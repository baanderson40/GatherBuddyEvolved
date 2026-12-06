using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class TrackedCraftingRunTests
{
    [Fact]
    public void RepeatKeepsTheSameOperationIdAndCountsEachBatchOnce()
    {
        var id = Guid.NewGuid();
        var run = new TrackedCraftingRun(id);
        var first = new CraftingQueueProgress(20, 18, 2, 0);
        run.Observe(first, 2, "Running", "Complete", null);
        Assert.Equal(18L, run.Status.ConfirmedCrafts);
        Assert.False(run.IsTerminal);

        run.CompleteBatch(first);
        run.Observe(null, 2, "Paused", "BetweenBatches", "Inventory not ready.");
        Assert.Equal(id, run.Status.OperationId);
        Assert.Equal(2, run.Status.Batch);
        Assert.Equal(1, run.Status.CompletedBatches);
        Assert.Equal(18L, run.Status.ConfirmedCrafts);

        run.Observe(new(20, 6, 2, 12), 2, "Running", "Crafting", null);
        Assert.Equal(24L, run.Status.ConfirmedCrafts);
        run.CompleteBatch(first);
        run.Finish("Completed", "Settled.");
        Assert.Equal(36L, run.Status.ConfirmedCrafts);
        Assert.Equal(4L, run.Status.ExplicitSkips);
        Assert.Equal(2, run.Status.CompletedBatches);
        Assert.True(run.Status.AccountingCertain);
    }

    [Fact]
    public void CancellationRetainsConfirmedProgressAndDoesNotAffectANewerRun()
    {
        var old = new TrackedCraftingRun(Guid.NewGuid());
        old.Observe(new(15, 5, 0, 10), 1, "Running", "Crafting", null);
        old.RequestCancel();
        Assert.True(old.CancelRequested);
        Assert.False(old.IsTerminal);
        old.Observe(new(15, 6, 0, 9), 1, "Cancelling", "Settling", null);
        old.Finish("Cancelled", "Result uncertain.", certain: false);
        var newer = new TrackedCraftingRun(Guid.NewGuid());
        old.RequestCancel();
        old.Observe(default, 1, "Running", "Crafting", null);
        Assert.False(newer.CancelRequested);
        Assert.Equal("Cancelled", old.Status.State);
        Assert.Equal(6L, old.Status.ConfirmedCrafts);
        Assert.False(old.Status.AccountingCertain);
    }
}
