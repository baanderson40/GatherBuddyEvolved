using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.AutoGather.Collectables;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Automation;
using GatherBuddy.Helpers;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Vulcan.Vendors;
using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

public static partial class CraftingGatherBridge
{
    private static AutoGatherList? _gatherList;
    private static global::GatherBuddy.GatherBuddy? _plugin;
    private static uint _recipeIdToCraft = 0;
    private static bool _waitingForGatherComplete = false;
    private static DateTime _jobSwitchTime = DateTime.MinValue;
    private static bool _waitingForJobSwitch = false;
    private static CraftingQueueProcessor? _queueProcessor = null;
    private static CraftingExecutionPlan? _activeExecutionPlan = null;
    private static bool _isQueueMode = false;
    private static readonly List<AutoGatherList> _disabledGatherLists = [];
    private static int? _ephemeralListId = null;
    private static bool _waitingForCollectables = false;
    private static bool _collectablesStartPending = false;
    private static DateTime _nextCollectablesRetry = DateTime.MinValue;
    private static DateTime _lastCollectablesWaitLog = DateTime.MinValue;
    private static DateTime _lastCollectablesExitAttempt = DateTime.MinValue;
    private static DateTime _lastCollectablesHardFailLog = DateTime.MinValue;
    private static bool _waitingForCollectablesHomeReturn = false;
    private static bool _finalCollectablesRunDone = false;
    private static bool _collectablesHomeReturnStarted = false;
    private static PreCraftHomeTravelHost? _singleHomeTravel;
    private static AutoGatherList? _gatherOnlyList = null;

    private static readonly List<AutoGatherList> _disabledGatherListsForGatherOnly = new();


    // Only the final gather handoff can provide a receipt; idle trips between nodes cannot.
    internal static bool TryHandleGatherHomeReturn(out bool submitted)
    {
        submitted = false;
        if (!_waitingForGatherComplete || !IsGatheringComplete())
            return false;
        if (!GatherBuddy.Config.VulcanReturnHomeBeforeCrafting)
            return true; // Handle final gather handoff without falling through to AutoGather's separate idle-return setting.
        var travel = _isQueueMode ? _queueProcessor?.HomeTravel : _singleHomeTravel;
        if (travel == null) return false;
        travel.Tick(allowStart: true);
        submitted = travel.Submitted;
        return true;
    }
    public static bool PreserveListOnDisable { get; set; } = false;

    public static bool IsGatherOnlySessionActive
        => _gatherOnlyList != null;

    internal static bool GatherOnlyCountsRetainers
        => _gatherOnlyList is { IgnoreRetainerInventory: false };

    public static void Initialize(global::GatherBuddy.GatherBuddy plugin)
    {
        _plugin = plugin;
    }

    private static int RoundUpToBatchSize(int quantity, int batchSize)
        => batchSize <= 1
            ? quantity
            : (int)Math.Min(int.MaxValue, ((long)quantity + batchSize - 1) / batchSize * batchSize);

    public static void BindCollectableManager(CollectableManager manager)
    {
        manager.OnFinishCollecting -= OnCollectablesFinished;
        manager.OnError -= OnCollectablesError;
        manager.OnFinishCollecting += OnCollectablesFinished;
        manager.OnError += OnCollectablesError;
    }

    public static uint RecipeToCraft => _recipeIdToCraft;
    public static bool WaitingForGatherComplete => _waitingForGatherComplete;
    internal static CraftingQueueProcessor? AutoRetainerQueue => _isQueueMode ? _queueProcessor : null;
    internal static bool SetActiveQueueCompletionPreference(bool enabled)
        => _isQueueMode && _queueProcessor?.SetCompletionPreference(enabled) == true;
    internal static string? AutoRetainerOwner => _isQueueMode && _queueProcessor is { } queue
        && queue.CurrentState is not (CraftingQueueProcessor.QueueState.Idle or CraftingQueueProcessor.QueueState.Complete or CraftingQueueProcessor.QueueState.Cancelled)
        ? $"Vulcan:{_activeExecutionPlan?.AcquisitionRunId}" : null;
    public static bool IsAcquiringMaterials => _isQueueMode && _queueProcessor?.IsAcquiringMaterials == true;
    public static bool HasActiveCraftingLogQueue => HasPendingCraftingStart || _isQueueMode && _queueProcessor != null
        && _queueProcessor.CurrentState is not (CraftingQueueProcessor.QueueState.Idle or CraftingQueueProcessor.QueueState.Complete or CraftingQueueProcessor.QueueState.Cancelled);
    internal static bool LocksGatherWindowActions => HasActiveCraftingLogQueue || _recipeIdToCraft != 0 || HasFolderRun;
    public static bool HasAcquisitionOwnership => HasPendingCraftingStart || FolderRetryPending || IsAcquiringMaterials || (_activeExecutionPlan?.PurchasePolicy.Enabled == true
         && _queueProcessor?.CurrentState is CraftingQueueProcessor.QueueState.NavigatingToRetainerBell
            or CraftingQueueProcessor.QueueState.WithdrawingFromRetainer or CraftingQueueProcessor.QueueState.WaitingForRetainerTravel);
    public static bool IsAcquiringMaterialsFor(Guid session)
        => IsAcquiringMaterials && _activeExecutionPlan?.AcquisitionRun.OwnsSession(session) == true;

    /// <summary> True while a crafting list (queue mode) is running, paused or finishing up. </summary>
    public static bool IsQueueActive
        => HasPendingCraftingStart || _isQueueMode && _queueProcessor != null;

    /// <summary> The processor of the crafting list that is currently running, or null. </summary>
    public static CraftingQueueProcessor? ActiveQueueProcessor
        => _isQueueMode ? _queueProcessor : null;

    /// <summary>
    /// Raised right before a running crafting list is torn down, while the processor still holds its queue.
    /// The flag is true when the list was stopped through <see cref="StopQueue"/> and false when it ran to completion.
    /// </summary>
    public static event Action<CraftingQueueProcessor, bool>? QueueEnding;

    private static void RaiseQueueEnding(CraftingQueueProcessor processor, bool stopped)
    {
        try
        {
            QueueEnding?.Invoke(processor, stopped);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[CraftingGatherBridge] Error in QueueEnding handler: {ex}");
        }
    }

