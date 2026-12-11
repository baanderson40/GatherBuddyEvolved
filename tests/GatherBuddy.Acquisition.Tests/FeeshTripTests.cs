using GatherBuddy.AutoGather;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class FeeshTripTests
{
    [Fact]
    public void UnconfirmedRequestNeverStopsSharedFeeshActivity()
    {
        var trip = new FeeshTrip(123, 456);
        Assert.False(trip.RequestStop());
        Assert.False(trip.StopRequested);
    }

    [Fact]
    public void AcceptedRequestSendsStopOnceAndRecordsAcknowledgementSeparately()
    {
        var trip = new FeeshTrip(123, 456);
        trip.Accept();
        Assert.True(trip.RequestStop());
        Assert.False(trip.StopAccepted);
        Assert.False(trip.RequestStop());
        trip.AcknowledgeStop(true);
        Assert.True(trip.StopAccepted);
        Assert.False(trip.CanSettle(ready: true, rodOut: false));
    }

    [Fact]
    public void CompletionIsFishSpecificAndCannotBeOverwrittenByDuplicate()
    {
        var trip = new FeeshTrip(123, 456);
        trip.Accept();
        trip.ObserveCompletion(124, true);
        Assert.Null(trip.Completed);
        trip.ObserveCompletion(123, false);
        trip.ObserveCompletion(123, true);
        Assert.False(trip.Completed);
        Assert.False(trip.RequestStop());
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public void TerminalTripStillRequiresReadyCharacterAndStowedRod(bool ready, bool rodOut, bool canSettle)
    {
        var trip = new FeeshTrip(123, 456);
        trip.Accept();
        trip.ObserveCompletion(123, true);
        Assert.Equal(canSettle, trip.CanSettle(ready, rodOut));
    }
}
