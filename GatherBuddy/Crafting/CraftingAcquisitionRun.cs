using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

/// <summary>Fresh ownership per retry, but one immutable policy's spending scope per crafting run.</summary>
public sealed class CraftingAcquisitionRun
{
    private Dictionary<uint, ulong> _spent = new();
    private readonly HashSet<Guid> _accountedSessions = new();
    private Guid? _gemstoneSession;
    public Guid RunId { get; } = Guid.NewGuid();
    public Guid SessionId { get; private set; }
    public CraftingAcquisitionRun() => SessionId = RunId;
    public Dictionary<uint, ulong> SpendingSnapshot() => _spent.ToDictionary();
    public bool OwnsSession(Guid session) => session == SessionId || session == _gemstoneSession;
    public void RegisterGemstoneSession(Guid session)
    {
        if (session == Guid.Empty || session == SessionId || _gemstoneSession is { } current && current != session)
            throw new InvalidOperationException("Invalid follow-up gemstone batch session.");
        _gemstoneSession = session;
    }

    public void Observe(TransientVendorResult? result)
    {
        if (result == null || !OwnsSession(result.SessionId) || _accountedSessions.Contains(result.SessionId)) return;
        if (!result.AccountingCertain || !result.CleanupSucceeded)
            throw new InvalidOperationException("Prior purchase accounting or cleanup remains uncertain; acquisition retry is unsafe.");
        var next = _spent.ToDictionary();
        foreach (var (currency, amount) in result.SettledSpending)
            next[currency] = checked(next.GetValueOrDefault(currency) + amount);
        _spent = next;
        _accountedSessions.Add(result.SessionId);
    }

    public void Retry(TransientVendorResult? previousResult)
    {
        Observe(previousResult);
        SessionId = Guid.NewGuid();
        _gemstoneSession = null;
    }
}
