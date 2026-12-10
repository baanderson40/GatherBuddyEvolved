using System;
using System.Threading;

namespace GatherBuddy.Crafting;

internal sealed record CraftingRunStatus(Guid OperationId, string State, string Phase, string? Message,
    int Batch, int BatchCount, int CompletedBatches, long ConfirmedCrafts, long ExplicitSkips, int CurrentBatchRemaining,
    bool? AccountingCertain);

/// <summary>Public run identity outlives individual processors in a repeated list.</summary>
internal sealed class TrackedCraftingRun(Guid id)
{
    private CraftingRunStatus _status = new(id, "Queued", "Queued", null, 1, 1, 0, 0, 0, 0, null);
    private int _cancelRequested;
    private volatile bool _hasStarted;
    private long _confirmedCrafts;
    private long _skippedCrafts;
    private int _batchesCompleted;
    private int _batchCount = 1;
    private CraftingQueueProgress _current;

    public Guid Id { get; } = id;
    public CraftingRunStatus Status => Volatile.Read(ref _status);
    public bool CancelRequested => Volatile.Read(ref _cancelRequested) != 0;
    public bool IsTerminal => Status.AccountingCertain.HasValue;
    internal bool HasStarted => _hasStarted;
    internal void MarkStarted() => _hasStarted = true;
    public void RequestCancel() => Volatile.Write(ref _cancelRequested, 1);

    public void Observe(CraftingQueueProgress? progress, int batchCount, string state, string phase, string? message)
    {
        if (IsTerminal) return;
        if (progress.HasValue) _current = progress.Value;
        _batchCount = batchCount;
        Publish(state, phase, message, null);
    }

    public void CompleteBatch(CraftingQueueProgress progress)
    {
        _confirmedCrafts += progress.ConfirmedCrafts;
        _skippedCrafts += progress.ExplicitSkips;
        _batchesCompleted++;
        _current = default;
    }

    public void Finish(string state, string message, bool certain = true)
    {
        if (!IsTerminal) Publish(state, "Finished", message, certain);
    }

    private void Publish(string state, string phase, string? message, bool? certain)
        => Volatile.Write(ref _status, new(Id, state, phase, message,
            Math.Min(_batchesCompleted + 1, _batchCount), _batchCount, _batchesCompleted,
            _confirmedCrafts + _current.ConfirmedCrafts, _skippedCrafts + _current.ExplicitSkips,
            _current.RemainingCrafts, certain));
}
