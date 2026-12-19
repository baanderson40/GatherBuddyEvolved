using System;
using Dalamud.Game.ClientState.Conditions;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

public partial class CraftingQueueProcessor
{
    private bool _retainerRestartAfterAr;
    private bool _retainerUsesLocalBell, _retainerLocationFallback;
    private bool _checkedSequentialRestockShortages;
    private TimeSpan? _retainerDataWaitSince;
    private RetainerHomeWorldGate? _retainerHomeWorld;
    private string _lastNavigationAdmission = string.Empty;
    private DateTime _nextNavigationAdmissionLog;
    public string RetainerCoordinationStatus { get; private set; } = string.Empty;
    // Last restock result for the status window: skipped, no stock, partial, failed or complete.
    public string RestockOutcomeText { get; private set; } = string.Empty;
    private int _retainerFallbackAttempts;
    private int _retainerWithdrawn;

    private bool CheckSequentialRestockShortages()
    {
        if (_executionPlan == null) return false;
        if (!IsCraftPlanningInventoryReady())
        {
            WaitForInventory(QueueState.WaitingForRetainerTravel);
            return false;
        }

        // Start each list from bag inventory so an old retainer estimate cannot hide new shortages.
        _executionPlan.RefreshFromCurrentInventory();
        if (!TryCaptureUsableInventory(MaterialTargets.Keys, out var inventory)) return false;
        var demands = _executionPlan.BuildQualityTargetsForItems(MaterialTargets);
        _checkedSequentialRestockShortages = true;
        // The bell may cover planned final crafts too, even when their raw ingredients are already in bags.
        if (_executionPlan.SkipIfEnough && QueueItems.Exists(item => !item.IsOriginalRecipe
                || _executionPlan.SkipFinalIfEnough && RecipeManager.GetRecipe(item.RecipeId) is { } recipe
                    && !recipe.ItemResult.Value.AlwaysCollectable))
            return true;
        foreach (var (itemId, demand) in demands)
        {
            var owned = inventory[itemId];
            if (demand.ConsumeSplit(owned.NQ, owned.HQ, out _, out _).Total > 0)
                return true;
        }

        GatherBuddy.Log.Information($"[Vulcan Restock] {CraftingGatherBridge.FolderHeader}: skipped (bag inventory covers the list).");
        RestockOutcomeText = RestockOutcome.Describe(RestockOutcomeKind.SkippedBagsCover, 0, 0);
        BeginMaterialAcquisition();
        return false;
    }

    // Non-sequential runs (Recipes, single lists): skip the bell entirely when the bags already cover every leaf material
    // with the right quality. Read-only, so it never changes the plan. A planned precraft pull still needs the bell.
    private bool CheckBagsCoverMaterials()
    {
        if (_executionPlan == null) return true;
        if (!IsCraftPlanningInventoryReady())
        {
            WaitForInventory(QueueState.WaitingForRetainerTravel);
            return false;
        }

        if (RetainerPrecraftTargets.Count > 0)
        {
            _checkedSequentialRestockShortages = true;
            return true;
        }

        if (!TryCaptureUsableInventory(MaterialTargets.Keys, out var inventory)) return false;
        _checkedSequentialRestockShortages = true;
        var demands = _executionPlan.BuildQualityTargetsForItems(MaterialTargets);
        foreach (var (itemId, demand) in demands)
        {
            var owned = inventory[itemId];
            if (demand.ConsumeSplit(owned.NQ, owned.HQ, out _, out _).Total > 0)
                return true;
        }

        GatherBuddy.Log.Information("[CraftingQueueProcessor] Retainer restock skipped: bag inventory already covers the craft.");
        RetainerCoordinationStatus = "Skipped restock: bags already cover the craft";
        RestockOutcomeText = RestockOutcome.Describe(RestockOutcomeKind.SkippedBagsCover, 0, 0);
        if (_executionPlan.InventoryOnly)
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

        return false;
    }

    private bool WaitForRetainerData()
    {
        if (RetainerDataReady())
        {
            _retainerDataWaitSince = null;
            return true;
        }

        var now = _runClock.Elapsed;
        if (_retainerDataWaitSince == null)
        {
            _retainerDataWaitSince = now;
            GatherBuddy.Log.Debug($"[Vulcan Restock] {CraftingGatherBridge.FolderHeader}: waiting for retainer stock data.");
        }
        RetainerCoordinationStatus = "Waiting for retainer stock data";
        if (now - _retainerDataWaitSince.Value >= TimeSpan.FromSeconds(30))
            PauseSequentialRestock("Retainer stock data is unavailable. Open a retainer at a summoning bell (or check Allagan Tools if it is your stock source) and resume to retry restock.");
        return false;
    }

