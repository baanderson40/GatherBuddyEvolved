using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

// One retainer's counts for one item. Freshness NeverScanned means the count is unknown, not zero.
internal readonly record struct RetainerStockCounts(ulong RetainerId, int NQ, int HQ, RetainerFreshness Freshness)
{
    public int Total => NQ + HQ;
    public bool IsKnown => Freshness.Kind != RetainerFreshnessKind.NeverScanned;
}

// The single query surface for retainer stock (plan section 3). Consumers depend on this, never on Allagan IPC
// or the cache directly.
internal interface IRetainerStockSource
{
    bool IsReady { get; }

    // True only when every owned retainer has a known snapshot.
    bool IsComplete { get; }

    IReadOnlyCollection<ulong> GetOwnedRetainerIds();

    // One entry per owned retainer, in id order. Unknown retainers are reported as NeverScanned, not zero.
    IReadOnlyList<RetainerStockCounts> GetCounts(uint itemId);

    int GetTotal(uint itemId);
}

// Native source over the in-house cache.
internal sealed class NativeRetainerStockSource : IRetainerStockSource
{
    private readonly RetainerInventoryCache _cache;
    private readonly Func<ulong> _character;
    private readonly Func<IReadOnlyCollection<ulong>> _ownedRetainers;

    public NativeRetainerStockSource(
        RetainerInventoryCache cache,
        Func<ulong> character,
        Func<IReadOnlyCollection<ulong>> ownedRetainers)
    {
        _cache = cache;
        _character = character;
        _ownedRetainers = ownedRetainers;
    }

    // Ready once the character is known and at least one snapshot exists (so "Auto" can tell data from none).
    public bool IsReady => _character() != 0 && _cache.GetSnapshots(_character()).Count > 0;

    public bool HasData => IsReady;

    public bool IsComplete
    {
        get
        {
            var character = _character();
            var owned = GetOwnedRetainerIds();
            return character != 0
                && owned.Count > 0
                && owned.All(id => _cache.GetSnapshot(character, id) != null);
        }
    }

    // Roster from the game when readable; otherwise whatever the cache knows for this character.
    public IReadOnlyCollection<ulong> GetOwnedRetainerIds()
    {
        var owned = _ownedRetainers();
        if (owned.Count > 0)
            return owned;

        return _cache.GetSnapshots(_character()).Select(s => s.RetainerId).ToList();
    }

    public IReadOnlyList<RetainerStockCounts> GetCounts(uint itemId)
    {
        var character = _character();
        return GetOwnedRetainerIds()
            .OrderBy(id => id)
            .Select(id =>
            {
                var snapshot = _cache.GetSnapshot(character, id);
                var freshness = _cache.GetFreshness(character, id);
                var counts = snapshot?.GetCounts(itemId) ?? default;
                return new RetainerStockCounts(id, counts.NQ, counts.HQ, freshness);
            })
            .ToList();
    }

    public int GetTotal(uint itemId) => GetCounts(itemId).Sum(c => c.Total);
}

internal static class RetainerStockSnapshots
{
    // Per-item split used by RetainerItemSnapshot. Sums known snapshots; any unscanned owned retainer makes the result
    // incomplete, so callers treat the stock as unknown instead of silently planning with zero (plan test D3).
    public static (int NQ, int HQ, bool IsComplete) Resolve(IRetainerStockSource source, uint itemId)
    {
        var counts = source.GetCounts(itemId);
        var complete = source.IsComplete && counts.All(c => c.IsKnown);
        return (counts.Sum(c => c.NQ), counts.Sum(c => c.HQ), complete);
    }
}
