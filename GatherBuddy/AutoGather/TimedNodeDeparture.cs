using System.Collections.Generic;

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

/// <summary>
/// Earliest future moment any viable timed-node candidate changes state (opens or becomes eligible after the delay),
/// across every candidate, including ones that lose the current ranking. Times are milliseconds.
/// </summary>
public sealed class TimedNodeWakeup
{
    private long _at;

    public long At => _at;

    public void Reset() => _at = 0;

    public void Consider(long atMs, long nowMs)
    {
        if (atMs > nowMs && (_at == 0 || atMs < _at))
            _at = atMs;
    }

    public bool IsDue(long nowMs) => _at != 0 && nowMs >= _at;
}

/// <summary>Reports each timed-node window once when it actually opens, or once when first seen already open.</summary>
public sealed class TimedNodeOpenTracker<TKey, TInfo> where TKey : notnull
{
    private readonly Dictionary<TKey, (long OpenMs, TInfo Info)> _pending = [];
    private readonly HashSet<TKey> _seen = [];

    /// <summary>Returns true when the window was first seen after it had already opened (log it now).</summary>
    public bool Track(TKey key, TInfo info, long openMs, long nowMs)
    {
        if (!_seen.Add(key))
            return false;
        if (_seen.Count > 2000)
        {
            _seen.Clear();
            _seen.Add(key);
        }
        if (openMs <= nowMs)
            return true;
        _pending[key] = (openMs, info);
        return false;
    }

    public List<(TKey Key, TInfo Info, long OpenMs)> TakeOpened(long nowMs)
    {
        var opened = new List<(TKey, TInfo, long)>();
        foreach (var (key, value) in _pending)
            if (value.OpenMs <= nowMs)
                opened.Add((key, value.Info, value.OpenMs));
        foreach (var entry in opened)
            _pending.Remove(entry.Item1);
        return opened;
    }
}
