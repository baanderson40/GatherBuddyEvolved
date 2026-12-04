using System;

namespace GatherBuddy.Marketboard;

internal sealed class MarketboardCleanupWindow(string name)
{
    internal static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan Stability = TimeSpan.FromMilliseconds(300);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(1);
    internal const int MaxAttempts = 3;

    private TimeSpan? _stableSince;
    private TimeSpan _lastAttempt;
    private nint _address;
    private bool _ready;

    public string Name { get; } = name;
    public int Attempts { get; private set; }
    public bool Visible => _address != 0;

    public void Observe(TimeSpan now, nint visibleAddress, bool ready)
    {
        if (!_stableSince.HasValue || _address != visibleAddress || _ready != ready)
            _stableSince = now;
        _address = visibleAddress;
        _ready = ready;
    }

    public bool IsStablyClosed(TimeSpan now) => !Visible && IsStable(now);
    public bool Matches(nint address) => _address == address;
    public bool CanClose(TimeSpan now) => Visible && _ready && IsStable(now)
        && Attempts < MaxAttempts && (Attempts == 0 || now - _lastAttempt >= RetryInterval);
    public bool Exhausted(TimeSpan now) => Visible && IsStable(now)
        && Attempts == MaxAttempts && now - _lastAttempt >= RetryInterval;

    public void RecordAttempt(TimeSpan now)
    {
        Attempts++;
        _lastAttempt = now;
    }

    private bool IsStable(TimeSpan now) => _stableSince is { } since && now - since >= Stability;
}
