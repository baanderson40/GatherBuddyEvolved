using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;
using GatherBuddy.Vulcan;
using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

public static class CraftingGameInterop
{
    private static readonly TimeSpan QuickSynthesisStartTimeout = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan QuickSynthesisCloseRetryDelay = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan QuickSynthesisCloseTimeout = TimeSpan.FromSeconds(5);
    private const int QuickSynthesisCloseMaxAttempts = 5;

    public enum CraftPreparationFailureReason
    {
        MissingIngredientsUnableToSelect,
        MissingMaterialsUnableToQuickSynth,
        FolderReservation,
        FolderInventoryUnavailable,
    }

    private static string GetItemName(uint itemId)
        => Dalamud.GameData.GetExcelSheet<Item>()?.TryGetRow(itemId, out var item) == true
            ? item.Name.ExtractText()
            : $"Item {itemId}";

    public sealed record CraftPreparationFailure(
        uint RecipeId,
        CraftPreparationFailureReason Reason,
        uint ItemId,
        int Needed,
        int AvailableNQ,
        int AvailableHQ,
        string Details);

    private enum IngredientAssignmentResult
    {
        Success,
        Retry,
        Fatal,
    }


    public enum CraftState
    {
        IdleNormal,
        PreparingCraft,
        WaitStart,
        InProgress,
        WaitAction,
        WaitFinish,
        IdleBetween,
        QuickSynthesis,
        InvalidState
    }

    private static CraftState _currentState = CraftState.IdleNormal;
    private static Recipe? _currentRecipe = null;
    private static uint? _currentRecipeId = null;
    private static Vulcan.CraftState? _vulcanCraftState = null;
    private static Vulcan.StepState? _vulcanStepState = null;
    private static CraftingActionExecutor? _actionExecutor = null;
    private static CraftingQualityPolicy? _currentQualityPolicy = null;
    private static Dictionary<uint, int>? _currentIngredientPreferences = null;
    private static bool _currentUseAllNQ = false;
    private static int _quickSynthTarget = 0;
    private static int _quickSynthCompleted = 0;
    private static bool _quickSynthWindowSeen = false;
    private static bool _foreignSynthesisLogged;
    private static DateTime _quickSynthStartRequestedAt = DateTime.MinValue;
    private static DateTime _quickSynthCloseStartedAt = DateTime.MinValue;
    private static DateTime _quickSynthLastCloseAttemptAt = DateTime.MinValue;
    private static int _quickSynthCloseAttempts = 0;
    private static bool _quickSynthCloseFailureHandled = false;
    private static readonly Dictionary<uint, bool> _equipmentItemCache = [];
    private static Vulcan.UserMacroLibrary? _userMacroLibrary = null;
    private static string? _currentSelectedMacroId = null;
    private static DateTime _taskManagerIdleSince = DateTime.MinValue;
    private static DateTime _nextActionAllowedAt = DateTime.MinValue;
    private static CraftPreparationFailure? _lastPreparationFailure = null;
    private static VulcanSolverMode _effectiveSolverMode;
    private static bool _adaptiveCraftRequired; // Latched before synthesis; stop/configuration cannot enable legacy fallback.


    public static Vulcan.UserMacroLibrary UserMacroLibrary => _userMacroLibrary ??= new();
    public static event Action<CraftState>? StateChanged;
    public static event Action<Recipe?, uint>? CraftStarted;
    public static event Action<Recipe?, bool>? CraftFinished;
    public static event Action<Recipe?>? CraftAdvanced;
    public static event Action<int, int>? QuickSynthProgress;

    public static CraftState CurrentState => _currentState;
    public static Recipe? CurrentRecipe => _currentRecipe;

    internal static bool AdaptiveSelected => _effectiveSolverMode == VulcanSolverMode.Adaptive;

    internal static bool CanStartSolver(VulcanSolverMode mode, uint recipeId, string? selectedMacroId,
        bool quickSynthesis, out string reason)
    {
        reason = "";
        if (quickSynthesis || mode != VulcanSolverMode.Adaptive) return true;
        return AdaptiveSolverSelection.CanStart(mode, quickSynthesis,
            AdaptiveLiveDiagnostics.OwnsCraft || AdaptiveLiveDiagnostics.Preparing, !string.IsNullOrEmpty(selectedMacroId)
                || (UserMacroLibrary.GetMacrosForRecipe(recipeId).Count > 0), out reason);
    }

    internal static bool TryResolveAdaptiveGoal(Vulcan.Adaptive.AdaptiveCraftSnapshot craft,
        out Vulcan.Adaptive.AdaptiveCraftGoal? goal, out string source, out string reason)
    {
        goal = null;
        source = "";
        reason = "Selected macro has no declared quality goal; live trial refuses to override it.";
        if (!string.IsNullOrEmpty(_currentSelectedMacroId)
            || CraftingProcessor.SolverDefinitions.Any(definition => definition is UserMacroSolverDefinition)
                && (_userMacroLibrary?.GetMacrosForRecipe(craft.RecipeId).Count ?? 0) > 0) return false;
        try
        {
            var mode = _effectiveSolverMode switch
            {
                VulcanSolverMode.ProgressOnly => Vulcan.Adaptive.AdaptiveLivePolicyMode.ProgressOnly,
                VulcanSolverMode.StandardSolver => Vulcan.Adaptive.AdaptiveLivePolicyMode.Standard,
                VulcanSolverMode.PureRaphael => Vulcan.Adaptive.AdaptiveLivePolicyMode.Raphael,
                VulcanSolverMode.Adaptive => Vulcan.Adaptive.AdaptiveLivePolicyMode.Adaptive,
                _ => throw new NotSupportedException("Unsupported selected solver policy."),
            };
            var config = GatherBuddy.Config.StandardSolverConfig;
            var policy = new Vulcan.Adaptive.AdaptiveLiveGoalPolicy(mode,
                mode == Vulcan.Adaptive.AdaptiveLivePolicyMode.Standard ? config.MaxPercentage : 100,
                mode == Vulcan.Adaptive.AdaptiveLivePolicyMode.Standard ? config.SolverCollectibleMode
                    : mode == Vulcan.Adaptive.AdaptiveLivePolicyMode.Adaptive ? GatherBuddy.Config.RaphaelSolverConfig.AdaptiveCollectabilityTier : 3);
            goal = policy.Resolve(craft);
            source = $"Active per-craft solver policy: {policy}; ingredient override={_currentQualityPolicy?.OverrideMode}; delayMs={GatherBuddy.Config.VulcanExecutionDelayMs}";
            reason = "Active policy captured; not diagnostic full raw quality.";
            return true;
        }
        catch (Exception error) when (error is ArgumentException or NotSupportedException)
        { reason = error.Message; return false; }
    }

    public static void Initialize()
    {
        _currentState = CraftState.IdleNormal;
        ResetQuickSynthesisState();
        _actionExecutor = new CraftingActionExecutor();
        _userMacroLibrary = new Vulcan.UserMacroLibrary();
        _userMacroLibrary.LoadFromConfig();
        CraftingProcessor.Setup();
        // Register UserMacro solver first (highest priority)
        CraftingProcessor.RegisterSolver(new Vulcan.UserMacroSolverDefinition(_userMacroLibrary));

        var solverMode = GatherBuddy.Config.RaphaelSolverConfig.SolverMode;
        _effectiveSolverMode = solverMode;
        switch (solverMode)
        {
            case VulcanSolverMode.PureRaphael:
                CraftingProcessor.RegisterSolver(new Vulcan.RaphaelSolverDefinition(GatherBuddy.RaphaelSolveCoordinator));
                break;
            case VulcanSolverMode.StandardSolver:
                CraftingProcessor.RegisterSolver(new Vulcan.StandardSolverDefinition());
                GatherBuddy.Log.Debug($"[CraftingGameInterop] Registered StandardSolver");
                break;
            case VulcanSolverMode.Adaptive:
                CraftingProcessor.UnregisterSolver(new Vulcan.ProgressOnlySolverDefinition());
                break;
        }
    }

    public static void ReloadSolvers()
    {
        if (AdaptiveLiveDiagnostics.OwnsCraft || AdaptiveLiveDiagnostics.Preparing) AdaptiveLiveDiagnostics.Stop("Solver configuration changed during Adaptive craft preparation/execution.");
        CraftingProcessor.Setup();

        // Re-register UserMacro solver first (highest priority)
        if (_userMacroLibrary != null)
        {
            CraftingProcessor.RegisterSolver(new Vulcan.UserMacroSolverDefinition(_userMacroLibrary));
        }

        var solverMode = GatherBuddy.Config.RaphaelSolverConfig.SolverMode;
        _effectiveSolverMode = solverMode;
        switch (solverMode)
        {
            case VulcanSolverMode.PureRaphael:
                CraftingProcessor.RegisterSolver(new Vulcan.RaphaelSolverDefinition(GatherBuddy.RaphaelSolveCoordinator));
                break;
            case VulcanSolverMode.StandardSolver:
                CraftingProcessor.RegisterSolver(new Vulcan.StandardSolverDefinition());
                GatherBuddy.Log.Debug($"[CraftingGameInterop] Reloaded: Registered StandardSolver");
                break;
            case VulcanSolverMode.Adaptive:
                CraftingProcessor.UnregisterSolver(new Vulcan.ProgressOnlySolverDefinition());
                break;
        }
    }

