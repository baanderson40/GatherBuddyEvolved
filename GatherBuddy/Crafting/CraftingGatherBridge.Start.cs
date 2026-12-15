using System;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

public static partial class CraftingGatherBridge
{
    private sealed record PendingCraftingStart(CraftingListDefinition List, bool InventoryOnly, int? EphemeralListId,
        QueuedCraftInventoryPoll InventoryPoll, Action? OnCompleted)
    {
        public string Message { get; set; } = "Waiting for player inventory.";
    }

    private static PendingCraftingStart? _pendingCraftingStart;
    internal static bool HasPendingCraftingStart => _pendingCraftingStart != null;
    internal static string? PendingCraftingStartMessage => _pendingCraftingStart is { } pending
        ? $"{pending.List.Name}: {pending.Message}" : null;

    internal static bool QueueCraftingList(CraftingListDefinition list, bool inventoryOnly = false, int? ephemeralListId = null,
        Action? onCompleted = null)
    {
        var characterId = Dalamud.PlayerState.ContentId;
        if (characterId == 0 || HasFolderRun || !CanStartCraftingQueue())
        {
            Communicator.PrintError("[Vulcan] Gather + Craft could not start; another automation may be active or the player is unavailable.");
            return false;
        }

        if (CraftingQueueProcessor.IsCraftPlanningInventoryReady())
            return StartReadyCraftingList(list, inventoryOnly, ephemeralListId, onCompleted);

        _pendingCraftingStart = new(list.CreateRetainerPlanningSnapshot(), inventoryOnly, ephemeralListId,
            new QueuedCraftInventoryPoll(characterId), onCompleted);
        GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
        return true;
    }

    private static bool StartReadyCraftingList(CraftingListDefinition list, bool inventoryOnly, int? ephemeralListId, Action? onCompleted)
    {
        if (!StartQueueCraftAndGather(CraftingExecutionPlan.Create(list, inventoryOnly), list.Consumables, ephemeralListId))
            return false;

        _queueProcessor!.AfterCleanup = onCompleted;
        return true;
    }

    private static void UpdatePendingCraftingStart()
    {
        if (_pendingCraftingStart is not { } pending) return;
        var characterId = Dalamud.PlayerState.ContentId;
        if (!pending.InventoryPoll.IsOwner(characterId))
        {
            pending.Message = "Waiting for the character that queued this list.";
            return;
        }

        if (!pending.InventoryPoll.TryClaim(Environment.TickCount64, characterId, TrackedCancellationPending, ReadyToStart))
            return;

        // Consume the request before planning. No later update can submit it again.
        _pendingCraftingStart = null;
        try
        {
            if (StartReadyCraftingList(pending.List, pending.InventoryOnly, pending.EphemeralListId, pending.OnCompleted)) return;
            if (TrackedCancellationPending) return;
            FailPendingCraftingStart("Gather + Craft could not start after inventory became ready.");
        }
        catch (Exception ex)
        {
            FailPendingCraftingStart($"Could not start {pending.List.Name}: {ex.GetBaseException().Message}");
        }

        bool ReadyToStart()
        {
            if (!CraftingQueueProcessor.IsCraftPlanningInventoryReady())
            {
                pending.Message = "Waiting for player inventory.";
                return false;
            }
            if (!CanStartCraftingQueue(ignorePendingStart: true, reportError: false))
            {
                pending.Message = "Waiting for other game interactions to settle.";
                return false;
            }
            return true;
        }
    }

    private static void FailPendingCraftingStart(string message)
    {
        FinishTrackedCraftingRun("Rejected", message);
        GatherBuddy.CraftingStatusWindow?.SetQueueProcessor(null);
        Communicator.PrintError($"[Vulcan] {message}");
    }
}
