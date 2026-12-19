using System.Linq;
using System;
using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Plan section 9 item 1: a withdrawal counts only once the bag count rose.
public class WithdrawalConfirmationTests
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(3);

    [Fact]
    public void ArrivedItemsConfirm()
        => Assert.Equal(WithdrawalConfirmation.Confirmed,
            WithdrawalConfirmationRule.Decide(5, 10, 15, TimeSpan.FromMilliseconds(100), Timeout, out var gained));

    [Fact]
    public void DelayedTransferWaitsInsteadOfFailing()
    {
        Assert.Equal(WithdrawalConfirmation.Waiting,
            WithdrawalConfirmationRule.Decide(5, 10, 10, TimeSpan.FromMilliseconds(500), Timeout, out var gained));
        Assert.Equal(0, gained);
    }

    [Fact]
    public void RejectedTransferIsShortAfterTimeoutAndReportsNothingGained()
    {
        Assert.Equal(WithdrawalConfirmation.Short,
            WithdrawalConfirmationRule.Decide(5, 10, 10, Timeout, Timeout, out var gained));
        Assert.Equal(0, gained);
    }

    [Fact]
    public void PartialArrivalIsShortWithGainedCount()
    {
        Assert.Equal(WithdrawalConfirmation.Short,
            WithdrawalConfirmationRule.Decide(5, 10, 12, TimeSpan.FromSeconds(5), Timeout, out var gained));
        Assert.Equal(2, gained);
    }

    [Fact]
    public void BagCountDroppingNeverCountsAsGain()
    {
        WithdrawalConfirmationRule.Decide(5, 10, 8, Timeout, Timeout, out var gained);
        Assert.Equal(0, gained);
    }

    [Fact]
    public void NothingExpectedIsAlwaysConfirmed()
        => Assert.Equal(WithdrawalConfirmation.Confirmed,
            WithdrawalConfirmationRule.Decide(0, 10, 10, TimeSpan.Zero, Timeout, out _));

    [Fact]
    public void UnmetTotalSumsRemainingHqAndNq()
        => Assert.Equal(7, WithdrawalConfirmationRule.UnmetTotal([(2, 3), (0, 2), (0, 0)]));
}

// Plan test D2: required HQ/NQ is met before flexible demand takes the same stock, across retainers.
public class RetainerAllocationReservationTests
{
    [Fact]
    public void RequiredHqIsFilledAcrossRetainersEvenWhenFlexibleDemandCouldUseTheSameStock()
    {
        // Needs 3 HQ no matter what, plus 2 flexible NQ-preferred. Retainer 1 holds only 2 HQ; retainer 2 has 1 HQ and 2 NQ.
        var demand = new IngredientQualityDemand(3, 0, 0, 2);
        var result = RetainerStockMath.Allocate(demand,
            [new RetainerStockEntry(1, 0, 2), new RetainerStockEntry(2, 2, 1)], false);

        Assert.Equal(0, result.Remaining.Total);
        Assert.Equal(3, result.Takes.Sum(t => t.HQ));
        Assert.Equal(2, result.Takes.Sum(t => t.NQ));
    }
}

// Restock outcome wording for the status window.
public class RestockOutcomeTests
{
    [Theory]
    [InlineData(false, 0, 0, RestockOutcomeKind.NoMatchingStock)]
    [InlineData(true, 5, 0, RestockOutcomeKind.Complete)]
    [InlineData(true, 3, 2, RestockOutcomeKind.Partial)]
    [InlineData(true, 0, 4, RestockOutcomeKind.RetrievalFailed)]
    public void Classify(bool hadTargets, int withdrawn, int unmet, RestockOutcomeKind expected)
        => Assert.Equal(expected, RestockOutcome.Classify(hadTargets, withdrawn, unmet));

    [Fact]
    public void DescriptionsNameTheQuantities()
    {
        Assert.Contains("3 withdrawn, 2 still missing", RestockOutcome.Describe(RestockOutcomeKind.Partial, 3, 2));
        Assert.Contains("bags already cover", RestockOutcome.Describe(RestockOutcomeKind.SkippedBagsCover, 0, 0));
        Assert.Contains("nothing could be withdrawn", RestockOutcome.Describe(RestockOutcomeKind.RetrievalFailed, 0, 4));
    }
}
