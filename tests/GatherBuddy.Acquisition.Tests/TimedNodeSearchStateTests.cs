using GatherBuddy.AutoGather;
using System.Numerics;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class TimedNodeSearchStateTests
{
    private static readonly DateTime Now = new(2026, 11, 18, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ExhaustedSearchWaitsThenStartsSingleRescan()
    {
        var state = new TimedNodeSearchState();
        state.SetWindow(1189, 123, 100, 200);
        state.ExcludedPositions.Add(new Vector3(1, 2, 3));

        Assert.True(state.WaitOrBeginRescan(Now));
        Assert.True(state.IsWaitingForRescan);
        Assert.Single(state.ExcludedPositions);

        Assert.True(state.WaitOrBeginRescan(Now.AddSeconds(29)));
        Assert.Single(state.ExcludedPositions);

        Assert.False(state.WaitOrBeginRescan(Now.Add(TimedNodeSearchState.RescanInterval)));
        Assert.False(state.IsWaitingForRescan);
        Assert.Empty(state.ExcludedPositions);
        Assert.True(state.WaitOrBeginRescan(Now.AddMinutes(2)));
        Assert.True(state.RescanAttempted);
    }

    [Fact]
    public void SkippingRequiresEveryPositionToSettleAndNoUnresolvedEvidence()
    {
        var state = new TimedNodeSearchState();
        state.SetWindow(1189, 123, 100, 200);
        var first = Vector3.One;
        var second = new Vector3(2, 3, 4);
        List<(uint Id, Vector3 Position)> positions = [(10, first), (11, second)];
        state.ExcludedPositions.Add(second);

        Assert.True(state.ObservePosition(first, true, Now));
        Assert.False(state.ObservePosition(first, true, Now.Add(TimedNodeSearchState.ObservationDelay)));
        Assert.False(state.CanSkipWindow(positions, markerUnresolved: false, hasPendingApproach: false));

        Assert.True(state.ObservePosition(second, true, Now));
        Assert.False(state.ObservePosition(second, false, Now.AddSeconds(1)));
        Assert.True(state.ObservePosition(second, true, Now.AddSeconds(2)));
        Assert.False(state.ObservePosition(second, true, Now.AddSeconds(4)));
        Assert.False(state.CanSkipWindow(positions, markerUnresolved: true, hasPendingApproach: false));
        Assert.False(state.CanSkipWindow(positions, markerUnresolved: false, hasPendingApproach: true));
        Assert.True(state.CanSkipWindow(positions, markerUnresolved: false, hasPendingApproach: false));

        state.ObserveActivePosition(second);
        Assert.False(state.CanSkipWindow(positions, markerUnresolved: false, hasPendingApproach: false));
        Assert.True(state.ObservePosition(second, true, Now.AddSeconds(5)));
        Assert.False(state.ObservePosition(second, true, Now.AddSeconds(7)));

        state.SetWindow(1189, 123, 300, 400);
        Assert.False(state.CanSkipWindow(positions, markerUnresolved: false, hasPendingApproach: false));
        Assert.Empty(state.ExcludedPositions);
    }

    [Fact]
    public void ChangingSpawnWindowClearsExclusionsAndWait()
    {
        var state = new TimedNodeSearchState();
        state.SetWindow(1189, 123, 100, 200);
        state.ExcludedPositions.Add(Vector3.One);
        state.WaitOrBeginRescan(Now);

        state.SetWindow(1189, 123, 300, 400);

        Assert.Empty(state.ExcludedPositions);
        Assert.False(state.IsWaitingForRescan);
        Assert.True(state.WaitOrBeginRescan(Now));
    }

    [Fact]
    public void ChangingNodeOrTerritoryResetsSearch()
    {
        var state = new TimedNodeSearchState();
        state.SetWindow(1189, 123, 100, 200);
        state.ExcludedPositions.Add(Vector3.One);

        state.SetWindow(1189, 124, 100, 200);
        Assert.Empty(state.ExcludedPositions);
        state.ExcludedPositions.Add(Vector3.One);

        state.SetWindow(1188, 124, 100, 200);
        Assert.Empty(state.ExcludedPositions);
    }
}
