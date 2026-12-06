using System;
using Dalamud.Game.ClientState.Conditions;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

public partial class CraftingQueueProcessor
{
    private DateTime? _trackedStopStarted;
    private DateTime? _trackedExitStarted;
    private DateTime _nextTrackedCraftExit;

    internal bool SettleTrackedCancellation(out bool certain, out string reason)
    {
        certain = true;
        reason = "Stopping the Vulcan queue.";
        var now = DateTime.UtcNow;
        if (_trackedStopStarted == null)
        {
            _trackedStopStarted = now;
            Pause("Cancellation requested.");
            if (_acquisition != null) _acquisitionPort?.Cancel(_acquisition.SessionId);
        }

        if (GatherBuddy.AutoRetainerIntegration is { Coordinator.YieldRequested: true } retainer)
        {
            if (CraftingGatherBridge.AutoRetainerOwner is { } owner) retainer.StopVulcanOwner(owner);
            reason = "Waiting for AutoRetainer handoff cleanup.";
            return false;
        }
        if (_retainerHomeWorld is { Pending: true } world)
        {
            ObserveRetainerHomeWorld(world);
            if (world.Pending)
            {
                reason = "Waiting for the submitted retainer world return.";
                return false;
            }
            certain &= world.Error == null;
        }
        if (_homeTravel is { Submitted: true } home)
        {
            var admission = home.Tick(allowStart: false);
            if (admission == HomeTravelAdmission.Waiting || Lifestream.Enabled && Lifestream.IsBusy())
            {
                reason = "Waiting for submitted pre-craft travel.";
                return false;
            }
            certain &= admission == HomeTravelAdmission.Ready;
        }

        if (_acquisition is { } acquisition)
        {
            var marketCertain = true;
            var marketSettled = _acquisitionPort?.SettleMarketboardForRunStop(acquisition.SessionId, out marketCertain, out reason) != false;
            certain &= marketCertain;
            if (!marketSettled) return false;
            var vendor = GatherBuddy.TransientVendorPurchases.Execution;
            if (vendor.SessionId == acquisition.SessionId)
            {
                if (vendor.IsBusy)
                {
                    reason = "Waiting for vendor settlement and cleanup.";
                    return false;
                }
                certain &= vendor.LastResult?.AccountingCertain != false;
            }
        }

        if (!HasUnsettledMaterialConsumption)
            return SettleTrackedCraftingUi(now, ref certain, out reason);
        if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.QuickSynthesis
            && now - _arLastQuickStop >= TimeSpan.FromSeconds(2))
        {
            _arQuickSynthStop = true;
            _arLastQuickStop = now;
            CloseQuickSynthWindow();
        }
        if ((_currentState == QueueState.WaitingForCraftResult
                || _currentState == QueueState.WaitingForPlayerInventory && _inventoryContinuation == QueueState.WaitingForCraftResult)
            && GetPlayerInventoryAvailability() == PlayerInventoryAvailability.Ready)
        {
            var confirmedBefore = Progress.ConfirmedCrafts;
            var expected = CraftReadiness.AttemptedCrafts(_lastCraftWasQuickSynth, _resultRequested, _resultReported, _arQuickSynthStop);
            _currentState = QueueState.WaitingForCraftResult;
            UpdateCraftResult();
            if (!HasUnsettledMaterialConsumption)
            {
                certain &= Progress.ConfirmedCrafts - confirmedBefore >= expected;
                return SettleTrackedCraftingUi(now, ref certain, out reason);
            }
        }

        var craftActive = Dalamud.Conditions[ConditionFlag.Crafting] || Dalamud.Conditions[ConditionFlag.PreparingToCraft]
            || Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction];
        var elapsed = now - _trackedStopStarted.Value;
        if (!craftActive && elapsed >= TimeSpan.FromSeconds(5) || elapsed >= TimeSpan.FromMinutes(2))
        {
            certain = false;
            reason = "Craft result could not be verified before stopping.";
            return true;
        }
        reason = "Waiting for the active craft or its inventory result.";
        return false;
    }

    private bool SettleTrackedCraftingUi(DateTime now, ref bool certain, out string reason)
    {
        reason = "Stopping the Vulcan queue.";
        if (CraftingGameInterop.CurrentState is not (CraftingGameInterop.CraftState.IdleBetween
            or CraftingGameInterop.CraftState.WaitFinish)) return true;
        _trackedExitStarted ??= now;
        if (now - _trackedExitStarted.Value >= TimeSpan.FromSeconds(10))
        {
            certain = false;
            reason = "Crafting UI could not be confirmed closed.";
            return true;
        }
        if (now >= _nextTrackedCraftExit)
        {
            _nextTrackedCraftExit = now.AddMilliseconds(500);
            CraftingTasks.TaskExitCraft();
        }
        reason = "Waiting for the crafting UI to close.";
        return false;
    }
}
