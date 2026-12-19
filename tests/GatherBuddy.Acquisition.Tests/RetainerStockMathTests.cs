using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Characterization of the retainer stock rules as they behave today (plan M0).
// Cases marked QUIRK pin behavior that is known to be imperfect; they change deliberately in the withdrawal-fix track.
public class RetainerStockMathTests
{
    [Fact]
    public void PooledGap_NoGapIsComplete() =>
        Assert.Equal((3, 2, true), RetainerStockMath.ResolvePooledGap(3, 2, 5));

    [Fact]
    public void PooledGap_QUIRK_UnknownRemainderBecomesNQAndFlagsIncomplete() =>
        Assert.Equal((4, 2, false), RetainerStockMath.ResolvePooledGap(1, 2, 6));

    [Fact]
    public void PooledGap_SplitLargerThanPooledStaysComplete() =>
        Assert.Equal((3, 2, true), RetainerStockMath.ResolvePooledGap(3, 2, 4));

    [Fact]
    public void PooledGap_NegativeSplitIsClampedToZero() =>
        Assert.Equal((0, 3, true), RetainerStockMath.ResolvePooledGap(-2, 3, 1));

    [Fact]
    public void Allocate_PreferHQTakesHQFirstThenNQ()
    {
        var result = RetainerStockMath.Allocate(
            IngredientQualityDemand.FromPreferHQ(3), [new(1, 2, 1)], failOnNegative: false);

        Assert.Equal([new RetainerTake(1, 1, 2)], result.Takes);
        Assert.Equal(0, result.Remaining.Total);
    }

    [Fact]
    public void Allocate_SpansRetainersInOrder()
    {
        var result = RetainerStockMath.Allocate(
            IngredientQualityDemand.FromPreferNQ(3), [new(1, 1, 0), new(2, 5, 0)], failOnNegative: false);

        Assert.Equal([new RetainerTake(1, 0, 1), new RetainerTake(2, 0, 2)], result.Takes);
        Assert.Equal(0, result.Remaining.Total);
        Assert.Equal(6, result.CountAcrossVisitedRetainers);
    }

    [Fact]
    public void Allocate_StopsReadingOnceDemandIsMet()
    {
        var read = 0;
        System.Collections.Generic.IEnumerable<RetainerStockEntry> Source()
        {
            read++;
            yield return new(1, 5, 0);
            read++;
            yield return new(2, 5, 0);
        }

        var result = RetainerStockMath.Allocate(IngredientQualityDemand.FromPreferNQ(2), Source(), false);

        Assert.Equal([new RetainerTake(1, 0, 2)], result.Takes);
        Assert.Equal(1, read);
        Assert.Equal(5, result.CountAcrossVisitedRetainers);
    }

    [Fact]
    public void Allocate_SkipsRetainersWithNothingUsableButStillCountsThem()
    {
        var result = RetainerStockMath.Allocate(
            IngredientQualityDemand.FromRequiredHQ(1, 1), [new(1, 4, 0), new(2, 0, 1)], failOnNegative: false);

        Assert.Equal([new RetainerTake(2, 1, 0)], result.Takes);
        Assert.Equal(5, result.CountAcrossVisitedRetainers);
    }

    [Fact]
    public void Allocate_ReportsShortfallInRemaining()
    {
        var result = RetainerStockMath.Allocate(
            IngredientQualityDemand.FromPreferNQ(5), [new(1, 2, 0)], failOnNegative: false);

        Assert.Equal(3, result.Remaining.Total);
    }

    [Fact]
    public void Allocate_NegativeSplitFailsOnlyWhenRequested()
    {
        var strict = RetainerStockMath.Allocate(
            IngredientQualityDemand.FromPreferNQ(1), [new(1, -1, 0), new(2, 1, 0)], failOnNegative: true);
        var lenient = RetainerStockMath.Allocate(
            IngredientQualityDemand.FromPreferNQ(1), [new(1, -1, 0), new(2, 1, 0)], failOnNegative: false);

        Assert.True(strict.Inconsistent);
        Assert.Empty(strict.Takes);
        Assert.False(lenient.Inconsistent);
        Assert.Equal([new RetainerTake(2, 0, 1)], lenient.Takes);
    }
}
