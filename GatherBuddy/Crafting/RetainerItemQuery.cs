using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Plugin;
using System;
using System.Linq;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

internal static class RetainerItemQuery
{
    // Vulcan's own retainer scans (the passive scanner). Null only while the scanner is not running.
    internal static IRetainerStockSource? ResolveSource()
    {
        RetainerInventoryService.EnsureStarted();
        return RetainerInventoryService.NativeSource;
    }

    // Changes when the native cache changes; view caches compare it to know when to rebuild.
    public static int StockVersion
        => RetainerInventoryService.Revision;

    public static bool IsReady
        => ResolveSource() is { IsReady: true };

    public static int GetTotalCount(uint itemId)
    {
        var source = ResolveSource();
        if (source is not { IsReady: true })
        {
            return 0;
        }

        try
        {
            return source.GetTotal(itemId);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Debug($"[RetainerItemQuery] Failed to query retainer total for item {itemId}: {ex.Message}");
            return 0;
        }
    }

    public static RetainerItemSnapshot CreateSnapshot(IEnumerable<uint> itemIds)
        => new(itemIds);
}

internal sealed class RetainerItemSnapshot
{
    public static RetainerItemSnapshot Empty { get; } = new([]);

    private readonly Dictionary<uint, (int NQ, int HQ)> _counts = [];
    public bool IsComplete { get; }

    public RetainerItemSnapshot(IEnumerable<uint> itemIds)
    {
        var source = RetainerItemQuery.ResolveSource();
        if (source is not { IsReady: true })
        {
            IsComplete = false;
            return;
        }

        var isComplete = true;
        var seenItemIds = new HashSet<uint>();
        foreach (var itemId in itemIds)
        {
            if (itemId == 0 || !seenItemIds.Add(itemId))
            {
                continue;
            }

            var (counts, itemComplete) = QuerySplitCounts(source, itemId);
            _counts[itemId] = counts;
            isComplete &= itemComplete;
        }

        IsComplete = isComplete;
    }

    private RetainerItemSnapshot(Dictionary<uint, (int NQ, int HQ)> counts, bool isComplete)
    {
        _counts = counts;
        IsComplete = isComplete;
    }

    public RetainerItemSnapshot RefreshItems(IEnumerable<uint> itemIds)
    {
        var counts = new Dictionary<uint, (int NQ, int HQ)>(_counts);
        var source = RetainerItemQuery.ResolveSource();
        if (source is not { IsReady: true })
        {
            return new RetainerItemSnapshot(counts, false);
        }

        var isComplete = IsComplete;
        foreach (var itemId in itemIds.Where(id => id > 0).Distinct())
        {
            var (itemCounts, itemComplete) = QuerySplitCounts(source, itemId);
            counts[itemId] = itemCounts;
            isComplete &= itemComplete;
        }

        return new RetainerItemSnapshot(counts, isComplete);
    }

    public int GetCountNQ(uint itemId)
        => _counts.GetValueOrDefault(itemId).NQ;

    public int GetCountHQ(uint itemId)
        => _counts.GetValueOrDefault(itemId).HQ;

    public int GetTotalCount(uint itemId)
    {
        var counts = _counts.GetValueOrDefault(itemId);
        return counts.NQ + counts.HQ;
    }

    private static ((int NQ, int HQ) Counts, bool IsComplete) QuerySplitCounts(IRetainerStockSource source, uint itemId)
    {
        try
        {
            var (nq, hq, isComplete) = RetainerStockSnapshots.Resolve(source, itemId);
            if (!isComplete)
            {
                GatherBuddy.Log.Debug($"[RetainerItemQuery] Split retainer counts incomplete for item {itemId} ({source.GetType().Name})");
            }

            return ((nq, hq), isComplete);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Debug($"[RetainerItemQuery] Failed to query retainer split counts for item {itemId}: {ex.Message}");
            return ((0, 0), false);
        }
    }
}
