using System;
using System.Collections.Generic;
using System.Linq;
using GatherBuddy.Automation;
using GatherBuddy.Marketboard;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

public static partial class CraftingGatherBridge
{
    private sealed class SequentialRun(string name, CraftingListDefinition[] lists, ulong characterId, int? repeatCount = null,
        FolderEntry[]? entries = null, int listCount = 0)
    {
        public FolderEntry[]? Entries { get; } = entries;
        public int ListCount { get; } = listCount;
        public string Name { get; } = name;
        public CraftingListDefinition[] Lists { get; } = lists;
        public ulong CharacterId { get; } = characterId;
        public bool RepeatsList => repeatCount.HasValue;
        public MarketboardPurchaseSettings? CapturedGlobalMarketboard { get; } = repeatCount.HasValue
            ? GatherBuddy.Config.AutomaticMarketboardPurchases.Clone() : null;
        public MobHuntSettings? CapturedGlobalMobHunting { get; } = repeatCount.HasValue
            ? GatherBuddy.Config.MobHunting.Snapshot() : null;
        public int Count => repeatCount ?? Lists.Length;
        public CraftingListDefinition CurrentList => Lists[RepeatsList ? 0 : Index];
        public CraftingFolderInventory Inventory { get; } = new();
        public int Index { get; set; }
        public string? BlockedReason { get; set; }
        public long? RetryAt { get; set; }
        public bool WaitingForInventory { get; set; }
        public FolderStartRetryGate StartRetry { get; } = new();
        public bool WaitingForAutoRetainer { get; set; }
        public string Kind => RepeatsList ? "Repeat" : "Folder";
        public string Position => $"{(RepeatsList ? "run" : "entry")} {Index + 1}/{Count}";
    }

    private static SequentialRun? _folderRun;
    internal static bool HasFolderRun => _folderRun != null;
    internal static bool IsRepeatingList => _folderRun?.RepeatsList == true;
    internal static CraftingFolderInventory? FolderInventory => _folderRun?.Inventory;
    internal static string? FolderHeader => _folderRun is { } run
        ? run.RepeatsList
            ? $"{run.Name} · Run {run.Index + 1} of {run.Count}"
            : run.Entries is { } entries
                ? $"{run.Name} · List {entries[run.Index].ListNumber} of {run.ListCount} · {run.CurrentList.Name}"
                  + (entries[run.Index].Passes > 1 ? $" · Run {entries[run.Index].Pass} of {entries[run.Index].Passes}" : "")
                : $"{run.Name} · List {run.Index + 1} of {run.Count} · {run.CurrentList.Name}"
        : null;
    internal static string? FolderCurrentListName => _folderRun?.CurrentList.Name;

    /// <summary>Lines for the expandable "List queue": run progress for a repeat, folder name and per-list status for a folder.</summary>
    internal static IEnumerable<string> ListQueueLines()
    {
        if (_folderRun is not { } run) yield break;
        if (run.RepeatsList)
        {
            yield return $"Run {run.Index + 1} of {run.Count}";
            yield break;
        }

        yield return run.Name;
        foreach (var line in FolderListStatus())
            yield return line;
    }

    internal static string? FolderBlockedReason => _folderRun is { WaitingForAutoRetainer: true, RetryAt: { } retryAt } run
        ? FolderStartRetryGate.WaitingStatus(retryAt - Environment.TickCount64, run.StartRetry.Deferring)
        : _folderRun?.BlockedReason;
    internal static bool FolderRetryPending => _folderRun?.RetryAt.HasValue == true;
    internal static bool FolderAutoRetainerRetryPending => _folderRun?.WaitingForAutoRetainer == true;
    internal static bool CaptureFolderSubmission(uint recipeId)
        => _folderRun is { } run && Dalamud.PlayerState.ContentId == run.CharacterId
            && _queueProcessor?.CaptureFolderSubmission(recipeId) == true;

