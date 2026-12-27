using GatherBuddy.AutoGather;
using System.Numerics;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class GatherNodeLandableEndpointTests
{
    // Southern Thanalan run: MTR rejected landing at the node because ground mesh was 1.1 y away (> 0.5 m tolerance).
    private static readonly Vector3 Node = new(150.5411f, 3.739756f, 947.5859f);
    private static readonly Vector3 Mesh = new(151.44261f, 3.1130476f, 947.93475f);

    [Fact]
    public void NearbyGroundMeshBecomesTheRouteEndpoint()
    {
        Assert.True(GatherNodeApproachRules.TryGetLandableEndpoint(Node, Mesh, out var endpoint));
        Assert.Equal(Mesh, endpoint);
        Assert.True(GatherNodeApproachRules.IsWithinInteractionRange(Node, endpoint));
    }

    [Fact]
    public void MeshOutsideInteractionRangeKeepsTheNodeCoordinate()
    {
        Assert.False(GatherNodeApproachRules.TryGetLandableEndpoint(Node, Node + new Vector3(0, 4, 0), out var endpoint));
        Assert.Equal(Node, endpoint);
        Assert.False(GatherNodeApproachRules.TryGetLandableEndpoint(Node, null, out endpoint));
        Assert.Equal(Node, endpoint);
    }

    [Fact]
    public void RepeatedFailuresForOneSpawnTriggerCooldownOnce()
    {
        var tracker = new RepeatedPathFailureTracker();
        for (var i = 1; i < RepeatedPathFailureTracker.Limit; i++)
            Assert.False(tracker.RecordFailure(31, Node));
        Assert.True(tracker.RecordFailure(31, Node));
        Assert.Equal(0, tracker.Count); // Reset after reporting.
    }

    [Fact]
    public void FailuresForDifferentSpawnsDoNotAccumulate()
    {
        var tracker = new RepeatedPathFailureTracker();
        Assert.False(tracker.RecordFailure(31, Node));
        Assert.False(tracker.RecordFailure(31, Node));
        Assert.False(tracker.RecordFailure(32, Node));
        Assert.Equal(1, tracker.Count);
        tracker.Reset();
        Assert.Equal(0, tracker.Count);
    }
}
