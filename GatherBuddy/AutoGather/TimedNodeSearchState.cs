using System;
using System.Collections.Generic;
using System.Numerics;

namespace GatherBuddy.AutoGather;

internal sealed class TimedNodeSearchState
{
    public static readonly TimeSpan RescanInterval = TimeSpan.FromSeconds(30);
    internal static readonly TimeSpan ObservationDelay = TimeSpan.FromSeconds(2);
    internal const float ObservationDistance = 25f;

    private (uint Territory, uint Node, long Start, long End, int Weather)? _window;
    private DateTime _nextRescanAt = DateTime.MinValue;
    private readonly Dictionary<Vector3, DateTime> _observedSince = [];
    private readonly HashSet<Vector3> _confirmedPositions = [];

    public HashSet<Vector3> ExcludedPositions { get; } = [];
    public bool IsWaitingForRescan { get; private set; }
    public bool RescanAttempted { get; private set; }

    public void Reset()
    {
        _window = null;
        _nextRescanAt = DateTime.MinValue;
        IsWaitingForRescan = false;
        RescanAttempted = false;
        ExcludedPositions.Clear();
        _observedSince.Clear();
        _confirmedPositions.Clear();
    }

    public void SetWindow(uint territory, uint node, long start, long end, int weather = 0)
    {
        var window = (territory, node, start, end, weather);
        if (_window == window)
            return;

        Reset();
        _window = window;
    }

    public bool ObservePosition(Vector3 position, bool inRange, DateTime now)
    {
        if (!inRange)
        {
            _observedSince.Remove(position);
            return false;
        }

        if (_confirmedPositions.Contains(position))
            return false;
        if (_observedSince.TryAdd(position, now) || now - _observedSince[position] < ObservationDelay)
            return true;

        _confirmedPositions.Add(position);
        ExcludedPositions.Add(position);
        return false;
    }

    public void ClearObservations() => _observedSince.Clear();

    public void ObserveActivePosition(Vector3 position)
    {
        ClearObservations();
        _confirmedPositions.Remove(position);
        ExcludedPositions.Remove(position);
    }

    public bool CanSkipWindow(List<(uint Id, Vector3 Position)> positions, bool markerUnresolved, bool hasPendingApproach)
        => !markerUnresolved && !hasPendingApproach && positions.Count > 0
            && positions.TrueForAll(candidate => _confirmedPositions.Contains(candidate.Position));

    /// <summary>Returns true while exhausted candidates should remain excluded.</summary>
    public bool WaitOrBeginRescan(DateTime now)
    {
        if (RescanAttempted)
            return true;

        if (_nextRescanAt == DateTime.MinValue)
        {
            _nextRescanAt = now + RescanInterval;
            IsWaitingForRescan = true;
            return true;
        }

        if (now < _nextRescanAt)
        {
            IsWaitingForRescan = true;
            return true;
        }

        ExcludedPositions.Clear();
        ExcludedPositions.UnionWith(_confirmedPositions);
        ClearObservations();
        IsWaitingForRescan = false;
        RescanAttempted = true;
        return false;
    }
}
