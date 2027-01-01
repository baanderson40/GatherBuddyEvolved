using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;

namespace GatherBuddy.Crafting;

public enum PlayerInventoryAvailability { Ready, Transitioning, Unavailable }
public enum InventoryRecoveryResult { Waiting, Ready, TimedOut, Cancelled }
internal enum FolderInventoryCheck { Verified, Unreadable, Missing }

internal sealed class QueuedCraftInventoryPoll(ulong characterId)
{
    internal const int IntervalMs = 1000;
    private long? _nextPoll;
    private bool _finished;

    internal bool IsOwner(ulong currentCharacterId) => characterId != 0 && currentCharacterId == characterId;

    internal bool TryClaim(long now, ulong currentCharacterId, bool cancelled, Func<bool> canStart)
    {
        _finished |= cancelled;
        if (_finished || !IsOwner(currentCharacterId) || now < _nextPoll) return false;
        _nextPoll = now + IntervalMs;
        return _finished = canStart();
    }
}

internal static class FolderHandoffRetry
{
    internal static bool IsDue(long now, long? retryAt) => retryAt is { } retry && now >= retry;

    internal static bool CanCheck(long now, bool blocked, long? retryAt) => !blocked || IsDue(now, retryAt);
}

internal enum FolderStartRetryDecision { NotDue, Deferred, Scheduled, Exhausted }

/// <summary>
/// Next repeat/list start blocked by an AutoRetainer handoff or its cleanup: attempts now, 10 s later, then 20 s after that.
/// A due attempt while AutoRetainer still owns the game is deferred (rechecked each poll) without consuming an attempt.
/// Early checks from other polls are not attempts. A successful start, a new repeat or a manual Resume resets it.
/// </summary>
internal sealed class FolderStartRetryGate
{
    internal static readonly long[] RetryDelaysMs = [10_000, 20_000];
    internal static int MaxAttempts => RetryDelaysMs.Length + 1;
    internal int Attempts { get; private set; }
    internal long? NextAttemptAt { get; private set; }
    internal bool Deferring { get; private set; }
    internal bool Waiting => NextAttemptAt.HasValue;
    private bool _deferralLogged;

    internal bool Due(long now) => NextAttemptAt is not { } at || now >= at;

    /// <param name="ownsGame">AutoRetainer currently controls the game (yielded pass, return or cleanup).</param>
    /// <param name="logDeferral">True only for the first deferral of the current wait.</param>
    internal FolderStartRetryDecision Blocked(long now, bool ownsGame, out bool logDeferral)
    {
        logDeferral = false;
        if (!Due(now)) return FolderStartRetryDecision.NotDue;
        if (ownsGame)
        {
            logDeferral = !_deferralLogged;
            _deferralLogged = Deferring = true;
            NextAttemptAt = now + QueuedCraftInventoryPoll.IntervalMs;
            return FolderStartRetryDecision.Deferred;
        }
        Deferring = _deferralLogged = false;
        Attempts++;
        if (Attempts >= MaxAttempts)
        {
            NextAttemptAt = null;
            return FolderStartRetryDecision.Exhausted;
        }
        NextAttemptAt = now + RetryDelaysMs[Attempts - 1];
        return FolderStartRetryDecision.Scheduled;
    }

    internal void Reset()
    {
        Attempts = 0;
        NextAttemptAt = null;
        Deferring = _deferralLogged = false;
    }

    internal static string WaitingStatus(long remainingMs, bool deferring)
        => deferring
            ? "Waiting for AutoRetainer to settle. Retrying when it finishes."
            : $"Waiting for AutoRetainer to settle. Retrying in {Math.Max(1, (remainingMs + 999) / 1000)}s.";
}

/// <summary>Only observed non-transition recovery time consumes the timeout. No native side effects.</summary>
public sealed class InventoryRecovery
{
    public static readonly TimeSpan Timeout = TimeSpan.FromSeconds(30);
    public static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(500);
    private TimeSpan _last;
    private TimeSpan _nextPoll;
    private TimeSpan _elapsed;
    private PlayerInventoryAvailability _previous = PlayerInventoryAvailability.Transitioning;
    private bool _paused;
    private bool _cancelled;

    public InventoryRecovery(TimeSpan now) { _last = now; _nextPoll = now; }
    public InventoryRecoveryResult Tick(TimeSpan now, PlayerInventoryAvailability availability)
    {
        if (_cancelled) return InventoryRecoveryResult.Cancelled;
        var delta = now > _last ? now - _last : TimeSpan.Zero;
        _last = now;
        if (_paused) return InventoryRecoveryResult.Waiting;
        if (availability != PlayerInventoryAvailability.Transitioning && _previous == PlayerInventoryAvailability.Unavailable)
            _elapsed += delta;
        _previous = availability;
        if (availability == PlayerInventoryAvailability.Ready && now >= _nextPoll)
        {
            _nextPoll = now + PollInterval;
            return InventoryRecoveryResult.Ready;
        }
        if (availability != PlayerInventoryAvailability.Transitioning && _elapsed >= Timeout)
            return InventoryRecoveryResult.TimedOut;
        return InventoryRecoveryResult.Waiting;
    }
    public void Pause(TimeSpan now) { _paused = true; _last = now; }
    public void Resume(TimeSpan now) { _paused = false; _last = now; _previous = PlayerInventoryAvailability.Transitioning; }
    public void Cancel() => _cancelled = true;
}

public enum GatherHandoffDecision { WaitForInventory, ContinueGathering, PauseGathering, ReadyToCraft }
public static class GatherHandoff
{
    public static GatherHandoffDecision Evaluate(PlayerInventoryAvailability availability, bool targetsKnown,
        bool targetsSatisfied, bool gatheringEnabled)
        => availability != PlayerInventoryAvailability.Ready ? GatherHandoffDecision.WaitForInventory
            : !targetsKnown ? GatherHandoffDecision.PauseGathering
            : targetsSatisfied ? GatherHandoffDecision.ReadyToCraft
            : gatheringEnabled ? GatherHandoffDecision.ContinueGathering : GatherHandoffDecision.PauseGathering;
}

/// <summary>Independent of the temporary list's lifetime; only an explicit new stage replaces this snapshot.</summary>
public sealed class RetainedGatherTargets(IDictionary<uint, uint> targets)
    : ReadOnlyDictionary<uint, uint>(new Dictionary<uint, uint>(targets))
{
    public bool SatisfiedBy(IReadOnlyDictionary<uint, AcquisitionInventory> inventory)
        => this.All(p => inventory.TryGetValue(p.Key, out var owned) && owned.NQ >= p.Value);
}
