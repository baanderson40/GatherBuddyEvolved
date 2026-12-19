using System;
using System.Collections.Generic;
using GatherBuddy.Automation;
using GatherBuddy.AutoGather.Collectables;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

public static partial class CraftingGatherBridge
{
    private static TrackedCraftingRun? _trackedCraftingRun;
    private static ulong _trackedCharacter;
    private static bool _trackedQueueCleared;
    private static bool _trackedStopCertain;
    private static DateTime _nextTrackedObservation;

    internal static bool TrackedCancellationPending => _trackedCraftingRun?.CancelRequested == true;

    internal static bool StartTrackedList(TrackedCraftingRun run, CraftingListDefinition list)
        => StartTrackedRun(run, () => StartSavedList(list));

    internal static bool StartTrackedFolder(TrackedCraftingRun run, string name, IEnumerable<CraftingListDefinition> lists)
        => StartTrackedRun(run, () => StartFolder(name, lists));

    internal static bool StartTrackedPlan(TrackedCraftingRun run, CraftingExecutionPlan plan, CraftingListConsumableSettings consumables)
        => StartTrackedRun(run, () => StartQueueCraftAndGather(plan, consumables));

    private static bool StartTrackedRun(TrackedCraftingRun run, Func<bool> start)
    {
        var character = Dalamud.PlayerState.ContentId;
        if (character == 0 || run.CancelRequested || _trackedCraftingRun != null || HasPendingCraftingStart || _queueProcessor != null || _folderRun != null
            || _waitingForGatherComplete || _recipeIdToCraft != 0 || CraftingGameInterop.HasPendingHomeTravel)
            return false;
        _trackedCraftingRun = run;
        var accepted = false;
        try
        {
            accepted = start();
        }
        finally
        {
            if (!accepted) _trackedCraftingRun = null;
        }
        if (!accepted) return false;
        _trackedCharacter = character;
        _trackedQueueCleared = false;
        _trackedStopCertain = true;
        _nextTrackedObservation = DateTime.UtcNow;
        ObserveTrackedRun(run);
        return true;
    }

    internal static void UpdateTrackedCraftingRun()
    {
        if (_trackedCraftingRun is not { } run) return;
        try
        {
            if (!run.CancelRequested)
            {
                var now = DateTime.UtcNow;
                if (now >= _nextTrackedObservation)
                {
                    _nextTrackedObservation = now.AddMilliseconds(250);
                    ObserveTrackedRun(run);
                }
                return;
            }
            if (!run.HasStarted && _queueProcessor == null)
            {
                _pendingCraftingStart = null;
                _folderRun = null;
                GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
                FinishTrackedCraftingRun("Cancelled", "Cancelled before crafting began.");
                return;
            }
            var batchCount = _folderRun?.Count ?? run.Status.BatchCount;
            if (Dalamud.PlayerState.ContentId != _trackedCharacter || !GenericHelpers.IsScreenReady())
            {
                run.Observe(null, batchCount, "Cancelling", "WaitingForPlayer", "Waiting for the original character and game readiness.");
                return;
            }
            if (!_trackedQueueCleared)
            {
                if (_waitingForCollectables && GatherBuddy.CollectableManager is { IsRunning: true, CurrentRunSource: CollectableRunSource.VulcanQueue } collectables)
                {
                    collectables.Stop();
                    // The collectables manager does not expose per-exchange receipts to the queue.
                    _trackedStopCertain = false;
                }
                if ((_waitingForCollectables || _collectablesHomeReturnStarted) && Lifestream.Enabled && Lifestream.IsBusy())
                {
                    run.Observe(null, batchCount, "Cancelling", "WaitingForTravel", "Waiting for the submitted collectables travel.");
                    return;
                }
                if (_queueProcessor is { } queue)
                {
                    var ready = queue.SettleTrackedCancellation(out var certain, out var reason);
                    _trackedStopCertain &= certain;
                    run.Observe(queue.Progress, batchCount, "Cancelling", queue.CurrentState.ToString(), reason);
                    if (!ready) return;
                }
                StopQueueImmediately();
                _trackedQueueCleared = true;
            }
            if (RetainerBellNavigator.CleanupPending || GatherBuddy.AutoRetainerIntegration?.Withdrawal.Owner.HasValue == true
                || GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true)
            {
                run.Observe(null, batchCount, "Cancelling", "CleaningUp", "Waiting for retainer and AutoRetainer cleanup.");
                return;
            }
            FinishTrackedCraftingRun("Cancelled", _trackedStopCertain
                ? "Crafting cancelled after in-flight work settled."
                : "Crafting cancelled; part of the in-flight work could not be confirmed.", _trackedStopCertain);
        }
        catch (Exception ex)
        {
            if (run.CancelRequested) _trackedStopCertain = false;
            run.Observe(null, run.Status.BatchCount, run.CancelRequested ? "Cancelling" : run.Status.State, run.Status.Phase,
                $"Could not observe crafting state: {ex.GetBaseException().Message}");
        }
    }

    private static void ObserveTrackedRun(TrackedCraftingRun run)
    {
        var queue = _queueProcessor;
        if (!run.HasStarted)
        {
            run.Observe(null, _folderRun?.Count ?? 1, "Queued", "WaitingForInventory",
                PendingCraftingStartMessage ?? _folderRun?.BlockedReason);
            return;
        }
        var waiting = queue?.Paused == true || _folderRun?.BlockedReason != null
            || queue?.CurrentState is CraftingQueueProcessor.QueueState.AcquisitionFailed or CraftingQueueProcessor.QueueState.BlockedByMaterials;
        var reason = _folderRun?.BlockedReason;
        if (reason == null && queue != null)
            reason = !string.IsNullOrEmpty(queue.PauseReason) ? queue.PauseReason : queue.AcquisitionStatus;
        if (GatherBuddy.AutoRetainerIntegration is { Coordinator.YieldRequested: true } retainer
            && retainer.Coordinator.Owner == AutoRetainerOwner && AutoRetainerOwner != null)
        {
            run.Observe(queue?.Progress, _folderRun?.Count ?? 1, "Paused", "AutoRetainer", retainer.Coordinator.Status);
            return;
        }
        run.Observe(queue?.Progress, _folderRun?.Count ?? 1, waiting ? "Paused" : "Running",
            _folderRun?.WaitingForInventory == true ? "WaitingForInventory" : queue?.CurrentState.ToString() ?? "BetweenBatches", reason);
    }

    private static void FinishTrackedCraftingRun(string state, string message, bool certain = true)
    {
        if (_trackedCraftingRun is not { } run) return;
        run.Finish(state, message, certain);
        _trackedCraftingRun = null;
    }
}
