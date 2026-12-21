using System.Collections.Generic;
using GatherBuddy.Automation;
using GatherBuddy.Crafting;

namespace GatherBuddy.Gui;

/// <summary>Managed-only status formatting. Never changes queue or handoff state.</summary>
internal static class CraftingStatusPresentation
{
    public static string GetHeader(CraftingQueueProcessor.QueueState state, bool paused,
        AutoRetainerHandoffState? handoff, string? recipeName, string? purchaseItemName = null, string? gatherItemName = null)
    {
        if (handoff != null)
            return GetHandoffHeader(handoff.Value);
        var vendor = state is CraftingQueueProcessor.QueueState.PurchasingMaterials or CraftingQueueProcessor.QueueState.WaitingForVendorCleanup;
        var marketboard = state is CraftingQueueProcessor.QueueState.AwaitingMarketboardApproval
            or CraftingQueueProcessor.QueueState.MarketboardTravel
            or CraftingQueueProcessor.QueueState.MarketboardPurchasing
            or CraftingQueueProcessor.QueueState.MarketboardCleanup;
        var planningMarketboard = state == CraftingQueueProcessor.QueueState.PlanningMarketboard && !string.IsNullOrWhiteSpace(purchaseItemName);
        marketboard |= planningMarketboard;
        var subject = vendor || marketboard ? purchaseItemName
            : state == CraftingQueueProcessor.QueueState.WaitingForGather ? gatherItemName
            : IsRecipePhase(state) && state != CraftingQueueProcessor.QueueState.WaitingForJobSwitch ? recipeName : null;
        var hasSubject = !string.IsNullOrWhiteSpace(subject);
        if (paused)
            return IsRecipePhase(state) && !string.IsNullOrWhiteSpace(recipeName) ? $"Paused · {recipeName}" : "Paused";

        // Short activity label; the specific step (travel, approval, cleanup...) is shown under Details.
        var phase = state switch
        {
            _ when vendor => hasSubject ? "Purchasing" : "Purchasing materials",
            _ when marketboard => "Market Board",
            CraftingQueueProcessor.QueueState.WaitingForGather => hasSubject ? "Gathering" : "Gathering materials",
            CraftingQueueProcessor.QueueState.WaitingForRaphaelSolution => "Solving",
            CraftingQueueProcessor.QueueState.WaitingForCraftResult => "Confirming output",
            CraftingQueueProcessor.QueueState.ReadyForCraft => "Preparing",
            CraftingQueueProcessor.QueueState.Crafting => "Crafting",
            _ => GetStateDisplayName(state),
        };
        return hasSubject ? $"{phase} · {subject}" : phase;
    }

    public static string GetHandoffHeader(AutoRetainerHandoffState handoff)
        => "AutoRetainer · " + handoff switch
        {
            AutoRetainerHandoffState.Yielding => "Yielding",
            AutoRetainerHandoffState.StartingPass => "Starting pass",
            AutoRetainerHandoffState.RunningPass => "Processing pass",
            AutoRetainerHandoffState.WaitingForIdle => "Cleaning up",
            AutoRetainerHandoffState.Returning => "Returning",
            AutoRetainerHandoffState.Settling => "Settling",
            AutoRetainerHandoffState.Cancelling => "Stopping",
            AutoRetainerHandoffState.Failed => "Recovery required",
            _ => "Waiting",
        };

    public static string? GetCompletionHeader(AutoRetainerCompletionState state)
        => state switch
        {
            AutoRetainerCompletionState.Waiting => "AutoRetainer · Waiting to start",
            AutoRetainerCompletionState.Submitted => "AutoRetainer · Starting multi-mode",
            AutoRetainerCompletionState.HandedOff => "AutoRetainer · Multi-mode enabled",
            AutoRetainerCompletionState.AlreadyEnabled => "AutoRetainer · Already enabled",
            AutoRetainerCompletionState.Cancelled => "AutoRetainer · Handoff cancelled",
            AutoRetainerCompletionState.Failed => "AutoRetainer · Handoff failed",
            _ => null,
        };

    public static string GetPendingStartHeader() => "Waiting to start";