    internal static IEnumerable<string> FolderListStatus()
    {
        if (_folderRun is not { } run) yield break;
        if (run.Entries is { } entries)
        {
            var current = entries[run.Index];
            for (var number = 1; number <= run.ListCount; number++)
            {
                var first = Array.FindIndex(entries, entry => entry.ListNumber == number);
                var status = number < current.ListNumber ? "Done"
                    : number == current.ListNumber ? current.Passes > 1 ? $"Current (run {current.Pass} of {current.Passes})" : "Current"
                    : "Pending";
                yield return $"{number}. {run.Lists[first].Name}{(entries[first].Passes > 1 ? $" × {entries[first].Passes}" : "")} — {status}";
            }

            yield break;
        }

        for (var i = 0; i < run.Lists.Length; i++)
        {
            var status = i < run.Index ? "Done" : i == run.Index ? "Current" : "Pending";
            yield return $"{i + 1}. {run.Lists[i].Name} — {status}";
        }
    }

    internal static bool HasFolderWork(CraftingListDefinition list)
        => list.Recipes.Any(recipe => recipe.Quantity > 0 && !recipe.Options.Skipping);

    internal static bool StartFolder(string name, IEnumerable<CraftingListDefinition> lists)
        => StartSequentialRun(name, lists, repeatCount: null);

    internal static bool StartSavedList(CraftingListDefinition list)
        => list.RepeatCount > 1
            ? StartSequentialRun(list.Name, [list], list.RepeatCount)
            : QueueCraftingList(list, ephemeralListId: list.Ephemeral ? list.ID : null);

    private static bool StartSequentialRun(string name, IEnumerable<CraftingListDefinition> lists, int? repeatCount)
    {
        if (!CanStartCraftingQueue() || _folderRun != null)
        {
            Communicator.PrintError("[Vulcan] Stop the active crafting run before starting another queue.");
            return false;
        }
        var runnable = lists.Where(HasFolderWork).ToArray();
        // A folder run honors each list's own repeat count: every repeat is its own pass, in order.
        var expanded = repeatCount.HasValue
            ? runnable
            : runnable.SelectMany(list => Enumerable.Repeat(list, Math.Max(1, list.RepeatCount))).ToArray();
        var snapshots = expanded.Select(list => list.CreateRetainerPlanningSnapshot()).ToArray();
        var entries = repeatCount.HasValue ? null : FolderRunPlan.Expand(runnable.Select(list => list.RepeatCount).ToArray());
        if (snapshots.Length == 0)
        {
            Communicator.PrintError("[Vulcan] No enabled recipes to queue.");
            return false;
        }
        if (Dalamud.PlayerState.ContentId == 0) return false;

        _folderRun = new(name, snapshots, Dalamud.PlayerState.ContentId, repeatCount, entries, runnable.Length);
        if (TryStartFolderList()) return true;
        if (FolderRetryPending)
        {
            GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
            return true;
        }
        Communicator.PrintError($"[Vulcan] {_folderRun.BlockedReason}");
        _folderRun = null;
        GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
        return false;
    }

    internal static void ResumeFolder()
    {
        if (TrackedCancellationPending) return;
        if (_folderRun is not { } run) return;
        if (_queueProcessor == null)
        {
            GatherBuddy.Log.Information($"[Vulcan {run.Kind}] Manual Resume for {run.Name} {run.Position}"
                + (run.StartRetry.Attempts > 0 || run.StartRetry.Waiting
                    ? $"; resetting AutoRetainer start retry after {run.StartRetry.Attempts}/{FolderStartRetryGate.MaxAttempts} attempt(s)"
                    : "") + $"; blocked by: {run.BlockedReason ?? "nothing"}");
            run.StartRetry.Reset();
            run.WaitingForAutoRetainer = false;
            TryStartFolderList();
        }
        else if (_queueProcessor.CurrentState == CraftingQueueProcessor.QueueState.Complete)
        {
            // Let the update loop retry the entire handoff once, including cleanup.
            run.BlockedReason = null;
        }
    }

    private static bool CheckFolderHandoff(SequentialRun run)
    {
        run.RetryAt = null;
        run.WaitingForInventory = false;
        if (Dalamud.PlayerState.ContentId != run.CharacterId)
        {
            run.BlockedReason = "Return to the character that started this queue.";
            ScheduleFolderInventoryRetry(run);
            return false;
        }
        var result = CraftingQueueProcessor.ValidateFolderInventory(run.Inventory, out var reason);
        run.BlockedReason = result == FolderInventoryCheck.Verified ? null : reason;
        if (result == FolderInventoryCheck.Unreadable)
            ScheduleFolderInventoryRetry(run);
        return result == FolderInventoryCheck.Verified;
    }