    public static AutoGatherList? GetTemporaryGatherList() => _gatherList;
    private static RetainedGatherTargets? _retainedGatherTargets;
    public static bool HasRetainedGatherTargets => _retainedGatherTargets != null;
    public static bool RetainQueueGatherOnDisable => _isQueueMode && _queueProcessor != null;
    public static void ConfirmQueueGatherHandoff()
    {
        _waitingForGatherComplete = false;
        if (!GatherBuddy.AutoGather.Enabled) return;
        var preserve = PreserveListOnDisable;
        PreserveListOnDisable = true;
        try { GatherBuddy.AutoGather.Enabled = false; }
        finally { PreserveListOnDisable = preserve; }
    }

    public static bool ResumeRetainedGathering()
    {
        if (_retainedGatherTargets == null || _plugin == null) return false;
        if (IsGatheringComplete()) return true;
        _waitingForGatherComplete = true;
        if (_gatherList == null || !_plugin.AutoGatherListsManager.Lists.Contains(_gatherList))
        {
            var targets = _retainedGatherTargets.ToDictionary(p => p.Key, p => checked((int)p.Value));
            CreateGatherListForMissingIngredients(targets, _reduceItems);
        }
        else
        {
            _gatherList.Enabled = true;
            _plugin.AutoGatherListsManager.SetActiveItems();
            _queueProcessor?.OnGatheringDeparture();
            GatherBuddy.AutoGather.Enabled = true;
        }
        return GatherBuddy.AutoGather.Enabled || IsGatheringComplete();
    }
    public static CraftingExecutionPlan? GetActiveExecutionPlan()
        => _activeExecutionPlan;

    public static CraftingExecutionPlan? GetActiveExecutionPlan(int listId)
        => _activeExecutionPlan != null && _activeExecutionPlan.MatchesList(listId)
            ? _activeExecutionPlan
            : null;

    public static void DeleteTemporaryGatherList()
    {
        if (_gatherList != null && _plugin != null)
        {
            try
            {
                _plugin.AutoGatherListsManager.DeleteList(_gatherList);
                GatherBuddy.Log.Debug($"[CraftingGatherBridge] Deleted temporary gather list: {_gatherList.Name}");
                _gatherList = null;
                ResetReductionTargets(); // Resuming rebuilds them from the retained targets.
            }
            catch (Exception ex)
            {
                GatherBuddy.Log.Warning($"[CraftingGatherBridge] Failed to delete temporary gather list: {ex.Message}");
            }
        }
    }

    public static void CreatePersistentGatherList(string listName, Dictionary<uint, int> materials,
        IReadOnlySet<uint>? reduceItems = null)
    {
        if (_plugin == null)
        {
            GatherBuddy.Log.Warning("[CraftingGatherBridge] Cannot create gather list: plugin not initialized");
            return;
        }

        try
        {
            var gatherList = BuildPersistentGatherList(listName, materials, reduceItems: reduceItems);

            if (gatherList.Items.Count > 0)
            {
                _plugin.AutoGatherListsManager.AddList(gatherList);
                _plugin.AutoGatherListsManager.SetActiveItems();
                GatherBuddy.Log.Information($"[CraftingGatherBridge] Created gather list '{listName}' with {gatherList.Items.Count} items.");
            }
            else
            {
                GatherBuddy.Log.Warning($"[CraftingGatherBridge] No gatherable items found for list '{listName}'.");
            }
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[CraftingGatherBridge] Failed to create gather list '{listName}': {ex.Message}");
        }
    }

    public static int ReplacePersistentGatherList(string listName, Dictionary<uint, int> materials,
        bool ignoreRetainerInventory, IReadOnlySet<uint>? reduceItems = null)
    {
        if (_plugin == null)
        {
            GatherBuddy.Log.Warning("[CraftingGatherBridge] Cannot replace gather list: plugin not initialized");
            return 0;
        }

        try
        {
            var manager = _plugin.AutoGatherListsManager;
            var existing = manager.Lists.FirstOrDefault(list => list.Name == listName);
            var generated = BuildPersistentGatherList(listName, materials, ignoreRetainerInventory, reduceItems);

            if (generated.Items.Count == 0)
            {
                if (existing != null)
                    manager.DeleteList(existing);
                GatherBuddy.Log.Information($"[CraftingGatherBridge] No gatherable shortages remain for '{listName}'.");
                return 0;
            }

            if (existing == null)
            {
                manager.AddList(generated);
            }
            else
            {
                for (var i = existing.Items.Count - 1; i >= 0; i--)
                    existing.RemoveAt(i);

                foreach (var item in generated.Items)
                    existing.Add(item, generated.Quantities[item]);

                existing.IgnoreRetainerInventory = ignoreRetainerInventory;
                manager.Save();
                if (existing.Enabled)
                    manager.SetActiveItems();
            }

            GatherBuddy.Log.Information($"[CraftingGatherBridge] Updated missing-material gather list '{listName}' with {generated.Items.Count} items.");
            return generated.Items.Count;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[CraftingGatherBridge] Failed to replace gather list '{listName}': {ex.Message}");
            return 0;
        }
    }

    private static AutoGatherList BuildPersistentGatherList(string listName, Dictionary<uint, int> materials,
        bool ignoreRetainerInventory = false, IReadOnlySet<uint>? reduceItems = null, List<SourcePool>? pools = null)
    {
        var gatherList = new AutoGatherList
        {
            Name = listName,
            Enabled = false,
            IgnoreRetainerInventory = ignoreRetainerInventory,
        };

        foreach (var (itemId, quantity) in materials)
        {
            if (TryAddGatherOnlyReduceSources(gatherList, itemId, quantity, reduceItems, pools))
                continue;

            var gatherQuantity = GetCraftingGatherTargetQuantity(itemId, quantity, out var gatherItemId);
            if (gatherQuantity <= 0)
                continue;

            IGatherable? gatherable = null;
            if (GatherBuddy.GameData.Gatherables.TryGetValue(gatherItemId, out var foundGatherable))
                gatherable = foundGatherable;
            else if (GatherBuddy.GameData.Fishes.TryGetValue(gatherItemId, out var fish))
                gatherable = fish;

            if (gatherable == null)
            {
                GatherBuddy.Log.Debug($"[CraftingGatherBridge] Item {gatherItemId} not found in gatherables or fish, skipping");
                continue;
            }

            if (!gatherList.Add(gatherable, (uint)gatherQuantity))
            {
                var currentQuantity = gatherList.Quantities[gatherable];
                gatherList.SetQuantity(gatherable, (uint)Math.Min(uint.MaxValue, (long)currentQuantity + gatherQuantity));
            }
        }

        return gatherList;
    }

