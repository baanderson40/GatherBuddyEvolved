using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class AetherialReductionTests
{
    // 46248 is Calamus Root (confirmed in game: gathered at its node, then reduced); 46247 is Levin Quartz.
    private const uint Levinchrome = 46246, LevinQuartz = 46247, CalamusRoot = 46248, PurplePalate = 46249;

    [Fact]
    public void TableMapsLevinchromeAethersandToItsSources()
        => Assert.Equal([LevinQuartz, CalamusRoot, PurplePalate], AetherialReductionTable.SourcesByResult[Levinchrome].Order());

    [Fact]
    public void TableHasNoCrystalResultsOrSelfReferences()
    {
        Assert.DoesNotContain(AetherialReductionTable.SourcesByResult.Keys, result => result <= 19);
        Assert.All(AetherialReductionTable.SourcesByResult, pair =>
        {
            Assert.NotEmpty(pair.Value);
            Assert.DoesNotContain(pair.Key, pair.Value);
            Assert.DoesNotContain(pair.Value, source => source <= 19);
        });
    }

    [Fact]
    public void SourcesAreFilteredToUsableGatherables()
    {
        // Runtime filter: collectable mining/botany only, so the fish (Purple Palate) is dropped.
        var sources = AetherialReduction.SourcesFor(Levinchrome, AetherialReductionTable.SourcesByResult, id => id != PurplePalate);
        Assert.Equal([LevinQuartz, CalamusRoot], sources.Order());
        Assert.Empty(AetherialReduction.SourcesFor(5, AetherialReductionTable.SourcesByResult, _ => true));
    }

    [Theory]
    [InlineData(3u, 0, 3)]
    [InlineData(3u, 2, 1)]
    [InlineData(3u, 5, 0)]
    [InlineData(3u, -1, 3)]
    public void MissingAssumesOneResultPerItem(uint target, int have, int expected)
        => Assert.Equal(expected, AetherialReduction.Missing(target, have));

    [Theory]
    [InlineData(3, 3, 40, false, true)]   // enough sources for the shortfall
    [InlineData(2, 3, 40, false, false)]  // keep gathering in the open window
    [InlineData(1, 3, 10, false, true)]   // bags nearly full
    [InlineData(1, 3, 40, true, true)]    // nothing to gather now: reduce before waiting
    [InlineData(0, 3, 0, true, false)]    // nothing held
    [InlineData(5, 0, 40, true, false)]   // target met: extras stay in the bags
    public void ReduceTriggers(int held, int missing, int freeSlots, bool nothingToGather, bool expected)
        => Assert.Equal(expected, AetherialReduction.ShouldReduce(held, missing, freeSlots, nothingToGather));

    [Fact]
    public void CandidatesAreOnlyCollectableMainBagCopiesOfListedSources()
    {
        ReductionBagSlot[] slots =
        [
            new(1, 4, LevinQuartz, Collectable: true),
            new(0, 9, CalamusRoot, Collectable: false),   // ordinary copy: can't be reduced, never selected
            new(0, 2, PurplePalate, Collectable: true),   // reducible, but not a listed source
            new(2, 0, 12345, Collectable: true),          // another reducible collectable
            new(3500, 0, CalamusRoot, Collectable: true), // not a main bag (armory/saddlebag)
            new(0, 1, CalamusRoot, Collectable: true),
        ];
        var picks = AetherialReduction.SelectCandidates(slots, [CalamusRoot, LevinQuartz], max: 5);
        Assert.Equal([(0, 1, CalamusRoot), (1, 4, LevinQuartz)], picks.Select(slot => (slot.Container, slot.Slot, slot.ItemId)));
    }

    [Fact]
    public void TimedFallbackUsesTheEarliestSourceWindow()
    {
        Assert.Equal(30, AetherialReduction.EarliestSourceWindow<int>([90, 30, 60]));
        Assert.Equal(45, AetherialReduction.EarliestSourceWindow<int>([45]));
    }

    [Fact]
    public void TimedFallbackHasNoWindowWhenAnySourceIsUntimedOrThereAreNone()
    {
        // An untimed or unknown source could be gathered instead, so the Market Board fallback must not buy.
        Assert.Null(AetherialReduction.EarliestSourceWindow<int>([30, null]));
        Assert.Null(AetherialReduction.EarliestSourceWindow<int>([]));
    }

    [Theory]
    [InlineData(3, 0, 10, 10, 3)]  // nothing held yet
    [InlineData(3, 2, 10, 10, 1)]  // collectables of any source count toward the pool
    [InlineData(3, 1, 10, 12, 0)]  // the general reduction already turned sources into results
    [InlineData(3, 5, 10, 10, 0)]  // extras never go negative
    [InlineData(0, 0, 10, 10, 0)]
    public void GatherOnlyPoolSharesTheShortfallAcrossSources(int needed, int held, int atStart, int now, int expected)
        => Assert.Equal(expected, AetherialReduction.PoolRemaining(needed, held, atStart, now));

    [Fact]
    public void GatherListPicksTheSourceWhoseWindowOpensFirst()
    {
        Assert.Equal(1, AetherialReduction.EarliestIndex<int>([90, 30, 60]));
        Assert.Equal(0, AetherialReduction.EarliestIndex<int>([30, 30]));
        Assert.Equal(-1, AetherialReduction.EarliestIndex<int>([]));
    }

    [Fact]
    public void ResultNeedsAFreeSlotOrAStackWithRoom()
    {
        ReductionBagSlot[] full = [new(0, 0, Levinchrome, false, 999), new(0, 1, CalamusRoot, true)];
        ReductionBagSlot[] roomy = [new(0, 0, Levinchrome, false, 12), new(0, 1, CalamusRoot, true)];
        Assert.True(AetherialReduction.HasRoomForResult(1, full, Levinchrome, 999));   // a free slot
        Assert.True(AetherialReduction.HasRoomForResult(0, roomy, Levinchrome, 999));  // the stack has room
        Assert.False(AetherialReduction.HasRoomForResult(0, full, Levinchrome, 999));  // full stack, full bags
        Assert.False(AetherialReduction.HasRoomForResult(0, [new(0, 1, CalamusRoot, true)], Levinchrome, 999)); // no stack
        Assert.False(AetherialReduction.HasRoomForResult(0, roomy, Levinchrome, 1));   // unstackable result
    }

    [Fact]
    public void CandidatesAreCappedAtTheShortfall()
    {
        ReductionBagSlot[] slots = [new(0, 0, CalamusRoot, true), new(0, 1, CalamusRoot, true), new(0, 2, LevinQuartz, true)];
        Assert.Equal(2, AetherialReduction.SelectCandidates(slots, [CalamusRoot, LevinQuartz], max: 2).Count);
        Assert.Empty(AetherialReduction.SelectCandidates(slots, [CalamusRoot], max: 0));
    }
}
