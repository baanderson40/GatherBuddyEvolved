using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class RetainerHomeWorldGateTests
{
    [Fact]
    public void AlreadyHomeDoesNotNeedTravelAfterAutoRetainerReturn()
    {
        var gate = new RetainerHomeWorldGate(1);
        Assert.Equal(RetainerWorldAdmission.Ready, gate.Observe(TimeSpan.Zero, 1, 10, 10, true, false));
        Assert.False(gate.Pending);
    }

    [Fact]
    public void VisitingRequiresOneReturnAndTwoStableSecondsOnHomeWorld()
    {
        var gate = new RetainerHomeWorldGate(1);
        Assert.Equal(RetainerWorldAdmission.NeedsReturn, See(0, 20));
        Assert.True(gate.TrySubmit(TimeSpan.Zero, 10));
        Assert.False(gate.TrySubmit(TimeSpan.FromSeconds(1), 10));
        Assert.Equal(RetainerWorldAdmission.Waiting, See(1, 20));
        Assert.Equal(RetainerWorldAdmission.Waiting, See(2, 10, busy: true));
        Assert.Equal(RetainerWorldAdmission.Waiting, See(3, 10));
        Assert.Equal(RetainerWorldAdmission.Waiting, See(4, 0));
        Assert.Equal(RetainerWorldAdmission.Waiting, See(5, 10));
        Assert.Equal(RetainerWorldAdmission.Ready, See(7, 10));
        Assert.False(gate.Pending);

        RetainerWorldAdmission See(int seconds, uint current, bool busy = false)
            => gate.Observe(TimeSpan.FromSeconds(seconds), 1, 10, current, true, busy);
    }

    [Fact]
    public void MissingWorldDoesNotAuthorizeTravelOrBellAccess()
    {
        var gate = new RetainerHomeWorldGate(1);
        Assert.Equal(RetainerWorldAdmission.Waiting, gate.Observe(TimeSpan.Zero, 1, 0, 0, true, false));
        Assert.False(RetainerHomeWorldGate.IsHome(0, 0));
        Assert.Equal(RetainerWorldAdmission.Failed, gate.Observe(TimeSpan.FromMinutes(2), 1, 0, 0, true, false));
    }

    [Theory]
    [InlineData(300, 1ul, 10u, 20u)]
    [InlineData(1, 2ul, 10u, 10u)]
    [InlineData(1, 1ul, 30u, 30u)]
    public void UnsettledOrMismatchedReturnFailsWithoutRetry(int seconds, ulong character, uint home, uint current)
    {
        var gate = new RetainerHomeWorldGate(1);
        Assert.True(gate.TrySubmit(TimeSpan.Zero, 10));
        Assert.Equal(RetainerWorldAdmission.Failed,
            gate.Observe(TimeSpan.FromSeconds(seconds), character, home, current, true, false));
        Assert.False(gate.TrySubmit(TimeSpan.FromSeconds(seconds), 10));
    }
}
