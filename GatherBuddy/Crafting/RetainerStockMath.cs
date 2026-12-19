using System.Collections.Generic;

namespace GatherBuddy.Crafting;

internal readonly record struct RetainerStockEntry(ulong RetainerId, int NQ, int HQ);

internal readonly record struct RetainerTake(ulong RetainerId, int HQ, int NQ);

internal readonly record struct RetainerAllocation(
    IReadOnlyList<RetainerTake> Takes,
    IngredientQualityDemand Remaining,
    int CountAcrossVisitedRetainers,
    bool Inconsistent);

// Pure retainer stock rules, kept free of game and IPC types so they can be unit tested.
internal static class RetainerStockMath
{
    // Split counts that sum to less than the pooled total are topped up as NQ and flagged incomplete.
    // Characterization of existing behavior: the unknown remainder has no verified quality.
    public static (int NQ, int HQ, bool IsComplete) ResolvePooledGap(int splitNQ, int splitHQ, int pooledTotal)
    {
        var isComplete = true;
        var splitTotal = splitNQ + splitHQ;
        if (splitTotal < pooledTotal)
        {
            splitNQ += pooledTotal - splitTotal;
            isComplete = false;
        }

        return (System.Math.Max(0, splitNQ), System.Math.Max(0, splitHQ), isComplete);
    }

    // Walks retainers in order, taking from each until the demand is met. Mirrors the executor's
    // per-item loop. When failOnNegative is set, a negative split stops the walk and flags it.
    public static RetainerAllocation Allocate(
        IngredientQualityDemand demand,
        IEnumerable<RetainerStockEntry> retainers,
        bool failOnNegative)
    {
        var takes = new List<RetainerTake>();
        var remaining = demand;
        var counted = 0;
        foreach (var entry in retainers)
        {
            if (failOnNegative && (entry.NQ < 0 || entry.HQ < 0))
                return new RetainerAllocation(takes, remaining, counted, true);

            counted += entry.NQ + entry.HQ;
            var updated = remaining.ConsumeSplit(entry.NQ, entry.HQ, out var takeNQ, out var takeHQ);
            if (takeHQ <= 0 && takeNQ <= 0)
                continue;

            takes.Add(new RetainerTake(entry.RetainerId, takeHQ, takeNQ));
            remaining = updated;
            if (remaining.Total <= 0)
                break;
        }

        return new RetainerAllocation(takes, remaining, counted, false);
    }
}
