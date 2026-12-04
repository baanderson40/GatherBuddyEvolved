using System;
using System.Collections.Generic;
using System.Linq;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

public static partial class CraftingGatherBridge
{
    private sealed class FolderRun(string name, CraftingListDefinition[] lists, ulong characterId)
    {
        public string Name { get; } = name;
        public CraftingListDefinition[] Lists { get; } = lists;
        public ulong CharacterId { get; } = characterId;
        public CraftingFolderInventory Inventory { get; } = new();
        public int Index { get; set; }
        public string? BlockedReason { get; set; }
        public DateTime? RetryAt { get; set; }
    }

    private static FolderRun? _folderRun;
    internal static bool HasFolderRun => _folderRun != null;
    internal static CraftingFolderInventory? FolderInventory => _folderRun?.Inventory;
    internal static string? FolderHeader => _folderRun is { } run
        ? $"{run.Name} · List {run.Index + 1} of {run.Lists.Length} · {run.Lists[run.Index].Name}" : null;
    internal static string? FolderBlockedReason => _folderRun?.BlockedReason;
    internal static bool CaptureFolderSubmission(uint recipeId)
        => _folderRun is { } run && Dalamud.PlayerState.ContentId == run.CharacterId
            && _queueProcessor?.CaptureFolderSubmission(recipeId) == true;

    internal static IEnumerable<string> FolderListStatus()
    {
        if (_folderRun is not { } run) yield break;
        for (var i = 0; i < run.Lists.Length; i++)
        {
            var status = i < run.Index ? "Done" : i == run.Index ? "Current" : "Pending";
            yield return $"{i + 1}. {run.Lists[i].Name} — {status}";
        }
    }

    internal static bool HasFolderWork(CraftingListDefinition list)
        => list.Recipes.Any(recipe => recipe.Quantity > 0 && !recipe.Options.Skipping);

    internal static bool StartFolder(string name, IEnumerable<CraftingListDefinition> lists)
    {
        if (_folderRun != null || _queueProcessor != null || _waitingForGatherComplete || _recipeIdToCraft != 0)
        {
            Communicator.PrintError("[Vulcan] Stop the active crafting run before queueing a folder.");
            return false;
        }
        var snapshots = lists.Where(HasFolderWork).Select(list => list.CreateRetainerPlanningSnapshot()).ToArray();
        if (snapshots.Length == 0 || Dalamud.PlayerState.ContentId == 0) return false;

        _folderRun = new(name, snapshots, Dalamud.PlayerState.ContentId);
        if (TryStartFolderList()) return true;
        Communicator.PrintError($"[Vulcan] {_folderRun.BlockedReason}");
        _folderRun = null;
        GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
        return false;
    }

    internal static void ResumeFolder()
    {
        if (_folderRun is not { } run) return;
        if (_queueProcessor == null) TryStartFolderList();
        else if (_queueProcessor.CurrentState == CraftingQueueProcessor.QueueState.Complete)
            CheckFolderHandoff(run);
    }

    private static bool CheckFolderHandoff(FolderRun run)
    {
        if (Dalamud.PlayerState.ContentId != run.CharacterId)
        {
            run.BlockedReason = "Return to the character that started this folder.";
            return false;
        }
        var ready = CraftingQueueProcessor.ValidateFolderInventory(run.Inventory, out var reason);
        run.BlockedReason = ready ? null : reason;
        return ready;
    }

    private static bool TryStartFolderList()
    {
        if (_folderRun is not { } run) return false;
        run.RetryAt = null;
        if (run.Index > 0 && (GatherBuddy.AutoGather.TaskManager.IsBusy
                || CraftingQueueProcessor.GetPlayerInventoryAvailability() != PlayerInventoryAvailability.Ready))
        {
            run.BlockedReason = "Waiting for the previous list's game interactions to settle.";
            run.RetryAt = DateTime.UtcNow.AddSeconds(1);
            return false;
        }
        if (!CheckFolderHandoff(run)) return false;
        try
        {
            var list = run.Lists[run.Index];
            var plan = CraftingExecutionPlan.CreateForFolder(list, run.Inventory);
            if (!StartQueueCraftAndGather(plan, list.Consumables))
            {
                run.BlockedReason = "Waiting for crafting, travel or other automation to settle. Resume the folder when ready.";
                return false;
            }
            run.BlockedReason = null;
            GatherBuddy.Log.Information($"[Vulcan Folder] {FolderHeader}");
            return true;
        }
        catch (Exception ex)
        {
            run.BlockedReason = $"Could not start {run.Lists[run.Index].Name}: {ex.Message}";
            GatherBuddy.Log.Warning($"[Vulcan Folder] {run.BlockedReason}");
            return false;
        }
    }
}