    internal static int GetCraftingGatherTargetQuantity(uint itemId, int quantity, out uint gatherItemId)
    {
        gatherItemId = itemId;
        if (quantity <= 0)
        {
            return 0;
        }

        if (!AutoGather.Helpers.Diadem.ApprovedToRawItemIds.TryGetValue(itemId, out var rawItemId))
        {
            return quantity;
        }

        var approvedDeficit = Math.Max(0, quantity - GetInventoryCount(itemId));
        if (approvedDeficit <= 0)
        {
            return 0;
        }

        gatherItemId = rawItemId;
        var batchSize = AutoGather.Helpers.Diadem.ApprovedInspectionBatchSizes.TryGetValue(itemId, out var configuredBatchSize) && configuredBatchSize > 0
            ? (int)configuredBatchSize
            : 1;
        return RoundUpToBatchSize(approvedDeficit, batchSize);
    }

    private static bool ListsContain(AutoGatherList target)
    {
        if (_plugin == null)
        {
            return false;
        }

        foreach (var l in _plugin.AutoGatherListsManager.Lists)
        {
            if (ReferenceEquals(l, target))
            {
                return true;
            }
        }

        return false;
    }

    internal static AutoGatherList? CreateAndEnableGatherListOnly(string listName, Dictionary<uint, int> materials, bool countRetainers,
        IReadOnlySet<uint>? reduceItems = null)
    {
        if (_plugin == null || GatherBuddy.AutoGather == null || LocksGatherWindowActions
         || TrackedCancellationPending || GatherBuddy.AutoRetainerIntegration?.CanStartAutomation() == false
         || GatherBuddy.MarketboardTravel?.BlocksAutoRetainerHandoff == true
         || GatherBuddy.VendorBuyListManager?.IsBusy == true || GatherBuddy.VendorPurchaseManager?.IsRunning == true
         || GatherBuddy.VendorNavigator?.IsActive == true || RetainerBellNavigator.HasOutstanding
         || GatherBuddy.VendorPurchaseManager?.AutomationLease.Owner.HasValue == true
         || GatherBuddy.CollectableManager?.IsRunning == true
         || (!IsGatherOnlySessionActive && GatherBuddy.AutoGather.Enabled))
        {
            return null;
        }

        try
        {
            _gatherOnlyPools.Clear();
            var list = BuildPersistentGatherList(listName, materials, ignoreRetainerInventory: !countRetainers,
                reduceItems, _gatherOnlyPools);
            if (list.Items.Count == 0)
            {
                GatherBuddy.Log.Warning($"[CraftingGatherBridge] No gatherable items found for list '{listName}'.");
                return null;
            }

            var manager = _plugin.AutoGatherListsManager;
            if (_gatherOnlyList is { } previous && ListsContain(previous))
            {
                manager.DeleteList(previous);
            }

            foreach (var other in manager.Lists)
            {
                if (other.Enabled && !other.Fallback)
                {
                    other.Enabled = false;
                    _disabledGatherListsForGatherOnly.Add(other);
                }
            }

            list.Enabled = true;
            _gatherOnlyList = list;
            manager.AddList(list);
            GatherBuddy.AutoGather.Enabled = true;
            if (!GatherBuddy.AutoGather.Enabled)
            {
                DisableGatherOnly();
                return null;
            }

            return list;
        }
        catch (Exception ex)
        {
            DisableGatherOnly();
            GatherBuddy.Log.Error($"[CraftingGatherBridge] Enable gather-only failed: {ex.Message}");
            return null;
        }
    }

    private static void RestoreDisabledGatherListsForGatherOnly()
    {
        if (_disabledGatherListsForGatherOnly.Count == 0 || _plugin == null)
        {
            return;
        }

        foreach (var list in _disabledGatherListsForGatherOnly)
        {
            if (!ListsContain(list))
            {
                continue;
            }

            list.Enabled = true;
            GatherBuddy.Log.Debug($"[CraftingGatherBridge] Re-enabled gather list '{list.Name}' after gather-only session");
        }

        _disabledGatherListsForGatherOnly.Clear();
        _plugin.AutoGatherListsManager.Save();
        _plugin.AutoGatherListsManager.SetActiveItems();
    }

    public static void SetGatherOnlyCountRetainers(bool countRetainers)
    {
        if (_gatherOnlyList is { } list)
        {
            _plugin?.AutoGatherListsManager.SetIgnoreRetainerInventory(list, !countRetainers);
        }
    }

    public static void DisableGatherOnly()
    {
        if (_gatherOnlyList is not { } list)
        {
            RestoreDisabledGatherListsForGatherOnly();
            return;
        }

        _gatherOnlyList = null;
        _gatherOnlyPools.Clear();
        if (GatherBuddy.AutoGather != null && !LocksGatherWindowActions)
        {
            GatherBuddy.AutoGather.Enabled = false;
        }

        if (_plugin != null && ListsContain(list))
        {
            _plugin.AutoGatherListsManager.DeleteList(list);
        }

        RestoreDisabledGatherListsForGatherOnly();
    }