    public static void ReloadSolversForCraft(VulcanSolverMode mode, bool registerUserMacroSolver = true)
    {
        if (AdaptiveLiveDiagnostics.OwnsCraft || AdaptiveLiveDiagnostics.Preparing) AdaptiveLiveDiagnostics.Stop("Per-craft solver configuration changed during Adaptive craft preparation/execution.");
        _effectiveSolverMode = mode;
        GatherBuddy.Log.Debug($"[CraftingGameInterop] ReloadSolversForCraft: {mode}");
        CraftingProcessor.Setup();
        if (registerUserMacroSolver && _userMacroLibrary != null)
        {
            if (_userMacroLibrary != null)
            {
                CraftingProcessor.RegisterSolver(new Vulcan.UserMacroSolverDefinition(_userMacroLibrary));
            }
        }

        switch (mode)
        {
            case VulcanSolverMode.PureRaphael:
                CraftingProcessor.RegisterSolver(new Vulcan.RaphaelSolverDefinition(GatherBuddy.RaphaelSolveCoordinator));
                break;
            case VulcanSolverMode.StandardSolver:
                CraftingProcessor.RegisterSolver(new Vulcan.StandardSolverDefinition());
                GatherBuddy.Log.Debug($"[CraftingGameInterop] Registered StandardSolver");
                break;
            case VulcanSolverMode.Adaptive:
                CraftingProcessor.UnregisterSolver(new Vulcan.ProgressOnlySolverDefinition());
                break;
        }
    }

    public static void Dispose()
    {
        _pendingHomeTravel?.Cancel();
        _pendingHomeTravel = null;
        _pendingHomeCraft = null;
        AdaptiveLiveDiagnostics.Shutdown();
        AdaptiveShadowDiagnostics.Shutdown();
        _adaptiveCraftRequired = false;
        _currentRecipe = null;
        _currentRecipeId = null;
        _currentState = CraftState.IdleNormal;
        _vulcanCraftState = null;
        _vulcanStepState = null;
        _currentQualityPolicy = null;
        _currentSelectedMacroId = null;
        _lastPreparationFailure = null;
        ResetQuickSynthesisState();
        CraftingProcessor.Dispose();
    }

    public static void SetIngredientPreferences(Dictionary<uint, int>? preferences, bool useAllNQ = false)
    {
        if (AdaptiveLiveDiagnostics.OwnsCraft || AdaptiveLiveDiagnostics.Preparing) AdaptiveLiveDiagnostics.Stop("Ingredient policy changed during Adaptive craft preparation/execution.");
        _currentIngredientPreferences = preferences;
        _currentUseAllNQ = useAllNQ;
        _currentQualityPolicy = null;
    }

    public static void SetQualityPolicy(CraftingQualityPolicy? qualityPolicy)
    {
        if (AdaptiveLiveDiagnostics.OwnsCraft || AdaptiveLiveDiagnostics.Preparing) AdaptiveLiveDiagnostics.Stop("Quality policy changed during Adaptive craft preparation/execution.");
        _currentQualityPolicy = qualityPolicy;
        _currentIngredientPreferences = qualityPolicy?.BuildGuaranteedHQPreferences();
        _currentUseAllNQ = false;
    }

    public static void SetSelectedMacro(string? macroId)
    {
        if (AdaptiveLiveDiagnostics.OwnsCraft || AdaptiveLiveDiagnostics.Preparing) AdaptiveLiveDiagnostics.Stop("Macro selection changed during Adaptive craft preparation/execution.");
        _currentSelectedMacroId = macroId;
    }

    public static string? GetSelectedMacro()
    {
        return _currentSelectedMacroId;
    }

    internal static bool TryGetAdaptiveExpectedInitialQuality(Recipe recipe, out int quality)
    {
        var policy = GetActiveQualityPolicy();
        quality = policy?.CalculateGuaranteedInitialQuality(recipe) ?? 0;
        return policy != null; // A solve estimate, never a reported native observation.
    }

    public static bool TryConsumePreparationFailure(out CraftPreparationFailure failure)
    {
        if (_lastPreparationFailure == null)
        {
            failure = null!;
            return false;
        }

        failure = _lastPreparationFailure;
        _lastPreparationFailure = null;
        return true;
    }

    public static void CancelCurrentCraft()
    {
        _pendingHomeTravel?.Cancel();
        _pendingHomeTravel = null;
        _pendingHomeCraft = null;
        AdaptiveLiveDiagnostics.Stop("Managed crafting cancelled; no fallback.");
        AdaptiveLiveDiagnostics.End(false);
        _adaptiveCraftRequired = false;
        AdaptiveShadowDiagnostics.EndCraft("Managed crafting cancelled; shadow session revoked.");
        var previousState = _currentState;
        GatherBuddy.AutoGather?.TaskManager.Abort();
        ResetQuickSynthesisState();
        _currentRecipe = null;
        _currentRecipeId = null;
        _vulcanCraftState = null;
        _vulcanStepState = null;
        _currentQualityPolicy = null;
        _currentIngredientPreferences = null;
        _currentUseAllNQ = false;
        _currentSelectedMacroId = null;
        _taskManagerIdleSince = DateTime.MinValue;
        _nextActionAllowedAt = DateTime.MinValue;
        _lastPreparationFailure = null;
        CraftingProcessor.Dispose();
        var nextState = Dalamud.Conditions[ConditionFlag.Crafting]
                     || Dalamud.Conditions[ConditionFlag.PreparingToCraft]
                     || Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction]
            ? CraftState.InvalidState
            : CraftState.IdleNormal;
        _currentState = nextState;

