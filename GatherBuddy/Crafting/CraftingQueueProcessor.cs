using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.UI.Misc;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;
using Lumina.Excel.Sheets;
using System;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

public partial class CraftingQueueProcessor
{
    private static readonly List<CraftingListItem> EmptyQueue = [];
    private static readonly Dictionary<uint, int> EmptyCounts = [];
    private static readonly Dictionary<uint, IngredientQualityDemand> EmptyIngredientDemands = [];
    public enum QueueState
    {
        Idle,
        NavigatingToRetainerBell,
        WithdrawingFromRetainer,
        WaitingForGather,
        WaitingForJobSwitch,
        Repairing,
        ExtractingMateria,
        WaitingForRaphaelSolution,
        ReadyForCraft,
        Crafting,
        Complete,
        PlanningAcquisition,
        WaitingForVendorData,
        PurchasingMaterials,
        WaitingForVendorCleanup,
        PlanningMarketboard,
        AwaitingMarketboardApproval,
        MarketboardTravel,
        MarketboardPurchasing,
        MarketboardCleanup,
        BlockedByMaterials,
        AcquisitionFailed,
        Cancelled,
        WaitingForCraftResult,
        WaitingForPlayerInventory,
        WaitingForTravelCompletion,
        WaitingForRetainerTravel,
        HuntingMaterials
    }

    private QueueState _currentState = QueueState.Idle;
    private CraftingExecutionPlan? _executionPlan = null;
    private int _currentQueueIndex = 0;
    private readonly List<Func<CraftingTasks.TaskResult>> _tasks = [];
    private RaphaelSolveCoordinator? _raphaelCoordinator = null;
    private CraftingListConsumableSettings? _listConsumables = null;
    private DateTime _consumableDelayUntil = DateTime.MinValue;
    private bool _retainerRestock = false;
    private RetainerTaskExecutor? _retainerExecutor = null;
    private RetainerBellNavigator? _retainerBellNavigator = null;

    private bool _paused = false;
    private bool _pausedDuringGather = false;
    private uint _currentProcessedRecipeId = 0;
    private int _currentProcessedRecipeCount = 0;
    private int _currentProcessedRecipeTotal = 0;
    private DateTime _craftHangSince = DateTime.MinValue;
    private bool _lastCraftWasQuickSynth = false;
    private readonly Dictionary<string, RaphaelSolveRequest> _enqueuedRaphaelRequests = [];
    private readonly HashSet<string> _prewarmedAdaptiveKeys = [];
    internal long EstimateQueueRevision { get; private set; }
    internal CraftTimingHistory CraftTimings { get; } = new();
    private CraftTimingHistory.Attempt? _craftTimingAttempt;
    private int _timingExpectedInitialQuality;
    private bool _timingStartMatched;
    private readonly Dictionary<uint, string?> _lastCraftTimingKeys = [];
    private readonly Dictionary<uint, int> _missingIngredientFailures = [];
    private string _pauseReason = string.Empty;
    private AutoRetainerCompletionTicket? _completionTicket;
    internal System.Action? AfterCleanup { get; set; }
    internal AutoRetainerCompletionTicket? SuccessfulCompletionTicket
    {
        get
        {
            if (_currentState != QueueState.Complete || _paused) return null;
            var progress = Progress;
            var inventorySatisfied = progress.TotalEntries == 0 && _executionPlan?.ResolvedPlan.AllFinalCraftsCoveredByInventory == true;
            return AutoRetainerCompletionEligibility.Queue(true, false, progress.ConfirmedCrafts, progress.RemainingCrafts, inventorySatisfied)
                ? _completionTicket : null;
        }
    }

    internal bool SetCompletionPreference(bool enabled)
    {
        if (_executionPlan == null || _currentState is QueueState.Idle or QueueState.Complete or QueueState.Cancelled)
            return false;
        return _completionTicket?.TrySetArmed(enabled) == true;
    }

    private List<CraftingListItem> QueueItems => _executionPlan?.Queue ?? EmptyQueue;
    private Dictionary<uint, int> MaterialTargets => _executionPlan?.Materials ?? EmptyCounts;
    private Dictionary<uint, int> RetainerPrecraftTargets => _executionPlan?.RetainerConsumedCraftables ?? EmptyCounts;
    private Dictionary<uint, IngredientQualityDemand> IngredientDemandTargets => _executionPlan?.IngredientDemands ?? EmptyIngredientDemands;
    private CraftingListDefinition? PlanningSnapshot => _executionPlan?.PlanningSnapshot;

    public QueueState CurrentState => _currentState;
    public int CurrentQueueIndex => _currentQueueIndex;
    public int QueueCount => QueueItems.Count;
    public CraftingQueueProgress Progress => CraftingQueueProgress.Capture(QueueItems, _currentQueueIndex, static item => item.Options.Skipping);
    public IReadOnlyList<CraftingListItem> Queue => QueueItems;
    public CraftingListItem? CurrentRecipeItem => _currentQueueIndex < QueueItems.Count ? QueueItems[_currentQueueIndex] : null;
    public bool Paused => _paused;
    public string PauseReason => _pauseReason;
    public uint CurrentProcessedRecipeId => _currentProcessedRecipeId;
    public int CurrentProcessedRecipeCount => _currentProcessedRecipeCount;
    public int CurrentProcessedRecipeTotal => _currentProcessedRecipeTotal;
    public CraftingListConsumableSettings? ListConsumables => _listConsumables;
    public bool HasPendingTasks() => _tasks.Count > 0;

    public delegate void StateChangedHandler(QueueState state);
    public delegate void QueueCompletedHandler();

    public event StateChangedHandler? StateChanged;
    public event QueueCompletedHandler? QueueCompleted;

    public CraftingQueueProcessor()
    {
        CraftingGameInterop.CraftStarted += ValidateTimingStart;
        CraftingGameInterop.CraftFinished += OnCraftFinished;
        CraftingGameInterop.QuickSynthProgress += OnQuickSynthProgress;
    }

    internal void DetachCraftEvents()
    {
        CraftingGameInterop.CraftStarted -= ValidateTimingStart;
        CraftingGameInterop.CraftFinished -= OnCraftFinished;
        CraftingGameInterop.QuickSynthProgress -= OnQuickSynthProgress;
    }

    public void StartQueue(CraftingExecutionPlan executionPlan, CraftingListConsumableSettings? listConsumables = null, RaphaelSolveCoordinator? raphaelCoordinator = null)
    {
        if (GatherBuddy.MarketboardTravel?.Coordinator.BlocksAutomation == true)
            throw new InvalidOperationException("Finish/recover Marketboard travel before starting another queue.");
        if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true)
            throw new InvalidOperationException("Finish/recover the AutoRetainer handoff before starting another queue.");
        if (RetainerBellNavigator.HasOutstanding)
            throw new InvalidOperationException("Wait for previous Vulcan bell movement to settle.");
        if (GatherBuddy.AutoRetainerIntegration?.Withdrawal.Owner.HasValue == true)
            throw new InvalidOperationException("Wait for previous Vulcan bell cleanup before starting another queue.");
        YesAlready.Lock();
        _executionPlan = executionPlan;
        MaterialResultRevision = 0;
        _completionTicket = new($"Vulcan:{executionPlan.AcquisitionRunId}", Dalamud.PlayerState.ContentId,
            GatherBuddy.Config.AutoGatherConfig.EnableAutoRetainerWhenFinished);
        _acquisition = null;
        _acquisitionPort = null;
        _inventoryRecovery?.Cancel();
        _inventoryRecovery = null;
        _resumeGatherAfterInventory = false;
        _readinessSelected = false;
        _jobSwitchGuard.Reset();
        _paused = false;
        _pausedDuringGather = false;
        _tasks.Clear();
        ResetPreparationGate();
        _homeTravel?.Cancel();
        _homeTravel = new();
        _currentQueueIndex = 0;
        _raphaelCoordinator = raphaelCoordinator;
        _listConsumables = listConsumables;
        _consumableDelayUntil = DateTime.MinValue;
        _enqueuedRaphaelRequests.Clear();
        _prewarmedAdaptiveKeys.Clear();
        EstimateQueueRevision++;
        CraftTimings.Clear();
        _lastCraftTimingKeys.Clear();
        _craftTimingAttempt = null;
        _missingIngredientFailures.Clear();
        _pauseReason = string.Empty;
        _retainerRestock = executionPlan.RetainerRestock;
        _retainerExecutor = null;
        _retainerBellNavigator = null;
        _retainerRestartAfterAr = false;
        _retainerFallbackAttempts = 0;
        _retainerShortStock.Clear();
        RestockOutcomeText = string.Empty;
        _retainerUsesLocalBell = _retainerLocationFallback = false;
        _checkedSequentialRestockShortages = false;
        _retainerDataWaitSince = null;
        _retainerHomeWorld = new(Dalamud.PlayerState.ContentId);
        RetainerCoordinationStatus = string.Empty;
        var isSequentialList = executionPlan.FolderInventory != null;
        var hasRetainerWork = _retainerRestock && (isSequentialList
            || (MaterialTargets.Count > 0 || RetainerPrecraftTargets.Count > 0));
        if (isSequentialList && !hasRetainerWork)
            GatherBuddy.Log.Information($"[Vulcan Restock] {CraftingGatherBridge.FolderHeader}: skipped (disabled for this list).");