    private static void ScheduleFolderInventoryRetry(SequentialRun run)
    {
        run.WaitingForInventory = true;
        run.RetryAt = Environment.TickCount64 + QueuedCraftInventoryPoll.IntervalMs;
    }

    /// <summary>
    /// An AutoRetainer handoff or Vulcan retainer cleanup that blocks the next start and clears on its own.
    /// A failed handoff needs recovery and is not retried. <paramref name="ownsGame"/>: AR still controls the game.
    /// </summary>
    private static string? AutoRetainerStartBlocker(out bool ownsGame)
    {
        ownsGame = false;
        if (GatherBuddy.AutoRetainerIntegration is not { } retainer) return null;
        var handoff = retainer.Coordinator;
        if (handoff.YieldRequested && handoff.State != AutoRetainerHandoffState.Failed)
        {
            ownsGame = handoff.BlocksAutomation;
            return $"AutoRetainer handoff {handoff.HandoffId} state={handoff.State} yielded={handoff.BlocksAutomation} ({handoff.Status})";
        }
        if (retainer.Withdrawal.Owner is { } owner)
            return $"Vulcan retainer cleanup owner={owner} ({retainer.Withdrawal.Status}); AR handoff {handoff.HandoffId} state={handoff.State}";
        return null;
    }

    /// <summary>First failing <see cref="CanStartCraftingQueue"/> check, for logs only.</summary>
    private static string DescribeCraftingStartBlocker()
    {
        var retainer = GatherBuddy.AutoRetainerIntegration;
        return TrackedCancellationPending ? "tracked cancellation pending"
            : HasPendingCraftingStart ? "pending crafting start"
            : _queueProcessor != null ? "queue processor still present"
            : _activeExecutionPlan != null ? "execution plan still present"
            : _waitingForGatherComplete ? "waiting for gather complete"
            : _recipeIdToCraft != 0 ? $"single recipe pending ({_recipeIdToCraft})"
            : CraftingGameInterop.HasPendingHomeTravel ? "pending home travel"
            : retainer?.CanStartAutomation(false) == false
                ? $"AutoRetainer.CanStartAutomation (handoff {retainer.Coordinator.HandoffId} state={retainer.Coordinator.State}: {retainer.Coordinator.Status}; completion={retainer.Completion.State}; withdrawal={retainer.Withdrawal.Owner?.ToString() ?? "none"})"
            : GatherBuddy.MarketboardTravel?.Coordinator.BlocksAutomation == true ? "Market Board travel"
            : RetainerBellNavigator.HasOutstanding ? "retainer bell navigation outstanding"
            : retainer?.Withdrawal.Owner.HasValue == true ? "retainer withdrawal owner"
            : IsGatherOnlySessionActive ? "gather-only session"
            : GatherBuddy.VendorPurchaseManager.AutomationLease.Owner.HasValue ? "vendor automation lease"
            : GatherBuddy.VendorPurchaseManager.IsRunning ? "vendor purchase running"
            : GatherBuddy.VendorBuyListManager.IsBusy ? "vendor buy list busy"
            : GatherBuddy.VendorNavigator.IsActive ? "vendor navigation"
            : GatherBuddy.AutoGather.Enabled ? "auto-gather enabled"
            : GatherBuddy.CollectableManager.IsRunning ? "collectable turn-in running"
            : "unknown";
    }

