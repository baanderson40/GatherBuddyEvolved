using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

// Pure retainer inventory model: no game, Dalamud or file types, so the Acquisition suite can test it.
// Rules (plan section 3): unknown is not zero, an incomplete capture never overwrites good data,
// a complete capture replaces one retainer's snapshot wholesale, characters never share data.

internal readonly record struct RetainerItemCounts(int NQ, int HQ)
{
    public int Total => NQ + HQ;
}

// One slot read from a retainer container (pages 1-7 or crystals). Quantity <= 0 or ItemId 0 means empty.
internal readonly record struct RetainerSlot(uint ItemId, int Quantity, bool IsHq);

internal sealed record RetainerSnapshot(
    ulong RetainerId,
    DateTime CapturedAtUtc,
    IReadOnlyDictionary<uint, RetainerItemCounts> Items)
{
    // Sums every slot per item. NQ and HQ are tracked separately so HQ can never exceed the total.
    public static RetainerSnapshot FromSlots(ulong retainerId, DateTime capturedAtUtc, IEnumerable<RetainerSlot> slots)
    {
        var items = new Dictionary<uint, RetainerItemCounts>();
        foreach (var slot in slots)
        {
            if (slot.ItemId == 0 || slot.Quantity <= 0)
                continue;

            items.TryGetValue(slot.ItemId, out var current);
            items[slot.ItemId] = slot.IsHq
                ? current with { HQ = current.HQ + slot.Quantity }
                : current with { NQ = current.NQ + slot.Quantity };
        }

        return new RetainerSnapshot(retainerId, capturedAtUtc, items);
    }

    public RetainerItemCounts GetCounts(uint itemId)
        => Items.TryGetValue(itemId, out var counts) ? counts : default;
}

internal enum RetainerFreshnessKind
{
    NeverScanned,
    LastSeen,
    VerifiedThisSession,
}

internal readonly record struct RetainerFreshness(RetainerFreshnessKind Kind, DateTime? CapturedAtUtc)
{
    public static RetainerFreshness NeverScanned => new(RetainerFreshnessKind.NeverScanned, null);
}

internal enum RetainerCaptureOutcome
{
    Accepted,
    RejectedIncomplete,
    RejectedUnknownIdentity,
}

internal sealed class RetainerInventoryCache
{
    private sealed class Entry
    {
        public required RetainerSnapshot Snapshot { get; set; }
        public bool VerifiedThisSession { get; set; }
    }

    // owner content id -> retainer id -> entry
    private readonly Dictionary<ulong, Dictionary<ulong, Entry>> _owners = new();

    // Records one capture. Only a complete capture with a known character and retainer is stored; it replaces
    // that retainer's snapshot wholesale. Anything else leaves the existing data untouched (including the
    // zero-overwrite case: an unreadable page must not turn good stock into an empty snapshot).
    public RetainerCaptureOutcome RecordCapture(
        ulong ownerContentId,
        ulong retainerId,
        bool complete,
        IEnumerable<RetainerSlot> slots,
        DateTime capturedAtUtc)
    {
        if (ownerContentId == 0 || retainerId == 0)
            return RetainerCaptureOutcome.RejectedUnknownIdentity;

        if (!complete)
            return RetainerCaptureOutcome.RejectedIncomplete;

        var snapshot = RetainerSnapshot.FromSlots(retainerId, capturedAtUtc, slots);
        GetOrAddOwner(ownerContentId)[retainerId] = new Entry { Snapshot = snapshot, VerifiedThisSession = true };
        return RetainerCaptureOutcome.Accepted;
    }

    public RetainerSnapshot? GetSnapshot(ulong ownerContentId, ulong retainerId)
        => _owners.TryGetValue(ownerContentId, out var retainers) && retainers.TryGetValue(retainerId, out var entry)
            ? entry.Snapshot
            : null;

    public RetainerFreshness GetFreshness(ulong ownerContentId, ulong retainerId)
    {
        if (!_owners.TryGetValue(ownerContentId, out var retainers) || !retainers.TryGetValue(retainerId, out var entry))
            return RetainerFreshness.NeverScanned;

        return new RetainerFreshness(
            entry.VerifiedThisSession ? RetainerFreshnessKind.VerifiedThisSession : RetainerFreshnessKind.LastSeen,
            entry.Snapshot.CapturedAtUtc);
    }

    public IReadOnlyList<RetainerSnapshot> GetSnapshots(ulong ownerContentId)
        => _owners.TryGetValue(ownerContentId, out var retainers)
            ? retainers.Values.Select(e => e.Snapshot).OrderBy(s => s.RetainerId).ToList()
            : [];

    // Drops snapshots for retainers the character no longer owns. An empty owned list means "could not read the
    // roster", not "owns nothing", so it removes nothing. Returns the removed retainer ids.
    public IReadOnlyList<ulong> SyncOwnedRetainers(ulong ownerContentId, IReadOnlyCollection<ulong> ownedRetainerIds)
    {
        if (ownedRetainerIds.Count == 0 || !_owners.TryGetValue(ownerContentId, out var retainers))
            return [];

        var removed = retainers.Keys.Where(id => !ownedRetainerIds.Contains(id)).ToList();
        foreach (var id in removed)
            retainers.Remove(id);

        return removed;
    }

    // Replaces a character's data with snapshots loaded from disk. Loaded data is "last seen", never
    // "verified this session". Existing live captures for the same retainer win over loaded ones.
    public void LoadSnapshots(ulong ownerContentId, IEnumerable<RetainerSnapshot> snapshots)
    {
        if (ownerContentId == 0)
            return;

        var retainers = GetOrAddOwner(ownerContentId);
        foreach (var snapshot in snapshots)
        {
            if (snapshot.RetainerId == 0 || retainers.ContainsKey(snapshot.RetainerId))
                continue;

            retainers[snapshot.RetainerId] = new Entry { Snapshot = snapshot, VerifiedThisSession = false };
        }
    }

    // Live state only: forget which snapshots were verified (for example after logout). Data is kept.
    public void ResetSessionVerification()
    {
        foreach (var entry in _owners.Values.SelectMany(r => r.Values))
            entry.VerifiedThisSession = false;
    }

    private Dictionary<ulong, Entry> GetOrAddOwner(ulong ownerContentId)
    {
        if (!_owners.TryGetValue(ownerContentId, out var retainers))
            _owners[ownerContentId] = retainers = new Dictionary<ulong, Entry>();

        return retainers;
    }
}