        if (hasRetainerWork)
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Retainer restock enabled");
            _currentState = QueueState.WaitingForRetainerTravel;
            RetainerCoordinationStatus = "Checking home world and local summoning bell";
        }
        else
        {
            if (executionPlan.InventoryOnly)
            {
                _currentState = QueueState.WaitingForJobSwitch;
                AcquisitionStatus = "Checking current inventory only; gathering and purchasing are disabled.";
                if (QueueItems.Count == 0)
                    BlockAcquisition("No craft entries were planned.", QueueState.AcquisitionFailed);
                else
                    SelectReadyCraft();
            }
            else
            {
                BeginMaterialAcquisition();
            }
        }
        GatherBuddy.Log.Information($"[CraftingQueueProcessor] Starting queue with {QueueItems.Count} recipes");
        StateChanged?.Invoke(_currentState);

        if (_raphaelCoordinator != null)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Evaluating queue for upfront Raphael solves using effective execution context");
            EnqueueRaphaelSolvesFromCraftStates(QueueItems);
        }
    }

    public void OnGatherComplete()
    {
        if (_currentState != QueueState.WaitingForGather || _paused)
            return;
        var plan = _executionPlan;
        if (!ReconcileGatherHandoff()) return;
        CraftingGatherBridge.ConfirmQueueGatherHandoff();
        if (_currentState != QueueState.WaitingForGather || _paused || !ReferenceEquals(_executionPlan, plan)) return;
        if (!ValidateAcquiredMaterials()) return;

        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Gather complete, moving to job check");
        YesAlready.Lock();
        CraftingGatherBridge.DeleteTemporaryGatherList();

        _currentState = QueueState.WaitingForJobSwitch;
        StateChanged?.Invoke(_currentState);
    }

    public void Update()
    {
        if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true)
        {
            _acquisition?.Pause(DateTime.UtcNow);
            UpdateAutoRetainerYield();
            return;
        }
        _acquisition?.Resume(DateTime.UtcNow);
        if (_paused)
        {
            return;
        }

        if (_currentState == QueueState.WaitingForPlayerInventory)
        {
            UpdateInventoryRecovery();
            return;
        }
        if (_currentState == QueueState.WaitingForRetainerTravel)
        {
            UpdateRetainerHomeTravel();
            return;
        }
        if (_currentState is QueueState.WaitingForJobSwitch or QueueState.WaitingForRaphaelSolution
            or QueueState.ReadyForCraft or QueueState.WaitingForTravelCompletion)
        {
            if (!EnsureCraftPreparationReady()) return;
        }
        if (_currentState is QueueState.WaitingForGather or QueueState.WaitingForJobSwitch
            or QueueState.WaitingForRaphaelSolution or QueueState.ReadyForCraft
            or QueueState.Crafting or QueueState.WaitingForCraftResult)
        {
            if (DeferForInventory(_currentState)) return;
        }

        ProcessTasks();
        if (IsAcquiringMaterials)
        {
            UpdateMaterialAcquisition();
            return;
        }

        switch (_currentState)
        {
            case QueueState.Idle:
                break;
            case QueueState.NavigatingToRetainerBell:
                break;
            case QueueState.WithdrawingFromRetainer:
                break;
            case QueueState.WaitingForGather:
                if (!GatherBuddy.AutoGather.Enabled) OnGatherInterrupted();
                else TryStartTimedMarketboardFallback();
                break;
            case QueueState.WaitingForJobSwitch:
                UpdateJobSwitch();
                break;
            case QueueState.Repairing:
                break;
            case QueueState.ExtractingMateria:
                break;
            case QueueState.WaitingForRaphaelSolution:
                CheckRaphaelSolutionReady();
                break;
            case QueueState.ReadyForCraft:
                StartNextCraft();
                break;
            case QueueState.WaitingForCraftResult:
                UpdateCraftResult();
                break;
            case QueueState.Crafting:
                if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.QuickSynthesis &&
                    (NeedsRepair() || NeedsMateria()))
                {
                    GatherBuddy.Log.Information("[CraftingQueueProcessor] Interrupting quick synth for repair/materia");
                    CloseQuickSynthWindow();
                }
                else if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleNormal)
                {
                    if (HandlePreparationFailure())
                    {
                        break;
                    }

                    if (_craftHangSince == DateTime.MinValue)
                    {
                        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Game returned to IdleNormal while in Crafting state, starting hang watchdog");
                        _craftHangSince = DateTime.Now;
                    }
                    else if ((DateTime.Now - _craftHangSince).TotalSeconds > 3.0)
                    {
                        if (IsInventoryFull())
                        {
                            _craftHangSince = DateTime.MinValue;
                            PauseForInventoryFull("Queue paused because crafting cannot continue with a full inventory.");
                            break;
                        }
                        GatherBuddy.Log.Warning("[CraftingQueueProcessor] Craft-start confirmation timed out; retaining entry and pausing for inspection");
                        _craftHangSince = DateTime.MinValue;
                        _currentState = QueueState.WaitingForJobSwitch;
                        StateChanged?.Invoke(_currentState);
                        Pause("Craft start was not confirmed. Inspect materials and craft outcome before resuming; remaining work retained.");
                    }
                }
                else
                {
                    _craftHangSince = DateTime.MinValue;
                }
                break;
            case QueueState.Complete:

                break;
        }
    }

    private void ProcessTasks()
    {
        while (_tasks.Count > 0)
        {
            var task = _tasks[0];
            var result = task();
            switch (result)
            {
                case CraftingTasks.TaskResult.Done:
                    // A state transition can clear/replace tasks while retaining a blocked queue.
                    if (_tasks.Count > 0 && ReferenceEquals(_tasks[0], task)) _tasks.RemoveAt(0);
                    break;
                case CraftingTasks.TaskResult.Retry:
                    return;
                case CraftingTasks.TaskResult.Abort:
                    _tasks.Clear();
                    if (_currentState == QueueState.Repairing)
                    {
                        GatherBuddy.Log.Warning("[CraftingQueueProcessor] Repair task aborted, recovering to WaitingForJobSwitch");
                        CraftingTasks.ResetRepairState();
                        _currentState = QueueState.WaitingForJobSwitch;
                        StateChanged?.Invoke(_currentState);
                    }
                    return;
            }
        }
    }

    private unsafe void UpdateJobSwitch()
    {
        if (!EnsureCraftPreparationReady()) return;
        if (!_readinessSelected && !SelectReadyCraft()) return;
        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
            return;
        }

        while (_currentQueueIndex < QueueItems.Count && QueueItems[_currentQueueIndex].Options.Skipping)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] UpdateJobSwitch: skipping recipe {QueueItems[_currentQueueIndex].RecipeId}");
            _currentQueueIndex++;
        }

        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
            return;
        }

        var recipeItem = QueueItems[_currentQueueIndex];
        var recipe = RecipeManager.GetRecipe(recipeItem.RecipeId);
        if (recipe == null)
        {
            GatherBuddy.Log.Error($"[CraftingQueueProcessor] Could not find recipe {recipeItem.RecipeId}");
            BlockAcquisition($"Recipe {recipeItem.RecipeId} unavailable; remaining intent retained.", QueueState.AcquisitionFailed);
            return;
        }

        var requiredJob = (uint)(recipe.Value.CraftType.RowId + 8);
        var currentJob = Dalamud.Objects.LocalPlayer?.ClassJob.RowId ?? 0;

        if (currentJob != requiredJob)
        {
            if (Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51] ||
                Lifestream.Enabled && Lifestream.IsBusy() || !GenericHelpers.IsScreenReady())
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] Deferring job switch: zone transition, Lifestream active, or screen not ready");
                return;
            }

            if (_tasks.Count == 0 && _jobSwitchGuard.ShouldSubmit(requiredJob, _runClock.Elapsed))
            {
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Job switch needed: {requiredJob}");
                var needExitCraft = CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleBetween;

                if (needExitCraft)
                {
                    GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing TaskExitCraft before job switch");
                    _tasks.Add(() => CraftingTasks.TaskExitCraft());
                }

                _tasks.Add(() =>
                {
                    if (Dalamud.Objects.LocalPlayer?.ClassJob.RowId == requiredJob)
                        return CraftingTasks.TaskResult.Done;
                    if (!EnsureCraftPreparationReady()) return CraftingTasks.TaskResult.Retry;
                    if (!_jobSwitchGuard.ShouldSubmit(requiredJob, _runClock.Elapsed)) return CraftingTasks.TaskResult.Done;
                    if (SwitchJob(requiredJob)) _jobSwitchGuard.MarkSubmitted(_runClock.Elapsed);
                    else if (_currentState == QueueState.WaitingForJobSwitch)
                        Pause($"Could not submit equip for job {requiredJob}. Check gearset/player state, then Resume.");
                    return CraftingTasks.TaskResult.Done;
                });
            }
            else if (_tasks.Count == 0 && _jobSwitchGuard.TimedOut)
            {
                Pause($"Job {requiredJob} was not confirmed after three equip attempts. Check gearset and player state, then resume.");
            }
        }
        else
        {
            _jobSwitchGuard.Reset();
            TransitionToRaphaelOrCraft();
        }
    }

    private void TransitionToRaphaelOrCraft()
    {
        if (!EnsureCraftPreparationReady()) return;
        if (NeedsMateria())
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Equipment has 100% spiritbond, extracting materia");
            QueueMateriaTasks();
            _currentState = QueueState.ExtractingMateria;
            StateChanged?.Invoke(_currentState);
            return;
        }

        if (NeedsRepair())
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Equipment needs repair before crafting");
            QueueRepairTasks();
            _currentState = QueueState.Repairing;
            StateChanged?.Invoke(_currentState);
            return;
        }


        if (_currentQueueIndex < QueueItems.Count)
        {
            var currentItem = QueueItems[_currentQueueIndex];
            var currentRecipe = RecipeManager.GetRecipe(currentItem.RecipeId);
            if (currentRecipe != null)
            {
                var executionContext = ResolveLiveCraftContext(currentItem, currentRecipe.Value);
                if (_raphaelCoordinator == null || !CraftingContextResolver.UsesRaphaelSolver(executionContext)
                    || (executionContext.EffectiveSolverMode == VulcanSolverMode.Adaptive && !executionContext.UseQuickSynthesis))
                {
                    _currentState = QueueState.ReadyForCraft;
                    StateChanged?.Invoke(_currentState);
                    return;
                }
                var r = currentRecipe.Value;
                var isNQOnly = !r.CanHq && !r.IsExpert && !r.ItemResult.Value.AlwaysCollectable && r.RequiredQuality == 0;
                if (isNQOnly || executionContext.UseQuickSynthesis)
                {
                    _currentState = QueueState.ReadyForCraft;
                    StateChanged?.Invoke(_currentState);
                    return;
                }
            }
        }

        if (_raphaelCoordinator == null)
        {
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
            return;
        }

        if (_currentQueueIndex >= QueueItems.Count)
        {
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
            return;
        }

        var recipeItem = QueueItems[_currentQueueIndex];
        var currentRequest = BuildRaphaelRequestForItem(recipeItem);
        if (currentRequest != null && !_enqueuedRaphaelRequests.ContainsKey(currentRequest.GetKey()))
        {
            if (HasEnqueuedRaphaelRecipe(currentRequest.RecipeId))
            {
                GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Enqueuing additional Raphael variant for recipe {currentRequest.RecipeId} (key: {currentRequest.GetKey()})");
            }

            _enqueuedRaphaelRequests[currentRequest.GetKey()] = currentRequest;
            _raphaelCoordinator!.EnqueueSolvesFromRequests(new[] { currentRequest });
            _currentState = QueueState.WaitingForRaphaelSolution;
            StateChanged?.Invoke(_currentState);
            return;
        }

        if (IsRaphaelSolutionReady(recipeItem))
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Raphael solution ready for recipe {recipeItem.RecipeId}");
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
        }
        else if (IsRaphaelSolutionFailed(recipeItem))
        {
            SkipFailedRaphaelItem(recipeItem);
        }
        else
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Waiting for Raphael solution for recipe {recipeItem.RecipeId}");
            _currentState = QueueState.WaitingForRaphaelSolution;
            StateChanged?.Invoke(_currentState);
        }
    }

    private void CheckRaphaelSolutionReady()
    {
        if (_currentQueueIndex >= QueueItems.Count)
        {
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
            return;
        }

        var recipeItem = QueueItems[_currentQueueIndex];

        if (RecipeManager.GetRecipe(recipeItem.RecipeId) is { } recipe)
        {
            var context = ResolveLiveCraftContext(recipeItem, recipe);
            if (UsesAdaptiveSeedPreparation(context) || !CraftingContextResolver.UsesRaphaelSolver(context))
            {
                _currentState = QueueState.ReadyForCraft;
                StateChanged?.Invoke(_currentState);
                return;
            }
        }
        if (IsRaphaelSolutionReady(recipeItem))
        {
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Raphael solution ready for recipe {recipeItem.RecipeId}");
            _currentState = QueueState.ReadyForCraft;
            StateChanged?.Invoke(_currentState);
        }
        else if (IsRaphaelSolutionFailed(recipeItem))
        {
            SkipFailedRaphaelItem(recipeItem);
        }
        else
        {
            var request = BuildRaphaelRequestForItem(recipeItem);
            if (request != null && _raphaelCoordinator != null)
            {
                _raphaelCoordinator.ReenqueueIfMissing(request);
            }
        }
    }

    private static bool UsesAdaptiveSeedPreparation(CraftingExecutionContext context)
        => context.EffectiveSolverMode == VulcanSolverMode.Adaptive && !context.UseQuickSynthesis;

    private bool IsRaphaelSolutionReady(CraftingListItem recipeItem)
    {
        if (_raphaelCoordinator == null)
        {
            return false;
        }

        var request = BuildRaphaelRequestForItem(recipeItem);
        if (request == null)
        {
            return false;
        }

        return _raphaelCoordinator.TryGetSolution(request, out var solution) && solution != null && !solution.IsFailed;
    }

    private bool IsRaphaelSolutionFailed(CraftingListItem recipeItem)
    {
        if (_raphaelCoordinator == null)
        {
            return false;
        }

        var request = BuildRaphaelRequestForItem(recipeItem);
        return request != null && _raphaelCoordinator.HasFailedSolution(request, out _);
    }

    private bool EnsureRaphaelSolutionReadyForCurrentCraft(CraftingListItem recipeItem, Recipe recipe, CraftingExecutionContext executionContext)
    {
        if (executionContext.EffectiveSolverMode == VulcanSolverMode.Adaptive && !executionContext.UseQuickSynthesis) return true;
        if (_raphaelCoordinator == null || !CraftingContextResolver.UsesRaphaelSolver(executionContext))
        {
            return true;
        }

        var isNQOnly = !recipe.CanHq && !recipe.IsExpert && !recipe.ItemResult.Value.AlwaysCollectable && recipe.RequiredQuality == 0;
        if (isNQOnly)
        {
            return true;
        }

        var currentRequest = BuildRaphaelRequestForItem(recipeItem);
        if (currentRequest == null)
        {
            return true;
        }

        if (!_enqueuedRaphaelRequests.ContainsKey(currentRequest.GetKey()))
        {
            if (HasEnqueuedRaphaelRecipe(currentRequest.RecipeId))
            {
                GatherBuddy.Log.Debug($@"[CraftingQueueProcessor] Raphael request changed before craft start for recipe {currentRequest.RecipeId}, enqueueing key {currentRequest.GetKey()}");
            }

            _enqueuedRaphaelRequests[currentRequest.GetKey()] = currentRequest;
            _raphaelCoordinator.EnqueueSolvesFromRequests(new[] { currentRequest });
            _currentState = QueueState.WaitingForRaphaelSolution;
            StateChanged?.Invoke(_currentState);
            return false;
        }

        if (_raphaelCoordinator.TryGetSolution(currentRequest, out var solution) && solution != null && !solution.IsFailed)
        {
            return true;
        }

        if (_raphaelCoordinator.HasFailedSolution(currentRequest, out _))
        {
            SkipFailedRaphaelItem(recipeItem);
            return false;
        }
        _raphaelCoordinator.ReenqueueIfMissing(currentRequest);
        _currentState = QueueState.WaitingForRaphaelSolution;
        StateChanged?.Invoke(_currentState);
        return false;
    }

    private unsafe void StartNextCraft()
    {
        if (!EnsureCraftPreparationReady()) return;
        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
            return;
        }

        if (_consumableDelayUntil != DateTime.MinValue)
        {
            if (DateTime.Now < _consumableDelayUntil)
            {
                return;
            }

            _consumableDelayUntil = DateTime.MinValue;
        }

        if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.QuickSynthesis)
        {
            var isComplete = IsQuickSynthesisComplete();
            if (isComplete)
            {
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Quick synthesis complete, closing window");
                CloseQuickSynthWindow();
            }
            return;
        }

        if (CraftingGameInterop.CurrentState != CraftingGameInterop.CraftState.IdleNormal &&
            CraftingGameInterop.CurrentState != CraftingGameInterop.CraftState.IdleBetween)
        {
            return;
        }

        if (IsInventoryFull())
        {
            PauseForInventoryFull("Queue paused because crafting cannot start with a full inventory.");
            return;
        }

        var recipeItem = QueueItems[_currentQueueIndex];

        if (recipeItem.Options.Skipping)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Skipping recipe {recipeItem.RecipeId} (Skipping flag)");
            SkipToNextRecipe();
            return;
        }

        var recipe = RecipeManager.GetRecipe(recipeItem.RecipeId);
        if (recipe == null)
        {
            GatherBuddy.Log.Error($"[CraftingQueueProcessor] Could not find recipe {recipeItem.RecipeId}");
            BlockAcquisition($"Recipe {recipeItem.RecipeId} unavailable; remaining intent retained.", QueueState.AcquisitionFailed);
            return;
        }

        var executionContext = ResolveLiveCraftContext(recipeItem, recipe.Value);
        var folder = _executionPlan?.FolderInventory;
        if (!CraftingGameInterop.CanStartSolver(executionContext.EffectiveSolverMode, recipe.Value.RowId,
                executionContext.SelectedMacroId, executionContext.UseQuickSynthesis, out var solverReason))
        {
            Pause(solverReason); // Retain queue intent on ownership/macro conflict.
            return;
        }
        if (!RevalidateCurrentCraft(recipeItem, recipe.Value)) return;
        var consumableSettings = executionContext.ConsumableSettings;
        if (consumableSettings != null)
        {
            if (!EnsureCraftPreparationReady()) return;
            var allApplied = ConsumableChecker.ApplyConsumables(consumableSettings);
            if (!allApplied)
            {
                if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleBetween)
                {
                    GatherBuddy.Log.Debug("[CraftingQueueProcessor] Need to apply consumables, exiting crafting log first");
                    _tasks.Add(() => CraftingTasks.TaskExitCraft());
                    _consumableDelayUntil = DateTime.Now.AddSeconds(5);
                }
                else
                {
                    GatherBuddy.Log.Debug("[CraftingQueueProcessor] Applied consumables, delaying craft start by 3 seconds");
                    _consumableDelayUntil = DateTime.Now.AddSeconds(3);
                }
                return;
            }
        }

        if (recipeItem.Options.NQOnly && recipe.Value.CanQuickSynth && !executionContext.HasCraftedBefore)
        {
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Recipe not yet crafted — using normal craft first: {recipe.Value.ItemResult.Value.Name.ExtractText()}");
        }

        var useQuickSynthesis = executionContext.UseQuickSynthesis;
        var qualityPolicy = executionContext.QualityPolicy;
        var craftQuantity = (uint)recipeItem.Quantity;

        if (useQuickSynthesis)
        {
            var batchConsumableSettings = consumableSettings;
            var batchQualityPolicy = qualityPolicy;
            var maxBatchSize = 1;
            for (var i = _currentQueueIndex + 1; i < QueueItems.Count && maxBatchSize < 99; i++)
            {
                var nextItem = QueueItems[i];
                if (!CanBatchQuickSynth(recipeItem, nextItem, recipe.Value, batchConsumableSettings, batchQualityPolicy))
                {
                    break;
                }

                maxBatchSize++;
            }

            if (!TryCaptureUsableInventory(qualityPolicy.IngredientDemands.Keys, out var available))
            {
                WaitForInventory(QueueState.WaitingForJobSwitch);
                return;
            }
            maxBatchSize = CraftReadiness.MaximumReadyBatch(qualityPolicy.IngredientDemands, available, maxBatchSize);
            if (folder != null)
                maxBatchSize = CraftingGameInterop.LimitFolderQuickSynth(folder, qualityPolicy, maxBatchSize);
            if (maxBatchSize == 0)
            {
                _readinessSelected = false;
                _currentState = QueueState.WaitingForJobSwitch;
                StateChanged?.Invoke(_currentState);
                return;
            }
            craftQuantity = (uint)maxBatchSize;
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Using Quick Synthesis for {recipe.Value.ItemResult.Value.Name.ExtractText()} x{craftQuantity}");
        }

        UpdateCurrentRecipeTracking((int)craftQuantity);

        CraftingGameInterop.SetQualityPolicy(qualityPolicy);

        var forceProgressOnlyUnlockCraft = executionContext.ForceProgressOnlyUnlockCraft;

        if (forceProgressOnlyUnlockCraft)
        {
            GatherBuddy.Log.Debug(
                $"[CraftingQueueProcessor] Forcing ProgressOnly solver for unlock craft of {recipe.Value.ItemResult.Value.Name.ExtractText()} to preserve NQ output");
        }

        var selectedMacroId = executionContext.SelectedMacroId;
        CraftingGameInterop.SetSelectedMacro(selectedMacroId);
        if (!string.IsNullOrEmpty(selectedMacroId))
        {
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Using macro: {selectedMacroId}");
        }
        var effectiveSolverMode = executionContext.EffectiveSolverMode;
        if (!EnsureRaphaelSolutionReadyForCurrentCraft(recipeItem, recipe.Value, executionContext))
        {
            return;
        }

        CraftingGameInterop.ReloadSolversForCraft(effectiveSolverMode, !forceProgressOnlyUnlockCraft);
        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Effective solver mode for this craft: {effectiveSolverMode}");

        if (!EnsureCraftPreparationReady()) return;
        _lastCraftWasQuickSynth = useQuickSynthesis;
        try
        {
            if (!BeginResultTracking(recipe.Value, useQuickSynthesis ? (int)craftQuantity : 1))
            {
                WaitForInventory(QueueState.WaitingForJobSwitch);
                return;
            }
        }
        catch (Exception ex)
        {
            BlockAcquisition($"Cannot capture craft output inventory: {ex.Message}", QueueState.AcquisitionFailed);
            return;
        }
        GatherBuddy.Log.Information($"[CraftingQueueProcessor] Starting craft {_currentQueueIndex + 1}/{QueueItems.Count}: {recipe.Value.ItemResult.Value.Name} x{craftQuantity}");
        (string Key, int InitialQuality)? timingProfile = null;
        try
        {
            timingProfile = CraftingTimeEstimator.TryTimingProfile(recipe.Value, executionContext, GatherBuddy.Config.VulcanExecutionDelayMs);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Timing profile unavailable for recipe {recipeItem.RecipeId}: {ex.Message}");
        }
        var timingKey = timingProfile?.Key;
        if (!_lastCraftTimingKeys.TryGetValue(recipeItem.RecipeId, out var previousTimingKey) || timingKey != previousTimingKey)
        {
            _lastCraftTimingKeys[recipeItem.RecipeId] = timingKey;
            EstimateQueueRevision++;
        }
        _timingExpectedInitialQuality = timingProfile?.InitialQuality ?? 0;
        _timingStartMatched = false;
        var timingAttempt = _craftTimingAttempt = timingKey == null ? null : new(timingKey);
        CraftingGameInterop.StartCraft(recipe.Value, craftQuantity, useQuickSynthesis, homeTravelHandled: true,
            timingAttempt == null ? null : running => timingAttempt.SetRunning(_runClock.Elapsed, running));
        _currentState = QueueState.Crafting;
        StateChanged?.Invoke(_currentState);
    }

    private bool CanBatchQuickSynth(
        CraftingListItem currentItem,
        CraftingListItem nextItem,
        Recipe recipe,
        RecipeCraftSettings? currentConsumableSettings,
        CraftingQualityPolicy currentQualityPolicy)
    {
        if (nextItem.Options.Skipping || nextItem.RecipeId != currentItem.RecipeId)
        {
            return false;
        }

        var nextExecutionContext = CraftingContextResolver.ResolveExecutionContext(nextItem, recipe, _listConsumables);
        if (!nextExecutionContext.UseQuickSynthesis)
        {
            return false;
        }

        if (!AreConsumableSettingsEquivalent(currentConsumableSettings, nextExecutionContext.ConsumableSettings))
        {
            return false;
        }

        return AreQualityPoliciesEquivalent(currentQualityPolicy, nextExecutionContext.QualityPolicy);
    }

    private CraftingExecutionContext ResolveLiveCraftContext(CraftingListItem item, Recipe recipe)
    {
        var context = CraftingContextResolver.ResolveExecutionContext(item, recipe, _listConsumables);
        if (_executionPlan?.FolderInventory is not { } folder || !context.UseQuickSynthesis
            || CraftingGameInterop.LimitFolderQuickSynth(folder, context.QualityPolicy, 1) > 0)
            return context;
        if (context.QualityPolicy.OverrideMode == CraftingQualityOverrideMode.RequireNQOnly)
            return context with
            {
                UseQuickSynthesis = false,
                EffectiveSolverMode = VulcanSolverMode.ProgressOnly,
                ForceProgressOnlyUnlockCraft = true,
                SelectedMacroId = null,
            };
        return context with { UseQuickSynthesis = false };
    }

    private static bool AreConsumableSettingsEquivalent(RecipeCraftSettings? left, RecipeCraftSettings? right)
    {
        if (left == null || right == null)
        {
            return left == right;
        }

        return left.FoodItemId == right.FoodItemId
            && left.FoodHQ == right.FoodHQ
            && left.MedicineItemId == right.MedicineItemId
            && left.MedicineHQ == right.MedicineHQ
            && left.ManualItemId == right.ManualItemId
            && left.SquadronManualItemId == right.SquadronManualItemId;
    }

    private static bool AreQualityPoliciesEquivalent(CraftingQualityPolicy left, CraftingQualityPolicy right)
    {
        if (left.OverrideMode != right.OverrideMode || left.HasExplicitHQRequirements != right.HasExplicitHQRequirements)
        {
            return false;
        }

        if (left.IngredientDemands.Count != right.IngredientDemands.Count)
        {
            return false;
        }

        foreach (var (itemId, leftDemand) in left.IngredientDemands)
        {
            if (!right.IngredientDemands.TryGetValue(itemId, out var rightDemand) || leftDemand != rightDemand)
            {
                return false;
            }
        }

        return true;
    }


    private void OnQuickSynthProgress(int current, int max)
    {
        if (_currentState != QueueState.Crafting || !_lastCraftWasQuickSynth || current <= _resultReported) return;
        // Progress reports attempts (and may jump). Only inventory output confirms success.
        _resultReported = current;
        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Quick synth attempted {current}/{max}; awaiting confirmed output");
    }

    public void OnCraftFinished(Recipe? recipe, bool cancelled)
    {
        var awaitingInventory = _currentState == QueueState.WaitingForPlayerInventory && _inventoryContinuation == QueueState.Crafting;
        if (_currentState != QueueState.Crafting && !awaitingInventory)
            return;

        if (recipe == null || _currentQueueIndex >= QueueItems.Count || recipe.Value.RowId != QueueItems[_currentQueueIndex].RecipeId)
        {
            return;
        }

        _craftHangSince = DateTime.MinValue;

        _resultCancelled = cancelled;
        _craftTimingAttempt?.Finish(_runClock.Elapsed);
        _resultDeadline = _runClock.Elapsed + TimeSpan.FromSeconds(3);
        if (awaitingInventory)
        {
            _inventoryContinuation = QueueState.WaitingForCraftResult;
            _inventoryWaitStarted = _runClock.Elapsed;
            return;
        }
        _currentState = QueueState.WaitingForCraftResult;
        StateChanged?.Invoke(_currentState);
    }

    private void ValidateTimingStart(Recipe? recipe, uint recipeId)
    {
        if (_craftTimingAttempt == null || _currentState != QueueState.Crafting
            || recipe?.RowId != recipeId || CurrentRecipeItem?.RecipeId != recipeId) return;
        // Ingredient fallback can change initial quality after we built the projected profile.
        // A sample from that different starting state must not calibrate the projected profile.
        try
        {
            _timingStartMatched = AdaptiveShadowNativeReader.TryFrame(out var frame, out _)
                && frame.IsFreshStart && frame.Quality == _timingExpectedInitialQuality;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Timing start unavailable for recipe {recipeId}: {ex.Message}");
        }
    }

    private bool HandlePreparationFailure()
    {
        if (!CraftingGameInterop.TryConsumePreparationFailure(out var failure))
        {
            return false;
        }

        if (_currentQueueIndex >= QueueItems.Count)
        {
            return false;
        }

        var currentRecipeId = QueueItems[_currentQueueIndex].RecipeId;
        if (failure.RecipeId != currentRecipeId)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Ignoring stale preparation failure for recipe {failure.RecipeId}; current recipe is {currentRecipeId}");
            return false;
        }

        _craftHangSince = DateTime.MinValue;
        if (failure.Reason == CraftingGameInterop.CraftPreparationFailureReason.FolderInventoryUnavailable)
        {
            _craftTimingAttempt = null;
            WaitForInventory(QueueState.WaitingForJobSwitch);
            return true;
        }
        if (failure.Reason == CraftingGameInterop.CraftPreparationFailureReason.FolderReservation)
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
            Pause(failure.Details);
            return true;
        }
        var recipe = RecipeManager.GetRecipe(failure.RecipeId);
        _craftTimingAttempt = null;
        var itemName = recipe != null ? recipe.Value.ItemResult.Value.Name.ExtractText() : $"Recipe {failure.RecipeId}";
        var priorFailures = _missingIngredientFailures.GetValueOrDefault(failure.RecipeId);
        var failureContext = failure.Reason switch
        {
            CraftingGameInterop.CraftPreparationFailureReason.MissingMaterialsUnableToQuickSynth => "quick synthesis material pre-check",
            _ => "RecipeNote ingredient assignment",
        };

        _missingIngredientFailures[failure.RecipeId] = priorFailures + 1;
        GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Deferring '{itemName}' after {failureContext}: {failure.Details}. Intent retained.");
        _readinessSelected = false;
        _currentState = QueueState.WaitingForJobSwitch;
        StateChanged?.Invoke(_currentState);
        return true;
    }


    private void SkipFailedRaphaelItem(CraftingListItem recipeItem)
    {
        var recipeId = recipeItem.RecipeId;
        var recipe = RecipeManager.GetRecipe(recipeId);
        var itemName = recipe != null ? recipe.Value.ItemResult.Value.Name.ExtractText() : $"Recipe {recipeId}";

        string? failureReason = "unknown";
        if (_raphaelCoordinator != null)
        {
            var request = BuildRaphaelRequestForItem(recipeItem);
            if (request != null)
            {
                _raphaelCoordinator.HasFailedSolution(request, out failureReason);
            }
        }

        Pause($"Raphael solution failed for {itemName}: {failureReason ?? "unknown"}. Queue entry retained; resolve solver failure before resuming.");
    }

    private RaphaelSolveRequest? BuildRaphaelRequestForItem(CraftingListItem recipeItem)
    {
        var recipeId = recipeItem.RecipeId;
        var recipe = RecipeManager.GetRecipe(recipeId);
        if (recipe == null)
        {
            return null;
        }

        var isNQOnly = !recipe.Value.CanHq && !recipe.Value.IsExpert && !recipe.Value.ItemResult.Value.AlwaysCollectable && recipe.Value.RequiredQuality == 0;
        if (isNQOnly)
        {
            return null;
        }

        var executionContext = ResolveLiveCraftContext(recipeItem, recipe.Value);
        if (!CraftingContextResolver.UsesRaphaelSolver(executionContext))
        {
            return null;
        }

        return CraftingContextResolver.TryBuildSimulationContext(recipe.Value, executionContext, CraftingStatsSource.PreferCurrentJobStats, out var simulationContext)
            ? simulationContext.RaphaelRequest
            : null;
    }

    private void SkipToNextRecipe()
    {
        _readinessSelected = false;
        _currentQueueIndex++;
        if (_currentQueueIndex >= QueueItems.Count)
        {
            CompleteQueue();
        }
        else
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
        }
    }

    private void CompleteQueue()
    {
        ReleaseRetainerWithdrawalProtection();
        if (_currentQueueIndex < QueueItems.Count)
        {
            BlockAcquisition("Queue stopped before all requested crafts completed. Remaining intent retained.", QueueState.AcquisitionFailed);
            return;
        }
        if (_executionPlan?.PendingDeliverables.Count > 0)
        {
            BlockAcquisition("Not all requested folder deliverables were confirmed. The next list will not start.", QueueState.AcquisitionFailed);
            return;
        }
        if (!CheckFolderDeliverables())
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
            return;
        }
        GatherBuddy.Log.Information($"[CraftingQueueProcessor] Queue complete!");
        YesAlready.Unlock();
        GatherBuddy.AutoGather.Enabled = false;

        var craftState = CraftingGameInterop.CurrentState;
        var needExitCraft = craftState == CraftingGameInterop.CraftState.IdleBetween ||
                            craftState == CraftingGameInterop.CraftState.WaitFinish ||
                            craftState == CraftingGameInterop.CraftState.QuickSynthesis;
        if (needExitCraft)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Queueing TaskExitCraft to close crafting log");
            _tasks.Add(() => CraftingTasks.TaskExitCraft());
        }

        _currentState = QueueState.Complete;
        StateChanged?.Invoke(_currentState);
        QueueCompleted?.Invoke();
    }

    private static string GetJobName(uint jobId)
    {
        return jobId switch
        {
            8 => "Carpenter",
            9 => "Blacksmith",
            10 => "Armorer",
            11 => "Goldsmith",
            12 => "Leatherworker",
            13 => "Weaver",
            14 => "Alchemist",
            15 => "Culinarian",
            _ => $"Job {jobId}"
        };
    }

    private unsafe bool SwitchJob(uint jobId)
    {
        try
        {
            var gearsetModule = RaptureGearsetModule.Instance();
            if (gearsetModule == null)
            {
                GatherBuddy.Log.Error("Failed to get gearset module");
                return false;
            }

            if (GearsetStatsReader.TryResolveExistingGearsetIndex(gearsetModule, jobId, out var gearsetIndex))
            {
                gearsetModule->EquipGearset(gearsetIndex);
                GatherBuddy.Log.Information($"Equipped gearset {gearsetIndex} for job {jobId}");
                return true;
            }

            var jobName = GetJobName(jobId);
            GatherBuddy.Log.Error($"[CraftingQueueProcessor] No gearset found for {jobName} (Job ID: {jobId})");
            Dalamud.Chat.PrintError($"[GatherBuddy] Cannot continue crafting: No gearset found for {jobName}. Please create a gearset for this job.");
            CompleteQueue();
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"Failed to switch job: {ex.Message}");
        }
        return false;
    }

    private void EnqueueRaphaelSolvesFromCraftStates(List<CraftingListItem> queue, bool adaptiveRefreshOnly = false)
    {
        if (_raphaelCoordinator == null)
        {
            return;
        }

        var recipeSheet = Dalamud.GameData.GetExcelSheet<Recipe>();
        if (recipeSheet == null)
        {
            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Cannot get recipe sheet for Raphael enqueue");
            return;
        }

        var requests = new List<RaphaelSolveRequest>();
        // Expanded entries share settings within each recipe/original group.
        var evaluated = new HashSet<(uint Recipe, bool Original)>();
        foreach (var item in queue)
        {
            try
            {
                if (item.Options.Skipping || !evaluated.Add((item.RecipeId, item.IsOriginalRecipe))
                    || !recipeSheet.TryGetRow(item.RecipeId, out var recipe))
                {
                    continue;
                }

                var executionContext = CraftingContextResolver.ResolveExecutionContext(item, recipe, _listConsumables);
                var adaptive = CraftingContextResolver.UsesAdaptiveSeed(recipe, executionContext);
                if (!adaptive && (adaptiveRefreshOnly || !CraftingContextResolver.UsesRaphaelSolver(executionContext)))
                {
                    continue;
                }

                var isNQOnly = !recipe.CanHq && !recipe.IsExpert && !recipe.ItemResult.Value.AlwaysCollectable && recipe.RequiredQuality == 0;
                if (!adaptive && isNQOnly)
                {
                    continue;
                }

                if (!CraftingContextResolver.TryBuildSimulationContext(recipe, executionContext, CraftingStatsSource.AlwaysGearsetStats, out var simulationContext))
                {
                    var requiredJob = (uint)(recipe.CraftType.RowId + 8);
                    GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Could not read gearset stats for job {requiredJob}, no gearset found");
                    continue;
                }

                var request = adaptive ? simulationContext.RaphaelRequest.ForAdaptiveSeed() : simulationContext.RaphaelRequest;
                if (adaptive)
                {
                    if (_prewarmedAdaptiveKeys.Add(request.GetKey())) requests.Add(request);
                }
                else if (_enqueuedRaphaelRequests.TryAdd(request.GetKey(), request))
                {
                    requests.Add(request);
                }
            }
            catch (Exception ex)
            {
                GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Failed to read gearset stats for recipe {item.RecipeId}: {ex.Message}");
            }
        }

        if (requests.Count > 0)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Enqueuing {requests.Count} requests with effective consumables");
            if (!adaptiveRefreshOnly && _enqueuedRaphaelRequests.Count > 0)
                _raphaelCoordinator.ClearIfAutoEnabled();
            _raphaelCoordinator.EnqueueSolvesFromRequests(requests, RaphaelSolvePriority.Background);
        }
    }


    private static bool NeedsRepair()
    {
        if (!GatherBuddy.Config.VulcanRepairConfig.Enabled)
        {
            return false;
        }

        var repairThreshold = GatherBuddy.Config.VulcanRepairConfig.RepairThreshold;
        return RepairManager.NeedsRepair(repairThreshold);
    }

    private unsafe void QueueRepairTasks()
    {
        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing repair tasks");
        CraftingTasks.ResetRepairState();

        var needExitCraft = CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleBetween;
        if (needExitCraft)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing TaskExitCraft before repair");
            _tasks.Add(() => CraftingTasks.TaskExitCraft());
        }

        var canSelfRepair = RepairManager.CanRepairAny();
        var hasRepairNPC = RepairManager.RepairNPCNearby(out var npc);
        var prioritizeNPC = GatherBuddy.Config.VulcanRepairConfig.PrioritizeNPCRepair;
        var preferredNPC = GatherBuddy.Config.VulcanRepairConfig.PreferredRepairNPC;

        if (prioritizeNPC && preferredNPC != null)
        {
            if (hasRepairNPC && npc != null && npc.BaseId == preferredNPC.DataId)
            {
                var repairPrice = RepairManager.GetNPCRepairPrice();
                var gilCount = InventoryManager.Instance()->GetInventoryItemCount(1);

                if (gilCount >= repairPrice)
                {
                    GatherBuddy.Log.Information($"[CraftingQueueProcessor] Using nearby preferred NPC repair (cost: {repairPrice} gil)");
                    _tasks.Add(() => CraftingTasks.TaskInteractWithRepairNPC());
                    _tasks.Add(() => CraftingTasks.TaskSelectRepairFromMenu());
                    _tasks.Add(() => CraftingTasks.TaskExecuteRepair());
                    _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
                    _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
                    return;
                }
                else
                {
                    GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Not enough gil for NPC repair ({gilCount}/{repairPrice})");
                }
            }
        }

        if (prioritizeNPC && preferredNPC != null)
        {
            var repairPrice = RepairManager.GetNPCRepairPrice();
            var gilCount = InventoryManager.Instance()->GetInventoryItemCount(1);

            if (gilCount >= repairPrice)
            {
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Navigating to preferred repair NPC: {preferredNPC.Name}");
                _tasks.Add(() => CraftingTasks.TaskNavigateToRepairNPC(preferredNPC));
                _tasks.Add(() => CraftingTasks.TaskInteractWithRepairNPC());
                _tasks.Add(() => CraftingTasks.TaskSelectRepairFromMenu());
                _tasks.Add(() => CraftingTasks.TaskExecuteRepair());
                _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
                _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
                return;
            }
            else
            {
                GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Not enough gil for NPC repair ({gilCount}/{repairPrice})");
            }
        }

        if (prioritizeNPC && preferredNPC == null && hasRepairNPC && npc != null)
        {
            var repairPrice = RepairManager.GetNPCRepairPrice();
            var gilCount = InventoryManager.Instance()->GetInventoryItemCount(1);

            if (gilCount >= repairPrice)
            {
                GatherBuddy.Log.Information($"[CraftingQueueProcessor] Using nearby repair NPC (no preferred set, cost: {repairPrice} gil)");
                _tasks.Add(() => CraftingTasks.TaskInteractWithRepairNPC());
                _tasks.Add(() => CraftingTasks.TaskSelectRepairFromMenu());
                _tasks.Add(() => CraftingTasks.TaskExecuteRepair());
                _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
                _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
                return;
            }
            else
            {
                GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Not enough gil for NPC repair ({gilCount}/{repairPrice})");
            }
        }

        if (prioritizeNPC && preferredNPC == null && !hasRepairNPC)
        {
            var currentZoneNPC = FindNearestRepairNPCInCurrentZone();
            if (currentZoneNPC != null)
            {
                var repairPrice = RepairManager.GetNPCRepairPrice();
                var gilCount = InventoryManager.Instance()->GetInventoryItemCount(1);

                if (gilCount >= repairPrice)
                {
                    GatherBuddy.Log.Information($"[CraftingQueueProcessor] Navigating to nearest repair NPC in current zone: {currentZoneNPC.Name}");
                    _tasks.Add(() => CraftingTasks.TaskNavigateToRepairNPC(currentZoneNPC));
                    _tasks.Add(() => CraftingTasks.TaskInteractWithRepairNPC());
                    _tasks.Add(() => CraftingTasks.TaskSelectRepairFromMenu());
                    _tasks.Add(() => CraftingTasks.TaskExecuteRepair());
                    _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
                    _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
                    return;
                }
                else
                {
                    GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Not enough gil for NPC repair ({gilCount}/{repairPrice})");
                }
            }
        }

        if (canSelfRepair)
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Using self-repair");
            _tasks.Add(() => CraftingTasks.TaskOpenRepairWindow());
            _tasks.Add(() => CraftingTasks.TaskExecuteRepair(isSelfRepair: true));
            _tasks.Add(() => CraftingTasks.TaskWaitForRepairAutoClose());
            _tasks.Add(() => CraftingTasks.TaskCloseRepairWindow());
            _tasks.Add(() => { TransitionFromRepairComplete(); return CraftingTasks.TaskResult.Done; });
            return;
        }

        GatherBuddy.Log.Error("[CraftingQueueProcessor] Cannot repair: no dark matter and no repair NPC available");
        _tasks.Add(() => { CompleteQueue(); return CraftingTasks.TaskResult.Abort; });
    }

    private void QueueRetainerBellNavigationTasks()
    {
        _tasks.Add(() =>
        {
            if (_retainerBellNavigator?.IsSettling == true)
            {
                RetainerCoordinationStatus = "Settling bell movement before withdrawal";
                _retainerBellNavigator.Update();
                return _retainerBellNavigator.IsComplete ? CraftingTasks.TaskResult.Done : CraftingTasks.TaskResult.Retry;
            }
            if (!EnsureRetainerNavigationAdmission())
            {
                _retainerBellNavigator?.Stop();
                _retainerBellNavigator = null;
                return CraftingTasks.TaskResult.Retry;
            }
            RetainerCoordinationStatus = "Navigating to reachable bell interaction range";
            if (_retainerBellNavigator == null)
            {
                var bell = RetainerTaskExecutor.FindNearestBell() ?? RetainerTaskExecutor.FindNearestBellForNavigation();
                if (bell == null) return CraftingTasks.TaskResult.Done;
                if (RetainerBellNavigator.HasOutstanding) return CraftingTasks.TaskResult.Retry;
                _retainerBellNavigator = new RetainerBellNavigator();
                _retainerBellNavigator.StartNavigation(bell);
            }
            _retainerBellNavigator.Update();
            if (_retainerBellNavigator.IsComplete)
            {
                if (_retainerBellNavigator.IsFailed)
                {
                    GatherBuddy.Log.Warning("[CraftingQueueProcessor] Retainer bell navigation failed; rechecking bell range after movement cleanup");
                }

                return CraftingTasks.TaskResult.Done;
            }
            return CraftingTasks.TaskResult.Retry;
        });

        _tasks.Add(() =>
        {
            if (RetainerBellNavigator.CleanupPending) return CraftingTasks.TaskResult.Retry;
            if (!IsOnRetainerHomeWorld())
            {
                RedirectRetainerWorldAdmission();
                return CraftingTasks.TaskResult.Retry;
            }
            if (RetainerTaskExecutor.FindNearestBell() == null)
            {
                HandleUnavailableRetainerBell("Navigation ended without a summoning bell in interaction range.");
                return CraftingTasks.TaskResult.Retry;
            }
            _retainerBellNavigator = null;
            _currentState = QueueState.WithdrawingFromRetainer;
            QueueRetainerWithdrawalTasks();
            return CraftingTasks.TaskResult.Done;
        });
    }

    private void QueueRetainerWithdrawalTasks()
    {
        // Queue startup must not interact with a bell before the framework's AR monitor can yield.
        _tasks.Add(() =>
        {
            if (_executionPlan?.FolderInventory != null && !WaitForRetainerData()) return CraftingTasks.TaskResult.Retry;
            if (!EnsureRetainerWithdrawalProtection()) return CraftingTasks.TaskResult.Retry;
            try { BuildProtectedRetainerWithdrawalTasks(); }
            catch (Exception ex) when (ex is not (AccessViolationException or System.Runtime.InteropServices.SEHException))
            {
                GatherBuddy.Log.Error($"[Retainer coordination] Withdrawal planning failed: {ex}");
                Pause($"Retainer withdrawal planning failed; owned bell cleanup pending. {ex.Message}");
                return CraftingTasks.TaskResult.Retry;
            }
            return CraftingTasks.TaskResult.Done;
        });
    }

    private void BuildProtectedRetainerWithdrawalTasks()
    {
        RefreshRetainerRestockPlanForWithdrawal();
        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Building retainer withdrawal plan ({RetainerPrecraftTargets.Count} craftable pull target(s), {MaterialTargets.Count} leaf material(s))");

        var combinedItems = new Dictionary<uint, int>(MaterialTargets);
        foreach (var (k, v) in RetainerPrecraftTargets)
        {
            if (combinedItems.ContainsKey(k))
            {
                combinedItems[k] += v;
            }
            else
            {
                combinedItems[k] = v;
            }
        }

        var qualityTargets = _executionPlan?.BuildQualityTargetsForItems(combinedItems) ?? [];
        if (_executionPlan?.FolderInventory != null)
            foreach (var (itemId, demand) in _executionPlan.ResolvedPlan.RetainerCraftableDemands)
                qualityTargets[itemId] = demand;
        _retainerExecutor = new RetainerTaskExecutor(combinedItems, qualityTargets, [.. RetainerPrecraftTargets.Keys], _executionPlan?.FolderInventory, _retainerShortStock);

        QueueRetainerWithdrawalExecutionTasks();
    }

    private void RefreshRetainerRestockPlanForWithdrawal()
    {
        if (!_retainerRestock || _executionPlan == null)
        {
            return;
        }

        var previousMaterials = new Dictionary<uint, int>(MaterialTargets);
        var previousPrecraftItems = new Dictionary<uint, int>(RetainerPrecraftTargets);
        var previousQueueCount = QueueItems.Count;
        _executionPlan.RefreshForRetainerWithdrawal();

        LogRetainerPlanDifferences("leaf material", previousMaterials, MaterialTargets);
        LogRetainerPlanDifferences("craftable pull", previousPrecraftItems, RetainerPrecraftTargets);

        if (previousQueueCount != QueueItems.Count)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Retainer queue plan refreshed: {previousQueueCount} -> {QueueItems.Count} crafts");
        }
    }

    private bool HasEnqueuedRaphaelRecipe(uint recipeId)
    {
        foreach (var request in _enqueuedRaphaelRequests.Values)
        {
            if (request.RecipeId == recipeId)
            {
                return true;
            }
        }

        return false;
    }

    private static void LogRetainerPlanDifferences(string label, Dictionary<uint, int> previousPlan, Dictionary<uint, int> refreshedPlan)
    {
        var changes = new List<(uint ItemId, int PreviousAmount, int RefreshedAmount)>();
        foreach (var (itemId, previousAmount) in previousPlan)
        {
            var refreshedAmount = refreshedPlan.GetValueOrDefault(itemId);
            if (previousAmount != refreshedAmount)
            {
                changes.Add((itemId, previousAmount, refreshedAmount));
            }
        }

        foreach (var (itemId, refreshedAmount) in refreshedPlan)
        {
            if (refreshedAmount != 0 && !previousPlan.ContainsKey(itemId))
            {
                changes.Add((itemId, 0, refreshedAmount));
            }
        }

        changes.Sort(static (lhs, rhs) => lhs.ItemId.CompareTo(rhs.ItemId));

        if (changes.Count == 0)
        {
            return;
        }

        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Retainer {label} plan refreshed with {changes.Count} change(s)");
        foreach (var change in changes)
        {
            GatherBuddy.Log.Debug($"[CraftingQueueProcessor]   {label}: item {change.ItemId} {change.PreviousAmount} -> {change.RefreshedAmount}");
        }
    }

    private void QueueRetainerWithdrawalExecutionTasks()
    {
        if (_retainerExecutor == null)
        {
            GatherBuddy.Log.Warning("[CraftingQueueProcessor] Retainer withdrawal executor unavailable, proceeding to gather stage");
        }
        else
        {
            _tasks.Add(() =>
            {
                if (_retainerExecutor == null)
                    return CraftingTasks.TaskResult.Done;
                if (!EnsureRetainerWithdrawalProtection()) return CraftingTasks.TaskResult.Retry;
                CraftingTasks.TaskResult result;
                try { result = _retainerExecutor.Tick(); }
                catch (Exception ex) when (ex is not (AccessViolationException or System.Runtime.InteropServices.SEHException))
                {
                    GatherBuddy.Log.Error($"[Retainer coordination] Withdrawal failed: {ex}");
                    Pause($"Retainer withdrawal failed; owned bell cleanup pending. {ex.Message}");
                    return CraftingTasks.TaskResult.Retry;
                }
                if (result == CraftingTasks.TaskResult.Done)
                {
                    if (_retainerExecutor.IsAborted)
                    {
                        if (_executionPlan?.FolderInventory != null)
                        {
                            PauseSequentialRestock(_retainerExecutor.PlanningFailure
                                ?? "Retainer withdrawal did not finish. Resume to retry from current inventory.");
                            return CraftingTasks.TaskResult.Retry;
                        }
                        GatherBuddy.Log.Warning("[CraftingQueueProcessor] Retainer withdrawal aborted, rebuilding from current inventory");
                    }
                    else if (_executionPlan?.FolderInventory != null)
                    {
                        var outcome = !_retainerExecutor.HasWithdrawalTargets ? "no matching retainer stock"
                            : _retainerExecutor.UnmetTotal > 0 ? $"withdrawal incomplete ({_retainerExecutor.UnmetTotal} item(s) not withdrawn)"
                            : "withdrawal complete";
                        GatherBuddy.Log.Information($"[Vulcan Restock] {CraftingGatherBridge.FolderHeader}: {outcome}.");
                    }
                    else
                    {
                        if (_retainerExecutor.UnmetTotal > 0)
                            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] Retainer withdrawal incomplete: {_retainerExecutor.UnmetTotal} item(s) not withdrawn; rebuilding from current inventory");
                        else
                            GatherBuddy.Log.Information("[CraftingQueueProcessor] Retainer withdrawal complete");
                    }
                }
                return result;
            });
        }

        _tasks.Add(() =>
        {
            if (!FinishRetainerWithdrawalProtection()) return CraftingTasks.TaskResult.Retry;
            var finished = _retainerExecutor;
            _retainerExecutor = null;
            if (finished != null)
            {
                _retainerWithdrawn += finished.WithdrawnTotal;
                // Shortfall: replan once from current inventory and the refreshed retainer cache, which may point at
                // another retainer that holds the remainder, before handing off to acquisition.
                // Retainers that came up short are excluded, so the replan only tries others with known stock.
                // Retry only while it can make progress: each pass excludes the combinations that failed, so it ends when no
                // eligible stock is left (the cap is a safety net).
                var excludedBefore = _retainerShortStock.Count;
                _retainerShortStock.UnionWith(finished.ShortStock);
                if (finished.UnmetTotal > 0 && !finished.IsAborted && _retainerShortStock.Count > excludedBefore
                    && _retainerFallbackAttempts < 8)
                {
                    _retainerFallbackAttempts++;
                    _retainerShortfall = finished.UnmetTotal;
                    GatherBuddy.Log.Information($"[CraftingQueueProcessor] {finished.UnmetTotal} item(s) were not withdrawn; replanning without the retainers that came up short");
                    RebuildQueueAndMaterialsFromCurrentInventory();
                    BuildProtectedRetainerWithdrawalTasks();
                    return CraftingTasks.TaskResult.Done;
                }

                // A retry that finds nothing left to pull must not hide the shortfall from the first attempt.
                // Each plan is rebuilt from the real bags, so the last plan's unmet plus what it could not allocate is the
                // full remaining restock demand, including stock the cache never covered.
                var attempted = finished.HasWithdrawalTargets || _retainerWithdrawn > 0 || _retainerFallbackAttempts > 0;
                var unmet = attempted ? finished.UnmetTotal + finished.UnallocatedTotal : 0;
                var kind = RestockOutcome.Classify(attempted, _retainerWithdrawn, unmet);
                RestockOutcomeText = RestockOutcome.Describe(kind, _retainerWithdrawn, unmet);
                _retainerWithdrawn = 0;
                _retainerShortfall = 0;
            }

            TransitionFromRetainerWithdrawComplete();
            return CraftingTasks.TaskResult.Done;
        });
    }

    private void TransitionFromRetainerWithdrawComplete()
    {
        GatherBuddy.CraftingMaterialsWindow?.OnRetainerWithdrawalComplete();
        RebuildQueueAndMaterialsFromCurrentInventory();
        BeginMaterialAcquisition();
    }
    private void RebuildQueueAndMaterialsFromCurrentInventory()
    {
        if (_executionPlan == null)
        {
            return;
        }

        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Rebuilding queue and materials from current inventory after retainer stage");
        _executionPlan.RefreshFromCurrentInventory();
        EstimateQueueRevision++;
        EnqueueRaphaelSolvesFromCraftStates(QueueItems, adaptiveRefreshOnly: true);
        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Rebuilt post-retainer queue with {QueueItems.Count} craft(s) and {MaterialTargets.Count} leaf material(s)");
    }

    private void TransitionFromRepairComplete()
    {
        GatherBuddy.Log.Information("[CraftingQueueProcessor] Repair complete, continuing to craft");
        _currentState = QueueState.WaitingForJobSwitch;
        StateChanged?.Invoke(_currentState);
    }

    private static bool NeedsMateria()
    {
        if (!GatherBuddy.Config.VulcanMateriaConfig.Enabled)
        {
            return false;
        }

        if (!MateriaManager.IsExtractionUnlocked())
        {
            return false;
        }

        if (!MateriaManager.HasFreeInventorySlots())
        {
            return false;
        }

        return MateriaManager.IsSpiritbondReadyAny();
    }

    private void QueueMateriaTasks()
    {
        GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing materia extraction tasks");

        if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleBetween)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Queueing TaskExitCraft before materia extraction");
            _tasks.Add(() => CraftingTasks.TaskExitCraft());
        }

        _tasks.Add(() => CraftingTasks.TaskExtractAllMateria());
        _tasks.Add(() => { TransitionFromMateriaComplete(); return CraftingTasks.TaskResult.Done; });
    }

    private void TransitionFromMateriaComplete()
    {
        GatherBuddy.Log.Information("[CraftingQueueProcessor] Materia extraction complete, continuing to craft");
        _currentState = QueueState.WaitingForJobSwitch;
        StateChanged?.Invoke(_currentState);
    }

    private unsafe bool IsQuickSynthesisComplete()
    {
        try
        {
            var quickSynthAddon = Dalamud.GameGui.GetAddonByName("SynthesisSimple");
            if (quickSynthAddon == null || quickSynthAddon.Address == nint.Zero)
            {
                return false;
            }

            var atkUnit = (AtkUnitBase*)quickSynthAddon.Address;
            if (atkUnit == null || !atkUnit->IsVisible || atkUnit->AtkValuesCount < 5)
            {
                return false;
            }

            var current = atkUnit->AtkValues[3].Int;
            var max = atkUnit->AtkValues[4].Int;

            return current >= max && max > 0;
        }
        catch
        {
            return false;
        }
    }

    private static unsafe void CloseQuickSynthWindow()
    {
        try
        {
            var quickSynthAddon = Dalamud.GameGui.GetAddonByName("SynthesisSimple");
            if (quickSynthAddon == null || quickSynthAddon.Address == nint.Zero)
            {
                return;
            }

            var atkUnit = (AtkUnitBase*)quickSynthAddon.Address;
            if (atkUnit == null)
            {
                return;
            }

            Callback.Fire(atkUnit, true, -1);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[CraftingQueueProcessor] Failed to close quick synth window: {ex.Message}");
        }
    }

    private static RepairNPCData? FindNearestRepairNPCInCurrentZone()
    {
        var currentTerritory = Dalamud.ClientState.TerritoryType;
        var playerPos = Dalamud.Objects.LocalPlayer?.Position;

        if (playerPos == null)
        {
            return null;
        }

        var npcsInZone = RepairNPCHelper.RepairNPCs.FindAll(npc => npc.TerritoryType == currentTerritory);

        if (npcsInZone.Count == 0)
        {
            GatherBuddy.Log.Warning($"[CraftingQueueProcessor] No repair NPCs found in current zone ({currentTerritory})");
            return null;
        }

        var nearest = npcsInZone[0];
        var nearestDistance = System.Numerics.Vector3.Distance(playerPos.Value, nearest.Position);
        for (var i = 1; i < npcsInZone.Count; i++)
        {
            var distance = System.Numerics.Vector3.Distance(playerPos.Value, npcsInZone[i].Position);
            if (distance < nearestDistance)
            {
                nearest = npcsInZone[i];
                nearestDistance = distance;
            }
        }

        GatherBuddy.Log.Debug($"[CraftingQueueProcessor] Found nearest repair NPC in zone: {nearest.Name}");
        return nearest;
    }

    public void Pause(string? reason = null)
    {
        GatherBuddy.AutoRetainerIntegration?.Coordinator.PreventResume();
        if (_paused || _currentState == QueueState.Complete || _currentState == QueueState.Idle)
        {
            return;
        }

        GatherBuddy.Log.Information("[CraftingQueueProcessor] Pausing queue");
        _craftTimingAttempt = null; // Don't calibrate from interrupted attempts.
        _paused = true;
        _preparationGate.Pause(_runClock.Elapsed);
        _inventoryRecovery?.Pause(_runClock.Elapsed);
        _pauseReason = reason ?? string.Empty;
        _acquisition?.Pause(DateTime.UtcNow);
        ReleaseRetainerWithdrawalProtection();
        if (_currentState == QueueState.WithdrawingFromRetainer) _retainerExecutor = null;
        if (_currentState == QueueState.NavigatingToRetainerBell)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Pausing retainer bell navigation");
            _retainerBellNavigator?.Stop();
            _retainerBellNavigator = null;
        }
        _tasks.Clear();
        _jobSwitchGuard.Reset();
        _readinessSelected = false;
        if (!IsAcquiringMaterials || !GatherBuddy.VendorPurchaseManager.HasSubmittedBatch) YesAlready.Unlock();

        if (_currentState == QueueState.WaitingForGather
            || _currentState == QueueState.WaitingForPlayerInventory && _inventoryContinuation == QueueState.WaitingForGather)
        {
            var gatherList = CraftingGatherBridge.GetTemporaryGatherList();
            if (gatherList != null || CraftingGatherBridge.HasRetainedGatherTargets)
            {
                GatherBuddy.Log.Debug("[CraftingQueueProcessor] Pausing auto-gather but keeping list");
                _pausedDuringGather = true;
                var preserve = CraftingGatherBridge.PreserveListOnDisable;
                CraftingGatherBridge.PreserveListOnDisable = true;
                try { GatherBuddy.AutoGather.Enabled = false; }
                finally { CraftingGatherBridge.PreserveListOnDisable = preserve; }
            }
        }
    }

    public void Resume()
    {
        if (CraftingGatherBridge.TrackedCancellationPending) return;
        if (GatherBuddy.AutoRetainerIntegration?.CanStartAutomation() == false) return;
        if (!_paused)
        {
            return;
        }

        GatherBuddy.Log.Information("[CraftingQueueProcessor] Resuming queue");
        _paused = false;
        _pauseReason = string.Empty;
        _retainerDataWaitSince = null;
        YesAlready.Lock();
        _preparationGate.Resume(_runClock.Elapsed);

        if (_currentState == QueueState.WaitingForPlayerInventory)
        {
            if (_pausedDuringGather && _inventoryContinuation == QueueState.WaitingForGather)
            {
                _resumeGatherAfterInventory = true;
                _pausedDuringGather = false;
            }
            if (_inventoryRecoveryTimedOut)
            {
                _inventoryRecovery = new(_runClock.Elapsed);
                _inventoryRecoveryTimedOut = false;
            }
            else _inventoryRecovery?.Resume(_runClock.Elapsed);
            return;
        }
        _acquisition?.Resume(DateTime.UtcNow);
        if (IsAcquiringMaterials) return;

        if (_currentState == QueueState.NavigatingToRetainerBell)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Resuming retainer bell navigation");
            _retainerRestartAfterAr = false;
            QueueRetainerBellNavigationTasks();
            return;
        }

        if (_currentState == QueueState.WithdrawingFromRetainer)
        {
            GatherBuddy.Log.Debug("[CraftingQueueProcessor] Resuming retainer withdrawal");
            _retainerRestartAfterAr = false;
            if (_retainerExecutor == null)
            {
                QueueRetainerWithdrawalTasks();
            }
            else
            {
                QueueRetainerWithdrawalExecutionTasks();
            }

            return;
        }

        if (_pausedDuringGather && _currentState == QueueState.WaitingForGather)
        {
            _resumeGatherAfterInventory = true;
            _pausedDuringGather = false;
            WaitForInventory(QueueState.WaitingForGather);
        }
        else if (_currentState == QueueState.Crafting && CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleNormal)
        {
            _currentState = QueueState.WaitingForJobSwitch;
            StateChanged?.Invoke(_currentState);
        }
    }

    public void Stop()
    {
        _craftTimingAttempt = null;
        _completionTicket?.Invalidate();
        _completionTicket = null;
        GatherBuddy.AutoRetainerIntegration?.Completion.Cancel();
        _homeTravel?.Cancel();
        _retainerRestartAfterAr = false;
        ReleaseRetainerWithdrawalProtection();
        var arOwner = _executionPlan == null ? null : $"Vulcan:{_executionPlan.AcquisitionRunId}";
        GatherBuddy.AutoRetainerIntegration?.Coordinator.PreventResume();
        _preparationGate.Cancel();
        _inventoryRecovery?.Cancel();
        _inventoryRecovery = null;
        _resumeGatherAfterInventory = false;
        if (_executionPlan != null)
        {
            _acquisition?.Cancel();
            _paused = false;
            _pauseReason = string.Empty;
            _tasks.Clear();
            _retainerBellNavigator?.Stop();
            GatherBuddy.AutoGather.Enabled = false;
            CraftingGatherBridge.DeleteTemporaryGatherList();
            YesAlready.Unlock();
            _currentState = QueueState.Cancelled;
            StateChanged?.Invoke(_currentState);
            GatherBuddy.AutoRetainerIntegration?.StopOwner(arOwner);
            return;
        }
        GatherBuddy.Log.Information("[CraftingQueueProcessor] Stopping queue");
        _paused = false;
        _pauseReason = string.Empty;
        _tasks.Clear();
        _retainerBellNavigator?.Stop();
        _retainerBellNavigator = null;
        YesAlready.Unlock();

        GatherBuddy.AutoGather.Enabled = false;
        CraftingGatherBridge.DeleteTemporaryGatherList();

        CompleteQueue();
        GatherBuddy.AutoRetainerIntegration?.StopOwner(arOwner);
    }

    private void UpdateCurrentRecipeTracking(int batchSize = 1)
    {
        if (_currentQueueIndex >= QueueItems.Count)
        {
            return;
        }

        var currentRecipeId = QueueItems[_currentQueueIndex].RecipeId;
        if (_currentProcessedRecipeId != currentRecipeId)
        {
            _currentProcessedRecipeId = currentRecipeId;
            _currentProcessedRecipeCount = 1;
            _currentProcessedRecipeTotal = batchSize;
        }
        else
        {
            _currentProcessedRecipeCount++;
        }
    }

    public void Reset()
    {
        _retainerHomeWorld = null;
        _craftTimingAttempt = null;
        _lastCraftTimingKeys.Clear();
        CraftTimings.Clear();
        _completionTicket?.Invalidate();
        _completionTicket = null;
        GatherBuddy.AutoRetainerIntegration?.Completion.Cancel();
        _homeTravel?.Cancel();
        _homeTravel = null;
        _retainerBellNavigator?.Stop();
        _retainerRestartAfterAr = false;
        ReleaseRetainerWithdrawalProtection();
        RetainerCoordinationStatus = string.Empty;
        _preparationGate.Cancel();
        _inventoryRecovery?.Cancel();
        _inventoryRecovery = null;
        _resumeGatherAfterInventory = false;
        _acquisition?.Cancel();
        _acquisition = null;
        _acquisitionPort = null;
        AcquisitionStatus = string.Empty;
        AcquisitionShortages = Array.Empty<string>();
        YesAlready.Unlock();
        _executionPlan = null;
        _currentQueueIndex = 0;
        _currentState = QueueState.Idle;
        _pauseReason = string.Empty;
        _tasks.Clear();
        _currentProcessedRecipeId = 0;
        _currentProcessedRecipeCount = 0;
        _currentProcessedRecipeTotal = 0;
        _craftHangSince = DateTime.MinValue;
        _missingIngredientFailures.Clear();
        _enqueuedRaphaelRequests.Clear();
        _jobSwitchGuard.Reset();
        _readinessSelected = false;
        _retainerRestock = false;
        _retainerExecutor = null;
        _retainerBellNavigator?.Stop();
        _retainerBellNavigator = null;
    }

    public void TestRepair()
    {
        GatherBuddy.Log.Information("[CraftingQueueProcessor] Testing repair system...");
        YesAlready.Lock();
        _currentState = QueueState.Repairing;
        StateChanged?.Invoke(_currentState);
        QueueRepairTasks();
    }

    private unsafe bool IsInventoryFull()
    {
        var inventoryManager = InventoryManager.Instance();
        return inventoryManager != null && inventoryManager->GetEmptySlotsInBag() == 0;
    }

    private void PauseForInventoryFull(string message)
    {
        var pauseReason = $"{message} Clear inventory, then press Resume to continue the current queue.";
        GatherBuddy.Log.Warning($"[CraftingQueueProcessor] {pauseReason}");
        Pause(pauseReason);
    }
}
