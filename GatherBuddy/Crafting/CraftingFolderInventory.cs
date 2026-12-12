using System;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

internal sealed class CraftingFolderInventory
{
    private readonly Dictionary<uint, AcquisitionInventory> _reserved = [];
    private readonly Dictionary<uint, int> _collectables = [];

    public IEnumerable<uint> ItemIds => _reserved.Keys;
    public IReadOnlyDictionary<uint, int> Collectables => _collectables;

    public AcquisitionInventory Reserved(uint itemId) => _reserved.GetValueOrDefault(itemId);

    internal FolderInventoryCheck CheckItem(uint itemId, AcquisitionInventory? owned, out AcquisitionInventory missing)
    {
        missing = default;
        if (owned is not { } observed) return FolderInventoryCheck.Unreadable;
        var reserved = Reserved(itemId);
        missing = new(Math.Max(0, reserved.NQ - observed.NQ), Math.Max(0, reserved.HQ - observed.HQ));
        return missing == default ? FolderInventoryCheck.Verified : FolderInventoryCheck.Missing;
    }

    internal FolderInventoryCheck CheckCollectables(uint itemId, int? owned, out int missing)
    {
        missing = 0;
        if (owned is not { } observed) return FolderInventoryCheck.Unreadable;
        missing = Math.Max(0, _collectables.GetValueOrDefault(itemId) - observed);
        return missing == 0 ? FolderInventoryCheck.Verified : FolderInventoryCheck.Missing;
    }

    public AcquisitionInventory Available(uint itemId, AcquisitionInventory owned)
    {
        var reserved = Reserved(itemId);
        return new(Math.Max(0, owned.NQ - reserved.NQ), Math.Max(0, owned.HQ - reserved.HQ));
    }

    public bool Protects(uint itemId) => _reserved.ContainsKey(itemId) || _collectables.ContainsKey(itemId);

    internal bool TryReserveExisting(IReadOnlyDictionary<uint, AcquisitionInventory> quantities,
        IReadOnlyDictionary<uint, AcquisitionInventory> owned)
    {
        var updated = new Dictionary<uint, AcquisitionInventory>(quantities.Count);
        foreach (var (itemId, quantity) in quantities)
        {
            if (quantity.NQ < 0 || quantity.HQ < 0 || quantity == default || !owned.TryGetValue(itemId, out var observed))
                return false;
            var reserved = Reserved(itemId);
            if ((long)reserved.NQ + quantity.NQ > observed.NQ || (long)reserved.HQ + quantity.HQ > observed.HQ)
                return false;
            updated.Add(itemId, new(reserved.NQ + quantity.NQ, reserved.HQ + quantity.HQ));
        }

        foreach (var (itemId, quantity) in updated)
            _reserved[itemId] = quantity;
        return true;
    }

    public bool TryReserve(uint itemId, int quantity, int confirmedOutput, AcquisitionInventory before, AcquisitionInventory after)
    {
        var added = new AcquisitionInventory(after.NQ - before.NQ, after.HQ - before.HQ);
        if (added.NQ < 0 || added.HQ < 0 || added.NQ + added.HQ != confirmedOutput || confirmedOutput < quantity)
            return false;

        var reserved = Reserved(itemId);
        var nq = Math.Min(added.NQ, quantity);
        _reserved[itemId] = new(checked(reserved.NQ + nq), checked(reserved.HQ + quantity - nq));
        return true;
    }

    public void ReserveCollectables(uint itemId, int quantity)
        => _collectables[itemId] = checked(_collectables.GetValueOrDefault(itemId) + quantity);

    // Native Quick Synth chooses its own quality mix. Bound what it could take
    // from either enabled quality, even if the other quality could cover the batch.
    public int LimitQuickSynth(uint itemId, AcquisitionInventory owned, int neededPerCraft, int batch, bool allowHQ)
    {
        if (neededPerCraft <= 0) return batch;
        var available = Available(itemId, owned);
        if (available.NQ < owned.NQ) batch = Math.Min(batch, available.NQ / neededPerCraft);
        if (allowHQ && available.HQ < owned.HQ) batch = Math.Min(batch, available.HQ / neededPerCraft);
        return batch;
    }
}
