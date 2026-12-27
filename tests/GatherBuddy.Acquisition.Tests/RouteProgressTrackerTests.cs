using System.Numerics;
using GatherBuddy.Plugin.Navigation;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class RouteProgressTrackerTests
{
    private static readonly Vector3[] Line =
    [
        new(0, 0, 0),
        new(10, 0, 0),
        new(20, 0, 0),
        new(30, 0, 0),
    ];

    [Fact]
    public void RemainingShrinksAsWaypointsAreReached()
    {
        var tracker = new RouteProgressTracker(Line, fly: false);
        tracker.Update(new Vector3(0, 0, 0));
        Assert.Equal(3, tracker.RemainingCount);
        Assert.Equal(new Vector3(10, 0, 0), tracker.Remaining()[0]);

        tracker.Update(new Vector3(9.5f, 0.5f, 0.2f));
        Assert.Equal(2, tracker.RemainingCount);
    }

    [Fact]
    public void PassedWaypointIsConsumedButTheFinalPointMustBeReached()
    {
        var tracker = new RouteProgressTracker(Line, fly: false);
        tracker.Update(new Vector3(0.2f, 0, 0));
        tracker.Update(new Vector3(12, 0, 1.5f)); // Beyond waypoint 1 along the incoming leg, outside reach radius.
        Assert.Equal(2, tracker.RemainingCount);

        tracker.Update(new Vector3(20.5f, 0, 0));
        Assert.Equal(1, tracker.RemainingCount);
        tracker.Update(new Vector3(32, 0, 0)); // Overshooting the end does not consume it.
        Assert.Equal(1, tracker.RemainingCount);
        tracker.Update(new Vector3(30.3f, 0, 0));
        Assert.Equal(0, tracker.RemainingCount);
    }

    [Fact]
    public void RemainingNeverGrowsWhenThePlayerMovesBack()
    {
        var tracker = new RouteProgressTracker(Line, fly: false);
        tracker.Update(new Vector3(20, 0, 0));
        var afterJump = tracker.RemainingCount;
        Assert.Equal(1, afterJump);
        tracker.Update(new Vector3(0, 0, 0));
        Assert.Equal(afterJump, tracker.RemainingCount);
    }

    [Fact]
    public void GroundReachIgnoresSmallHeightButNotAnotherFloor()
    {
        var tracker = new RouteProgressTracker(Line, fly: false);
        tracker.Update(new Vector3(10, 6, 0)); // Directly above the waypoint on another floor.
        Assert.Equal(4, tracker.RemainingCount);
    }

    [Fact]
    public void FlightUsesThreeDimensionalReach()
    {
        Vector3[] air = [new(0, 50, 0), new(0, 50, 10), new(0, 20, 20)];
        var tracker = new RouteProgressTracker(air, fly: true);
        tracker.Update(new Vector3(0, 50, 0));
        Assert.Equal(2, tracker.RemainingCount);
        tracker.Update(new Vector3(0, 52.5f, 10)); // 2.5 above: outside flight reach.
        Assert.Equal(2, tracker.RemainingCount);
        tracker.Update(new Vector3(0, 50.5f, 10));
        Assert.Equal(1, tracker.RemainingCount);
    }
}