    /// <summary>True when an AR blocker set the run's wait or exhaustion state; false when the AR retry doesn't apply.</summary>
    private static bool ScheduleAutoRetainerStartRetry(SequentialRun run)
    {
        if (run.Index == 0 || AutoRetainerStartBlocker(out var ownsGame) is not { } blocker) return false;
        var now = Environment.TickCount64;
        var gate = run.StartRetry;
        var decision = gate.Blocked(now, ownsGame, out var logDeferral);
        switch (decision)
        {
            case FolderStartRetryDecision.NotDue:
                break;
            case FolderStartRetryDecision.Deferred:
                if (logDeferral)
                    GatherBuddy.Log.Information($"[Vulcan {run.Kind}] Start of {run.Name} {run.Position} deferred: AutoRetainer still owns the game; "
                        + $"attempt {gate.Attempts}/{FolderStartRetryGate.MaxAttempts} not consumed. Blocker: {blocker}");
                break;
            case FolderStartRetryDecision.Scheduled:
                GatherBuddy.Log.Information($"[Vulcan {run.Kind}] Start of {run.Name} {run.Position} blocked (attempt {gate.Attempts}/{FolderStartRetryGate.MaxAttempts}); "
                    + $"retrying in {(gate.NextAttemptAt!.Value - now) / 1000}s. Blocker: {blocker}");
                break;
            case FolderStartRetryDecision.Exhausted:
                run.WaitingForAutoRetainer = false;
                run.RetryAt = null;
                run.BlockedReason = $"AutoRetainer did not settle after {FolderStartRetryGate.MaxAttempts} attempts. "
                    + $"{GatherBuddy.AutoRetainerIntegration?.Coordinator.Status}. Resume when ready.";
                GatherBuddy.Log.Warning($"[Vulcan {run.Kind}] Start of {run.Name} {run.Position} retries exhausted "
                    + $"({gate.Attempts}/{FolderStartRetryGate.MaxAttempts}). Blocker: {blocker}. Waiting for manual Resume.");
                return true;
        }
        run.WaitingForAutoRetainer = true;
        run.RetryAt = gate.NextAttemptAt;
        run.BlockedReason = FolderStartRetryGate.WaitingStatus(gate.NextAttemptAt!.Value - now, gate.Deferring);
        return true;
    }

    private static bool TryStartFolderList()
    {
        if (_folderRun is not { } run) return false;
        run.RetryAt = null;
        if (run.Index > 0 && GatherBuddy.AutoGather.TaskManager.IsBusy)
        {
            run.BlockedReason = "Waiting for the previous run's game interactions to settle.";
            run.WaitingForInventory = false;
            run.WaitingForAutoRetainer = false;
            run.RetryAt = Environment.TickCount64 + QueuedCraftInventoryPoll.IntervalMs;
            return false;
        }
        run.WaitingForAutoRetainer = false;
        if (!CheckFolderHandoff(run)) return false;
        if (!CanStartCraftingQueue(reportError: false))
        {
            if (ScheduleAutoRetainerStartRetry(run)) return false;
            run.BlockedReason = "Waiting for crafting, travel or other automation to settle. Resume when ready.";
            GatherBuddy.Log.Information($"[Vulcan {run.Kind}] Start of {run.Name} {run.Position} blocked without automatic retry: "
                + DescribeCraftingStartBlocker());
            return false;
        }
        try
        {
            var list = run.CurrentList;
            var plan = CraftingExecutionPlan.CreateForFolder(list, run.Inventory, run.CapturedGlobalMarketboard, run.CapturedGlobalMobHunting);
            var ephemeralListId = run.RepeatsList && list.Ephemeral && run.Index + 1 == run.Count
                ? (int?)list.ID : null;
            if (!StartQueueCraftAndGather(plan, list.Consumables, ephemeralListId))
            {
                run.BlockedReason = "Waiting for crafting, travel or other automation to settle. Resume when ready.";
                return false;
            }
            run.BlockedReason = null;
            if (run.StartRetry.Attempts > 0)
                GatherBuddy.Log.Information($"[Vulcan {run.Kind}] Started {run.Name} {run.Position} after "
                    + $"{run.StartRetry.Attempts} AutoRetainer-blocked attempt(s)");
            run.StartRetry.Reset();
            GatherBuddy.Log.Information($"[Vulcan {(run.RepeatsList ? "Repeat" : "Folder")}] {FolderHeader}");
            return true;
        }
        catch (Exception ex)
        {
            run.BlockedReason = $"Could not start {run.CurrentList.Name}: {ex.Message}";
            GatherBuddy.Log.Warning($"[Vulcan] {run.BlockedReason}");
            return false;
        }
    }
}
