using System;
using System.Collections.Generic;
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
    private int _retainerShortfall;
    private readonly System.Collections.Generic.HashSet<(ulong RetainerId, uint ItemId, bool Hq)> _retainerShortStock = [];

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
        var shortages = new List<(uint, IngredientQualityDemand)>();
        // The bell may cover planned precrafts and final crafts too, even when their raw ingredients are already in bags.
        // They count toward the trip only while a scanned retainer still holds them.
        var plannedPulls = _executionPlan.SkipIfEnough ? _executionPlan.ResolvedPlan.RetainerCraftableDemands : null;
        if (plannedPulls != null)
            foreach (var (itemId, demand) in plannedPulls)
                if (demand.Total > 0) shortages.Add((itemId, demand));
        foreach (var (itemId, demand) in demands)
        {
            var owned = inventory[itemId];
            var available = _executionPlan.FolderInventory?.Available(itemId, owned) ?? owned;
            var remaining = demand.ConsumeSplit(available.NQ, available.HQ, out _, out _);
            if (remaining.Total > 0) shortages.Add((itemId, remaining));
        }

        if (shortages.Count > 0)
        {
            var verdict = RetainerTrip.Evaluate(RetainerItemQuery.ResolveSource(), shortages, failOnNegative: true);
            if (verdict == RetainerTripVerdict.Go) return true;
            GatherBuddy.Log.Information($"[Vulcan Restock] {CraftingGatherBridge.FolderHeader}: skipped bell ({verdict}).");
            RestockOutcomeText = verdict == RetainerTripVerdict.Unknown
                ? "Restock skipped: retainer stock unknown. Open your retainers once to scan them."
                : RestockOutcome.Describe(RestockOutcomeKind.NoMatchingStock, 0, 0);
            // Planned pulls that no longer have stock must drop out of the plan, so replan from the real inventory.
            if (plannedPulls is { Count: > 0 }) TransitionFromRetainerWithdrawComplete();
            else BeginMaterialAcquisition();
            return false;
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

        if (!TryCaptureUsableInventory(MaterialTargets.Keys, out var inventory)) return false;
        _checkedSequentialRestockShortages = true;
        var demands = _executionPlan.BuildQualityTargetsForItems(MaterialTargets);
        if (RetainerPrecraftTargets.Count > 0)
        {
            // Planned precraft pulls take the exact retainer amount, so they only count when a retainer holds them.
            var precraftShortages = new List<(uint, IngredientQualityDemand)>();
            foreach (var (itemId, demand) in demands)
            {
                var owned = inventory[itemId];
                var remaining = demand.ConsumeSplit(owned.NQ, owned.HQ, out _, out _);
                if (remaining.Total > 0) precraftShortages.Add((itemId, remaining));
            }

            foreach (var (itemId, demand) in _executionPlan.BuildQualityTargetsForItems(RetainerPrecraftTargets))
                precraftShortages.Add((itemId, demand));
            var precraftVerdict = RetainerTrip.Evaluate(RetainerItemQuery.ResolveSource(), precraftShortages);
            if (precraftVerdict == RetainerTripVerdict.Go) return true;
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Retainer restock skipped: {precraftVerdict} (planned pulls included).");
            RetainerCoordinationStatus = "Skipped restock: no matching stock on retainers";
            RestockOutcomeText = precraftVerdict == RetainerTripVerdict.Unknown
                ? "Restock skipped: retainer stock unknown. Open your retainers once to scan them."
                : RestockOutcome.Describe(RestockOutcomeKind.NoMatchingStock, 0, 0);
            // Same path as after a bell visit that pulled nothing: replan from the real inventory, then acquire.
            TransitionFromRetainerWithdrawComplete();
            return false;
        }

        var shortages = new List<(uint, IngredientQualityDemand)>();
        foreach (var (itemId, demand) in demands)
        {
            var owned = inventory[itemId];
            var remaining = demand.ConsumeSplit(owned.NQ, owned.HQ, out _, out _);
            if (remaining.Total > 0) shortages.Add((itemId, remaining));
        }

        if (shortages.Count > 0)
        {
            // Bags are short, but the bell only helps if the scanned retainers hold something to pull.
            var verdict = RetainerTrip.Evaluate(RetainerItemQuery.ResolveSource(), shortages);
            if (verdict == RetainerTripVerdict.Go) return true;
            GatherBuddy.Log.Information($"[CraftingQueueProcessor] Retainer restock skipped: {verdict}.");
            RetainerCoordinationStatus = "Skipped restock: no matching stock on retainers";
            RestockOutcomeText = verdict == RetainerTripVerdict.Unknown
                ? "Restock skipped: retainer stock unknown. Open your retainers once to scan them."
                : RestockOutcome.Describe(RestockOutcomeKind.NoMatchingStock, 0, 0);
        }
        else
        {
            GatherBuddy.Log.Information("[CraftingQueueProcessor] Retainer restock skipped: bag inventory already covers the craft.");
            RetainerCoordinationStatus = "Skipped restock: bags already cover the craft";
            RestockOutcomeText = RestockOutcome.Describe(RestockOutcomeKind.SkippedBagsCover, 0, 0);
        }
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
