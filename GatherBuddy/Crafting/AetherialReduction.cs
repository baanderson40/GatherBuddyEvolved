using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

/// <summary>
/// One reduction goal of a Vulcan gather run: hold <paramref name="Target"/> of <paramref name="ResultItemId"/> by
/// gathering collectable <paramref name="Sources"/> and reducing only those.
/// </summary>
public sealed record ReductionTarget(uint ResultItemId, uint Target, IReadOnlyList<uint> Sources);

/// <summary>A main-bag slot as seen by targeted reduction.</summary>
public readonly record struct ReductionBagSlot(int Container, int Slot, uint ItemId, bool Collectable, int Quantity = 1);

/// <summary>
/// Gather-only Reduce material: <paramref name="Needed"/> collectable sources shared across <paramref name="Sources"/>
/// (one result per item). Results gained since <paramref name="ResultAtStart"/> count as sources already reduced.
/// </summary>
public sealed record SourcePool(uint ResultItemId, int Needed, int ResultAtStart, IReadOnlyList<uint> Sources);

public static class AetherialReduction
{
    /// <summary>Main bags (Inventory1-4); armory, saddlebags and retainers are never reduced.</summary>
    public static readonly int[] MainBagContainers = [0, 1, 2, 3];

    /// <summary>Gathering sources for a result: listed in the table and accepted by <paramref name="isUsableSource"/>.</summary>
    public static uint[] SourcesFor(uint resultItemId, IReadOnlyDictionary<uint, uint[]> table, Func<uint, bool> isUsableSource)
        => table.TryGetValue(resultItemId, out var sources)
            ? sources.Where(source => source != resultItemId && isUsableSource(source)).Distinct().ToArray()
            : [];

    /// <summary>Results still missing, assuming one result per reduced item.</summary>
    public static int Missing(uint target, int have)
        => Math.Max(0, (int)Math.Min(int.MaxValue, target) - Math.Max(0, have));

    /// <summary>
    /// Whether to run a targeted pass now: enough sources for the shortfall, bags nearly full, or no source can be
    /// gathered right now (<paramref name="nothingToGatherNow"/>) so reduce what's held before waiting.
    /// </summary>
    public static bool ShouldReduce(int heldSources, int missing, int freeSlots, bool nothingToGatherNow)
        => missing > 0 && heldSources > 0
            && (heldSources >= missing || freeSlots < 20 || nothingToGatherNow);

    /// <summary>
    /// Next window of a Reduce material for the timed-node Market Board fallback: the earliest start across its sources.
    /// Null when there are no sources or any source has no timed window (it can be gathered any time, or its schedule is
    /// unknown), so the fallback never buys what could be gathered instead.
    /// </summary>
    public static T? EarliestSourceWindow<T>(IEnumerable<T?> sourceWindowStarts) where T : struct, IComparable<T>
    {
        T? earliest = null;
        foreach (var start in sourceWindowStarts)
        {
            if (start is not { } value) return null;
            if (earliest is not { } current || value.CompareTo(current) < 0) earliest = value;
        }
        return earliest;
    }

    /// <summary>
    /// Collectable sources a gather-only pool still needs: held collectables of any source count, and so do results
    /// gained since the list was made (sources the general reduction setting already reduced).
    /// </summary>
    public static int PoolRemaining(int needed, int collectablesHeld, int resultAtStart, int resultNow)
        => Math.Max(0, needed - Math.Max(0, collectablesHeld) - Math.Max(0, resultNow - resultAtStart));

    /// <summary>
    /// The reduction result has somewhere to go: a free main-bag slot, or an ordinary stack of it with room. Conservative:
    /// the game may free the source's slot first, but full bags are refused rather than timing out.
    /// </summary>
    public static bool HasRoomForResult(int freeMainBagSlots, IEnumerable<ReductionBagSlot> slots, uint resultItemId, int stackSize)
        => freeMainBagSlots > 0
            || stackSize > 1 && slots.Any(slot => slot.ItemId == resultItemId && !slot.Collectable && slot.Quantity < stackSize);

    /// <summary>Index of the earliest window start (first on ties), or -1 when there are none.</summary>
    public static int EarliestIndex<T>(IReadOnlyList<T> windowStarts) where T : IComparable<T>
    {
        var best = -1;
        for (var i = 0; i < windowStarts.Count; i++)
            if (best < 0 || windowStarts[i].CompareTo(windowStarts[best]) < 0)
                best = i;
        return best;
    }

    /// <summary>
    /// Slots to reduce: main-bag collectable copies of the listed sources, in bag order, at most <paramref name="max"/>.
    /// Anything else (other reducible items, non-collectable copies, other containers) is never selected.
    /// </summary>
    public static IReadOnlyList<ReductionBagSlot> SelectCandidates(IEnumerable<ReductionBagSlot> slots,
        IReadOnlyCollection<uint> sources, int max)
    {
        if (max <= 0 || sources.Count == 0) return [];
        return slots.Where(slot => slot.Collectable && slot.ItemId != 0 && sources.Contains(slot.ItemId)
                && Array.IndexOf(MainBagContainers, slot.Container) >= 0)
            .OrderBy(slot => slot.Container).ThenBy(slot => slot.Slot)
            .Take(max)
            .ToArray();
    }
}