    public static void Update()
    {
        if (TrackedCancellationPending) return;
        UpdatePendingCraftingStart();
        if (_queueProcessor == null && FolderHandoffRetry.IsDue(Environment.TickCount64, _folderRun?.RetryAt))
            TryStartFolderList();
        if (TrackedCancellationPending) return;
        if (!_isQueueMode && _waitingForGatherComplete && !_waitingForJobSwitch
            && !GatherBuddy.AutoGather.Enabled && _singleHomeTravel != null && IsGatheringComplete())
            OnGatherComplete();
        if (_isQueueMode && _queueProcessor != null)
        {
            if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested != true)
            {
                UpdateCollectablesHomeReturnBeforeResume();
                TryStartCollectablesInterruption();
            }
            _queueProcessor.Update();

            if (_queueProcessor.CurrentState == CraftingQueueProcessor.QueueState.Complete
             && !_queueProcessor.Paused
             && !_queueProcessor.HasPendingTasks()
             && !_collectablesStartPending
             && !_waitingForCollectables
             && !_waitingForCollectablesHomeReturn)
            {
                if (_folderRun is { } folder && (!FolderHandoffRetry.CanCheck(Environment.TickCount64,
                        folder.BlockedReason != null, folder.RetryAt)
                    || !CheckFolderHandoff(folder)))
                    return;
                var completion = _queueProcessor.SuccessfulCompletionTicket;
                var afterCleanup = _queueProcessor.AfterCleanup;
                var completedRunId = _activeExecutionPlan?.AcquisitionRunId;
                GatherBuddy.Log.Information("[CraftingGatherBridge] All completion tasks done, cleaning up");
                RaiseQueueEnding(_queueProcessor, false);
                RestoreDisabledGatherLists();
                _queueProcessor.DetachCraftEvents();
                if (_folderRun != null) GatherBuddy.CraftingMaterialsWindow?.ReleaseFolderList();
                _trackedCraftingRun?.CompleteBatch(_queueProcessor.Progress);
                _queueProcessor = null;
                _activeExecutionPlan = null;
                _retainedGatherTargets = null;
                ResetReductionTargets();
                _isQueueMode = false;

                if (_ephemeralListId.HasValue)
                {
                    GatherBuddy.Log.Information($"[CraftingGatherBridge] Deleting ephemeral crafting list {_ephemeralListId.Value}");
                    GatherBuddy.CraftingListManager.DeleteList(_ephemeralListId.Value);
                    _ephemeralListId = null;
                }
                if (_folderRun is { } run && run.Index + 1 < run.Count)
                {
                    GatherBuddy.Log.Information($"[Vulcan {run.Kind}] Batch complete: {run.Name} {run.Position} done; "
                        + $"starting {(run.RepeatsList ? "run" : "entry")} {run.Index + 2}/{run.Count}; run ID {completedRunId}");
                    run.Index++;
                    run.StartRetry.Reset();
                    run.WaitingForAutoRetainer = false;
                    if (!TryStartFolderList())
                        GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
                }
                else
                {
                    if (_folderRun is { } finished)
                        GatherBuddy.Log.Information($"[Vulcan {(finished.RepeatsList ? "Repeat" : "Folder")}] Completed {finished.Name}");
                    _folderRun = null;
                    GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
                    FinishTrackedCraftingRun("Completed", "Crafting and queue cleanup completed.");
                    // Only a handoff this queue actually started may reopen the window; an older result must not.
                    if (GatherBuddy.AutoRetainerIntegration?.RequestCompletion(completion) == true)
                        GatherBuddy.CraftingStatusWindow?.OpenOrRestore();
                    afterCleanup?.Invoke();
                }
            }
        }

        if (!_waitingForJobSwitch)
        {
            return;
        }

