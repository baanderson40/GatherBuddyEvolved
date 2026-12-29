using System;
using System.Collections.Generic;
using System.Linq;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;

namespace GatherBuddy.Crafting;

// Vulcan's Reduce acquisition: the gather list holds collectable reduction sources (one per missing result), while
// completion is measured on the result itself, like the Diadem approved/raw mapping.
public static partial class CraftingGatherBridge
{
    private static readonly List<ReductionTarget> _reductionTargets = [];
    private static HashSet<uint> _reduceItems = [];

    /// <summary>Reduction goals of the active crafting gather run, for AutoGather's targeted reduction.</summary>
    internal static IReadOnlyList<ReductionTarget> ActiveReductionTargets
        => _waitingForGatherComplete && _gatherList != null ? _reductionTargets : [];

    /// <summary>The current crafting gather run has Reduce targets (met or not), until the run is cleaned up.</summary>
    internal static bool HasReductionTargets
        => _reductionTargets.Count > 0;

    private static void ResetReductionTargets()
        => _reductionTargets.Clear();

    /// <summary>
    /// Adds the collectable sources of a Reduce material to the gather list. Returns false when the item isn't a
    /// Reduce material for this run, so the caller treats it as a normal gather target.
    /// </summary>
    private static bool TryAddReductionTarget(AutoGatherList list, uint itemId, int quantity, HashSet<uint> reductionSourceIds)
    {
        if (!_reduceItems.Contains(itemId) || GatherBuddy.GameData.Gatherables.ContainsKey(itemId))
            return false;
        var sources = ReductionSources.For(itemId);
        if (sources.Count == 0)
        {
            GatherBuddy.Log.Warning($"[CraftingGatherBridge] Item {itemId} is set to Reduce but has no collectable mining or botany source.");
            return false;
        }

        var target = (uint)Math.Max(0, quantity);
        _reductionTargets.Add(new ReductionTarget(itemId, target, sources));
        var missing = AetherialReduction.Missing(target, GetInventoryCount(itemId));
        GatherBuddy.Log.Information($"[CraftingGatherBridge] Reduce {itemId}: target {target}, missing {missing}; gathering collectable {string.Join(", ", sources)}.");
        if (missing <= 0) return true;
        foreach (var source in sources)
        {
            if (!GatherBuddy.GameData.Gatherables.TryGetValue(source, out var gatherable)) continue;
            reductionSourceIds.Add(source);
            var rowQuantity = SourceRowQuantity(gatherable, missing);
            if (!list.Add(gatherable, rowQuantity) && list.Quantities.TryGetValue(gatherable, out var existing) && existing < rowQuantity)
                list.SetQuantity(gatherable, rowQuantity);
        }
        return true;
    }

    /// <summary>
    /// After a reduction pass: set every source row to its shortfall (one result per item), or drop it once every
    /// result it feeds is held, so AutoGather keeps gathering in the open window only while results are missing.
    /// </summary>
    internal static void RefreshReductionTargets()
    {
        if (_gatherList == null || _plugin == null || _reductionTargets.Count == 0) return;
        var needed = new Dictionary<uint, int>();
        foreach (var target in _reductionTargets)
        {
            var missing = AetherialReduction.Missing(target.Target, GetInventoryCount(target.ResultItemId));
            foreach (var source in target.Sources)
                needed[source] = Math.Max(needed.GetValueOrDefault(source), missing);
        }

        var manager = _plugin.AutoGatherListsManager;
        foreach (var (source, missing) in needed)
        {
            var index = _gatherList.Items.ToList().FindIndex(item => item.ItemId == source);
            if (index < 0) continue;
            var item = _gatherList.Items[index];
            if (missing <= 0)
            {
                manager.RemoveItem(_gatherList, index);
                GatherBuddy.Log.Information($"[CraftingGatherBridge] Reduction target met; removed source {source} from the gather list.");
            }
            else if (item is Gatherable gatherable)
            {
                manager.ChangeQuantity(_gatherList, item, SourceRowQuantity(gatherable, missing));
            }
        }
    }

    /// <summary>
    /// Gather-list quantity that makes AutoGather hold <paramref name="missing"/> collectable copies. List counts
    /// include ordinary copies, which can't be reduced, so they're added on top instead of satisfying the row.
    /// </summary>
    private static uint SourceRowQuantity(Gatherable source, int missing)
    {
        var ordinary = Math.Max(0, source.GetInventoryCount() - AutoGather.AutoGather.CountMainBagCollectables(source.ItemId));
        return (uint)Math.Min(int.MaxValue, (long)missing + ordinary);
    }
}
