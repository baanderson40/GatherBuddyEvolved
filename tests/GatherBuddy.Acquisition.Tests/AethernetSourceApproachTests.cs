using GatherBuddy.Vulcan.Vendors;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class AethernetSourceApproachTests
{
    private static readonly DateTime Now = new(2026, 11, 3, 10, 0, 0, DateTimeKind.Utc);
    private static readonly AethernetSourceRange Near = new(1, 4, 0);
    private static readonly AethernetSourceRange Far = new(1, 5, 0);

    [Theory]
    [InlineData(8.93f, 0.54f, true)] // Solution Nine vendor failure
    [InlineData(9.08f, 0.55f, true)] // Solution Nine manual interaction
    [InlineData(10.99f, 0f, true)]
    [InlineData(11f, 0f, false)]
    [InlineData(10.5f, 4f, false)] // Inside the horizontal and vertical limits, outside the 3D limit
    [InlineData(3f, 5.01f, false)] // Inside the 3D limit, outside the vertical guard
    public void MainAetheryteUsesStrictLifestreamDistanceAndVerticalGuard(float horizontal, float vertical,
        bool inRange)
    {
        var range = new AethernetSourceRange(2, horizontal, vertical, HorizontalMargin: 4, IsLocalMainAetheryte: true);

        Assert.Equal(11f, range.HorizontalLimit);
        Assert.Equal(inRange, range.InRange);
        Assert.Equal(inRange ? AethernetSourceAction.Ready : AethernetSourceAction.Approach,
            new AethernetSourceApproach().Evaluate(Now, 1186, 1, range, recognized: true));
    }

    [Fact]
    public void WiderRangeStillRequiresLifestreamRecognition()
    {
        var range = new AethernetSourceRange(2, 8.93f, 0.54f, IsLocalMainAetheryte: true);
        Assert.Equal(AethernetSourceAction.Stop,
            new AethernetSourceApproach().Evaluate(Now, 1186, 1, range, recognized: false));
    }

    [Theory]
    [InlineData(0f, 3f, true, 0f)]
    [InlineData(1f, 4f, true, 0f)]
    [InlineData(8f, 11f, true, 0f)]
    [InlineData(8f, 11.2f, false, 0.2f)]
    [InlineData(0f, 3.01f, false, 0.01f)]
    public void UsesLiveRadiusPlusThree(float radius, float horizontal, bool within, float remaining)
    {
        var range = new AethernetSourceRange(radius, horizontal, 0);
        Assert.Equal(radius + 3, range.Limit);
        Assert.Equal(within, range.InRange);
        Assert.Equal(remaining, range.Remaining, 4);
    }

    [Fact]
    public void HorizontalAndLiveVerticalLimitsRemainIndependent()
    {
        var firmamentSource = new AethernetSourceRange(2, 6, 5, HorizontalMargin: 4, VerticalMargin: 3);
        var shard = new AethernetSourceRange(1, 4, 3.9f);

        Assert.Equal(6, firmamentSource.HorizontalLimit);
        Assert.Equal(5, firmamentSource.VerticalLimit);
        Assert.True(firmamentSource.InRange);
        Assert.Equal(4, shard.HorizontalLimit);
        Assert.Equal(4, shard.VerticalLimit);
        Assert.False(new AethernetSourceRange(2, 5, 5.01f, HorizontalMargin: 4, VerticalMargin: 3).InRange);
    }

    [Fact]
    public void ShortRepathAimsOneMeterInsideInteractionLimit()
    {
        var slightlyOutOfRange = new AethernetSourceRange(2, 5.04f, 0);

        Assert.True(AethernetSourceApproach.TryGetShortRepathDistance(slightlyOutOfRange, 0.35f, out var targetDistance));
        Assert.Equal(4f, targetDistance);
        Assert.True(targetDistance < slightlyOutOfRange.Limit);
        Assert.False(AethernetSourceApproach.TryGetShortRepathDistance(
            new AethernetSourceRange(float.NaN, 0, 0), 0.35f, out _));
    }

    [Fact]
    public void ShortRepathIsAttemptedOnlyOncePerSource()
    {
        var approach = new AethernetSourceApproach();

        approach.Evaluate(Now, 128, 1, Near, recognized: false);
        Assert.True(approach.TryBeginShortRepath());
        Assert.False(approach.TryBeginShortRepath());
        approach.Evaluate(Now.AddMilliseconds(1), 128, 1, Near, recognized: false);
        Assert.False(approach.TryBeginShortRepath());
        approach.Evaluate(Now.AddSeconds(1), 128, 2, Near, recognized: false);
        Assert.True(approach.TryBeginShortRepath());
    }

    [Theory]
    [InlineData(-1f, 0f, 0f)]
    [InlineData(float.NaN, 0f, 0f)]
    [InlineData(float.PositiveInfinity, 0f, 0f)]
    [InlineData(1f, float.NaN, 0f)]
    [InlineData(1f, 0f, float.PositiveInfinity)]
    [InlineData(1f, -1f, 0f)]
    [InlineData(1f, 0f, -1f)]
    public void InvalidGeometryCannotHandoff(float radius, float horizontal, float vertical)
    {
        var range = new AethernetSourceRange(radius, horizontal, vertical);
        Assert.False(range.InRange);
        Assert.Equal(float.PositiveInfinity, range.Remaining);
        Assert.Equal(AethernetSourceAction.Failed,
            new AethernetSourceApproach().Evaluate(Now, 128, 1, range, true));
    }

    [Fact]
    public void VerticalGuardRejectsOtherFloorEvenWhenHorizontallyClose()
    {
        var range = new AethernetSourceRange(1, 0, 10);
        Assert.False(range.InRange);
        Assert.Equal(6, range.Remaining);
        Assert.Equal(AethernetSourceAction.Approach,
            new AethernetSourceApproach().Evaluate(Now, 128, 1, range, true));
    }

    [Fact]
    public void StopsOnceThenMakesOneCorrectiveApproachAfterGrace()
    {
        var approach = new AethernetSourceApproach();
        Assert.Equal(AethernetSourceAction.Approach, approach.Evaluate(Now, 128, 1, Far, false));
        Assert.Equal(AethernetSourceAction.Stop, approach.Evaluate(Now.AddSeconds(1), 128, 1, Near, false));
        approach.MarkStopped();
        Assert.Equal(AethernetSourceAction.Wait, approach.Evaluate(Now.AddSeconds(2), 128, 1, Near, false));
        Assert.Equal(AethernetSourceAction.CorrectiveApproach, approach.Evaluate(Now.AddSeconds(3), 128, 1, Near, false));
        approach.MarkCorrectiveApproachStarted();
        Assert.Equal(AethernetSourceAction.Wait, approach.Evaluate(Now.AddSeconds(4), 128, 1, Near, false));
        Assert.Equal(AethernetSourceAction.Wait, approach.Evaluate(Now.AddSeconds(5), 128, 1, Near, false));
        Assert.Equal(AethernetSourceAction.Ready, approach.Evaluate(Now.AddSeconds(6), 128, 1, Near, true));
        approach.Finish();
        Assert.Equal(AethernetSourceAction.Failed, approach.Evaluate(Now.AddSeconds(7), 128, 1, Near, true));
    }

    [Fact]
    public void NoRecognitionTimesOutWithoutRepeatedStopOrTeleport()
    {
        var approach = new AethernetSourceApproach();
        approach.Evaluate(Now, 128, 1, Near, false);
        approach.MarkStopped();
        Assert.Equal(AethernetSourceAction.Failed, approach.Evaluate(Now.AddSeconds(10), 128, 1, Near, false));
        Assert.Equal(AethernetSourceAction.Failed, approach.Evaluate(Now.AddSeconds(11), 128, 1, Near, true));
    }

    [Fact]
    public void RefusedTeleportCannotWaitForeverEvenWithRecognition()
    {
        var approach = new AethernetSourceApproach();
        Assert.Equal(AethernetSourceAction.Ready, approach.Evaluate(Now, 128, 1, Near, true));
        Assert.Equal(AethernetSourceAction.Failed, approach.Evaluate(Now.AddSeconds(10), 128, 1, Near, true));
    }

    [Fact]
    public void DriftingOutsideResumesApproachButDoesNotResetDeadline()
    {
        var approach = new AethernetSourceApproach();
        approach.Evaluate(Now, 128, 1, Near, false);
        approach.MarkStopped();
        Assert.Equal(AethernetSourceAction.Approach, approach.Evaluate(Now.AddSeconds(1), 128, 1, Far, false));
        Assert.Equal(AethernetSourceAction.Stop, approach.Evaluate(Now.AddSeconds(2), 128, 1, Near, false));
        Assert.Equal(AethernetSourceAction.Failed, approach.Evaluate(Now.AddSeconds(10), 128, 1, Far, false));
    }

    [Fact]
    public void MissingOrChangingSourceCannotExtendOverallTimeout()
    {
        var approach = new AethernetSourceApproach();
        Assert.Equal(AethernetSourceAction.Wait, approach.Evaluate(Now, 128, 0, default, false));
        Assert.Equal(AethernetSourceAction.Approach, approach.Evaluate(Now.AddSeconds(30), 128, 1, Far, false));
        Assert.Equal(AethernetSourceAction.Failed, approach.Evaluate(Now.AddSeconds(60), 128, 2, Far, false));
    }

    [Fact]
    public void SourceChangeGetsFreshRecognitionGraceAndTerritoryChangeResetsApproach()
    {
        var approach = new AethernetSourceApproach();
        approach.Evaluate(Now, 128, 1, Near, false);
        approach.MarkStopped();
        approach.MarkCorrectiveApproachStarted();
        Assert.Equal(AethernetSourceAction.Stop, approach.Evaluate(Now.AddSeconds(9), 128, 2, Near, false));
        approach.MarkStopped();
        Assert.Equal(AethernetSourceAction.Wait, approach.Evaluate(Now.AddSeconds(10), 128, 2, Near, false));
        Assert.Equal(AethernetSourceAction.Stop, approach.Evaluate(Now.AddSeconds(61), 129, 2, Near, false));
    }

    [Fact]
    public void CancellationIsTerminalUntilExplicitReset()
    {
        var approach = new AethernetSourceApproach();
        approach.Evaluate(Now, 128, 1, Far, false);
        approach.Finish();
        Assert.Equal(AethernetSourceAction.Failed, approach.Evaluate(Now.AddSeconds(1), 128, 1, Near, true));
        Assert.Equal(AethernetSourceAction.Failed, approach.Evaluate(Now.AddSeconds(2), 129, 2, Near, true));
        approach.Reset();
        Assert.Equal(AethernetSourceAction.Ready, approach.Evaluate(Now.AddSeconds(3), 129, 2, Near, true));
    }
}