        var timeSinceSwitch = (DateTime.Now - _jobSwitchTime).TotalSeconds;
        if (timeSinceSwitch >= 2)
        {
            GatherBuddy.Log.Debug($"[CraftingGatherBridge] Job switch wait complete, retrying gather-to-craft");
            _waitingForJobSwitch = false;
            _jobSwitchTime = DateTime.MinValue;
            OnGatherComplete();
        }
    }

    internal static void ObserveHomeTravel()
        => (_isQueueMode ? _queueProcessor?.HomeTravel : _singleHomeTravel)?.Observe();

    internal static PreCraftHomeTravelHost? HomeTravelForAutoRetainer(string? owner)
    {
        if (owner == null) return null;
        if (_isQueueMode) return owner == AutoRetainerOwner ? _queueProcessor?.HomeTravel : null;
        return _waitingForGatherComplete && owner == $"AutoGather:{GatherBuddy.AutoGather.AutomationRunId}"
            ? _singleHomeTravel : null;
    }
    public static void OnCraftFinished(Recipe? recipe, bool cancelled)
    {
        if (_isQueueMode && _queueProcessor != null)
        {
            _queueProcessor.OnCraftFinished(recipe, cancelled);
        }
    }

    public static void StartGatherAndCraft(uint recipeId, Dictionary<uint, int> missing)
    {
        if (GatherBuddy.AutoRetainerIntegration?.CanStartAutomation() == false) return;
        // Completion handoff requires the queue's confirmed-output accounting, not a bare craft-finished callback.
        if (ResolvedVendorPurchasePolicy.Resolve(GatherBuddy.Config.AutomaticVendorPurchases).Enabled
            || GatherBuddy.Config.AutoGatherConfig.EnableAutoRetainerWhenFinished)
        {
            var list = new CraftingListDefinition { ID = -1, Name = "Quick Gather + Craft", Recipes = [new(recipeId, 1)] };
            QueueCraftingList(list);
            return;
        }
        if (HasFolderRun || HasPendingCraftingStart || IsGatherOnlySessionActive
            || GatherBuddy.VendorPurchaseManager.AutomationLease.Owner.HasValue || _activeExecutionPlan != null
            || GatherBuddy.VendorPurchaseManager.IsRunning || GatherBuddy.VendorBuyListManager.IsBusy
            || GatherBuddy.VendorNavigator.IsActive || GatherBuddy.AutoGather.Enabled || GatherBuddy.CollectableManager.IsRunning)
        {
            Communicator.PrintError($"[{GatherBuddy.DisplayName}] Stop existing crafting, gathering, shopping, or collectable automation before starting Gather + Craft.");
            return;
        }
        _isQueueMode = false;
        _singleHomeTravel?.Cancel();
        _singleHomeTravel = new();
        _recipeIdToCraft = recipeId;
        _waitingForGatherComplete = true;
        CreateGatherListForMissingIngredients(missing);
    }

    private static bool CanStartCraftingQueue(bool ignorePendingStart = false, bool reportError = true)
        => !TrackedCancellationPending && (ignorePendingStart || !HasPendingCraftingStart)
            && _queueProcessor == null && _activeExecutionPlan == null && !_waitingForGatherComplete && _recipeIdToCraft == 0
            && !CraftingGameInterop.HasPendingHomeTravel
            && GatherBuddy.AutoRetainerIntegration?.CanStartAutomation(reportError) != false
            && GatherBuddy.MarketboardTravel?.Coordinator.BlocksAutomation != true
            && !RetainerBellNavigator.HasOutstanding
            && GatherBuddy.AutoRetainerIntegration?.Withdrawal.Owner.HasValue != true
            && !IsGatherOnlySessionActive && !GatherBuddy.VendorPurchaseManager.AutomationLease.Owner.HasValue
            && !GatherBuddy.VendorPurchaseManager.IsRunning && !GatherBuddy.VendorBuyListManager.IsBusy
            && !GatherBuddy.VendorNavigator.IsActive && !GatherBuddy.AutoGather.Enabled && !GatherBuddy.CollectableManager.IsRunning;

    public static bool StartQueueCraftAndGather(CraftingExecutionPlan executionPlan, CraftingListConsumableSettings? listConsumables = null, int? ephemeralListId = null)
    {
        if (!CanStartCraftingQueue() || _folderRun is { } folder && !ReferenceEquals(folder.Inventory, executionPlan.FolderInventory))
        {
            Communicator.PrintError($"[{GatherBuddy.DisplayName}] Stop existing crafting, gathering, shopping, or collectable automation before starting Gather + Craft.");
            return false;
        }
        _isQueueMode = true;
        _singleHomeTravel?.Cancel();
        _singleHomeTravel = null;
        _retainedGatherTargets = null;
        ResetReductionTargets();
        _ephemeralListId = ephemeralListId;
        _activeExecutionPlan = executionPlan;
        ResetCollectablesInterruptionState();
        _finalCollectablesRunDone = false;
        _lastCollectablesHardFailLog = DateTime.MinValue;
        _queueProcessor = new CraftingQueueProcessor();
        _queueProcessor.QueueCompleted += OnQueueCompleted;
        _waitingForGatherComplete = false;
        GatherBuddy.Log.Information($"[CraftingGatherBridge] Starting queue automation with {executionPlan.QueueView.Count} recipes, retainerRestock={executionPlan.RetainerRestock}");
        try
        {
            _queueProcessor.StartQueue(executionPlan, listConsumables, GatherBuddy.RaphaelSolveCoordinator);
        }
        catch
        {
            ClearQueue();
            throw;
        }

        GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(_queueProcessor);
        _trackedCraftingRun?.MarkStarted();
        return true;
    }

    internal static bool StartRecipeBrowserQueue(Recipe recipe, int quantity, bool quickSynthesis, bool retainerRestock,
        IReadOnlyDictionary<uint, int>? selectedHq = null, System.Action? onCompleted = null)
    {
        if (quantity <= 0)
            return false;

        var list = new CraftingListDefinition
        {
            ID = -1,
            Name = recipe.ItemResult.Value.Name.ExtractText(),
            SkipIfEnough = true,
            SkipFinalIfEnough = false,
            RetainerRestock = retainerRestock,
        };
        var savedSettings = GatherBuddy.RecipeBrowserSettings.Get(recipe.RowId);
        var settings = selectedHq != null
            ? CraftingQualityPolicyResolver.WithExactIngredientQualities(savedSettings, selectedHq)
            : quickSynthesis || savedSettings?.HasAnySettings() == true ? savedSettings?.Clone() : null;

        list.Recipes.Add(new CraftingListItem(recipe.RowId, quantity)
        {
            IsOriginalRecipe = true,
            CraftSettings = settings,
            Options = new ListItemOptions { NQOnly = quickSynthesis },
        });

        return QueueCraftingList(list, onCompleted: onCompleted);
    }

    /// <param name="reduceItems">Materials set to Reduce: their collectable sources are gathered and reduced instead.</param>
    public static void CreateGatherListForMissingIngredients(Dictionary<uint, int> missing, IReadOnlySet<uint>? reduceItems = null)
    {
        _waitingForGatherComplete = true;
        _retainedGatherTargets = null;
        ResetReductionTargets();
        _reduceItems = reduceItems == null ? [] : [.. reduceItems];
        try
        {
            if (_plugin != null)
            {
                var enabledLists = new List<AutoGatherList>();
                foreach (var l in _plugin.AutoGatherListsManager.Lists)
                {
                    if (l.Enabled && !l.Fallback)
                    {
                        enabledLists.Add(l);
                    }
                }

                if (enabledLists.Count > 0)
                {
                    _disabledGatherLists.Clear();
                    foreach (var existingList in enabledLists)
                    {
                        existingList.Enabled = false;
                        _disabledGatherLists.Add(existingList);
                        GatherBuddy.Log.Debug($"[CraftingGatherBridge] Disabled gather list '{existingList.Name}' before starting craft gather");
                    }
                    _plugin.AutoGatherListsManager.Save();
                }
            }

            _gatherList = new AutoGatherList()
            {
                Name = "Crafting Materials (Auto-Generated)",
                Enabled = true,
                UsesRetainerInventory = false
            };

            var reductionSourceIds = new HashSet<uint>();
            var directItemIds = new HashSet<uint>();
            foreach (var (itemId, quantity) in missing)
            {
                if (TryAddReductionTarget(_gatherList, itemId, quantity, reductionSourceIds))
                    continue;
                var gatherQuantity = GetCraftingGatherTargetQuantity(itemId, quantity, out var gatherItemId);
                directItemIds.Add(gatherItemId);
                if (gatherQuantity <= 0)
                {
                    continue;
                }

                if (GatherBuddy.GameData.Gatherables.TryGetValue(gatherItemId, out var gatherable))
                {
                    _gatherList.Add(gatherable, (uint)gatherQuantity);
                }
                else if (GatherBuddy.GameData.Fishes.TryGetValue(gatherItemId, out var fish))
                {
                    _gatherList.Add(fish, (uint)gatherQuantity);
                }
                else
                {
                    GatherBuddy.Log.Debug($"[CraftingGatherBridge] Item {gatherItemId} not found in gatherables or fish, skipping");
                }
            }

            var retainedTargets = new Dictionary<uint, uint>();
            foreach (var item in _gatherList.Items)
            {
                // Reduction sources are consumed by reduction; completion is measured on the result instead.
                if (reductionSourceIds.Contains(item.ItemId) && !directItemIds.Contains(item.ItemId)) continue;
                var quantity = _gatherList.Quantities.TryGetValue(item, out var count) ? count : 0;
                retainedTargets[item.ItemId] = Math.Max(retainedTargets.GetValueOrDefault(item.ItemId), quantity);
            }
            foreach (var reduction in _reductionTargets)
                retainedTargets[reduction.ResultItemId] = Math.Max(retainedTargets.GetValueOrDefault(reduction.ResultItemId), reduction.Target);
            _retainedGatherTargets = new(retainedTargets);
            if (_gatherList.Items.Count > 0 && _plugin != null)
            {
                _plugin.AutoGatherListsManager.AddList(_gatherList);
                _plugin.AutoGatherListsManager.SetActiveItems();

                if (IsGatheringComplete())
                {
                    GatherBuddy.Log.Debug($"[CraftingGatherBridge] Gather list created but all items already in inventory, proceeding directly to crafting");
                    OnGatherComplete();
                }
                else
                {
                    _waitingForGatherComplete = true;
                    _queueProcessor?.OnGatheringDeparture();
                    GatherBuddy.AutoGather.Enabled = true;
                    GatherBuddy.Log.Information($"Created crafting gather list with {_gatherList.Items.Count} items. Starting auto-gather.");
                }
            }
            else
            {
                GatherBuddy.Log.Debug($"[CraftingGatherBridge] No gatherable items needed, proceeding directly to crafting");
                OnGatherComplete();
            }
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"Failed to create gather list: {ex.Message}");
        }
    }

    public static void OnGatherComplete()
    {
        if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true) return;
        if (_isQueueMode && _queueProcessor != null)
        {
            if (_queueProcessor.Paused || _queueProcessor.CurrentState != CraftingQueueProcessor.QueueState.WaitingForGather) return;
            _waitingForGatherComplete = false;
            GatherBuddy.Log.Debug("[CraftingGatherBridge] Gather handoff requested; queue will reconcile retained targets and player readiness");
            _queueProcessor.OnGatherComplete();
            return;
        }

        if (_recipeIdToCraft == 0)
        {
            return;
        }

        var home = _singleHomeTravel?.Tick(allowStart: true) ?? HomeTravelAdmission.Ready;
        if (home is HomeTravelAdmission.Failed or HomeTravelAdmission.Cancelled)
        {
            Communicator.PrintError($"[Vulcan] {_singleHomeTravel?.Status}");
            _waitingForGatherComplete = false;
            _recipeIdToCraft = 0;
            return;
        }
        if (home != HomeTravelAdmission.Ready) return;
        _singleHomeTravel?.Consume();
        var recipeSheet = Dalamud.GameData.GetExcelSheet<Recipe>();
        if (recipeSheet == null || !recipeSheet.TryGetRow(_recipeIdToCraft, out var recipe))
        {
            GatherBuddy.Log.Error($"Could not find recipe {_recipeIdToCraft}");
            _recipeIdToCraft = 0;
            _waitingForGatherComplete = false;
            return;
        }

        var requiredCraftJob = (uint)(recipe.CraftType.RowId + 8);
        var currentJob = Dalamud.Objects.LocalPlayer?.ClassJob.RowId ?? 0;

        if (currentJob != requiredCraftJob)
        {
            if (!_waitingForJobSwitch)
            {
                GatherBuddy.Log.Information($"Switching from job {currentJob} to job {requiredCraftJob} for crafting");
                SwitchJob(requiredCraftJob);
                _jobSwitchTime = DateTime.Now;
                _waitingForJobSwitch = true;
            }
            return;
        }

        _waitingForGatherComplete = false;
        _waitingForJobSwitch = false;
        GatherBuddy.Log.Information($"Gathering complete. Starting craft for recipe {_recipeIdToCraft}");

        DeleteTemporaryGatherList();
        CraftingGameInterop.StartCraft(recipe, 1, homeTravelHandled: true);
        _recipeIdToCraft = 0;
    }

    private static unsafe void SwitchJob(uint jobId)
    {
        try
        {
            var gearsetModule = FFXIVClientStructs.FFXIV.Client.UI.Misc.RaptureGearsetModule.Instance();
            if (gearsetModule == null)
            {
                GatherBuddy.Log.Error("Failed to get gearset module");
                return;
            }

            if (GearsetStatsReader.TryResolveExistingGearsetIndex(gearsetModule, jobId, out var gearsetIndex))
            {
                gearsetModule->EquipGearset(gearsetIndex);
                GatherBuddy.Log.Information($"Equipped gearset {gearsetIndex} for job {jobId}");
                return;
            }

            GatherBuddy.Log.Warning($"No gearset found for job {jobId}");
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"Failed to switch job: {ex.Message}");
        }
    }

    public static bool IsGatheringComplete()
        => TryGetGatherCompletion(out var complete) && complete;

    internal static bool TryGetGatherCompletion(out bool complete)
    {
        complete = false;
        if (GatherBuddy.AutoGather.HasFeeshTrip) return true;
        if (CraftingQueueProcessor.GetPlayerInventoryAvailability() != PlayerInventoryAvailability.Ready) return false;
        if (_retainedGatherTargets == null) return true; // No proof of completion; caller handles unknown targets.
        if (!CraftingQueueProcessor.TryCaptureCraftInventory(_retainedGatherTargets.Keys, out var inventory)) return false;
        complete = _retainedGatherTargets.SatisfiedBy(inventory);
        return true;
    }

    private static unsafe int GetInventoryCount(uint itemId)
    {
        try
        {
            var inventory = InventoryManager.Instance();
            if (inventory == null)
            {
                return 0;
            }

            return inventory->GetInventoryItemCount(itemId, false, false, false);
        }
        catch
        {
            return 0;
        }
    }

    public static void TestRepairSystem()
    {
        if (_queueProcessor != null && _isQueueMode)
        {
            GatherBuddy.Log.Warning("[CraftingGatherBridge] Cannot test repair - queue is already running");
            return;
        }

        GatherBuddy.Log.Information("[CraftingGatherBridge] Starting repair system test");
        _isQueueMode = true;
        _queueProcessor = new CraftingQueueProcessor();
        _queueProcessor.TestRepair();

        GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(_queueProcessor);
    }

    private static void RestoreDisabledGatherLists()
    {
        if (_disabledGatherLists.Count == 0 || _plugin == null)
        {
            return;
        }

        foreach (var list in _disabledGatherLists)
        {
            list.Enabled = true;
            GatherBuddy.Log.Debug($"[CraftingGatherBridge] Re-enabled gather list '{list.Name}'");
        }
        _plugin.AutoGatherListsManager.SetActiveItems();
        _plugin.AutoGatherListsManager.Save();
        _disabledGatherLists.Clear();
    }

    private static void OnQueueCompleted()
    {
        GatherBuddy.Log.Information("[CraftingGatherBridge] Queue completed, will clean up after tasks finish");
    }

    private static void TryStartCollectablesInterruption()
    {
        if (_queueProcessor == null || HasFolderRun
         || HasAcquisitionOwnership
         || _queueProcessor.CurrentState is CraftingQueueProcessor.QueueState.BlockedByMaterials
              or CraftingQueueProcessor.QueueState.AcquisitionFailed or CraftingQueueProcessor.QueueState.Cancelled
              or CraftingQueueProcessor.QueueState.Crafting or CraftingQueueProcessor.QueueState.WaitingForCraftResult
              or CraftingQueueProcessor.QueueState.WaitingForPlayerInventory
               or CraftingQueueProcessor.QueueState.WaitingForTravelCompletion
               or CraftingQueueProcessor.QueueState.WaitingForRetainerTravel
         || _queueProcessor.CurrentState == CraftingQueueProcessor.QueueState.Idle
         || GatherBuddy.CollectableManager == null
         || GatherBuddy.CollectableManager.IsRunning
         || _waitingForCollectablesHomeReturn
         || DateTime.UtcNow < _nextCollectablesRetry)
        {
            return;
        }

        if (_waitingForCollectables)
        {
            return;
        }

        var queueComplete = _queueProcessor.CurrentState == CraftingQueueProcessor.QueueState.Complete;
        if (CollectablesQueueInterruptionPolicy.ShouldSkipCompletedQueue(
                queueComplete, _collectablesStartPending, _finalCollectablesRunDone, _queueProcessor.HasPendingTasks()))
        {
            return;
        }

        var collectableConfig = GatherBuddy.Config.CollectableConfig;
        if (!collectableConfig.AutoTurnInCollectables)
        {
            if (_collectablesStartPending)
            {
                GatherBuddy.Log.Information("[CraftingGatherBridge] Collectables interruption was pending when auto turn-ins were forced off, resuming the queue without starting collectables");
                ResetCollectablesInterruptionState();
                _queueProcessor.Resume();
            }
            LogCollectablesHardFailState(collectableConfig.AutoTurnInHardFailReason);
            return;
        }

        if (!_collectablesStartPending)
        {
            if (_queueProcessor.Paused)
            {
                return;
            }

            var thresholdState = CollectableInventoryHelper.GetThresholdState(GatherBuddy.Config.CollectableConfig);
            if (!thresholdState.ThresholdReached)
            {
                return;
            }

            if (queueComplete)
            {
                GatherBuddy.Log.Information($"[CraftingGatherBridge] Queue finished with the collectables threshold reached ({thresholdState.CollectableCount}), turning in before cleanup");
            }

            _queueProcessor.Pause();
            _collectablesStartPending = true;
            _lastCollectablesWaitLog = DateTime.MinValue;
            _lastCollectablesExitAttempt = DateTime.MinValue;
        }

        TryExitCraftingUiForCollectables();
        if (!IsReadyToStartCollectables(out var waitReason))
        {
            LogCollectablesWaitReason(waitReason);
            return;
        }

        if (IsWaitingForCollectablesRouteData(out waitReason))
        {
            LogCollectablesWaitReason(waitReason);
            return;
        }

        if (GatherBuddy.CollectableManager.Start(CollectableRunSource.VulcanQueue, returnHomeAfterCompletion: true))
        {
            if (queueComplete)
            {
                _finalCollectablesRunDone = true;
            }

            _collectablesStartPending = false;
            _waitingForCollectables = true;
            _lastCollectablesWaitLog = DateTime.MinValue;
            _lastCollectablesExitAttempt = DateTime.MinValue;
            return;
        }

        if (IsWaitingForCollectablesRouteData(out waitReason))
        {
            LogCollectablesWaitReason(waitReason);
            return;
        }

        GatherBuddy.Log.Warning($"[CraftingGatherBridge] Failed to start collectables interruption: {GatherBuddy.CollectableManager.StatusText}");
        ResetCollectablesInterruptionState();
        _nextCollectablesRetry = DateTime.UtcNow.AddSeconds(5);
        _queueProcessor.Resume();
    }

    private static void TryExitCraftingUiForCollectables()
    {
        if (CraftingGameInterop.CurrentState != CraftingGameInterop.CraftState.IdleBetween)
        {
            return;
        }

        if (_lastCollectablesExitAttempt != DateTime.MinValue
         && DateTime.UtcNow - _lastCollectablesExitAttempt < TimeSpan.FromMilliseconds(500))
        {
            return;
        }

        _lastCollectablesExitAttempt = DateTime.UtcNow;
        CraftingTasks.TaskExitCraft();
    }

    private static bool IsReadyToStartCollectables(out string waitReason)
    {
        if (Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51])
        {
            waitReason = "area transition is still active";
            return false;
        }

        if (Lifestream.Enabled && Lifestream.IsBusy())
        {
            waitReason = "Lifestream is still busy";
            return false;
        }

        if (!GenericHelpers.IsScreenReady())
        {
            waitReason = "the screen is not ready";
            return false;
        }

        if (Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction])
        {
            waitReason = "a crafting action is still executing";
            return false;
        }

        if (Dalamud.Conditions[ConditionFlag.PreparingToCraft])
        {
            waitReason = "craft preparation is still active";
            return false;
        }

        if (Dalamud.Conditions[ConditionFlag.Crafting])
        {
            waitReason = $"crafting state is still {CraftingGameInterop.CurrentState}";
            return false;
        }

        if (CraftingGameInterop.CurrentState != CraftingGameInterop.CraftState.IdleNormal)
        {
            waitReason = $"crafting has not returned to IdleNormal yet ({CraftingGameInterop.CurrentState})";
            return false;
        }

        if (IsCraftingAddonVisible("RecipeNote") || IsCraftingAddonVisible("Synthesis") || IsCraftingAddonVisible("SynthesisSimple") || IsCraftingAddonVisible("WKSRecipeNotebook"))
        {
            waitReason = "crafting windows are still visible";
            return false;
        }

        waitReason = string.Empty;
        return true;
    }

    private static unsafe bool IsCraftingAddonVisible(string addonName)
    {
        var addon = (AtkUnitBase*)(nint)Dalamud.GameGui.GetAddonByName(addonName);
        return addon != null && addon->IsVisible;
    }

    private static bool IsWaitingForCollectablesRouteData(out string waitReason)
    {
        if (!CollectableTurnInRouteResolver.HasLookupData)
        {
            waitReason = string.Empty;
            return false;
        }

        var collectableNpcIds = CollectableTurnInRouteResolver.GetCollectableNpcIds();
        if (collectableNpcIds.Count == 0)
        {
            waitReason = string.Empty;
            return false;
        }

        VendorNpcLocationCache.InitializeAsync(collectableNpcIds);
        if (VendorNpcLocationCache.IsInitialized)
        {
            waitReason = string.Empty;
            return false;
        }

        waitReason = VendorNpcLocationCache.IsInitializing
            ? $"collectables route locations are still loading ({VendorNpcLocationCache.ResolvedNpcCount}/{VendorNpcLocationCache.RequestedNpcCount} NPCs resolved)"
            : "collectables route locations are still loading";
        return true;
    }

    private static void LogCollectablesWaitReason(string waitReason)
    {
        if (_lastCollectablesWaitLog != DateTime.MinValue && DateTime.UtcNow - _lastCollectablesWaitLog < TimeSpan.FromSeconds(10))
        {
            return;
        }

        GatherBuddy.Log.Debug($"[CraftingGatherBridge] Waiting to start collectables interruption: {waitReason}");
        _lastCollectablesWaitLog = DateTime.UtcNow;
    }

    private static void OnCollectablesFinished()
    {
        if (!_waitingForCollectables && !_collectablesStartPending)
        {
            return;
        }

        ResetCollectablesInterruptionState();
        _queueProcessor?.Resume();
    }

    private static void OnCollectablesError(string error)
    {
        if (!_waitingForCollectables && !_collectablesStartPending)
        {
            return;
        }

        GatherBuddy.Log.Error($"[CraftingGatherBridge] Collectables interruption failed: {error}");
        var hardFailReason = GatherBuddy.Config.CollectableConfig.AutoTurnInHardFailReason;
        if (!GatherBuddy.Config.CollectableConfig.AutoTurnInCollectables && !string.IsNullOrWhiteSpace(hardFailReason))
        {
            LogCollectablesHardFailState(hardFailReason);
            StartCollectablesHomeReturnBeforeResume(hardFailReason);
            return;
        }

        ResetCollectablesInterruptionState();
        _nextCollectablesRetry = DateTime.UtcNow.AddSeconds(5);
        _lastCollectablesWaitLog = DateTime.MinValue;
        _lastCollectablesExitAttempt = DateTime.MinValue;
        _lastCollectablesHardFailLog = DateTime.MinValue;
        _queueProcessor?.Resume();
    }

    private static void StartCollectablesHomeReturnBeforeResume(string hardFailReason)
    {
        _collectablesStartPending = false;
        _waitingForCollectables = false;
        _waitingForCollectablesHomeReturn = true;
        _collectablesHomeReturnStarted = false;
        _nextCollectablesRetry = DateTime.MinValue;
        _lastCollectablesWaitLog = DateTime.MinValue;
        _lastCollectablesExitAttempt = DateTime.MinValue;
        GatherBuddy.Log.Warning("[CraftingGatherBridge] Returning home before resuming the queue after collectables hard fail");
    }

    private static void UpdateCollectablesHomeReturnBeforeResume()
    {
        if (!_waitingForCollectablesHomeReturn)
        {
            return;
        }

        if (!_collectablesHomeReturnStarted)
        {
            if (Lifestream.Enabled && Lifestream.IsBusy())
            {
                return;
            }

            if (!HomeNavigationHelper.TryStartReturnHome(out var error))
            {
                if (string.IsNullOrWhiteSpace(error))
                {
                    return;
                }

                GatherBuddy.Log.Warning($"[CraftingGatherBridge] {error}");
                GatherBuddy.Log.Warning("[CraftingGatherBridge] Resuming the queue without a home return after collectables hard fail");
                ResetCollectablesInterruptionState();
                _queueProcessor?.Resume();
                return;
            }

            _collectablesHomeReturnStarted = true;
            return;
        }

        if (!HomeNavigationHelper.IsReturnComplete())
        {
            return;
        }

        GatherBuddy.Log.Information("[CraftingGatherBridge] Home return complete, resuming the queue after collectables hard fail");
        ResetCollectablesInterruptionState();
        _queueProcessor?.Resume();
    }

    public static void StopQueue()
    {
        if (_trackedCraftingRun is { } tracked)
        {
            tracked.RequestCancel();
            return;
        }
        StopQueueImmediately();
    }

    internal static void StopQueueImmediately()
    {
        if (HasPendingCraftingStart)
        {
            _pendingCraftingStart = null;
            GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
            return;
        }
        if (_folderRun is { } run)
        {
            if (run.WaitingForAutoRetainer || run.RetryAt.HasValue)
                GatherBuddy.Log.Information($"[Vulcan {run.Kind}] Stop cancelled the pending start retry for {run.Name} {run.Position} "
                    + $"(AutoRetainer attempts {run.StartRetry.Attempts}/{FolderStartRetryGate.MaxAttempts}; blocked by: {run.BlockedReason})");
            GatherBuddy.CraftingMaterialsWindow?.ReleaseFolderList();
        }
        _folderRun = null;
        ClearQueue();
    }

    private static void ClearQueue()
    {
        _singleHomeTravel?.Cancel();
        _singleHomeTravel = null;
        _recipeIdToCraft = 0;
        _waitingForJobSwitch = false;
        _waitingForGatherComplete = false;
        var arOwner = AutoRetainerOwner;
        if (_queueProcessor != null)
        {
            GatherBuddy.Log.Information("[CraftingGatherBridge] Stopping queue processor");
            if (_isQueueMode)
            {
                RaiseQueueEnding(_queueProcessor, true);
            }

            ResetCollectablesInterruptionState();
            _lastCollectablesHardFailLog = DateTime.MinValue;
            _ephemeralListId = null;
            GatherBuddy.AutoGather.Enabled = false;
            CraftingGameInterop.CancelCurrentCraft();
            DeleteTemporaryGatherList();
            _queueProcessor.Reset();
            _queueProcessor.DetachCraftEvents();
            _queueProcessor = null;
            _activeExecutionPlan = null;
            _waitingForGatherComplete = false;
            _retainedGatherTargets = null;
            ResetReductionTargets();
            _isQueueMode = false;
            RestoreDisabledGatherLists();
        }
        else
        {
            if (CraftingGameInterop.HasPendingHomeTravel) CraftingGameInterop.CancelCurrentCraft();
            GatherBuddy.Log.Information("[CraftingGatherBridge] No queue processor running");
        }
        GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
        GatherBuddy.AutoRetainerIntegration?.StopVulcanOwner(arOwner);
    }

    public static void PauseQueue(string reason)
    {
        if (_isQueueMode && _queueProcessor is { Paused: false })
        {
            _queueProcessor.Pause(reason);
        }
    }

    private static void LogCollectablesHardFailState(string hardFailReason)
    {
        if (string.IsNullOrWhiteSpace(hardFailReason))
        {
            return;
        }

        if (_lastCollectablesHardFailLog != DateTime.MinValue && DateTime.UtcNow - _lastCollectablesHardFailLog < TimeSpan.FromSeconds(30))
        {
            return;
        }

        GatherBuddy.Log.Warning($"[CraftingGatherBridge] Skipping collectables interruption because auto turn-ins were forced off: {hardFailReason}");
        _lastCollectablesHardFailLog = DateTime.UtcNow;
    }

    private static void ResetCollectablesInterruptionState()
    {
        _collectablesStartPending = false;
        _waitingForCollectables = false;
        _waitingForCollectablesHomeReturn = false;
        _collectablesHomeReturnStarted = false;
        _nextCollectablesRetry = DateTime.MinValue;
        _lastCollectablesWaitLog = DateTime.MinValue;
        _lastCollectablesExitAttempt = DateTime.MinValue;
    }
}