    public static string GetFolderBlockedHeader(bool retryPending)
        => retryPending ? "Retrying list queue" : "List queue blocked";

    /// <summary>Hunt pill: short activity and item. Progress is shown under Details.</summary>
    public static string GetHuntHeader(string itemName) => string.IsNullOrWhiteSpace(itemName) ? "Hunt" : $"Hunt · {itemName}";

    public static bool IsRecipePhase(CraftingQueueProcessor.QueueState state)
        => state is CraftingQueueProcessor.QueueState.WaitingForJobSwitch
            or CraftingQueueProcessor.QueueState.WaitingForRaphaelSolution
            or CraftingQueueProcessor.QueueState.ReadyForCraft
            or CraftingQueueProcessor.QueueState.Crafting
            or CraftingQueueProcessor.QueueState.WaitingForCraftResult;

    private static string GetStateDisplayName(CraftingQueueProcessor.QueueState state)
        => state switch
        {
            CraftingQueueProcessor.QueueState.Idle => "Idle",
            CraftingQueueProcessor.QueueState.NavigatingToRetainerBell => "Retainer restock",
            CraftingQueueProcessor.QueueState.WithdrawingFromRetainer => "Withdrawing materials",
            CraftingQueueProcessor.QueueState.WaitingForGather => "Gathering",
            CraftingQueueProcessor.QueueState.PlanningAcquisition => "Planning materials",
            CraftingQueueProcessor.QueueState.WaitingForVendorData => "Waiting for vendor data",
            CraftingQueueProcessor.QueueState.PurchasingMaterials => "Purchasing",
            CraftingQueueProcessor.QueueState.WaitingForVendorCleanup => "Vendor cleanup",
            CraftingQueueProcessor.QueueState.HuntingMaterials => "Hunt",
            CraftingQueueProcessor.QueueState.PlanningMarketboard => "Checking Market Board",
            CraftingQueueProcessor.QueueState.AwaitingMarketboardApproval => "Market Board approval",
            CraftingQueueProcessor.QueueState.MarketboardTravel => "Market Board travel",
            CraftingQueueProcessor.QueueState.MarketboardPurchasing => "Market Board purchase",
            CraftingQueueProcessor.QueueState.MarketboardCleanup => "Market Board cleanup",
            CraftingQueueProcessor.QueueState.BlockedByMaterials => "Materials blocked",
            CraftingQueueProcessor.QueueState.AcquisitionFailed => "Acquisition failed",
            CraftingQueueProcessor.QueueState.Cancelled => "Cancelled",
            CraftingQueueProcessor.QueueState.WaitingForJobSwitch => "Switching job",
            CraftingQueueProcessor.QueueState.Repairing => "Repairing gear",
            CraftingQueueProcessor.QueueState.ExtractingMateria => "Extracting materia",
            CraftingQueueProcessor.QueueState.WaitingForRaphaelSolution => "Solving",
            CraftingQueueProcessor.QueueState.ReadyForCraft => "Preparing",
            CraftingQueueProcessor.QueueState.Crafting => "Crafting",
            CraftingQueueProcessor.QueueState.WaitingForCraftResult => "Confirming output",
            CraftingQueueProcessor.QueueState.WaitingForPlayerInventory => "Waiting for inventory",
            CraftingQueueProcessor.QueueState.WaitingForTravelCompletion => "Traveling",
            CraftingQueueProcessor.QueueState.WaitingForRetainerTravel => "Retainer restock",
            CraftingQueueProcessor.QueueState.Complete => "Complete",
            _ => "Unknown",
        };

    public static CraftingQueueProgress GetRecipeProgress(IReadOnlyList<CraftingListItem> queue, int currentIndex, uint recipeId)
    {
        var total = 0;
        var confirmed = 0;
        var skipped = 0;
        var remaining = 0;
        for (var i = 0; i < queue.Count; i++)
        {
            if (queue[i].RecipeId != recipeId) continue;
            total++;
            if (queue[i].Options.Skipping) skipped++;
            else if (i < currentIndex) confirmed++;
            else remaining++;
        }
        return new(total, confirmed, skipped, remaining);
    }
}
