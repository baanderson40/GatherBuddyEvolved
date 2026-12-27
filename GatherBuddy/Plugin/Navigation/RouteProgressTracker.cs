using System;
using System.Collections.Generic;
using System.Numerics;

namespace GatherBuddy.Plugin.Navigation;

/// <summary>
/// GBE-side progress through a waypoint list submitted to a provider that does not report its live waypoints
/// (MappingTheRealm). Remaining waypoints only shrink, like vnavmesh's follower, and are derived from the
/// player's real position: a waypoint counts as consumed when reached or passed.
/// </summary>
public sealed class RouteProgressTracker
{
    public const float GroundReachXZ = 1.0f;
    public const float GroundReachY  = 2.5f;
    public const float FlightReach   = 1.5f;
    public const float PassedWindow  = 4.0f;
    private const int  Lookahead     = 3;

    private readonly Vector3[] _points;
    private readonly bool      _fly;
    private          int       _next;

    public RouteProgressTracker(IReadOnlyList<Vector3> points, bool fly)
    {
        _points = new Vector3[points.Count];
        for (var i = 0; i < points.Count; i++)
            _points[i] = points[i];
        _fly = fly;
    }

    public int Total
        => _points.Length;

    public int NextIndex
        => _next;

    public int RemainingCount
        => _points.Length - _next;

    public List<Vector3> Remaining()
    {
        var list = new List<Vector3>(RemainingCount);
        for (var i = _next; i < _points.Length; i++)
            list.Add(_points[i]);
        return list;
    }

    public void Update(Vector3 player)
    {
        // Jump ahead when the player is already at a later waypoint (corner cut or replan by the follower).
        var last = Math.Min(_points.Length - 1, _next + Lookahead);
        for (var i = last; i >= _next; i--)
        {
            if (Reached(player, _points[i]))
            {
                _next = i + 1;
                break;
            }
        }

        while (_next < _points.Length && Passed(player, _next))
            _next++;
    }

    private bool Reached(Vector3 player, Vector3 point)
    {
        if (_fly)
            return Vector3.DistanceSquared(player, point) <= FlightReach * FlightReach;
        var dx = player.X - point.X;
        var dz = player.Z - point.Z;
        return dx * dx + dz * dz <= GroundReachXZ * GroundReachXZ && Math.Abs(player.Y - point.Y) <= GroundReachY;
    }

    /// <summary>Near the waypoint and already beyond it along the incoming leg.</summary>
    private bool Passed(Vector3 player, int index)
    {
        if (index == 0 || index >= _points.Length - 1)
            return false; // Never pass the start implicitly, and the final point must be reached.
        var target   = _points[index];
        var incoming = target - _points[index - 1];
        var offset   = player - target;
        if (!_fly)
        {
            incoming.Y = 0;
            offset.Y   = 0;
        }

        if (incoming.LengthSquared() < 1e-4f || offset.LengthSquared() > PassedWindow * PassedWindow)
            return false;
        return Vector3.Dot(offset, incoming) > 0;
    }
}
