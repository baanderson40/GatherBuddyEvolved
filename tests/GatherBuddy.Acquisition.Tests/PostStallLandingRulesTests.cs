using GatherBuddy.AutoGather;
using System;
using Xunit;
using Stage = GatherBuddy.AutoGather.PostStallLandingStage;
using Step = GatherBuddy.AutoGather.PostStallLandingStep;

namespace GatherBuddy.Acquisition.Tests;

// Coerthas Western Highlands, Dec 27: node 31319 stalled hovering 0.2 y from the node (native range 1); opening it at once failed
// "while in flight", and a coordinate route ended still airborne. Node 31317 cleared InFlight while Jumping was still set.
public class PostStallLandingRulesTests
{
    private static readonly TimeSpan Soon = TimeSpan.FromSeconds(1);

    private static Step Next(bool inFlight = true, bool transitioning = false, bool inRange = false, Stage stage = Stage.Pending,
        bool pathing = false, TimeSpan? elapsed = null, bool sameNode = true)
        => PostStallLandingRules.Next(sameNode, inFlight, transitioning, inRange, stage, pathing, elapsed ?? Soon);

    [Fact]
    public void HoveringInInteractionRangeLandsInPlace()
        => Assert.Equal(Step.ForceLand, Next(inRange: true));

    [Fact]
    public void FlyingOutOfRangeKeepsTheCoordinateApproach()
        => Assert.Equal(Step.StartLanding, Next(inRange: false));

    [Fact]
    public void JumpAfterFlightClearedIsWaitedOut()
    {
        Assert.Equal(Step.Wait, Next(inFlight: false, transitioning: true, inRange: true, stage: Stage.Routing));
        Assert.Equal(Step.Wait, Next(inFlight: true, transitioning: true, inRange: true));
    }

    [Fact]
    public void GroundedOpensTheNode()
    {
        Assert.Equal(Step.Done, Next(inFlight: false, inRange: true, stage: Stage.Forced));
        Assert.Equal(Step.Done, Next(inFlight: false, inRange: false, stage: Stage.Routing)); // Out of range: the regular approach continues.
    }

    [Fact]
    public void LandingRouteRunsThenForcesLandingIfStillAirborne()
    {
        Assert.Equal(Step.Wait, Next(stage: Stage.Routing, pathing: true));
        Assert.Equal(Step.ForceLand, Next(stage: Stage.Routing, pathing: false));
        Assert.Equal(Step.ForceLand, Next(stage: Stage.Routing, pathing: true, elapsed: PostStallLandingRules.LandingTimeout));
    }

    [Fact]
    public void ForcedLandingIsIssuedOnceThenWaitedFor()
    {
        Assert.Equal(Step.Wait, Next(stage: Stage.Forced, inRange: true));
        Assert.Equal(Step.Done, Next(stage: Stage.Forced, elapsed: PostStallLandingRules.LandingTimeout));
    }

    [Fact]
    public void AnotherNodeOrAStaleRecoveryDoesNotBlock()
    {
        Assert.Equal(Step.Done, Next(sameNode: false, inRange: true));
        Assert.Equal(Step.Done, Next(elapsed: PostStallLandingRules.StaleAfter));
    }

    [Theory]
    [InlineData(true, false, true)]
    [InlineData(true, true, false)]
    [InlineData(false, false, false)]
    public void InteractionIsSentOnlyWhenTargetableAndNotJumping(bool targetable, bool jumping, bool expected)
        => Assert.Equal(expected, NodeInteractionGuard.CanOpen(targetable, jumping));
}
