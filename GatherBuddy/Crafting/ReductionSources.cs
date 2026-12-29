using System.Collections.Concurrent;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

/// <summary>
/// Collectable mining and botany items that reduce into a material, from <see cref="AetherialReductionTable"/>.
/// Fish are excluded: Vulcan's Reduce acquisition gathers only with Miner and Botanist.
/// </summary>
public static class ReductionSources
{
    private static readonly ConcurrentDictionary<uint, uint[]> Cache = new();

    public static IReadOnlyList<uint> For(uint resultItemId)
        => Cache.GetOrAdd(resultItemId, id => AetherialReduction.SourcesFor(id, AetherialReductionTable.SourcesByResult, IsUsableSource));

    public static bool HasSources(uint resultItemId)
        => For(resultItemId).Count > 0;

    /// <summary>The quest that unlocks aetherial reduction.</summary>
    public const uint UnlockQuest = 67633;

    /// <summary>Aetherial reduction is unlocked on this character. Game state: call on the framework thread.</summary>
    public static bool Unlocked
        => FFXIVClientStructs.FFXIV.Client.Game.QuestManager.IsQuestComplete(UnlockQuest);

    private static bool IsUsableSource(uint itemId)
        => GatherBuddy.GameData.Gatherables.TryGetValue(itemId, out var gatherable)
            && gatherable.ItemData.AetherialReduce > 0
            && gatherable.ItemData.IsCollectable;
}
