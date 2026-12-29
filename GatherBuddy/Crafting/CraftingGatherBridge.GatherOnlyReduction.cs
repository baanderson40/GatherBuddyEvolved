using System;
using System.Collections.Generic;
using System.Linq;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;

namespace GatherBuddy.Crafting;

// Reduce materials in gather-only lists (Start Gather, Gather list): gather collectable sources 1:1 with the missing
// results. No targeted reduction or retry; the general Aetherial reduction setting applies as usual.
public static partial class CraftingGatherBridge
{
    private static readonly List<SourcePool> _gatherOnlyPools = [];
    private static long _nextGatherOnlyPoolRefresh;

    /// <summary>
    /// Adds the sources of a Reduce material. With <paramref name="pools"/> (Start Gather) every source gets the shared
    /// amount and <see cref="RefreshGatherOnlyPools"/> keeps the rows in step; without it (saved Gather list) the source
    /// whose window opens first gets the whole amount. False when the item isn't a Reduce material with sources.
    /// </summary>
    private static bool TryAddGatherOnlyReduceSources(AutoGatherList list, uint itemId, int quantity,
        IReadOnlySet<uint>? reduceItems, List<SourcePool>? pools)
    {
        if (reduceItems == null || !reduceItems.Contains(itemId) || GatherBuddy.GameData.Gatherables.ContainsKey(itemId))
            return false;
        var sources = ReductionSources.For(itemId)
            .Select(id => GatherBuddy.GameData.Gatherables.GetValueOrDefault(id)).OfType<Gatherable>().ToList();
        if (sources.Count == 0) return false;

        var have = GetInventoryCount(itemId);
        var missing = AetherialReduction.Missing((uint)Math.Max(0, quantity), have);
        var held = sources.Sum(source => AutoGather.AutoGather.CountMainBagCollectables(source.ItemId));
        var remaining = AetherialReduction.PoolRemaining(missing, held, have, have);
        var ids = sources.Select(source => source.ItemId).ToArray();
        if (remaining <= 0)
        {
            GatherBuddy.Log.Information($"[CraftingGatherBridge] Gather-only: Reduce {itemId} needs no sources ({missing} missing, {held} collectable source(s) held).");
            return true;
        }

        if (pools != null)
        {
            foreach (var source in sources)
                AddOrRaise(list, source, PoolRowQuantity(list, source, remaining));
            pools.Add(new SourcePool(itemId, missing, have, ids));
            GatherBuddy.Log.Information($"[CraftingGatherBridge] Gather-only: Reduce {itemId} → {remaining} collectable(s) from any of {string.Join(", ", ids)}.");
            return true;
        }

        var starts = sources.Select(source => GatherBuddy.UptimeManager.BestLocation(source).Interval.Start).ToArray();
        var pick = sources[AetherialReduction.EarliestIndex(starts)];
        AddOrRaise(list, pick, PoolRowQuantity(list, pick, remaining));
        GatherBuddy.Log.Information($"[CraftingGatherBridge] Gather-only: Reduce {itemId} → {remaining} collectable(s) of {pick.ItemId} (next window first).");
        return true;
    }

    /// <summary>
    /// List quantities are totals counted the way AutoGather counts this list (retainer copies included when the list
    /// counts retainers), so the row asks for <paramref name="remaining"/> more copies either way.
    /// </summary>
    private static uint PoolRowQuantity(AutoGatherList list, Gatherable source, int remaining)
        => (uint)Math.Min(int.MaxValue, (long)source.GetTotalCount(list.UsesRetainerInventory && !list.IgnoreRetainerInventory) + remaining);

    private static void AddOrRaise(AutoGatherList list, Gatherable gatherable, uint quantity)
    {
        if (!list.Add(gatherable, quantity) && list.Quantities.TryGetValue(gatherable, out var existing) && existing < quantity)
            list.SetQuantity(gatherable, quantity);
    }

    /// <summary>
    /// Start Gather: keep the pooled source rows at the shared remainder and drop them all once it's covered, so the
    /// next open window of any source finishes the material.
    /// </summary>
    internal static void RefreshGatherOnlyPools()
    {
        if (_gatherOnlyList is not { } list || _plugin == null || _gatherOnlyPools.Count == 0) return;
        var now = Environment.TickCount64;
        if (now < _nextGatherOnlyPoolRefresh) return;
        _nextGatherOnlyPoolRefresh = now + 1000;

        var manager = _plugin.AutoGatherListsManager;
        foreach (var pool in _gatherOnlyPools.ToArray())
        {
            var held = pool.Sources.Sum(AutoGather.AutoGather.CountMainBagCollectables);
            var remaining = AetherialReduction.PoolRemaining(pool.Needed, held, pool.ResultAtStart, GetInventoryCount(pool.ResultItemId));
            foreach (var source in pool.Sources)
            {
                var index = list.Items.ToList().FindIndex(item => item.ItemId == source);
                if (index < 0) continue;
                var item = list.Items[index];
                if (remaining <= 0)
                    manager.RemoveItem(list, index);
                else if (item is Gatherable gatherable && list.Quantities.TryGetValue(item, out var current)
                         && current != PoolRowQuantity(list, gatherable, remaining))
                    manager.ChangeQuantity(list, item, PoolRowQuantity(list, gatherable, remaining));
            }

            if (remaining > 0) continue;
            _gatherOnlyPools.Remove(pool);
            GatherBuddy.Log.Information($"[CraftingGatherBridge] Gather-only: Reduce {pool.ResultItemId} sources covered; removed {string.Join(", ", pool.Sources)}.");
        }
    }
}
