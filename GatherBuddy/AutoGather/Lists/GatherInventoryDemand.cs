using System;

namespace GatherBuddy.AutoGather.Lists;

/// <summary>
/// Combined inventory target for one item across every enabled list entry (normal and fallback lists are tracked
/// separately). Each entry's quantity counts once: entries that ignore retainers need their sum in the player's bags
/// (<see cref="PlayerOnlyTarget"/>), and all entries together need their sum across bags and retainers
/// (<see cref="CombinedTarget"/>). Stock in the bags may satisfy both, but never covers more than its own count.
/// </summary>
internal sealed class GatherInventoryDemand
{
    public long PlayerOnlyTarget { get; private set; }
    public long RetainerAwareTarget { get; private set; }

    /// <summary>Every entry's quantity: the stock needed across bags and retainers once all entries are met.</summary>
    public long CombinedTarget
        => AddSaturated(PlayerOnlyTarget, RetainerAwareTarget);

    public void Add(uint quantity, bool useRetainerInventory)
    {
        if (useRetainerInventory)
            RetainerAwareTarget = AddSaturated(RetainerAwareTarget, quantity);
        else
            PlayerOnlyTarget = AddSaturated(PlayerOnlyTarget, quantity);
    }

    private static long AddSaturated(long current, long quantity)
        => current > long.MaxValue - quantity ? long.MaxValue : current + quantity;

    public int GetRemaining(int playerInventory, int totalInventory)
        => GetRemaining(playerInventory, totalInventory, retainerInventoryAvailable: true);

    /// <summary>
    /// Items still to gather. Gathered items go to the bags, so this is the larger of the bag shortfall for the player-only
    /// entries and the combined shortfall for all entries; without readable retainers every entry needs the bags.
    /// </summary>
    public int GetRemaining(int playerInventory, int totalInventory, bool retainerInventoryAvailable)
    {
        if (!retainerInventoryAvailable)
            return (int)Math.Min(int.MaxValue, Math.Max(0, CombinedTarget - playerInventory));

        var playerOnlyRemaining = Math.Max(0, PlayerOnlyTarget - playerInventory);
        var combinedRemaining   = Math.Max(0, CombinedTarget - totalInventory);
        return (int)Math.Min(int.MaxValue, Math.Max(playerOnlyRemaining, combinedRemaining));
    }

    public GatherInventoryDemandProgress GetProgress(int playerInventory, int retainerInventory, bool retainerInventoryAvailable)
    {
        var playerOnlyTarget    = retainerInventoryAvailable ? PlayerOnlyTarget : CombinedTarget;
        var retainerAwareTarget = retainerInventoryAvailable ? RetainerAwareTarget : 0;
        var combinedTarget      = retainerInventoryAvailable ? CombinedTarget : 0;
        var totalInventory      = (int)Math.Min(int.MaxValue, (long)playerInventory + retainerInventory);
        var remaining           = GetRemaining(playerInventory, totalInventory, retainerInventoryAvailable);
        return new(playerOnlyTarget, retainerAwareTarget, playerInventory, totalInventory, remaining, combinedTarget);
    }
}

/// <param name="CombinedTarget">Bags plus retainers needed for all entries; 0 when no entry may count retainers.</param>
internal readonly record struct GatherInventoryDemandProgress(
    long PlayerOnlyTarget,
    long RetainerAwareTarget,
    int PlayerInventory,
    int TotalInventory,
    int Remaining,
    long CombinedTarget = 0)
{
    public bool HasPlayerOnlyTarget => PlayerOnlyTarget > 0;
    public bool HasRetainerAwareTarget => RetainerAwareTarget > 0;
    public bool NeedsPlayerOnlyInventory => HasPlayerOnlyTarget && PlayerInventory < PlayerOnlyTarget;
    public bool NeedsRetainerInventory => HasRetainerAwareTarget && TotalInventory < CombinedTarget;
    public bool IsSatisfied => Remaining == 0;
}
