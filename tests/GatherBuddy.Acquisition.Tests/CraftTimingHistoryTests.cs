using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class CraftTimingHistoryTests
{
    [Fact]
    public void FirstConfirmedCraftReplacesEstimateAndExcludesSeedWait()
    {
        var history = new CraftTimingHistory();
        var attempt = new CraftTimingHistory.Attempt("Adaptive/recipe/setup");
        attempt.SetRunning(TimeSpan.FromSeconds(1), true);
        attempt.SetRunning(TimeSpan.FromSeconds(3), false);
        attempt.SetRunning(TimeSpan.FromSeconds(18), true);
        attempt.SetRunning(TimeSpan.FromSeconds(19), true);
        attempt.Finish(TimeSpan.FromSeconds(28));
        Assert.Null(history.EstimateMs(attempt.Key));

        history.Record(attempt, confirmed: true);
        Assert.Equal(12000, history.EstimateMs(attempt.Key));
        Assert.Null(history.EstimateMs("PureRaphael/recipe/setup"));
        Assert.Null(history.EstimateMs("Adaptive/recipe/changed-setup"));
        history.Record(attempt, confirmed: true);
        Assert.Equal(1, history.Revision);
    }

    [Fact]
    public void AverageUsesOnlyTheLastFiveSuccessfulSamples()
    {
        var history = new CraftTimingHistory();
        for (var seconds = 1; seconds <= 6; seconds++)
            history.Record(Finished("recipe", seconds), confirmed: true);

        Assert.Equal(4000, history.EstimateMs("recipe"));
        history.Clear();
        Assert.Null(history.EstimateMs("recipe"));
        Assert.Equal(7, history.Revision);
    }

    [Fact]
    public void UnfinishedAndUnconfirmedAttemptsNeverPublish()
    {
        var history = new CraftTimingHistory();
        var unfinished = new CraftTimingHistory.Attempt("recipe");
        history.Record(unfinished, confirmed: true);
        var unconfirmed = Finished("recipe", 35);
        history.Record(unconfirmed, confirmed: false);
        history.Record(unconfirmed, confirmed: true);

        Assert.Null(history.EstimateMs("recipe"));
        Assert.Equal(0, history.Revision);
    }

    private static CraftTimingHistory.Attempt Finished(string key, int seconds)
    {
        var attempt = new CraftTimingHistory.Attempt(key);
        attempt.SetRunning(TimeSpan.Zero, true);
        attempt.Finish(TimeSpan.FromSeconds(seconds));
        return attempt;
    }
}
