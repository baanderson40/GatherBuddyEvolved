namespace GatherBuddy.AutoGather;

// Pure rule for the "timed node departure delay" setting. Times are server milliseconds.
// Auto Gather compares windows against server time plus the precognition offset, so the shifted start
// includes that offset: the node becomes eligible once real time reaches open time + delay.
public static class TimedNodeDeparture
{
    public const long MillisecondsPerSecond = 1000;

    // Returns false when the delay runs past the end of the window (that spawn is skipped).
    public static bool TryShiftStart(long startMs, long endMs, int delaySeconds, int precogSeconds, out long shiftedStartMs)
    {
        shiftedStartMs = startMs;
        if (delaySeconds <= 0)
            return true;

        shiftedStartMs = startMs + (delaySeconds + (long)precogSeconds) * MillisecondsPerSecond;
        return shiftedStartMs < endMs;
    }
}
