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

    /// <summary>Flight when GBE would fly; a ground mount when already mounted or GBE would mount for the distance; else walking.</summary>
    public static global::GatherBuddy.Plugin.Navigation.NativeApproachMovement ChooseNativeMovement(bool shouldFly, bool mounted, bool wouldMount)
        => shouldFly ? global::GatherBuddy.Plugin.Navigation.NativeApproachMovement.Fly
         : mounted || wouldMount ? global::GatherBuddy.Plugin.Navigation.NativeApproachMovement.Mount
         : global::GatherBuddy.Plugin.Navigation.NativeApproachMovement.Walk;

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


/// <summary>
/// Detects a MappingTheRealm interaction approach that keeps moving without getting anywhere. Progress means reaching a position at
/// least <see cref="ProgressDistance"/> (3D) from every area this operation already visited, so walking back and forth between the
/// same spots or repeated standing jumps that land where they started do not reset the clock (Coerthas Western Highlands node
/// 31317: four jumps in 20 s, all landing within 0.2 y). Samples taken mid-jump or during a mount transition are ignored.
/// </summary>
internal sealed class NativeApproachStallTracker
{
    public const float ProgressDistance = 1f;
    public const int MaxAnchors = 256;
    public static readonly System.TimeSpan StallTime = System.TimeSpan.FromSeconds(10);

    private readonly List<Vector3> _anchors = [];
    private System.DateTime _lastProgress;

    public bool Started => _anchors.Count > 0;

    /// <summary>The most recent position that counted as progress.</summary>
    public Vector3 LastProgressPosition => _anchors.Count > 0 ? _anchors[^1] : default;

    public System.TimeSpan SinceProgress(System.DateTime now)
        => Started ? now - _lastProgress : System.TimeSpan.Zero;

    public void Reset()
        => _anchors.Clear();

    /// <summary>Samples the player; true once no progress was made for <see cref="StallTime"/>. The first sample starts the clock.</summary>
    /// <param name="transitioning">Mid-jump or mounting: the position is not sampled, but the clock keeps running.</param>
    public bool Update(System.DateTime now, Vector3 position, bool transitioning)
    {
        if (!Started)
        {
            if (transitioning)
                return false;
            _anchors.Add(position);
            _lastProgress = now;
            return false;
        }

        if (!transitioning && IsNewArea(position))
        {
            if (_anchors.Count >= MaxAnchors)
                _anchors.RemoveAt(0);
            _anchors.Add(position);
            _lastProgress = now;
        }

        return now - _lastProgress >= StallTime;
    }

    private bool IsNewArea(Vector3 position)
    {
        foreach (var anchor in _anchors)
            if (Vector3.DistanceSquared(anchor, position) < ProgressDistance * ProgressDistance)
                return false;
        return true;
    }
}

internal enum PostStallLandingStep
{
    /// <summary>Grounded at this node (or the recovery no longer applies): the regular flow opens the node.</summary>
    Done,
    /// <summary>Flying out of interaction range: route to a landable ground point beside the node (coordinate approach).</summary>
    StartLanding,
    /// <summary>A landing route, a forced landing or a jump/mount transition is still in progress: do not open the node yet.</summary>
    Wait,
    /// <summary>Flying in interaction range, or the landing route ended / timed out still airborne: land where the player is
    /// (falls back to Advanced Unstuck).</summary>
    ForceLand,
}

internal enum PostStallLandingStage
{
    /// <summary>Stall recovery chosen but nothing issued yet.</summary>
    Pending,
    /// <summary>Coordinate landing route issued.</summary>
    Routing,
    /// <summary>Forced landing issued.</summary>
    Forced,
}

