using System;
using System.Collections.Generic;
using System.Linq;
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

    internal static string? FolderBlockedReason => _folderRun?.BlockedReason;
    internal static bool FolderRetryPending => _folderRun?.RetryAt.HasValue == true;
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
        if (_queueProcessor == null) TryStartFolderList();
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

    private static bool TryStartFolderList()
    {
        if (_folderRun is not { } run) return false;
        run.RetryAt = null;
        if (run.Index > 0 && GatherBuddy.AutoGather.TaskManager.IsBusy)
        {
            run.BlockedReason = "Waiting for the previous run's game interactions to settle.";
            run.WaitingForInventory = false;
            run.RetryAt = Environment.TickCount64 + QueuedCraftInventoryPoll.IntervalMs;
            return false;
        }
        if (!CheckFolderHandoff(run)) return false;
        if (!CanStartCraftingQueue(reportError: false))
        {
            run.BlockedReason = "Waiting for crafting, travel or other automation to settle. Resume when ready.";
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
