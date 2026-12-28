using GatherBuddy.AutoGather;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Churning Mists, Dec 28 23:30: node 31359 Failed with an MTR landing failure 0.15 y from the node (native range 1) while still
// flying; GBE opened it at once and got "Unable to execute command while in flight".
public class LandingFailureRulesTests
{
    private const string Descent = "Route failed (Failed): Step 1/1 (Moving, T400 (The Churning Mists) -> T400 (The Churning Mists)): "
        + "The interaction descent stalled and no reachable alternate landing spot was found. Move to ExitRange: no.";

    [Theory]
    [InlineData(Descent, true)]
    [InlineData("Route failed (Failed): The character remained airborne just below the verified landing surface.", true)]
    [InlineData("Route failed (Failed): No complete flight path to the interactable.", false)]
    [InlineData("No path found to <1, 2, 3>.", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    public void OnlyExplicitLandingFailuresMatch(string? failure, bool expected)
        => Assert.Equal(expected, LandingFailureRules.IsLandingFailure(failure));

    [Theory]
    [InlineData(false, false, true, (int)LandingRequirementStep.Open)]
    [InlineData(false, false, false, (int)LandingRequirementStep.Approach)]
    [InlineData(true, false, true, (int)LandingRequirementStep.Skip)]   // Recovery timed out still airborne: never open in flight.
    [InlineData(true, true, true, (int)LandingRequirementStep.Wait)]
    [InlineData(false, true, true, (int)LandingRequirementStep.Wait)]   // InFlight can clear before Jumping does.
    public void AfterRecoveryOpensOnlyGroundedAndInRange(bool inFlight, bool transitioning, bool inRange, int expected)
        => Assert.Equal(expected, (int)LandingFailureRules.Next(inFlight, transitioning, inRange));

    [Theory]
    [InlineData(false, true, true, true)]   // Ordinary approach: unchanged, flight allowed.
    [InlineData(false, false, false, true)]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, false)]  // 31359: in range but flying.
    [InlineData(true, true, false, false)]
    public void LandingRequirementNeedsGroundedAndInRangeOnTheSendFrame(bool landingRequired, bool grounded, bool inRange, bool expected)
        => Assert.Equal(expected, NodeInteractionGuard.CanOpen(true, false, landingRequired, grounded, inRange));

    [Fact]
    public void LandingRequirementKeepsTheJumpAndTargetableGuard()
    {
        Assert.False(NodeInteractionGuard.CanOpen(true, true, true, true, true));
        Assert.False(NodeInteractionGuard.CanOpen(false, false, true, true, true));
    }
}