/// <summary>
/// After GBE stops a stalled MappingTheRealm node approach while airborne, the node must not be opened in the air or mid-jump
/// ("Unable to execute command while in flight" at node 31319, "... while jumping" at node 31317, Coerthas Western Highlands).
/// Hovering in interaction range lands in place; out of range keeps the coordinate approach so it can get around the obstacle.
/// </summary>
internal static class PostStallLandingRules
{
    /// <summary>A landing route or forced landing that has not grounded the player by then moves on.</summary>
    public static readonly System.TimeSpan LandingTimeout = System.TimeSpan.FromSeconds(15);
    /// <summary>A pending recovery older than this is stale (AutoGather stopped or moved on) and is dropped.</summary>
    public static readonly System.TimeSpan StaleAfter = System.TimeSpan.FromSeconds(60);

    /// <param name="stageElapsed">Time since the current stage started (stall for <see cref="PostStallLandingStage.Pending"/>).</param>
    public static PostStallLandingStep Next(bool sameNode, bool inFlight, bool transitioning, bool inInteractionRange,
        PostStallLandingStage stage, bool pathing, System.TimeSpan stageElapsed)
    {
        if (!sameNode || stageElapsed >= StaleAfter)
            return PostStallLandingStep.Done;
        if (transitioning)
            return PostStallLandingStep.Wait; // InFlight can clear before Jumping does.
        if (!inFlight)
            return PostStallLandingStep.Done;
        return stage switch
        {
            PostStallLandingStage.Pending => inInteractionRange ? PostStallLandingStep.ForceLand : PostStallLandingStep.StartLanding,
            PostStallLandingStage.Routing => pathing && stageElapsed < LandingTimeout ? PostStallLandingStep.Wait : PostStallLandingStep.ForceLand,
            _                             => stageElapsed < LandingTimeout ? PostStallLandingStep.Wait : PostStallLandingStep.Done,
        };
    }
}

/// <summary>Last check on the frame that sends the node interaction.</summary>
internal static class NodeInteractionGuard
{
    /// <summary>The game rejects interaction mid-jump ("Unable to execute command while jumping") and with a vanished node.</summary>
    public static bool CanOpen(bool targetable, bool jumping)
        => targetable && !jumping;

    /// <summary>
    /// After an explicit MTR landing failure, opening also needs the player grounded and in the game's interaction range: node 31359
    /// was 0.15 yalms away and in range but still flying ("Unable to execute command while in flight"). Other approaches may still
    /// open from flight (the <c>No complete flight path</c> fallback relies on it).
    /// </summary>
    public static bool CanOpen(bool targetable, bool jumping, bool landingRequired, bool grounded, bool inInteractionRange)
        => CanOpen(targetable, jumping) && (!landingRequired || grounded && inInteractionRange);
}

internal enum LandingRequirementStep
{
    /// <summary>Grounded and in range: open the node (the final guard rechecks on the send frame).</summary>
    Open,
    /// <summary>Grounded but out of range: drop the requirement and continue the coordinate approach.</summary>
    Approach,
    /// <summary>Jump or mount transition: wait.</summary>
    Wait,
    /// <summary>Still airborne after landing recovery: never open in flight; skip the spawn for now.</summary>
    Skip,
}

/// <summary>Recovery after MappingTheRealm explicitly failed to land beside a node.</summary>
internal static class LandingFailureRules
{
    /// <summary>
    /// MTR route failures that mean the character never reached the ground beside the interactable (node 31359, Churning Mists).
    /// <c>No complete flight path</c> is not one: that fallback opens nodes from flight successfully.
    /// </summary>
    public static bool IsLandingFailure(string? failure)
        => !string.IsNullOrEmpty(failure)
        && (failure.Contains("interaction descent stalled and no reachable alternate landing spot", System.StringComparison.Ordinal)
         || failure.Contains("remained airborne just below the verified landing surface", System.StringComparison.Ordinal));

    /// <summary>Decision once the landing recovery has finished (or never started because the player was already grounded).</summary>
    public static LandingRequirementStep Next(bool inFlight, bool transitioning, bool inInteractionRange)
        => transitioning ? LandingRequirementStep.Wait
         : inFlight      ? LandingRequirementStep.Skip
         : inInteractionRange ? LandingRequirementStep.Open
         : LandingRequirementStep.Approach;
}
