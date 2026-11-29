using System;

namespace GatherBuddy.Crafting;

internal enum RetainerWorldAdmission { Waiting, NeedsReturn, Ready, Failed }

/// <summary>One explicit world return per restock, independent of location travel.</summary>
internal sealed class RetainerHomeWorldGate(ulong character)
{
    private TimeSpan? _started, _submitted, _stableSince;
    private uint _destination;
    private bool _settled;
    internal string? Error { get; private set; }
    internal bool Pending => _submitted.HasValue && !_settled && Error == null;

    internal static bool IsHome(uint home, uint current) => home != 0 && current == home;

    internal RetainerWorldAdmission Observe(TimeSpan now, ulong currentCharacter, uint home, uint current,
        bool ready, bool busy)
    {
        if (Error != null) return RetainerWorldAdmission.Failed;
        if (currentCharacter != 0 && character != currentCharacter)
            return Fail("Character changed during retainer world admission. Restart the queue.");
        _started ??= now;
        if (Pending && now - _submitted!.Value >= TimeSpan.FromMinutes(5))
            return Fail("Lifestream did not settle on the home world within five minutes. Inspect travel and restart.");
        if (_destination != 0 && home != 0 && home != _destination)
            return Fail("Home world changed during retainer world return. Restart the queue.");
        if (currentCharacter == 0 || home == 0 || current == 0 || !ready || busy)
        {
            _stableSince = null;
            if (!Pending && now - _started.Value >= TimeSpan.FromMinutes(2))
                return Fail("Player/world readiness did not settle for retainer restock. Restart the queue.");
            return RetainerWorldAdmission.Waiting;
        }
        if (!IsHome(home, current))
        {
            _stableSince = null;
            if (_settled) return Fail("Player left the home world after retainer world return. Restart the queue.");
            return Pending ? RetainerWorldAdmission.Waiting : RetainerWorldAdmission.NeedsReturn;
        }
        _started = now;
        if (!Pending) return RetainerWorldAdmission.Ready;
        _stableSince ??= now;
        if (now - _stableSince.Value < TimeSpan.FromSeconds(2)) return RetainerWorldAdmission.Waiting;
        _settled = true;
        return RetainerWorldAdmission.Ready;
    }

    internal bool TrySubmit(TimeSpan now, uint home)
    {
        if (_submitted.HasValue || Error != null || home == 0) return false;
        _submitted = now;
        _destination = home;
        return true;
    }

    internal RetainerWorldAdmission Fail(string reason)
    {
        Error ??= reason;
        return RetainerWorldAdmission.Failed;
    }
}
