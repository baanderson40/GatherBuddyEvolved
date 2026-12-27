using System.Collections.Generic;
using System.Numerics;

namespace GatherBuddy.AutoGather;

internal static class GatherNodeApproachRules
{
    public const float HorizontalInteractionLimit = 3.5f;
    public const float VerticalInteractionLimit = 3f;

    public static bool IsWithinInteractionRange(Vector3 node, Vector3 player)
        => Vector2.DistanceSquared(new Vector2(node.X, node.Z), new Vector2(player.X, player.Z))
            < HorizontalInteractionLimit * HorizontalInteractionLimit
            && System.Math.Abs(node.Y - player.Y) < VerticalInteractionLimit;

    /// <summary>Player movement below this between attempts counts as the same start for a native node approach.</summary>
    public const float NativeRetrySameStartDistance = 5f;

    /// <summary>
    /// MappingTheRealm reports <c>No complete flight path</c> when no flight route reaches the node from the current start. Retrying
    /// from the same start (and the same node) fails identically, so the coordinate approach takes over right away.
    /// </summary>
    public static bool ShouldSkipNativeRetry(string? failure, Vector3 attemptStart, Vector3 player)
        => failure != null
            && failure.Contains("No complete flight path", System.StringComparison.Ordinal)
            && Vector3.Distance(attemptStart, player) < NativeRetrySameStartDistance;

    public static bool IsPathEndpointReachable(Vector3 node, Vector3 endpoint)
        => IsWithinInteractionRange(node, endpoint);

    /// <summary>
    /// MappingTheRealm rejects route endpoints that are not on its mesh (a flight landing must be within 0.5 m of ground mesh), while a
    /// gathering node's coordinate usually floats beside the rock. Use the nearest ground mesh point when it still allows interaction.
    /// </summary>
    public static bool TryGetLandableEndpoint(Vector3 node, Vector3? meshPoint, out Vector3 endpoint)
    {
        if (meshPoint is { } point && IsWithinInteractionRange(node, point))
        {
            endpoint = point;
            return true;
        }

        endpoint = node;
        return false;
    }

    public const int   MaxLandingCandidates      = 3;
    public const float LandingCandidateSeparation = 1f;

    /// <summary>
    /// Ordered route endpoints for one node: <paramref name="preferred"/> first (configured offset or nearest ground mesh), then
    /// distinct mesh projections that still allow interaction, closest to the player first. At most <see cref="MaxLandingCandidates"/>.
    /// </summary>
    public static Vector3[] SelectLandingCandidates(Vector3 node, Vector3 preferred, IEnumerable<Vector3?> projections, Vector3 player)
    {
        var result = new List<Vector3>(MaxLandingCandidates) { preferred };
        var extra  = new List<Vector3>();
        foreach (var projection in projections)
        {
            if (projection is { } point && IsWithinInteractionRange(node, point))
                extra.Add(point);
        }

        extra.Sort((a, b) => Vector3.DistanceSquared(a, player).CompareTo(Vector3.DistanceSquared(b, player)));
        foreach (var point in extra)
        {
            if (result.Count >= MaxLandingCandidates)
                break;
            var distinct = true;
            foreach (var existing in result)
            {
                if (Vector3.DistanceSquared(existing, point) < LandingCandidateSeparation * LandingCandidateSeparation)
                {
                    distinct = false;
                    break;
                }
            }

            if (distinct)
                result.Add(point);
        }

        return result.ToArray();
    }

    public static bool TryGetCombinedPathGroundEndpoint(IReadOnlyList<Vector3> path, out Vector3 endpoint)
    {
        if (path.Count < 2)
        {
            endpoint = default;
            return false;
        }

        endpoint = path[^2]; // FindCombinedPath appends landingWP as metadata.
        return true;
    }
}

/// <summary>Consecutive "no path at all" results for one gathering spawn. A spawn that keeps failing is put on cooldown instead of
/// looping path searches and Advanced Unstuck forever.</summary>
internal sealed class RepeatedPathFailureTracker
{
    public const int Limit = 3;
    private (uint NodeId, Vector3 Destination) _key;
    private int _count;

    public int Count => _count;

    /// <summary>Records a failure; true when <see cref="Limit"/> consecutive failures for the same spawn are reached (then resets).</summary>
    public bool RecordFailure(uint nodeId, Vector3 destination)
    {
        if (_key != (nodeId, destination))
        {
            _key   = (nodeId, destination);
            _count = 0;
        }

        if (++_count < Limit)
            return false;
        Reset();
        return true;
    }

    public void Reset()
    {
        _key   = default;
        _count = 0;
    }
}

