using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace GatherBuddy.Vulcan.Vendors;

internal enum VendorLandingPhase { None, Flight, Touchdown, Ground }

internal sealed record VendorLandingPlan(Vector3 Nominal, Vector3 Floor, List<Vector3> FlightPath, bool AtStaging);

internal sealed class VendorLandingApproach
{
    private const float FloorProbeHeight = 5f;
    private const float FloorProbeRadius = 1f;
    private const float MaximumFloorDrop = 2f;
    private static readonly TimeSpan FlightStallTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan LandingTimeout = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan GroundStallTimeout = TimeSpan.FromSeconds(3);

    private DateTime _touchdownDeadline;
    private DateTime _lastProgress;
    private Vector3 _progressPosition;
    private bool _groundRetried;

    public VendorLandingPhase Phase { get; private set; }

    public void BeginFlight() => Phase = VendorLandingPhase.Flight;

    public void BeginTouchdown(DateTime now)
    {
        Phase = VendorLandingPhase.Touchdown;
        _touchdownDeadline = now + LandingTimeout;
    }

    public bool TouchdownTimedOut(DateTime now) => Phase == VendorLandingPhase.Touchdown && now >= _touchdownDeadline;

    public bool TryBeginGround(DateTime now, Vector3 position, bool airborne)
    {
        if (Phase != VendorLandingPhase.Touchdown || airborne || TouchdownTimedOut(now))
            return false;
        Phase = VendorLandingPhase.Ground;
        MarkProgress(now, position);
        return true;
    }

    public void MarkProgress(DateTime now, Vector3 position)
    {
        _progressPosition = position;
        _lastProgress = now;
    }

    public bool MovementStalled(DateTime now, Vector3 position)
    {
        if (Vector3.DistanceSquared(position, _progressPosition) >= 1f)
            MarkProgress(now, position);
        var timeout = Phase == VendorLandingPhase.Flight ? FlightStallTimeout : GroundStallTimeout;
        return now - _lastProgress >= timeout;
    }

    public bool TryRetryGround()
    {
        if (Phase != VendorLandingPhase.Ground || _groundRetried)
            return false;
        _groundRetried = true;
        return true;
    }

    public void Reset()
    {
        Phase = VendorLandingPhase.None;
        _groundRetried = false;
    }

    public static bool Reaches(List<Vector3> path, Vector3 target, float tolerance)
        => path.Count > 0 && Vector3.DistanceSquared(path[^1], target) <= tolerance * tolerance;

    public static async Task<VendorLandingPlan?> FindPlan(
        Vector3 player, Vector3 staging, IReadOnlyList<Vector3> candidates, float arrivalTolerance,
        Func<Vector3, bool, float, Task<Vector3?>> pointOnFloor,
        Func<Vector3, Vector3, bool, CancellationToken, Task<List<Vector3>>> pathfind,
        CancellationToken token, Action<string>? reportRejection = null)
    {
        foreach (var nominal in candidates)
        {
            token.ThrowIfCancellationRequested();
            var projected = await pointOnFloor(nominal + Vector3.UnitY * FloorProbeHeight, false, FloorProbeRadius);
            token.ThrowIfCancellationRequested();
            if (projected is not { } floor || !IsValidFloor(nominal, floor))
            {
                reportRejection?.Invoke(projected == null
                    ? $"Landing candidate {nominal}: PointOnFloor found no surface"
                    : $"Landing candidate {nominal}: projected floor {projected} exceeded the drift limits");
                continue;
            }

            var ground = await pathfind(floor, staging, false, token);
            token.ThrowIfCancellationRequested();
            if (!Reaches(ground, staging, arrivalTolerance))
            {
                reportRejection?.Invoke($"Landing candidate {nominal}: ground path from {floor} did not reach staging {staging} (end={DescribeEnd(ground)})");
                continue;
            }

            var flight = await pathfind(player, floor, true, token);
            token.ThrowIfCancellationRequested();
            if (Reaches(flight, floor, arrivalTolerance))
                return new(nominal, floor, flight, AtStaging: false);
            reportRejection?.Invoke($"Landing candidate {nominal}: flight path did not reach {floor} (end={DescribeEnd(flight)})");
        }

        // Staging has already been projected onto the mesh. A failed early-landing probe
        // does not invalidate it, and there is no precomputed ground leg to verify here.
        token.ThrowIfCancellationRequested();
        var stagingFlight = await pathfind(player, staging, true, token);
        token.ThrowIfCancellationRequested();
        if (Reaches(stagingFlight, staging, arrivalTolerance))
            return new(staging, staging, stagingFlight, AtStaging: true);
        reportRejection?.Invoke($"Staging fallback: flight path did not reach {staging} (end={DescribeEnd(stagingFlight)})");
        return null;
    }

    private static string DescribeEnd(List<Vector3> path) => path.Count == 0 ? "none" : path[^1].ToString();

    private static bool IsValidFloor(Vector3 nominal, Vector3 floor)
        => float.IsFinite(floor.X) && float.IsFinite(floor.Y) && float.IsFinite(floor.Z)
            && Vector2.DistanceSquared(new(nominal.X, nominal.Z), new(floor.X, floor.Z))
                <= FloorProbeRadius * FloorProbeRadius
            && floor.Y >= nominal.Y - MaximumFloorDrop && floor.Y <= nominal.Y + FloorProbeHeight;
}