        if (previousState != nextState)
        {
            StateChanged?.Invoke(nextState);
        }
    }
    private static PreCraftHomeTravelHost? _pendingHomeTravel;
    private static (Recipe Recipe, uint Quantity, bool Quick)? _pendingHomeCraft;
    internal static bool HasPendingHomeTravel => _pendingHomeCraft != null;
    internal static void ObserveHomeTravel() => _pendingHomeTravel?.Observe();

    public static void StartCraft(Recipe recipe, uint quantity, bool useQuickSynthesis = false,
        bool homeTravelHandled = false, Action<bool>? measure = null)
    {
        if (!Marketboard.MarketboardTravelIntegration.CanStartAutomation()) return;
        if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true) return;
        if (recipe.RowId == 0)
        {
            return;
        }

        if (!CanStartSolver(_effectiveSolverMode, recipe.RowId, _currentSelectedMacroId, useQuickSynthesis, out var solverReason))
        {
            AdaptiveLiveDiagnostics.Stop(solverReason, recipe.RowId);
            GatherBuddy.Log.Warning($"[Crafting] {solverReason}");
            return;
        }
        if (_pendingHomeCraft != null) return;
        if (!homeTravelHandled && GatherBuddy.Config.VulcanReturnHomeBeforeCrafting)
        {
            _pendingHomeTravel = new();
            _pendingHomeCraft = (recipe, quantity, useQuickSynthesis);
            if (_currentState == CraftState.IdleNormal) _currentState = CraftState.PreparingCraft;
            return;
        }

        ResetQuickSynthesisState();
        _currentRecipe = recipe;
        _currentRecipeId = recipe.RowId;
        _currentState = CraftState.PreparingCraft;
        _taskManagerIdleSince = DateTime.MinValue;
        _lastPreparationFailure = null;
        _adaptiveCraftRequired = !useQuickSynthesis && AdaptiveSelected;
        GatherBuddy.Log.Debug($"[Crafting] StartCraft - entering PreparingCraft state (QuickSynth={useQuickSynthesis})");

        var tm = GatherBuddy.AutoGather?.TaskManager;
        if (tm == null)
        {
            return;
        }

        var preparation = _adaptiveCraftRequired ? AdaptiveLiveDiagnostics.BeginSeedPreparation(recipe.RowId) : default;
        if (_adaptiveCraftRequired)
            tm.Enqueue(() => AdaptiveLiveDiagnostics.PrepareCaptureForCraft(preparation, recipe.RowId),
                AdaptiveLiveDiagnostics.PreparationTimeoutMs + 30_000, true, "PrepareAdaptiveCapture");
        tm.Enqueue(() =>
        {
            measure?.Invoke(true);
            return OpenRecipe(recipe.RowId);
        }, 3000, "OpenRecipe");
        tm.Enqueue(() => WaitForRecipeOpen(), 3000, true, "WaitForRecipeOpen");

        if (useQuickSynthesis)
        {
            tm.DelayNext(500);
            tm.Enqueue(() => { ExecuteQuickSynthesis((int)quantity); return true; }, 3000, "ExecuteQuickSynthesis");
        }
        else
        {
            tm.DelayNext(150);
            tm.Enqueue(() => WaitForIngredientsAssigned(), 3000, true, "WaitForIngredientsAssigned");
            if (_adaptiveCraftRequired)
            {
                tm.Enqueue(() =>
                {
                    measure?.Invoke(false);
                    return WaitForAdaptiveSeed(preparation, recipe);
                }, AdaptiveLiveDiagnostics.PreparationTimeoutMs + 30_000,
                    true, "PrepareAdaptiveSeed");
                tm.Enqueue(() => ExecuteAdaptivePreparedCraft(preparation, recipe, measure), 3000, "ExecuteAdaptivePreparedCraft");
            }
            else tm.Enqueue(() => ExecuteCraft(), 3000, "ExecuteCraft");
        }

        GatherBuddy.Log.Information($"[Crafting] Starting craft of {recipe.ItemResult.Value.Name.ExtractText()} (qty: {quantity}, QuickSynth={useQuickSynthesis})");
    }

    private static unsafe bool OpenRecipe(uint recipeId)
    {
        try
        {
            var recipeNote = FFXIVClientStructs.FFXIV.Client.Game.UI.RecipeNote.Instance();
            if (recipeNote != null && recipeNote->RecipeList != null)
            {
                var selectedRecipe = recipeNote->RecipeList->SelectedRecipe;
                if (selectedRecipe != null && selectedRecipe->RecipeId == recipeId)
                {
                    GatherBuddy.Log.Debug($"[Crafting] Recipe {recipeId} already selected, skipping OpenRecipe");
                    return true;
                }
            }

            var agent = AgentRecipeNote.Instance();
            if (agent == null)
            {
                return false;
            }

            agent->OpenRecipeByRecipeId(recipeId);
            GatherBuddy.Log.Debug($"[Crafting] Opened recipe {recipeId}");
            return true;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Crafting] Failed to open recipe: {ex.Message}");
            return false;
        }
    }

    private static unsafe bool WaitForRecipeOpen()
    {
        try
        {
            var addon = Dalamud.GameGui.GetAddonByName("RecipeNote");
            if (addon != null && addon.Address != nint.Zero)
            {
                var atkUnit = (AtkUnitBase*)addon.Address;
                if (atkUnit != null && atkUnit->IsVisible)
                {
                    return true;
                }
            }
        }
        catch { }

        return false;
    }

    private static unsafe bool? WaitForIngredientsAssigned()
    {
        try
        {
            var addon = Dalamud.GameGui.GetAddonByName("RecipeNote");
            if (addon == null || addon.Address == nint.Zero)
            {
                GatherBuddy.Log.Debug("[Crafting] WaitForIngredientsAssigned: RecipeNote not found, re-opening");
                if (_currentRecipeId.HasValue)
                {
                    OpenRecipe(_currentRecipeId.Value);
                }

                return false;
            }

            var atkUnit = (AtkUnitBase*)addon.Address;
            if (atkUnit == null || !atkUnit->IsVisible)
            {
                GatherBuddy.Log.Debug("[Crafting] WaitForIngredientsAssigned: RecipeNote not visible, re-opening");
                if (_currentRecipeId.HasValue)
                {
                    OpenRecipe(_currentRecipeId.Value);
                }

                return false;
            }
            return SelectIngredientsForCraft() switch
            {
                IngredientAssignmentResult.Success => true,
                IngredientAssignmentResult.Fatal => null,
                _ => false,
            };
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Crafting] Failed to validate ingredients: {ex.Message}");
            return false;
        }
    }

    private static unsafe IngredientAssignmentResult SelectIngredientsForCraft()
    {
        try
        {
            var addon = Dalamud.GameGui.GetAddonByName("RecipeNote");
            if (addon == null || addon.Address == nint.Zero)
            {
                GatherBuddy.Log.Debug($"[Crafting] RecipeNote addon not found");
                return IngredientAssignmentResult.Retry;
            }

            var atkUnit = (AtkUnitBase*)addon.Address;
            var recipeNote = FFXIVClientStructs.FFXIV.Client.Game.UI.RecipeNote.Instance();
            if (recipeNote == null || recipeNote->RecipeList == null)
            {
                GatherBuddy.Log.Debug($"[Crafting] RecipeNote or RecipeList is null");
                return IngredientAssignmentResult.Retry;
            }

            var recipeData = recipeNote->RecipeList;
            var selectedRecipe = recipeData->SelectedRecipe;
            if (selectedRecipe == null)
            {
                GatherBuddy.Log.Debug($"[Crafting] SelectedRecipe is null");
                return IngredientAssignmentResult.Retry;
            }
            var qualityPolicy = GetActiveQualityPolicy();
            if (qualityPolicy == null)
            {
                GatherBuddy.Log.Debug("[Crafting] Quality policy unavailable during ingredient assignment");
                return IngredientAssignmentResult.Retry;
            }

            var ingredients = RecipeNoteExt.GetIngredientsSpan(selectedRecipe);
            var folder = CraftingGatherBridge.FolderInventory;
            for (var i = 0; i < ingredients.Length; i++)
            {
                var ingredient = ingredients[i];
                if (ingredient.ItemId == 0)
                {
                    break;
                }

                if (ingredient.NumTotal == 0)
                {
                    continue;
                }

                var availableCounts = GetInventoryAvailableCounts(ingredient.ItemId);
                var selectableNQ = (int)ingredient.NumAvailableNQ;
                var selectableHQ = (int)ingredient.NumAvailableHQ;
                if (folder?.Protects(ingredient.ItemId) == true)
                {
                    var available = folder.Available(ingredient.ItemId, new(availableCounts.NQ, availableCounts.HQ));
                    availableCounts = (available.NQ, available.HQ);
                    selectableNQ = Math.Min(selectableNQ, available.NQ);
                    selectableHQ = Math.Min(selectableHQ, available.HQ);
                }
                if (availableCounts.NQ + availableCounts.HQ < ingredient.NumTotal)
                {
                    SetMissingIngredientFailure(ingredient.ItemId, ingredient.NumTotal, availableCounts.NQ, availableCounts.HQ);
                    return IngredientAssignmentResult.Fatal;
                }
                if (!qualityPolicy.TryResolveIngredientSelection(
                        ingredient.ItemId,
                        selectableNQ,
                        selectableHQ,
                        out var desiredNQ,
                        out var desiredHQ,
                        out var failureDetails))
                {
                    SetMissingIngredientFailure(ingredient.ItemId, ingredient.NumTotal, selectableNQ, selectableHQ, failureDetails);
                    return IngredientAssignmentResult.Fatal;
                }
                if (ingredient.NumAssignedNQ == desiredNQ && ingredient.NumAssignedHQ == desiredHQ)
                {
                    continue;
                }

                if (qualityPolicy.UsesHQFallbackForNQPreference(ingredient.ItemId, desiredHQ))
                {
                    GatherBuddy.Log.Debug(
                        $"[Crafting] Using HQ fallback for NQ-preferred ingredient {ingredient.ItemId}: desired NQ={desiredNQ}, HQ={desiredHQ}");
                }
                else if (qualityPolicy.UsesNQFallbackForHQPreference(ingredient.ItemId, desiredNQ))
                {
                    GatherBuddy.Log.Debug(
                        $"[Crafting] Using NQ fallback for HQ-preferred ingredient {ingredient.ItemId}: desired NQ={desiredNQ}, HQ={desiredHQ}");
                }

                if (IsEquipmentIngredient(ingredient.ItemId))
                {
                    if (!SelectEquipmentIngredient(atkUnit, (uint)i, ingredient.ItemId, desiredHQ > 0))
                    {
                        GatherBuddy.Log.Debug(
                            $"[Crafting] Equipment ingredient selection did not apply for item {ingredient.ItemId}, retrying");
                        return IngredientAssignmentResult.Retry;
                    }

                    System.Threading.Thread.Sleep(150);
                    continue;
                }

                var missingHQ = Math.Max(0, desiredHQ - ingredient.NumAssignedHQ);
                if (missingHQ > 0 && ingredient.NumAvailableHQ >= missingHQ)
                {
                    for (var m = 0; m < missingHQ; m++)
                    {
                        ClickMaterial(atkUnit, (uint)i, true);
                    }
                }
                var missingNQ = Math.Max(0, desiredNQ - ingredient.NumAssignedNQ);
                if (missingNQ > 0 && ingredient.NumAvailableNQ >= missingNQ)
                {
                    for (var m = 0; m < missingNQ; m++)
                    {
                        ClickMaterial(atkUnit, (uint)i, false);
                    }
                }
            }

            System.Threading.Thread.Sleep(50);
            if (!AreIngredientsAssigned())
            {
                return IngredientAssignmentResult.Retry;
            }

            _lastPreparationFailure = null;
            GatherBuddy.Log.Debug($"[Crafting] Ingredients assigned, ready to craft");
            return IngredientAssignmentResult.Success;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Debug($"[Crafting] Error selecting ingredients: {ex.Message}\n{ex.StackTrace}");
            return IngredientAssignmentResult.Retry;
        }
    }

    private static unsafe void ClickMaterial(AtkUnitBase* recipeNoteUnit, uint index, bool hq)
    {
        try
        {
            var callbackIndex = index;
            if (hq)
            {
                callbackIndex += 0x10_000;
            }

            Callback.Fire(recipeNoteUnit, false, 6, callbackIndex, 0);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Debug($"[Crafting] Error clicking material: {ex.Message}");
        }
    }

    private static bool IsEquipmentIngredient(uint itemId)
    {
        if (_equipmentItemCache.TryGetValue(itemId, out var cached))
        {
            return cached;
        }

        try
        {
            var itemSheet = Dalamud.GameData.GetExcelSheet<Item>();
            if (itemSheet == null)
            {
                return false;
            }

            if (!itemSheet.TryGetRow(itemId, out var item))
            {
                return false;
            }

            var isEquipment = item.EquipSlotCategory.RowId > 0;
            _equipmentItemCache[itemId] = isEquipment;
            return isEquipment;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Debug($"[Crafting] Error checking if item {itemId} is equipment: {ex.Message}");
            return false;
        }
    }

    private static unsafe bool SelectEquipmentIngredient(AtkUnitBase* recipeNoteUnit, uint index, uint itemId, bool preferHQ)
    {
        try
        {
            var componentNode = recipeNoteUnit->GetComponentNodeById(89 + index);
            if (componentNode == null || !componentNode->AtkResNode.IsVisible())
            {
                GatherBuddy.Log.Warning($"[Crafting] Ingredient node {index} not found or not visible");
                return false;
            }

            if (componentNode->Component == null)
            {
                GatherBuddy.Log.Warning($"[Crafting] Component is null for ingredient {index}");
                return false;
            }

            var selectionButton = componentNode->Component->GetNodeById(7);
            if (selectionButton == null || !selectionButton->IsVisible())
            {
                return false;
            }

            var clickButtonNode = componentNode->Component->GetNodeById(5);
            if (clickButtonNode == null)
            {
                GatherBuddy.Log.Warning($"[Crafting] Click button node not found for ingredient {index}");
                return false;
            }

            var clickButton = clickButtonNode->GetAsAtkComponentButton();
            if (clickButton == null)
            {
                GatherBuddy.Log.Warning($"[Crafting] Click button not found for ingredient {index}");
                return false;
            }

            var buttonClickEvent = stackalloc AtkEvent[1];
            var eventData = (AtkEventData*)clickButtonNode;
            recipeNoteUnit->ReceiveEvent(AtkEventType.ButtonClick, 5, buttonClickEvent, eventData);

            System.Threading.Thread.Sleep(150);

            var contextMenuAddon = Dalamud.GameGui.GetAddonByName("ContextIconMenu");
            if (contextMenuAddon.Address == nint.Zero)
            {
                GatherBuddy.Log.Warning($"[Crafting] ContextIconMenu addon not found after button click");
                return false;
            }

            var contextMenu = (AtkUnitBase*)contextMenuAddon.Address;
            if (contextMenu == null || !contextMenu->IsVisible)
            {
                GatherBuddy.Log.Warning($"[Crafting] ContextIconMenu not visible after button click");
                return false;
            }

            var selectItemId = itemId;
            if (preferHQ)
            {
                selectItemId += 1_000_000;
            }

            Callback.Fire(contextMenu, true, 0, 0, 0, selectItemId, 0);

            System.Threading.Thread.Sleep(50);

            return true;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Crafting] Error selecting equipment ingredient: {ex.Message}\n{ex.StackTrace}");
            return false;
        }
    }

    public static void DebugClickRecipeNote(uint ingredientIndex, int clickCount, bool isHQ, bool autoOpen = false, uint recipeId = 0)
    {
        _ = DebugClickRecipeNoteAsync(ingredientIndex, clickCount, isHQ, autoOpen, recipeId);
    }

    private static async System.Threading.Tasks.Task DebugClickRecipeNoteAsync(uint ingredientIndex, int clickCount, bool isHQ, bool autoOpen, uint recipeId)
    {
        try
        {
            if (autoOpen)
            {
                GatherBuddy.Log.Information(recipeId > 0
                    ? $"[Debug] Opening Recipe Note for recipe {recipeId}..."
                    : "[Debug] Opening Recipe Note...");

                if (!OpenRecipeNoteUI(recipeId))
                {
                    GatherBuddy.Log.Warning("[Debug] Failed to open Recipe Note");
                    return;
                }

                GatherBuddy.Log.Information("[Debug] Waiting for Recipe Note to open...");
                for (var i = 0; i < 50; i++) // 5 second timeout
                {
                    var (isOpen, _, _, _, _, _, _) = GetIngredientState(ingredientIndex);
                    if (isOpen)
                    {
                        GatherBuddy.Log.Information("[Debug] Recipe Note opened successfully");
                        await System.Threading.Tasks.Task.Delay(200);
                        break;
                    }
                    await System.Threading.Tasks.Task.Delay(100);
                }
            }

            var (valid, beforeNQ, beforeHQ, itemId, availNQ, availHQ, needed) = GetIngredientState(ingredientIndex);
            if (!valid)
            {
                return;
            }

            GatherBuddy.Log.Information($"[Debug] Testing clicks on ingredient {ingredientIndex}: ItemId={itemId}, " +
                $"NQ avail={availNQ}, HQ avail={availHQ}, needed={needed}, clicking {clickCount} times (HQ={isHQ})");
            GatherBuddy.Log.Information($"[Debug] Before: Assigned NQ={beforeNQ}, Assigned HQ={beforeHQ}");

            for (var i = 0; i < clickCount; i++)
            {
                ClickMaterialSafe(ingredientIndex, isHQ);
                await System.Threading.Tasks.Task.Delay(50);
            }

            await System.Threading.Tasks.Task.Delay(200);

            var (validAfter, afterNQ, afterHQ, _, _, _, _) = GetIngredientState(ingredientIndex);
            if (!validAfter)
            {
                return;
            }

            GatherBuddy.Log.Information($"[Debug] After: Assigned NQ={afterNQ}, Assigned HQ={afterHQ}");
            var actualClicks = isHQ ? (afterHQ - beforeHQ) : (afterNQ - beforeNQ);
            GatherBuddy.Log.Information($"[Debug] Result: Requested {clickCount} clicks, {actualClicks} were registered (success rate: {actualClicks * 100.0 / clickCount:F1}%)");
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Debug] Error testing Recipe Note clicks: {ex.Message}\n{ex.StackTrace}");
        }
    }

    private static unsafe (bool valid, int assignedNQ, int assignedHQ, uint itemId, int availNQ, int availHQ, int needed) GetIngredientState(uint ingredientIndex)
    {
        var addon = Dalamud.GameGui.GetAddonByName("RecipeNote");
        if (addon == null || addon.Address == nint.Zero)
        {
            GatherBuddy.Log.Warning("[Debug] RecipeNote window not open");
            return (false, 0, 0, 0, 0, 0, 0);
        }

        var atkUnit = (AtkUnitBase*)addon.Address;
        if (atkUnit == null || !atkUnit->IsVisible)
        {
            GatherBuddy.Log.Warning("[Debug] RecipeNote window not visible");
            return (false, 0, 0, 0, 0, 0, 0);
        }

        var recipeNote = FFXIVClientStructs.FFXIV.Client.Game.UI.RecipeNote.Instance();
        if (recipeNote == null || recipeNote->RecipeList == null)
        {
            GatherBuddy.Log.Warning("[Debug] RecipeNote data not available");
            return (false, 0, 0, 0, 0, 0, 0);
        }

        var selectedRecipe = recipeNote->RecipeList->SelectedRecipe;
        if (selectedRecipe == null)
        {
            GatherBuddy.Log.Warning("[Debug] No recipe selected");
            return (false, 0, 0, 0, 0, 0, 0);
        }

        var ingredients = RecipeNoteExt.GetIngredientsSpan(selectedRecipe);
        if (ingredientIndex >= ingredients.Length)
        {
            GatherBuddy.Log.Warning($"[Debug] Ingredient index {ingredientIndex} out of range (recipe has {ingredients.Length} ingredients)");
            return (false, 0, 0, 0, 0, 0, 0);
        }

        var ingredient = ingredients[(int)ingredientIndex];
        return (true, ingredient.NumAssignedNQ, ingredient.NumAssignedHQ, ingredient.ItemId,
                ingredient.NumAvailableNQ, ingredient.NumAvailableHQ, ingredient.NumTotal);
    }

    private static unsafe void ClickMaterialSafe(uint ingredientIndex, bool isHQ)
    {
        var addon = Dalamud.GameGui.GetAddonByName("RecipeNote");
        if (addon == null || addon.Address == nint.Zero)
        {
            return;
        }

        var atkUnit = (AtkUnitBase*)addon.Address;
        if (atkUnit == null)
        {
            return;
        }

        ClickMaterial(atkUnit, ingredientIndex, isHQ);
    }

    private static unsafe bool OpenRecipeNoteUI(uint recipeId = 0)
    {
        try
        {
            var addon = Dalamud.GameGui.GetAddonByName("RecipeNote");
            if (addon != null && addon.Address != nint.Zero)
            {
                var atkUnit = (AtkUnitBase*)addon.Address;
                if (atkUnit != null && atkUnit->IsVisible)
                {
                    if (recipeId > 0)
                    {
                        GatherBuddy.Log.Debug($"[Debug] Recipe Note already open, switching to recipe {recipeId}");
                    }
                    else
                    {
                        GatherBuddy.Log.Debug("[Debug] Recipe Note already open");
                        return true;
                    }
                }
            }

            var agent = AgentRecipeNote.Instance();
            if (agent == null)
            {
                GatherBuddy.Log.Warning("[Debug] AgentRecipeNote not available");
                return false;
            }

            agent->OpenRecipeByRecipeId(recipeId);
            return true;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Debug] Failed to open Recipe Note: {ex.Message}");
            return false;
        }
    }

    private static unsafe bool? WaitForAdaptiveSeed(Guid ticket, Recipe recipe)
    {
        if (!Dalamud.Framework.IsInFrameworkUpdateThread) return null;
        if (!AdaptiveLiveDiagnostics.IsSeedPreparationCurrent(ticket, recipe.RowId)) return null;
        if (_currentRecipeId != recipe.RowId) return null;
        var note = FFXIVClientStructs.FFXIV.Client.Game.UI.RecipeNote.Instance();
        if (note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null) return false;
        if (note->RecipeList->SelectedRecipe->RecipeId != recipe.RowId)
        {
            AdaptiveLiveDiagnostics.Stop("Selected recipe changed during Adaptive preparation; synthesis not sent.");
            return null;
        }
        return AdaptiveLiveDiagnostics.PrepareSeed(ticket, recipe);
    }

    private static bool? ExecuteAdaptivePreparedCraft(Guid ticket, Recipe recipe, Action<bool>? measure)
    {
        var ready = WaitForAdaptiveSeed(ticket, recipe); // Recheck ticket, pause and context immediately before synthesis.
        if (ready != true)
        {
            measure?.Invoke(false);
            return ready;
        }
        measure?.Invoke(true);
        return ExecuteCraft();
    }

    private static unsafe bool ExecuteCraft()
    {
        if (_adaptiveCraftRequired && (!AdaptiveSelected || !AdaptiveLiveDiagnostics.CaptureReady))
        {
            AdaptiveLiveDiagnostics.Stop("Adaptive startup stopped or unavailable before synthesis; no fallback or synthesis sent.");
            return false;
        }
        try
        {
            var addon = Dalamud.GameGui.GetAddonByName("RecipeNote");
            if (addon == null || addon.Address == nint.Zero)
            {
                return false;
            }

            var atkUnit = (AtkUnitBase*)addon.Address;
            if (atkUnit == null || !atkUnit->IsVisible)
            {
                return false;
            }

            if (CraftingGatherBridge.FolderInventory is { } folder
                && (!ValidateFolderIngredientAssignment(folder) || !CaptureFolderOutputBaseline())) return true;
            Callback.Fire(atkUnit, true, 8);
            GatherBuddy.Log.Information($"[Crafting] Craft started");
            return true;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Crafting] Failed to execute craft: {ex.Message}");
            return false;
        }
    }

    internal static int LimitFolderQuickSynth(CraftingFolderInventory folder, CraftingQualityPolicy policy, int quantity)
    {
        foreach (var (id, demand) in policy.IngredientDemands)
        {
            if (!folder.Protects(id)) continue;
            var owned = GetInventoryAvailableCounts(id);
            quantity = folder.LimitQuickSynth(id, new(owned.NQ, owned.HQ), demand.Total, quantity,
                policy.AllowHQMaterialsInQuickSynthesis);
        }
        return quantity;
    }

    private static unsafe bool ValidateFolderIngredientAssignment(CraftingFolderInventory folder)
    {
        var inventory = CraftingQueueProcessor.ValidateFolderInventory(folder, out var reason);
        if (inventory != FolderInventoryCheck.Verified)
            return RefuseFolderCraft(reason, inventory);
        var note = FFXIVClientStructs.FFXIV.Client.Game.UI.RecipeNote.Instance();
        if (note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null
            || note->RecipeList->SelectedRecipe->RecipeId != _currentRecipeId || !AreIngredientsAssigned())
            return RefuseFolderCraft("Recipe or ingredient selection changed before synthesis.");
        var assigned = new Dictionary<uint, AcquisitionInventory>();
        foreach (var ingredient in RecipeNoteExt.GetIngredientsSpan(note->RecipeList->SelectedRecipe))
        {
            if (ingredient.ItemId == 0) break;
            if (!folder.Protects(ingredient.ItemId)) continue;
            var used = assigned.GetValueOrDefault(ingredient.ItemId);
            assigned[ingredient.ItemId] = new(used.NQ + ingredient.NumAssignedNQ, used.HQ + ingredient.NumAssignedHQ);
        }
        if (GetActiveQualityPolicy() is not { } policy)
            return RefuseFolderCraft("Ingredient quality policy is unavailable.");
        foreach (var (id, demand) in policy.IngredientDemands)
        {
            if (!folder.Protects(id)) continue;
            var owned = GetInventoryAvailableCounts(id);
            var available = folder.Available(id, new(owned.NQ, owned.HQ));
            var used = assigned.GetValueOrDefault(id);
            if (used.NQ > available.NQ || used.HQ > available.HQ
                || demand.ConsumeSplit(available.NQ, available.HQ, out _, out _).Total > 0)
                return RefuseFolderCraft($"Ingredient selection for {GetItemName(id)} would use reserved folder stock. Adjust the RecipeNote selection or restock before resuming.");
        }
        return true;
    }

    private static bool RefuseFolderCraft(string reason, FolderInventoryCheck? inventory = null)
    {
        SetPreparationFailure(inventory == FolderInventoryCheck.Unreadable
            ? CraftPreparationFailureReason.FolderInventoryUnavailable
            : CraftPreparationFailureReason.FolderReservation, 0, 0, 0, 0, reason);
        return false;
    }

    private static bool CaptureFolderOutputBaseline()
        => (_currentRecipeId is { } id && CraftingGatherBridge.CaptureFolderSubmission(id))
            || RefuseFolderCraft("Could not verify the active folder recipe and capture its output inventory before synthesis.");

    public static unsafe void ExecuteQuickSynthesis(int quantity)
    {
        try
        {
            var recipeNoteAddon = Dalamud.GameGui.GetAddonByName("RecipeNote");
            if (recipeNoteAddon == null || recipeNoteAddon.Address == nint.Zero)
            {
                GatherBuddy.Log.Warning("[Crafting] RecipeNote not open for quick synthesis");
                return;
            }

            var atkUnit = (AtkUnitBase*)recipeNoteAddon.Address;
            if (atkUnit == null || !atkUnit->IsVisible)
            {
                GatherBuddy.Log.Warning("[Crafting] RecipeNote not visible for quick synthesis");
                return;
            }
            var qualityPolicy = _currentQualityPolicy;
            var allowHQMaterials = qualityPolicy?.AllowHQMaterialsInQuickSynthesis ?? true;
            if (!TryPrepareQuickSynthesisQuantity(quantity, allowHQMaterials, out var adjustedQuantity))
            {
                return;
            }

            _quickSynthTarget = adjustedQuantity;
            _quickSynthCompleted = 0;
            _quickSynthWindowSeen = false;
            _quickSynthStartRequestedAt = DateTime.MinValue;

            GatherBuddy.Log.Debug($"[Crafting] Opening quick synthesis dialog for {_quickSynthTarget} item(s)");
            Callback.Fire(atkUnit, true, 9);

            var tm = GatherBuddy.AutoGather?.TaskManager;
            if (tm == null)
            {
                return;
            }

            tm.DelayNext(200);
            tm.Enqueue(() => ConfirmQuickSynthesis(_quickSynthTarget), 3000, "ConfirmQuickSynthesis");
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Crafting] Failed to execute quick synthesis: {ex.Message}");
        }
    }

    private static unsafe bool TryPrepareQuickSynthesisQuantity(int requestedQuantity, bool allowHQMaterials, out int adjustedQuantity)
    {
        adjustedQuantity = Math.Clamp(requestedQuantity, 1, 99);

        var (canEvaluate, maxCraftable, blockingItemId, neededPerCraft, availableNQ, availableHQ) =
            EvaluateQuickSynthAvailability(allowHQMaterials);
        var hasRecipeNoteCraftableCount = TryReadRecipeNoteCraftableCount(out var recipeNoteCraftableCount);
        if (hasRecipeNoteCraftableCount)
        {
            GatherBuddy.Log.Debug($"[Crafting] Quick synthesis RecipeNote craftable count: {recipeNoteCraftableCount}");
            if (!canEvaluate || recipeNoteCraftableCount < maxCraftable)
            {
                maxCraftable = recipeNoteCraftableCount;
            }
        }

        if (!canEvaluate && !hasRecipeNoteCraftableCount)
        {
            GatherBuddy.Log.Debug("[Crafting] Quick synthesis material precheck unavailable, proceeding without clamp");
            return true;
        }

        GatherBuddy.Log.Debug(
            $"[Crafting] Quick synthesis material precheck: requested={requestedQuantity}, clamped={adjustedQuantity}, maxCraftable={maxCraftable}, allowHQMaterials={allowHQMaterials}");

        if (maxCraftable <= 0)
        {
            if (blockingItemId != 0)
            {
                var itemName = GetItemName(blockingItemId);
                var modeText = allowHQMaterials ? "using all available materials" : "using NQ-only materials";
                SetPreparationFailure(
                    CraftPreparationFailureReason.MissingMaterialsUnableToQuickSynth,
                    blockingItemId,
                    neededPerCraft,
                    availableNQ,
                    availableHQ,
                    $"unable to quick synth '{itemName}' (item {blockingItemId}) {modeText}: needed per craft {neededPerCraft}, available NQ={availableNQ}, HQ={availableHQ}");
                GatherBuddy.Log.Warning(
                    $"[Crafting] Quick synthesis blocked by missing materials for '{itemName}' (item {blockingItemId})");
            }
            else
            {
                SetPreparationFailure(
                    CraftPreparationFailureReason.MissingMaterialsUnableToQuickSynth,
                    0,
                    0,
                    0,
                    0,
                    "RecipeNote reports 0 craftable items from current inventory for quick synthesis");
                GatherBuddy.Log.Warning("[Crafting] Quick synthesis blocked because RecipeNote reports 0 craftable items from current inventory");
            }
            return false;
        }

        if (maxCraftable < adjustedQuantity)
        {
            var itemName = GetItemName(blockingItemId);
            GatherBuddy.Log.Warning(
                $"[Crafting] Quick synthesis batch reduced from {adjustedQuantity} to {maxCraftable} because '{itemName}' (item {blockingItemId}) is the limiting ingredient");
            adjustedQuantity = maxCraftable;
        }

        return true;
    }

    private static unsafe (bool CanEvaluate, int MaxCraftable, uint BlockingItemId, int NeededPerCraft, int AvailableNQ, int AvailableHQ) EvaluateQuickSynthAvailability(bool allowHQMaterials)
    {
        var recipeNote = FFXIVClientStructs.FFXIV.Client.Game.UI.RecipeNote.Instance();
        if (recipeNote == null || recipeNote->RecipeList == null || recipeNote->RecipeList->SelectedRecipe == null)
        {
            return (false, 0, 0, 0, 0, 0);
        }

        var ingredients = RecipeNoteExt.GetIngredientsSpan(recipeNote->RecipeList->SelectedRecipe);
        var maxCraftable = int.MaxValue;
        uint blockingItemId = 0;
        var blockingNeeded = 0;
        var blockingAvailableNQ = 0;
        var blockingAvailableHQ = 0;

        for (var i = 0; i < ingredients.Length; i++)
        {
            var ingredient = ingredients[i];
            if (ingredient.ItemId == 0)
            {
                break;
            }

            if (ingredient.NumTotal == 0)
            {
                continue;
            }

            var availableNQ = ingredient.NumAvailableNQ;
            var availableHQ = ingredient.NumAvailableHQ;
            var availableTotal = allowHQMaterials ? availableNQ + availableHQ : availableNQ;
            var craftableByIngredient = availableTotal / ingredient.NumTotal;

            GatherBuddy.Log.Debug(
                $"[Crafting] Quick synthesis ingredient check: item={ingredient.ItemId}, needed={ingredient.NumTotal}, availableNQ={availableNQ}, availableHQ={availableHQ}, allowHQMaterials={allowHQMaterials}, craftable={craftableByIngredient}");

            if (craftableByIngredient >= maxCraftable)
            {
                continue;
            }

            maxCraftable = craftableByIngredient;
            blockingItemId = ingredient.ItemId;
            blockingNeeded = ingredient.NumTotal;
            blockingAvailableNQ = availableNQ;
            blockingAvailableHQ = availableHQ;
        }

        if (maxCraftable == int.MaxValue)
        {
            return (false, 0, 0, 0, 0, 0);
        }

        return (true, maxCraftable, blockingItemId, blockingNeeded, blockingAvailableNQ, blockingAvailableHQ);
    }

    private static unsafe bool TryReadRecipeNoteCraftableCount(out int craftableCount)
    {
        craftableCount = 0;
        var addon = (AddonRecipeNote*)Dalamud.GameGui.GetAddonByName("RecipeNote").Address;
        if (addon == null || !addon->AtkUnitBase.IsVisible || addon->SelectedRecipeQuantityCraftableFromMaterialsInInventory == null)
        {
            return false;
        }

        return int.TryParse(addon->SelectedRecipeQuantityCraftableFromMaterialsInInventory->NodeText.ToString(), out craftableCount);
    }

    private static unsafe bool ConfirmQuickSynthesis(int quantity)
    {
        try
        {
            var quickSynthDialogAddon = Dalamud.GameGui.GetAddonByName("SynthesisSimpleDialog");
            if (quickSynthDialogAddon == null || quickSynthDialogAddon.Address == nint.Zero)
            {
                return false;
            }

            var dialogUnit = (AtkUnitBase*)quickSynthDialogAddon.Address;
            if (dialogUnit == null || !dialogUnit->IsVisible)
            {
                return false;
            }

            var clampedQuantity = Math.Min(quantity, 99);
            GatherBuddy.Log.Information($"[Crafting] Confirming quick synthesis for {clampedQuantity} items");
            var qualityPolicy = _currentQualityPolicy;
            var allowHQMaterials = qualityPolicy?.AllowHQMaterialsInQuickSynthesis ?? true;
            var synthesizeNQOnly = qualityPolicy?.OverrideMode == CraftingQualityOverrideMode.RequireNQOnly;
            if (CraftingGatherBridge.FolderInventory is { } folder)
            {
                var inventory = CraftingQueueProcessor.ValidateFolderInventory(folder, out var reason);
                var valid = inventory == FolderInventoryCheck.Verified;
                if (!valid || qualityPolicy == null || LimitFolderQuickSynth(folder, qualityPolicy, clampedQuantity) != clampedQuantity)
                {
                    RefuseFolderCraft(valid ? "Quick Synthesis can no longer start without risking reserved folder stock." : reason, inventory);
                    dialogUnit->Close(true);
                    return true;
                }
                var note = FFXIVClientStructs.FFXIV.Client.Game.UI.RecipeNote.Instance();
                if (note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null
                    || note->RecipeList->SelectedRecipe->RecipeId != _currentRecipeId)
                {
                    RefuseFolderCraft("Selected recipe changed before Quick Synthesis.");
                    dialogUnit->Close(true);
                    return true;
                }
                if (!CaptureFolderOutputBaseline())
                {
                    dialogUnit->Close(true);
                    return true;
                }
            }
            GatherBuddy.Log.Debug(
                $"[Crafting] Quick synthesis flags: allowHQMaterials={allowHQMaterials}, synthesizeNQOnly={synthesizeNQOnly}");

            var values = stackalloc AtkValue[3];
            values[0] = new()
            {
                Type = FFXIVClientStructs.FFXIV.Component.GUI.AtkValueType.Int,
                Int = clampedQuantity,
            };
            values[1] = new()
            {
                Type = FFXIVClientStructs.FFXIV.Component.GUI.AtkValueType.Bool,
                Byte = allowHQMaterials ? (byte)1 : (byte)0,
            };
            values[2] = new()
            {
                Type = FFXIVClientStructs.FFXIV.Component.GUI.AtkValueType.Bool,
                Byte = synthesizeNQOnly ? (byte)1 : (byte)0
            };
            Callback.Fire(dialogUnit, true, values[0], values[1], values[2]);
            _quickSynthStartRequestedAt = DateTime.Now;

            return true;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Crafting] Failed to confirm quick synthesis: {ex.Message}");
            return false;
        }
    }

    private static async void ExecuteSolverRecommendation(Vulcan.CraftState craft, Vulcan.StepState step, Solver.Recommendation recommendation)
    {
        if (AdaptiveLiveDiagnostics.OwnsCraft) return;
        if (_actionExecutor == null || recommendation.Action == VulcanSkill.None)
        {
            return;
        }

        var shadowRequest = default(Vulcan.Adaptive.AdaptiveShadowRequest);
        try
        {
            var canExecute = _actionExecutor.CanExecuteAction(recommendation.Action, craft, step);
            if (!canExecute)
            {
                GatherBuddy.Log.Debug($"[Crafting] Solver recommendation {recommendation.Action} could not be executed at {step}");
                return;
            }

            shadowRequest = AdaptiveShadowDiagnostics.RecordRequest(recommendation.Action);
            var success = await _actionExecutor.TryExecuteActionAsync(recommendation.Action);
            AdaptiveShadowDiagnostics.ReportRequest(shadowRequest, success);
            if (!success)
            {
                GatherBuddy.Log.Debug($"[Crafting] Solver recommendation {recommendation.Action} failed to execute after passing pre-check");
                return;
            }

            var (result, nextStep) = Vulcan.Simulator.Execute(craft, step, recommendation.Action, 0.5f, 0.5f);
            if (result == Vulcan.Simulator.ExecuteResult.Succeeded || result == Vulcan.Simulator.ExecuteResult.Failed)
            {
                _vulcanStepState = nextStep;
            }
        }
        catch (Exception ex)
        {
            AdaptiveShadowDiagnostics.ReportRequest(shadowRequest, false);
            GatherBuddy.Log.Error($"[Crafting] Error executing solver action: {ex.Message}");
        }
    }

    private static void CheckGatherToCraftTransition()
    {
        if (!CraftingGatherBridge.WaitingForGatherComplete)
        {
            return;
        }

        if (!GatherBuddy.AutoGather.Enabled && CraftingGatherBridge.IsGatheringComplete())
        {
            CraftingGatherBridge.OnGatherComplete();
        }
    }

    private static DateTime _lastJobSwitchAttempt = DateTime.MinValue;

    private static void RetryGatherToCraftAfterJobSwitch()
    {
        var timeSinceAttempt = (DateTime.Now - _lastJobSwitchAttempt).TotalSeconds;
        if (timeSinceAttempt < 2)
        {
            return;
        }

        _lastJobSwitchAttempt = DateTime.MinValue;
        CraftingGatherBridge.OnGatherComplete();
    }


    public static void Update()
    {
        CheckGatherToCraftTransition();
        if (_pendingHomeCraft is { } pending)
        {
            if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true) return;
            var admission = _pendingHomeTravel!.Tick(allowStart: true);
            if (admission is HomeTravelAdmission.Failed or HomeTravelAdmission.Cancelled)
            {
                Communicator.PrintError($"[Vulcan] {_pendingHomeTravel.Status}");
                _pendingHomeTravel.Cancel();
                _pendingHomeTravel = null;
                _pendingHomeCraft = null;
                _currentState = CraftState.IdleNormal;
                return;
            }
            if (admission != HomeTravelAdmission.Ready) return;
            _pendingHomeTravel.Consume();
            _pendingHomeTravel = null;
            _pendingHomeCraft = null;
            StartCraft(pending.Recipe, pending.Quantity, pending.Quick, homeTravelHandled: true);
        }
        if (_currentState != CraftState.IdleNormal)
        {
            GatherBuddy.Log.Verbose($"[Crafting] Update: state={_currentState}, Crafting={Dalamud.Conditions[ConditionFlag.Crafting]}, ExecutingAction={Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction]}");
        }

        var newState = _currentState switch
        {
            CraftState.IdleNormal => TransitionFromIdleNormal(),
            CraftState.PreparingCraft => TransitionFromPreparingCraft(),
            CraftState.WaitStart => TransitionFromWaitStart(),
            CraftState.InProgress => TransitionFromInProgress(),
            CraftState.WaitAction => TransitionFromWaitAction(),
            CraftState.WaitFinish => TransitionFromWaitFinish(),
            CraftState.IdleBetween => TransitionFromIdleBetween(),
            CraftState.QuickSynthesis => TransitionFromQuickSynthesis(),
            _ => TransitionFromInvalid()
        };

        if (newState != _currentState)
        {
            GatherBuddy.Log.Debug($"[Crafting] State transition: {_currentState} -> {newState}");
            _currentState = newState;
            StateChanged?.Invoke(newState);
        }
    }

    private static CraftState TransitionFromIdleNormal()
    {
        if (Dalamud.Conditions[ConditionFlag.Crafting])
        {
            return CraftState.IdleBetween;
        }

        if (Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction])
        {
            return CraftState.WaitStart;
        }

        return CraftState.IdleNormal;
    }


    private static unsafe bool AreIngredientsAssigned()
    {
        var recipeNote = FFXIVClientStructs.FFXIV.Client.Game.UI.RecipeNote.Instance();
        if (recipeNote == null || recipeNote->RecipeList == null || recipeNote->RecipeList->SelectedRecipe == null)
        {
            return false;
        }

        var ingredients = RecipeNoteExt.GetIngredientsSpan(recipeNote->RecipeList->SelectedRecipe);
        for (var i = 0; i < ingredients.Length; i++)
        {
            var ingredient = ingredients[i];
            if (ingredient.ItemId == 0)
            {
                break;
            }

            if (ingredient.NumTotal == 0)
            {
                continue;
            }

            if (ingredient.NumAssignedNQ + ingredient.NumAssignedHQ < ingredient.NumTotal)
            {
                GatherBuddy.Log.Debug($"[Crafting] Ingredient assignment incomplete for item {ingredient.ItemId}: assigned NQ={ingredient.NumAssignedNQ}, HQ={ingredient.NumAssignedHQ}, needed={ingredient.NumTotal}");
                return false;
            }
        }

        return true;
    }

    private static unsafe (int NQ, int HQ) GetInventoryAvailableCounts(uint itemId)
    {
        var inventoryManager = InventoryManager.Instance();
        if (inventoryManager == null)
        {
            return (0, 0);
        }

        return (
            (int)inventoryManager->GetInventoryItemCount(itemId, false, false, false),
            (int)inventoryManager->GetInventoryItemCount(itemId, true, false, false));
    }
    private static CraftingQualityPolicy? GetActiveQualityPolicy()
    {
        if (_currentQualityPolicy != null)
        {
            return _currentQualityPolicy;
        }

        if (!_currentRecipeId.HasValue)
        {
            return null;
        }

        return TryGetRecipe(_currentRecipeId.Value, out var recipe) && recipe.HasValue
            ? CraftingQualityPolicyResolver.Resolve(recipe.Value, null)
            : null;
    }

    private static void SetMissingIngredientFailure(uint itemId, int needed, int availableNQ, int availableHQ, string? detailsOverride = null)
        => SetPreparationFailure(
            CraftPreparationFailureReason.MissingIngredientsUnableToSelect,
            itemId,
            needed,
            availableNQ,
            availableHQ,
            detailsOverride);

    private static void SetPreparationFailure(
        CraftPreparationFailureReason reason,
        uint itemId,
        int needed,
        int availableNQ,
        int availableHQ,
        string? detailsOverride = null)
    {
        if (!_currentRecipeId.HasValue)
        {
            return;
        }

        var itemName = GetItemName(itemId);
        var details = detailsOverride ?? reason switch
        {
            CraftPreparationFailureReason.MissingMaterialsUnableToQuickSynth =>
                $"unable to quick synth '{itemName}' (item {itemId}): needed {needed}, available NQ={availableNQ}, HQ={availableHQ}",
            _ =>
                $"unable to select '{itemName}' (item {itemId}) in RecipeNote: needed {needed}, available NQ={availableNQ}, HQ={availableHQ}",
        };
        _lastPreparationFailure = new CraftPreparationFailure(
            _currentRecipeId.Value,
            reason,
            itemId,
            needed,
            availableNQ,
            availableHQ,
            details);
        GatherBuddy.Log.Warning($"[Crafting] Recipe {_currentRecipeId.Value} preparation failed ({reason}) due to missing materials: {details}");
    }
    private static CraftState TransitionFromPreparingCraft()
    {
        if (_lastPreparationFailure != null)
        {
            GatherBuddy.Log.Debug("[Crafting] PreparingCraft detected recorded preparation failure, forcing IdleNormal");
            _taskManagerIdleSince = DateTime.MinValue;
            return CraftState.IdleNormal;
        }

        if (_quickSynthStartRequestedAt != DateTime.MinValue)
        {
            return TransitionFromPreparingQuickSynthesis();
        }

        var tm = GatherBuddy.AutoGather?.TaskManager;
        if (tm != null && tm.IsBusy)
        {
            _taskManagerIdleSince = DateTime.MinValue;
            return CraftState.PreparingCraft;
        }

        if (Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction])
        {
            _taskManagerIdleSince = DateTime.MinValue;
            return CraftState.WaitStart;
        }

        if (Dalamud.Conditions[ConditionFlag.Crafting])
        {
            _taskManagerIdleSince = DateTime.MinValue;
            return CraftState.IdleBetween;
        }

        if (tm != null)
        {
            if (_taskManagerIdleSince == DateTime.MinValue)
            {
                _taskManagerIdleSince = DateTime.Now;
            }

            if ((DateTime.Now - _taskManagerIdleSince).TotalSeconds > 1.0)
            {
                GatherBuddy.Log.Warning("[Crafting] PreparingCraft: craft tasks completed but no crafting conditions after 1s, resetting to IdleNormal");
                _taskManagerIdleSince = DateTime.MinValue;
                return CraftState.IdleNormal;
            }
        }
        else
        {
            _taskManagerIdleSince = DateTime.MinValue;
        }

        return CraftState.PreparingCraft;
    }

    private static unsafe CraftState TransitionFromPreparingQuickSynthesis()
    {
        var quickSynthAddon = Dalamud.GameGui.GetAddonByName("SynthesisSimple");
        if (quickSynthAddon != null && quickSynthAddon.Address != nint.Zero)
        {
            var atkUnit = (AtkUnitBase*)quickSynthAddon.Address;
            if (atkUnit != null && atkUnit->IsVisible && atkUnit->AtkValuesCount >= 5)
            {
                GatherBuddy.Log.Debug("[Crafting] Quick synthesis start acknowledged by SynthesisSimple");
                _quickSynthWindowSeen = true;
                _quickSynthStartRequestedAt = DateTime.MinValue;
                _taskManagerIdleSince = DateTime.MinValue;
                return CraftState.QuickSynthesis;
            }
        }

        if (DateTime.Now - _quickSynthStartRequestedAt < QuickSynthesisStartTimeout)
        {
            return CraftState.PreparingCraft;
        }

        GatherBuddy.Log.Warning($"[Crafting] Quick synthesis start was not acknowledged within {QuickSynthesisStartTimeout.TotalSeconds:0} seconds, returning to idle for queue recovery");
        ResetQuickSynthesisState();
        _taskManagerIdleSince = DateTime.MinValue;
        return CraftState.IdleNormal;
    }

    private static void ResetQuickSynthesisState()
    {
        _quickSynthTarget = 0;
        _quickSynthCompleted = 0;
        _quickSynthWindowSeen = false;
        _quickSynthStartRequestedAt = DateTime.MinValue;
        _quickSynthCloseStartedAt = DateTime.MinValue;
        _quickSynthLastCloseAttemptAt = DateTime.MinValue;
        _quickSynthCloseAttempts = 0;
        _quickSynthCloseFailureHandled = false;
    }

    private static unsafe CraftState TransitionFromQuickSynthesis()
    {
        if (_quickSynthWindowSeen && Dalamud.Conditions[ConditionFlag.PreparingToCraft])
        {
            return CompleteQuickSynthesis();
        }

        var now = DateTime.Now;
        var quickSynthAddon = Dalamud.GameGui.GetAddonByName("SynthesisSimple");

        if (quickSynthAddon != null && quickSynthAddon.Address != nint.Zero)
        {
            var atkUnit = (AtkUnitBase*)quickSynthAddon.Address;
            if (atkUnit != null && atkUnit->IsVisible && atkUnit->AtkValuesCount >= 5)
            {
                _quickSynthWindowSeen = true;

                var current = atkUnit->AtkValues[3].Int;
                var max = atkUnit->AtkValues[4].Int;

                if (_quickSynthCompleted != current)
                {
                    _quickSynthCompleted = current;
                    GatherBuddy.Log.Debug($"[Crafting] Quick synthesis progress: {current}/{max}");
                    QuickSynthProgress?.Invoke(current, max);
                }

                if (current >= max && max > 0)
                {
                    if (_quickSynthCloseStartedAt == DateTime.MinValue)
                    {
                        _quickSynthCloseStartedAt = now;
                    }

                    if (atkUnit->IsReady
                     && _quickSynthCloseAttempts < QuickSynthesisCloseMaxAttempts
                     && (_quickSynthLastCloseAttemptAt == DateTime.MinValue || now - _quickSynthLastCloseAttemptAt >= QuickSynthesisCloseRetryDelay))
                    {
                        _quickSynthCloseAttempts++;
                        _quickSynthLastCloseAttemptAt = now;
                        GatherBuddy.Log.Debug($"[Crafting] Quick synthesis complete ({current}/{max}), closing window (attempt {_quickSynthCloseAttempts}/{QuickSynthesisCloseMaxAttempts})");
                        Callback.Fire(atkUnit, true, -1);
                    }

                    HandleQuickSynthesisCloseTimeout(now);
                    return CraftState.QuickSynthesis;
                }

                return CraftState.QuickSynthesis;
            }
        }

        if (!_quickSynthWindowSeen)
        {
            return CraftState.QuickSynthesis;
        }

        HandleQuickSynthesisCloseTimeout(now);
        return CraftState.QuickSynthesis;
    }

    private static void HandleQuickSynthesisCloseTimeout(DateTime now)
    {
        if (_quickSynthCloseStartedAt == DateTime.MinValue
         || _quickSynthCloseFailureHandled
         || now - _quickSynthCloseStartedAt < QuickSynthesisCloseTimeout)
        {
            return;
        }

        _quickSynthCloseFailureHandled = true;
        var pauseReason = "Quick Synthesis completed, but its window did not close automatically. Close the Quick Synthesis window, then resume the queue.";
        GatherBuddy.Log.Warning($"[Crafting] Quick synthesis exit was not acknowledged within {QuickSynthesisCloseTimeout.TotalSeconds:0} seconds. {pauseReason}");
        CraftingGatherBridge.PauseQueue(pauseReason);
    }

    private static CraftState CompleteQuickSynthesis()
    {
        GatherBuddy.Log.Debug("[Crafting] Quick synthesis complete, back in crafting menu");
        var finishedRecipe = _currentRecipe;
        ResetQuickSynthesisState();
        _currentQualityPolicy = null;
        _currentIngredientPreferences = null;
        _currentUseAllNQ = false;
        _currentSelectedMacroId = null;
        _currentRecipe = null;
        _currentRecipeId = null;
        CraftFinished?.Invoke(finishedRecipe, false);
        return CraftState.IdleBetween;
    }

    private static CraftState TransitionFromIdleBetween()
    {
        var preparingFlag = Dalamud.Conditions[ConditionFlag.PreparingToCraft];
        var craftingFlag = Dalamud.Conditions[ConditionFlag.Crafting];
        var executingFlag = Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction];

        GatherBuddy.Log.Verbose($"[Crafting] IdleBetween check: Preparing={preparingFlag}, Crafting={craftingFlag}, Executing={executingFlag}");

        var tm = GatherBuddy.AutoGather?.TaskManager;
        if (tm != null && tm.IsBusy)
        {
            return CraftState.IdleBetween;
        }

        // A synthesis Vulcan didn't start (manual craft, or one left over after a reload or stop): leave it alone
        // instead of "exiting" every frame and bouncing IdleNormal <-> IdleBetween until it ends.
        if (craftingFlag && !preparingFlag && !executingFlag && SynthesisReader.IsSynthesisWindowOpen())
        {
            if (!_foreignSynthesisLogged)
            {
                _foreignSynthesisLogged = true;
                GatherBuddy.Log.Information("[Crafting] A synthesis Vulcan didn't start is in progress; leaving it alone.");
            }
            return CraftState.IdleBetween;
        }
        _foreignSynthesisLogged = false;

        if (_lastPreparationFailure != null)
        {
            GatherBuddy.Log.Debug("[Crafting] IdleBetween detected recorded preparation failure, closing RecipeNote");
            return TransitionFromIdleBetweenToExit();
        }

        if (preparingFlag)
        {
            return CraftState.IdleBetween;
        }

        if (executingFlag)
        {
            return CraftState.WaitStart;
        }

        return TransitionFromIdleBetweenToExit();
    }

    private static unsafe CraftState TransitionFromIdleBetweenToExit()
    {
        GatherBuddy.Log.Information($"[Crafting] Exiting crafting menu, closing windows");
        try
        {
            var recipeAddon = Dalamud.GameGui.GetAddonByName("RecipeNote");
            if (recipeAddon != null && recipeAddon.Address != nint.Zero)
            {
                var atkUnit = (AtkUnitBase*)recipeAddon.Address;
                if (atkUnit != null && atkUnit->IsVisible)
                {
                    GatherBuddy.Log.Information("[Crafting] Closing RecipeNote window on exit from IdleBetween");
                    atkUnit->Close(true);
                }
            }
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Crafting] Error closing recipe note on exit: {ex.Message}");
        }
        return CraftState.IdleNormal;
    }

    private static CraftState TransitionFromWaitStart()
    {
        if (Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction])
        {
            return CraftState.WaitStart;
        }

        if (!Dalamud.Conditions[ConditionFlag.Crafting])
        {
            return CraftState.IdleNormal;
        }

        if (_currentRecipeId == null)
        {
            return CraftState.WaitStart;
        }

        if (!TryGetRecipe(_currentRecipeId.Value, out var recipe))
        {
            return CraftState.InvalidState;
        }

        if (recipe == null)
        {
            return CraftState.InvalidState;
        }

        _currentRecipe = recipe;
        CraftStarted?.Invoke(recipe, _currentRecipeId.Value);

        var actualRecipe = recipe.Value;
        if (AdaptiveLiveDiagnostics.TryBegin(actualRecipe, _adaptiveCraftRequired || _effectiveSolverMode == VulcanSolverMode.Adaptive))
        {
            CraftingProcessor.Dispose(); // Trial never starts legacy executor or requests a mid-craft Raphael solve.
            _nextActionAllowedAt = DateTime.MinValue;
            return CraftState.InProgress;
        }
        GatherBuddy.Log.Debug($"[Crafting] Building craft state for recipe {_currentRecipeId}");
        _vulcanCraftState = CraftingStateBuilder.BuildCraftState(actualRecipe);
        var qualityPolicy = GetActiveQualityPolicy();
        if (qualityPolicy != null)
        {
            var iq = qualityPolicy.CalculateGuaranteedInitialQuality(actualRecipe);
            if (iq > 0)
            {
                GatherBuddy.Log.Debug($"[Crafting] Setting guaranteed InitialQuality={iq} from quality policy for Raphael key");
                _vulcanCraftState = _vulcanCraftState with { InitialQuality = iq };
            }
        }
        if (HasRaphaelSolver())
        {
            var liveRaphaelRequest = RaphaelSolveRequest.FromCraftState(_vulcanCraftState, GatherBuddy.Config.RaphaelSolverConfig.RaphaelAllowSpecialistActions);
            GatherBuddy.Log.Debug($@"[Crafting] Live Raphael request at craft start: {liveRaphaelRequest.GetKey()}");
        }
        _vulcanStepState = _vulcanCraftState is { } initialCraft
            ? CraftingStateBuilder.BuildInitialStepState(initialCraft)
            : null;
        if (_vulcanCraftState != null && _vulcanStepState != null)
        {
            AdaptiveShadowDiagnostics.BeginCraft(actualRecipe, _vulcanCraftState);
            CraftingProcessor.OnCraftStarted(_vulcanCraftState, _vulcanStepState, _currentRecipeId.Value, false);
            var recommendation = CraftingProcessor.NextRecommendation;
            GatherBuddy.Log.Debug($"[Crafting] OnCraftStarted recommendation: {recommendation.Action}");
            if (recommendation.Action != VulcanSkill.None)
            {
                ExecuteSolverRecommendation(_vulcanCraftState, _vulcanStepState, recommendation);
            }
        }

        return CraftState.InProgress;
    }

    private static CraftState TransitionFromInProgress()
    {
        if (AdaptiveLiveDiagnostics.OwnsCraft)
        {
            if (!Dalamud.Conditions[ConditionFlag.Crafting])
                return Finish(cancelled: !AdaptiveLiveDiagnostics.HasTerminal);
            if (AdaptiveLiveDiagnostics.HasTerminal) return CraftState.WaitFinish;
            AdaptiveLiveDiagnostics.DispatchIfReady();
            return CraftState.InProgress; // Stopped trials retain ownership; never enter legacy fallback.
        }
        if (!Dalamud.Conditions[ConditionFlag.Crafting])
        {
            return Finish(cancelled: true);
        }

        if (Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction])
        {
            return CraftState.WaitAction;
        }

        if (_nextActionAllowedAt != DateTime.MinValue)
        {
            if (DateTime.Now < _nextActionAllowedAt)
            {
                return CraftState.InProgress;
            }

            _nextActionAllowedAt = DateTime.MinValue;
            var cachedRecommendation = CraftingProcessor.NextRecommendation;
            if (cachedRecommendation.Action != VulcanSkill.None && _vulcanCraftState != null && _vulcanStepState != null)
            {
                ExecuteSolverRecommendation(_vulcanCraftState, _vulcanStepState, cachedRecommendation);
            }

            return CraftState.InProgress;
        }

        if (_vulcanCraftState != null && _vulcanStepState != null)
        {
            var actualState = SynthesisReader.ReadCurrentStepState(_vulcanCraftState, _vulcanStepState);
            if (actualState != null)
            {
                if (actualState.Durability <= 0)
                {
                    GatherBuddy.Log.Debug($"[Crafting] Durability depleted, finishing craft");
                    return Finish(cancelled: false);
                }

                if (actualState.Progress >= _vulcanCraftState.CraftProgress)
                {
                    GatherBuddy.Log.Debug($"[Crafting] Progress complete, transitioning to WaitFinish");
                    return CraftState.WaitFinish;
                }

                actualState.PrevComboAction = _vulcanStepState.PrevComboAction;
                actualState.PrevActionFailed = _vulcanStepState.PrevActionFailed;
                _vulcanStepState = actualState;
            }
            else
            {
                GatherBuddy.Log.Debug($"[Crafting] Could not read actual state from Synthesis window, using simulation");
                if (_vulcanStepState.Progress >= _vulcanCraftState.CraftProgress)
                {
                    return CraftState.WaitFinish;
                }
            }

            if (_currentRecipe != null)
            {
                CraftAdvanced?.Invoke(_currentRecipe);
            }

            CraftingProcessor.OnCraftAdvanced(_vulcanCraftState, _vulcanStepState, _currentRecipeId);
            var recommendation = CraftingProcessor.NextRecommendation;
            if (recommendation.Action != VulcanSkill.None)
            {
                var delayMs = GatherBuddy.Config.VulcanExecutionDelayMs;
                if (delayMs > 0)
                {
                    _nextActionAllowedAt = DateTime.Now.AddMilliseconds(delayMs);
                    return CraftState.InProgress;
                }
                ExecuteSolverRecommendation(_vulcanCraftState, _vulcanStepState, recommendation);
            }
        }

        return CraftState.InProgress;
    }

    private static CraftState TransitionFromWaitAction()
    {
        if (Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction])
        {
            return CraftState.WaitAction;
        }

        if (!Dalamud.Conditions[ConditionFlag.Crafting])
        {
            return Finish(cancelled: true);
        }

        return CraftState.InProgress;
    }

    private static unsafe CraftState TransitionFromWaitFinish()
    {
        if (Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction])
        {
            return CraftState.WaitFinish;
        }

        var synthesisAddon = Dalamud.GameGui.GetAddonByName("Synthesis");
        var synthVisible = synthesisAddon != null && synthesisAddon.Address != nint.Zero;
        if (!synthVisible)
        {
            GatherBuddy.Log.Debug($"[Crafting] Craft finished, closing windows");
            return Finish(cancelled: false);
        }

        return CraftState.WaitFinish;
    }

    private static CraftState TransitionFromInvalid()
    {
        if (!Dalamud.Conditions[ConditionFlag.Crafting] && !Dalamud.Conditions[ConditionFlag.PreparingToCraft] && !Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction])
        {
            return CraftState.IdleNormal;
        }

        if (Dalamud.Conditions[ConditionFlag.Crafting] && Dalamud.Conditions[ConditionFlag.PreparingToCraft])
        {
            return CraftState.IdleBetween;
        }

        return CraftState.InvalidState;
    }

    private static unsafe CraftState Finish(bool cancelled)
    {
        AdaptiveLiveDiagnostics.End(true);
        _adaptiveCraftRequired = false;
        AdaptiveShadowDiagnostics.EndCraft(cancelled ? "Managed craft cancelled." : "Managed craft finished; inspect trace for observed terminal outcome.", managedCraftEnded: true);
        _nextActionAllowedAt = DateTime.MinValue;
        _lastPreparationFailure = null;

        if (_currentRecipe != null)
        {
            CraftFinished?.Invoke(_currentRecipe, cancelled);
        }

        if (_vulcanCraftState != null && _vulcanStepState != null)
        {
            CraftingProcessor.OnCraftFinished(_vulcanCraftState, _vulcanStepState, _currentRecipeId, cancelled);
        }

        _currentSelectedMacroId = null;
        _currentQualityPolicy = null;

        _currentRecipe = null;
        _currentRecipeId = null;
        _vulcanCraftState = null;
        _vulcanStepState = null;

        GatherBuddy.Log.Debug($"[Crafting] Craft finished. Preparing={Dalamud.Conditions[ConditionFlag.PreparingToCraft]}, Crafting={Dalamud.Conditions[ConditionFlag.Crafting]}");

        if (Dalamud.Conditions[ConditionFlag.PreparingToCraft])
        {
            return CraftState.IdleBetween;
        }

        return CraftState.IdleNormal;
    }

    private static unsafe uint? GetRecipeIdFromUI()
    {
        try
        {
            var addon = Dalamud.GameGui.GetAddonByName("Synthesis");
            if (addon == null)
            {
                return null;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryGetRecipe(uint recipeId, out Recipe? recipe)
    {
        recipe = null;
        var sheet = Dalamud.GameData.GetExcelSheet<Recipe>();
        if (sheet != null && sheet.TryGetRow(recipeId, out var row))
        {
            recipe = row;
            return true;
        }

        return false;
    }

    private static bool HasRaphaelSolver()
    {
        foreach (var definition in CraftingProcessor.SolverDefinitions)
        {
            if (definition is RaphaelSolverDefinition)
            {
                return true;
            }
        }

        return false;
    }
}
