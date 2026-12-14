using GatherBuddy.Classes;
using GatherBuddy.Interfaces;
using System;
using System.Collections.Generic;

namespace GatherBuddy.AutoGather.Lists;

/// <summary>Share list demand across source types while keeping the actual source on a gather target.</summary>
internal static class GatherableSources
{
    private const uint CompanionLocationFlag = 0x40000000u;
    private static readonly Dictionary<IGatherable, IReadOnlyList<ILocation>> CombinedLocations = new(ReferenceEqualityComparer.Instance);

    internal static IGatherable Canonical(IGatherable item)
        => item is Fish && GatherBuddy.GameData.Gatherables.TryGetValue(item.ItemId, out var gatherable) ? gatherable : item;

    internal static Fish? FishingAlternative(IGatherable item)
        => item is Gatherable && GatherBuddy.GameData.Fishes.TryGetValue(item.ItemId, out var fish) && fish.Locations.Count > 0 ? fish : null;

    internal static IGatherable Source(IGatherable item, ILocation? location)
        => location is FishingSpot ? FishingAlternative(item) ?? item : item;

    internal static IReadOnlyList<ILocation> Locations(IGatherable item)
    {
        item = Canonical(item);
        if (FishingAlternative(item) is not { } fish) return item.Locations;
        if (!CombinedLocations.TryGetValue(item, out var locations))
        {
            locations = [.. item.Locations, .. fish.Locations];
            CombinedLocations[item] = locations;
        }
        return locations;
    }

    internal static bool SameLocation(ILocation? left, ILocation? right)
        => left == right || left != null && right != null && left.Id == right.Id && left.GetType() == right.GetType();

    internal static uint ToLocationKey(IGatherable item, ILocation location)
        => item is Gatherable && location is FishingSpot ? location.Id | CompanionLocationFlag : location.Id;

    internal static ILocation? FromLocationKey(IGatherable item, uint key)
    {
        var fishingLocations = FishingAlternative(item)?.Locations;
        if ((key & CompanionLocationFlag) != 0)
            return Find(fishingLocations, key & ~CompanionLocationFlag);

        // An older list could save a raw fishing-spot ID before both sources shared one entry.
        return Find(item.Locations, key) ?? Find(fishingLocations, key);
    }

    private static ILocation? Find(IReadOnlyList<ILocation>? locations, uint id)
    {
        if (locations != null)
            foreach (var location in locations)
                if (location.Id == id) return location;
        return null;
    }
}
