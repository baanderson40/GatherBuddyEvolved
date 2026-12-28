namespace GatherBuddy.Plugin.Navigation;

/// <summary>
/// Arrival rule for MappingTheRealm interaction approaches. The game's own interaction check is authoritative: geometric distance
/// is neither required (MTR may stop farther than GBE's legacy 5-yalm window, e.g. 6.31 yalms from a counter vendor) nor sufficient.
/// </summary>
public static class NativeApproachRules
{
    /// <param name="targetable">The live object is still targetable.</param>
    /// <param name="liveObjectId">GameObjectId of the object found now.</param>
    /// <param name="expectedObjectId">GameObjectId of the object the approach was issued for.</param>
    /// <param name="grounded">The player is on the ground (not flying, jumping, diving or between areas).</param>
    /// <param name="nativeResult">EventFramework interaction check: 1 in range, 0 not, -1 unavailable.</param>
    public static bool IsReady(bool targetable, ulong liveObjectId, ulong expectedObjectId, bool grounded, int nativeResult)
        => targetable
        && liveObjectId != 0
        && liveObjectId == expectedObjectId
        && grounded
        && nativeResult > 0;

    /// <summary>
    /// Whether a settled approach spends a retry. A stop GBE did not request for this approach (an AutoRetainer handoff or another
    /// caller stopping navigation) is an interruption, not a pathing failure; GBE's own stall or timeout stop still counts.
    /// </summary>
    public static bool CountsAsAttempt(NativeMoveOutcome outcome, bool stoppedByApproach)
        => outcome != NativeMoveOutcome.Stopped || stoppedByApproach;

    /// <summary>
    /// A searched ground path is handed to MappingTheRealm's own <c>MoveTo</c> (plans and follows inside MTR, so planned jumps are
    /// kept) instead of <c>MoveAlongPath</c>, which follows plain points and drops them. Only for ground legs whose caller cares about
    /// the endpoint, not the exact points, and only when MTR registers <c>MoveTo</c> and has jumps ready in this zone.
    /// </summary>
    public static bool UseNativeGroundMoveTo(bool mappingTheRealm, bool moveToRegistered, bool jumpsReady, bool fly, int waypointCount)
        => mappingTheRealm && moveToRegistered && jumpsReady && !fly && waypointCount > 0;

    /// <summary>
    /// MappingTheRealm is moving the character for someone else: a route owned by another caller (a /mtr travel route, another
    /// plugin), or local movement with no route at all (<c>/mtr moveto</c>, <c>movetarget</c>, <c>flyflag</c>...) while GBE owns
    /// no movement of its own (<paramref name="ownMovementActive"/>: running, planning or still settling).
    /// </summary>
    public static bool IsForeignMovement(bool pathing, bool pathingForCaller, bool moving, bool ownMovementActive)
        => pathing ? !pathingForCaller : moving && !pathingForCaller && !ownMovementActive;
}
