using GatherBuddy.AutoGather;
using System.Numerics;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class GatherNodeNativeRetryTests
{
    // Dec 27 run: 11 airborne attempts failed twice in a row with the same start and target.
    private const string NoFlightPath =
        "Route failed (Failed): Step 1/1 (Moving, T155 -> T155): No complete flight path reaches <115.4, 286.7, 82.4> from <133.0, 313.7, -12.5>. Move to ExitRange: no.";
    private static readonly Vector3 Start = new(132.99911f, 313.66995f, -12.537968f);

    [Fact]
    public void NoFlightPathFromTheSameStartSkipsTheRetry()
        => Assert.True(GatherNodeApproachRules.ShouldSkipNativeRetry(NoFlightPath, Start, Start + new Vector3(1, 0, 1)));

    [Fact]
    public void NoFlightPathAfterMovingAwayAllowsTheRetry()
        => Assert.False(GatherNodeApproachRules.ShouldSkipNativeRetry(NoFlightPath, Start, Start + new Vector3(20, 0, 0)));

    [Theory]
    [InlineData(null)]
    [InlineData("Route failed (Failed): Land before continuing this ground-only route.")]
    public void OtherFailuresKeepTheSecondAttempt(string? failure)
        => Assert.False(GatherNodeApproachRules.ShouldSkipNativeRetry(failure, Start, Start));
}

public class GatherNodeNativeMovementTests
{
    // XIVLauncher1, Dec 27: a character without flight was mounted 96.6 y from node 31033 (Middle La Noscea); walking-only options
    // made MTR dismount before the ground route.
    [Theory]
    [InlineData(true, false, false, GatherBuddy.Plugin.Navigation.NativeApproachMovement.Fly)]
    [InlineData(false, true, false, GatherBuddy.Plugin.Navigation.NativeApproachMovement.Mount)]
    [InlineData(false, false, true, GatherBuddy.Plugin.Navigation.NativeApproachMovement.Mount)]
    [InlineData(false, false, false, GatherBuddy.Plugin.Navigation.NativeApproachMovement.Walk)]
    public void ChoosesFlightGroundMountOrWalking(bool shouldFly, bool mounted, bool wouldMount,
        GatherBuddy.Plugin.Navigation.NativeApproachMovement expected)
        => Assert.Equal(expected, GatherNodeApproachRules.ChooseNativeMovement(shouldFly, mounted, wouldMount));
}
