using System.Numerics;
using GatherBuddy.Vulcan.Vendors;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class VendorLandingApproachTests
{
    private static readonly DateTime Now = new(2026, 12, 10, 9, 28, 0, DateTimeKind.Utc);
    private static readonly Vector3 Nominal = new(-354.389f, 58f, 323.857f);
    private static readonly Vector3 Ramp = new(-354.718f, 61.030f, 323.660f);
    private static readonly Vector3 Staging = new(-332.665f, 59.055f, 311.725f);

    [Fact]
    public async Task SelectsHigherRampAndReturnsOnlyFlightWaypoints()
    {
        var start = new Vector3(-420, 83, 306);
        var flightCalls = 0;
        var plan = await VendorLandingApproach.FindPlan(start, Staging, [Nominal], 2.5f,
            (probe, allowUnreachable, extent) =>
            {
                Assert.Equal(63f, probe.Y);
                Assert.False(allowUnreachable);
                Assert.Equal(1f, extent);
                return Task.FromResult<Vector3?>(Ramp);
            },
            (from, to, fly, _) =>
            {
                if (fly) flightCalls++;
                Assert.Equal(fly ? start : Ramp, from);
                Assert.Equal(fly ? Ramp : Staging, to);
                return Task.FromResult<List<Vector3>>([from, to]);
            }, CancellationToken.None);

        Assert.NotNull(plan);
        Assert.Equal(Ramp, plan.Floor);
        Assert.Equal(new[] { start, Ramp }, plan.FlightPath);
        Assert.False(plan.AtStaging);
        Assert.Equal(1, flightCalls);
    }

    [Fact]
    public async Task RejectsDriftAndPartialGroundRouteBeforeFlyingToProjectedStaging()
    {
        var alternate = Nominal + Vector3.UnitX * 4;
        var partialPathCalls = 0;
        var rejections = new List<string>();
        var plan = await VendorLandingApproach.FindPlan(Vector3.One, Staging, [Nominal, alternate], 2.5f,
            (probe, _, _) => Task.FromResult<Vector3?>(probe - Vector3.UnitY * 5
                + (probe.X == Nominal.X ? Vector3.UnitX * 2 : Vector3.Zero)),
            (from, to, fly, _) =>
            {
                Assert.NotEqual(Nominal.X + 2, from.X);
                if (from == alternate)
                {
                    Assert.False(fly);
                    partialPathCalls++;
                    return Task.FromResult<List<Vector3>>([alternate, Staging + Vector3.UnitY * 3]);
                }
                Assert.True(fly);
                Assert.Equal(Staging, to);
                return Task.FromResult<List<Vector3>>([to]);
            }, CancellationToken.None, rejections.Add);

        Assert.Equal(1, partialPathCalls);
        Assert.Collection(rejections,
            reason => Assert.Contains("drift limits", reason),
            reason => Assert.Contains("ground path", reason));
        Assert.NotNull(plan);
        Assert.True(plan.AtStaging);
        Assert.Equal(Staging, plan.Floor);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MissingFloorStillAttemptsDirectFlightAndRejectsIncompletePath(bool reachesStaging)
    {
        var probes = 0;
        var flightCalls = 0;
        var plan = await VendorLandingApproach.FindPlan(Vector3.One, Staging, [Nominal], 2.5f,
            (_, _, _) =>
            {
                probes++;
                return Task.FromResult<Vector3?>(null);
            },
            (_, to, fly, _) =>
            {
                Assert.True(fly);
                Assert.Equal(Staging, to);
                flightCalls++;
                return Task.FromResult<List<Vector3>>([reachesStaging ? Staging : Staging + Vector3.UnitY * 3]);
            }, CancellationToken.None);

        Assert.Equal(1, probes);
        Assert.Equal(1, flightCalls);
        if (reachesStaging)
        {
            Assert.NotNull(plan);
            Assert.True(plan.AtStaging);
        }
        else
        {
            Assert.Null(plan);
        }
    }

    [Fact]
    public async Task CancellationDuringVerificationDoesNotRequestFlight()
    {
        using var cancellation = new CancellationTokenSource();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            VendorLandingApproach.FindPlan(Vector3.One, Staging, [Nominal], 2.5f,
                (_, _, _) => Task.FromResult<Vector3?>(Ramp),
                (_, _, fly, _) =>
                {
                    Assert.False(fly);
                    cancellation.Cancel();
                    return Task.FromResult<List<Vector3>>([Staging]);
                }, cancellation.Token));
    }

    [Fact]
    public void AirborneFlightCompletionWaitsForTouchdownAndGroundGetsOneRetry()
    {
        var approach = new VendorLandingApproach();
        approach.BeginFlight();
        approach.BeginTouchdown(Now);
        Assert.False(approach.TryBeginGround(Now, Nominal, airborne: true));
        Assert.True(approach.TryBeginGround(Now.AddSeconds(1), Ramp, airborne: false));
        Assert.False(approach.MovementStalled(Now.AddSeconds(3), Ramp));
        Assert.True(approach.MovementStalled(Now.AddSeconds(4), Ramp));
        Assert.True(approach.TryRetryGround());
        Assert.False(approach.TryRetryGround());
    }

    [Fact]
    public void TimedOutOrCancelledLandingCannotStartGroundMovement()
    {
        var approach = new VendorLandingApproach();
        approach.BeginFlight();
        approach.BeginTouchdown(Now);
        Assert.True(approach.TouchdownTimedOut(Now.AddSeconds(12)));
        Assert.False(approach.TryBeginGround(Now.AddSeconds(12), Ramp, airborne: false));
        approach.Reset();
        Assert.False(approach.TryBeginGround(Now, Ramp, airborne: false));
        Assert.False(approach.TryRetryGround());
    }
}
