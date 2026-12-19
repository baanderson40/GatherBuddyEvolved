using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

internal enum RetainerPageState
{
    NeverScanned,
    Empty,
    HasItems,
}

internal readonly record struct RetainerPageItem(uint ItemId, int NQ, int HQ)
{
    public int Total => NQ + HQ;
}

internal readonly record struct RetainerPageRow(
    ulong RetainerId,
    int Position,
    RetainerPageState State,
    DateTime? CapturedAtUtc,
    bool IsStale,
    IReadOnlyList<RetainerPageItem> Items)
{
    public int TotalItems => Items.Sum(i => i.Total);
}

// Pure row model for the Retainer Inventory page. No game reads; the host supplies the cache and roster.
internal static class RetainerInventoryRows
{
    public static IReadOnlyList<RetainerPageRow> Build(
        RetainerInventoryCache cache,
        ulong character,
        IReadOnlyList<ulong> ownedInOrder,
        DateTime nowUtc,
        TimeSpan staleAfter)
    {
        if (character == 0)
            return [];

        // Unreadable roster: fall back to whatever the cache knows, in id order.
        var order = ownedInOrder.Where(id => id != 0).Distinct().ToList();
        if (order.Count == 0)
            order = cache.GetSnapshots(character).Select(s => s.RetainerId).ToList();

        var rows = new List<RetainerPageRow>(order.Count);
        for (var i = 0; i < order.Count; i++)
        {
            var id = order[i];
            var snapshot = cache.GetSnapshot(character, id);
            if (snapshot == null)
            {
                rows.Add(new RetainerPageRow(id, i + 1, RetainerPageState.NeverScanned, null, false, []));
                continue;
            }

            var items = snapshot.Items
                .Select(kv => new RetainerPageItem(kv.Key, kv.Value.NQ, kv.Value.HQ))
                .Where(item => item.Total > 0)
                .OrderBy(item => item.ItemId)
                .ToList();
            var stale = staleAfter > TimeSpan.Zero && nowUtc - snapshot.CapturedAtUtc > staleAfter;
            rows.Add(new RetainerPageRow(id, i + 1, items.Count == 0 ? RetainerPageState.Empty : RetainerPageState.HasItems,
                snapshot.CapturedAtUtc, stale, items));
        }

        return rows;
    }
}