    private static bool RetainerDataReady()
    {
        try { return RetainerInventoryService.Running; }
        catch (Exception ex) when (ex is not (AccessViolationException or System.Runtime.InteropServices.SEHException))
        {
            // The plugin may be visible before its IPC is registered.
            return false;
        }
    }

    private void PauseSequentialRestock(string reason)
    {
        GatherBuddy.Log.Warning($"[Vulcan Restock] {CraftingGatherBridge.FolderHeader}: {reason}");
        Pause(reason);
    }

    private static bool IsOnRetainerHomeWorld()
        => Dalamud.Objects.LocalPlayer is { } player
            && RetainerHomeWorldGate.IsHome(player.HomeWorld.RowId, player.CurrentWorld.RowId);

    private RetainerWorldAdmission ObserveRetainerHomeWorld(RetainerHomeWorldGate gate)
    {
        var player = Dalamud.Objects.LocalPlayer;
        return gate.Observe(_runClock.Elapsed,
            Dalamud.ClientState.IsLoggedIn ? Dalamud.PlayerState.ContentId : 0,
            player?.HomeWorld.RowId ?? 0, player?.CurrentWorld.RowId ?? 0,
            CapturePreparationBlockers() == CraftPreparationBlocker.None
                && !Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell]
                && !Dalamud.Conditions[ConditionFlag.OccupiedInEvent]
                && !Dalamud.Conditions[ConditionFlag.Casting],
            Lifestream.Enabled && Lifestream.IsBusy());
    }

    private bool EnsureRetainerHomeWorld()
    {
        if (_retainerHomeWorld is not { } gate) return false;
        try
        {
            if (gate.Pending && !Lifestream.Enabled)
                gate.Fail("Lifestream disappeared during return to the home world. Inspect travel and restart.");
            var admission = ObserveRetainerHomeWorld(gate);
            if (admission == RetainerWorldAdmission.Ready) return true;
            RetainerCoordinationStatus = "Waiting for stable home-world access before retainer restock";
            if (admission == RetainerWorldAdmission.NeedsReturn)
            {
                var home = Dalamud.Objects.LocalPlayer?.HomeWorld.RowId ?? 0;
                var changeWorld = Dalamud.PluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.ChangeWorldById");
                if (Dalamud.Conditions[ConditionFlag.BoundByDuty] || !Lifestream.Enabled || !changeWorld.HasFunction)
                    gate.Fail("Cannot return to the home world for retainer restock. Leave duty and check Lifestream.");
                else if (gate.TrySubmit(_runClock.Elapsed, home))
                {
                    GatherBuddy.Log.Information($"[Vulcan] Returning to home world {home} before retainer restock");
                    if (!changeWorld.InvokeFunc(home))
                        gate.Fail("Lifestream rejected the home-world return for retainer restock. Inspect travel and restart.");
                }
            }
        }
        catch (Exception ex)
        {
            gate.Fail($"Home-world return could not be confirmed ({ex.GetType().Name}). Inspect travel and restart.");
        }
        if (gate.Error is { } error) Pause(error);
        return false;
    }

    private bool CheckRetainerBellArrival()
        => _retainerUsesLocalBell || _homeTravel?.CheckBellArrival() != false;

    private void HandleUnavailableRetainerBell(string reason)
    {
        if (_retainerUsesLocalBell && !_retainerLocationFallback && GatherBuddy.Config.VulcanReturnHomeBeforeCrafting)
        {
            _retainerLocationFallback = true;
            _retainerUsesLocalBell = false;
            _retainerBellNavigator = null;
            _tasks.Clear();
            ResetPreparationGate();
            _currentState = QueueState.WaitingForRetainerTravel;
            RetainerCoordinationStatus = "Local bell unavailable; trying Lifestream location fallback";
            GatherBuddy.Log.Warning($"[RetainerBellNavigator] {reason} Trying configured Lifestream location after cleanup.");
            StateChanged?.Invoke(_currentState);
            return;
        }
        Pause($"{reason} Move into range of a home-world summoning bell, then resume.");
    }

    private bool EnsureRetainerNavigationAdmission()
    {
        if (!IsOnRetainerHomeWorld()) return RedirectRetainerWorldAdmission();
        if (_retainerUsesLocalBell && _retainerBellNavigator == null
            && CapturePreparationBlockers() != CraftPreparationBlocker.None)
        { RetainerCoordinationStatus = "Waiting for local bell navigation readiness"; return false; }
        if (_retainerBellNavigator == null && !CheckRetainerBellArrival())
        { RetainerCoordinationStatus = _homeTravel!.Status; return false; }
        if (GatherBuddy.AutoRetainerIntegration is not { } integration)
            return !RetainerBellNavigator.CleanupPending && SeFunctions.TeleportData.IsReady;
        var admitted = integration.CanNavigateToRetainerBell(out var reason);
        RetainerCoordinationStatus = reason;
        if (reason != _lastNavigationAdmission && DateTime.UtcNow >= _nextNavigationAdmissionLog)
        {
            _lastNavigationAdmission = reason;
            _nextNavigationAdmissionLog = DateTime.UtcNow.AddSeconds(5);
            GatherBuddy.Log.Debug($"[RetainerBellNavigator] run={_executionPlan?.AcquisitionRunId}; admission={admitted}; {reason}");
        }
        return admitted;
    }

    private bool EnsureRetainerWithdrawalProtection()
    {
        if (RetainerBellNavigator.HasOutstanding)
        { RetainerCoordinationStatus = "Settling bell movement before withdrawal"; return false; }
        if (!IsOnRetainerHomeWorld()) return RedirectRetainerWorldAdmission();
        if (_retainerExecutor == null || _retainerExecutor.NeedsBellInteraction)
        {
            if (_retainerUsesLocalBell && CapturePreparationBlockers() != CraftPreparationBlocker.None)
            { RetainerCoordinationStatus = "Waiting for local bell interaction readiness"; return false; }
            if (!CheckRetainerBellArrival())
            { RetainerCoordinationStatus = _homeTravel!.Status; return false; }
            if (!Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell] && RetainerTaskExecutor.FindNearestBell() == null)
            {
                ReleaseRetainerWithdrawalProtection();
                _retainerExecutor = null;
                HandleUnavailableRetainerBell("No summoning bell in interaction range.");
                return false;
            }
        }
        var integration = GatherBuddy.AutoRetainerIntegration;
        if (integration == null) return true;
        if (integration.Coordinator.YieldRequested)
        { RetainerCoordinationStatus = "Waiting for AutoRetainer handoff before bell access"; return false; }
        if (_executionPlan == null) return false;
        var ready = integration.Withdrawal.TryAcquire(_executionPlan.AcquisitionRunId, Environment.TickCount64);
        RetainerCoordinationStatus = integration.Withdrawal.Status;
        if (integration.Withdrawal.Faulted) Pause(RetainerCoordinationStatus);
        return ready;
    }

    private bool RedirectRetainerWorldAdmission()
    {
        // Never continue bell work on a visited world, even if an AR restart reused these tasks.
        _retainerBellNavigator?.Stop();
        _retainerBellNavigator = null;
        _retainerExecutor = null;
        ReleaseRetainerWithdrawalProtection();
        _tasks.Clear();
        ResetPreparationGate();
        _currentState = QueueState.WaitingForRetainerTravel;
        StateChanged?.Invoke(_currentState);
        return false;
    }

    private void ReleaseRetainerWithdrawalProtection()
    {
        if (_executionPlan != null)
            GatherBuddy.AutoRetainerIntegration?.Withdrawal.RequestRelease(_executionPlan.AcquisitionRunId);
    }

    private bool FinishRetainerWithdrawalProtection()
    {
        ReleaseRetainerWithdrawalProtection();
        var guard = GatherBuddy.AutoRetainerIntegration?.Withdrawal;
        if (guard?.Owner.HasValue == true)
        { RetainerCoordinationStatus = guard.Status; return false; }
        RetainerCoordinationStatus = string.Empty;
        return true;
    }

    private void SuspendRetainerStageForAutoRetainer()
    {
        _retainerRestartAfterAr = true;
        _tasks.Clear();
        _retainerBellNavigator?.Stop();
        _retainerBellNavigator = null;
        _retainerExecutor = null;
        ReleaseRetainerWithdrawalProtection();
    }

    private void RestartRetainerStageAfterAutoRetainer()
    {
        if (!_retainerRestartAfterAr) return;
        _retainerRestartAfterAr = false;
        _retainerDataWaitSince = null;
        _retainerExecutor = null;
        _tasks.Clear();
        // Planning is rebuilt behind the entry guard, after AR cleanup/character readiness.
        if (_currentState == QueueState.NavigatingToRetainerBell) QueueRetainerBellNavigationTasks();
        else QueueRetainerWithdrawalTasks();
    }
}
