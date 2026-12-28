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
}
