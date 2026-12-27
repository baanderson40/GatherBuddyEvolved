using GatherBuddy.AutoGather;
using System;
using System.Numerics;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class NativeApproachStallTrackerTests
{
    private static readonly DateTime T0 = new(2026, 12, 27, 20, 0, 26, DateTimeKind.Utc);
    // Coerthas Western Highlands node 31317 (Dec 27, 14:00): route start, then four standing-jump landings 5 s apart.
    private static readonly Vector3 Start = new(526.2555f, 165.31398f, -553.77826f);
    private static readonly Vector3[] Landings =
    [
        new(526.40027f, 165.28362f, -555.88855f),
        new(526.425f,   165.28624f, -555.8917f),
        new(526.4218f,  165.28644f, -555.8667f),
        new(526.2712f,  165.26712f, -555.9982f),
    ];

    private readonly NativeApproachStallTracker _tracker = new();

    [Fact]
    public void StandingStillStallsAfterTenSeconds()
    {
        Assert.False(_tracker.Update(T0, Start, false));
        Assert.False(_tracker.Update(T0.AddSeconds(9.9), Start + new Vector3(0.3f, 0, 0), false));
        Assert.True(_tracker.Update(T0.AddSeconds(10), Start, false));
    }

    [Fact]
    public void RepeatedJumpsBetweenTheSameSpotsStall()
    {
        _tracker.Update(T0, Start, false);
        var stalledAt = -1.0;
        for (var i = 0; i < Landings.Length; ++i)
        {
            var t = 2.0 + 5 * i;
            _tracker.Update(T0.AddSeconds(t - 1), Landings[i] + new Vector3(0, 1.2f, 0), transitioning: true); // Mid-jump.
            if (_tracker.Update(T0.AddSeconds(t), Landings[i], false) && stalledAt < 0)
                stalledAt = t;
            if (_tracker.Update(T0.AddSeconds(t + 3.4), Start, false) && stalledAt < 0) // Walked back to the start.
                stalledAt = t + 3.4;
        }

        // Only the first landing counted as progress (t = 2 s); the stall is detected 10 s later, not after 60 s.
        Assert.InRange(stalledAt, 12, 13);
    }

    [Fact]
    public void JumpOntoNewGroundIsProgress()
    {
        _tracker.Update(T0, Start, false);
        Assert.False(_tracker.Update(T0.AddSeconds(9), Start + new Vector3(0, 2.5f, 1), false));
        Assert.False(_tracker.Update(T0.AddSeconds(18), Start + new Vector3(0, 2.5f, 1), false));
        Assert.True(_tracker.Update(T0.AddSeconds(19), Start + new Vector3(0, 2.5f, 1), false));
    }

    [Fact]
    public void SlowWalkingAccumulatesProgress()
    {
        for (var i = 0; i <= 60; ++i)
            Assert.False(_tracker.Update(T0.AddSeconds(i), Start + new Vector3(0, 0, 0.2f * i), false));
    }

    [Fact]
    public void DetourAwayFromTheNodeIsProgress()
    {
        for (var i = 0; i <= 30; ++i)
            Assert.False(_tracker.Update(T0.AddSeconds(i), Start + new Vector3(-1.5f * i, 0, 0.5f * i), false));
    }

    [Fact]
    public void ClimbingInFlightIsProgress()
    {
        for (var i = 0; i <= 30; ++i)
            Assert.False(_tracker.Update(T0.AddSeconds(i), Start + new Vector3(0, 1.1f * i, 0), false));
    }

    [Fact]
    public void TransitionSamplesAreIgnoredButTheClockRuns()
    {
        _tracker.Update(T0, Start, false);
        Assert.True(_tracker.Update(T0.AddSeconds(10), Start + new Vector3(0, 5, 0), transitioning: true));
    }

    [Fact]
    public void ResetStartsANewOperation()
    {
        _tracker.Update(T0, Start, false);
        Assert.True(_tracker.Update(T0.AddSeconds(11), Start, false));
        _tracker.Reset();
        Assert.False(_tracker.Started);
        Assert.False(_tracker.Update(T0.AddSeconds(11), Start, false));
        Assert.False(_tracker.Update(T0.AddSeconds(20), Start, false));
        Assert.True(_tracker.Update(T0.AddSeconds(21), Start, false));
    }
}
