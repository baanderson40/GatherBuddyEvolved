using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class InventoryRecoveryTests
{
    private static TimeSpan S(double seconds) => TimeSpan.FromSeconds(seconds);

    [Fact]
    public void QueuedStartWaitsWithoutPlanningAndClaimsReadinessOnlyOnce()
    {
        var poll = new QueuedCraftInventoryPoll(41);
        var ready = false;
        var checks = 0;
        bool InventoryReady()
        {
            checks++;
            return ready;
        }

        Assert.False(poll.TryClaim(0, 41, false, InventoryReady));
        ready = true;
        Assert.False(poll.TryClaim(999, 41, false, InventoryReady));
        Assert.True(poll.TryClaim(1000, 41, false, InventoryReady));
        Assert.False(poll.TryClaim(2000, 41, false, InventoryReady));
        Assert.Equal(2, checks);
    }

    [Fact]
    public void QueuedStartDoesNotReadInventoryForAnotherCharacterOrAfterCancellation()
    {
        var poll = new QueuedCraftInventoryPoll(41);
        Assert.False(poll.TryClaim(0, 41, false, () => false));
        Assert.False(poll.TryClaim(1000, 42, false, () => throw new InvalidOperationException()));
        Assert.False(poll.TryClaim(2000, 0, false, () => throw new InvalidOperationException()));
        Assert.False(poll.TryClaim(3000, 41, true, () => throw new InvalidOperationException()));
        Assert.False(poll.TryClaim(4000, 41, false, () => throw new InvalidOperationException()));
    }

    [Fact]
    public void CompletedBatchRechecksAfterTemporaryWaitButNotAfterConfirmedShortage()
    {
        Assert.True(FolderHandoffRetry.CanCheck(0, blocked: false, retryAt: null));
        Assert.False(FolderHandoffRetry.CanCheck(999, blocked: true, retryAt: 1000));
        Assert.True(FolderHandoffRetry.CanCheck(1000, blocked: true, retryAt: 1000));
        Assert.False(FolderHandoffRetry.CanCheck(10000, blocked: true, retryAt: null));
        Assert.True(FolderHandoffRetry.CanCheck(10000, blocked: false, retryAt: null));
    }

    [Fact]
    public void NextRepeatBlockedBySettlingAutoRetainerStartsExactlyOnceOnRetry()
    {
        // Logged race: batch 1 cleanup tries run 2 at t=0 while the AR handoff settles 32 ms later.
        var gate = new FolderStartRetryGate();
        var arSettledAt = 32L;
        long? retryAt = null;
        var starts = 0;
        for (long t = 0; t <= 60_000; t += 16)
        {
            if (t > 0 && (retryAt is not { } at || t < at)) continue;
            if (t < arSettledAt)
            {
                Assert.Equal(FolderStartRetryDecision.Scheduled, gate.Blocked(t, ownsGame: false, out _));
                retryAt = gate.NextAttemptAt;
                continue;
            }
            starts++;
            gate.Reset();
            retryAt = null;
        }
        Assert.Equal(1, starts);
        Assert.False(gate.Waiting);
    }

    [Fact]
    public void AutoRetainerStartRetryUsesMarketBoardScheduleAndExhaustsAfterThreeAttempts()
    {
        var gate = new FolderStartRetryGate();
        Assert.Equal(3, FolderStartRetryGate.MaxAttempts);
        Assert.Equal(FolderStartRetryDecision.Scheduled, gate.Blocked(0, false, out _));
        Assert.Equal(10_000, gate.NextAttemptAt);
        // A 1 s inventory/interaction poll reaching the check early is not an attempt.
        Assert.Equal(FolderStartRetryDecision.NotDue, gate.Blocked(1_000, false, out _));
        Assert.Equal(1, gate.Attempts);
        Assert.Equal(FolderStartRetryDecision.Scheduled, gate.Blocked(10_000, false, out _));
        Assert.Equal(30_000, gate.NextAttemptAt);
        Assert.Equal(FolderStartRetryDecision.Exhausted, gate.Blocked(30_000, false, out _));
        Assert.Equal(3, gate.Attempts);
        Assert.False(gate.Waiting);
        // Manual Resume resets and retries immediately.
        gate.Reset();
        Assert.True(gate.Due(30_001));
        Assert.Equal(0, gate.Attempts);
    }

    [Fact]
    public void AutoRetainerStartRetryDefersWhileArOwnsTheGameWithoutConsumingAnAttempt()
    {
        var gate = new FolderStartRetryGate();
        Assert.Equal(FolderStartRetryDecision.Scheduled, gate.Blocked(0, false, out _));
        Assert.Equal(FolderStartRetryDecision.Deferred, gate.Blocked(10_000, true, out var first));
        Assert.True(first);
        Assert.True(gate.Deferring);
        Assert.Equal(11_000, gate.NextAttemptAt);
        Assert.Equal(FolderStartRetryDecision.Deferred, gate.Blocked(11_000, true, out var second));
        Assert.False(second); // logged once
        Assert.Equal(1, gate.Attempts);
        Assert.Equal(FolderStartRetryDecision.Scheduled, gate.Blocked(200_000, false, out _));
        Assert.Equal(2, gate.Attempts);
        Assert.False(gate.Deferring);
        Assert.Equal(220_000, gate.NextAttemptAt);
    }

    [Fact]
    public void AutoRetainerStartRetryStatusCountsDown()
    {
        Assert.Equal("Waiting for AutoRetainer to settle. Retrying in 10s.", FolderStartRetryGate.WaitingStatus(10_000, false));
        Assert.Equal("Waiting for AutoRetainer to settle. Retrying in 10s.", FolderStartRetryGate.WaitingStatus(9_001, false));
        Assert.Equal("Waiting for AutoRetainer to settle. Retrying in 1s.", FolderStartRetryGate.WaitingStatus(-50, false));
        Assert.Equal("Waiting for AutoRetainer to settle. Retrying when it finishes.", FolderStartRetryGate.WaitingStatus(500, true));
    }

    [Fact]
    public void FolderReservationDistinguishesUnreadableFromMissingAndVerified()
    {
        var inventory = new CraftingFolderInventory();
        Assert.True(inventory.TryReserve(10, 3, 3, default, new(1, 2)));
        inventory.ReserveCollectables(20, 4);

        Assert.Equal(FolderInventoryCheck.Unreadable, inventory.CheckItem(10, null, out _));
        Assert.Equal(FolderInventoryCheck.Unreadable, inventory.CheckCollectables(20, null, out _));
        Assert.Equal(FolderInventoryCheck.Missing, inventory.CheckItem(10, new(3, 1), out var materialShortage));
        Assert.Equal(new AcquisitionInventory(0, 1), materialShortage);
        Assert.Equal(FolderInventoryCheck.Missing, inventory.CheckCollectables(20, 2, out var collectableShortage));
        Assert.Equal(2, collectableShortage);
        Assert.Equal(FolderInventoryCheck.Verified, inventory.CheckItem(10, new(1, 2), out _));
        Assert.Equal(FolderInventoryCheck.Verified, inventory.CheckCollectables(20, 4, out _));
    }

    [Fact]
    public void LongApartmentLoadingDoesNotConsumeRecoveryWindow()
    {
        var wait = new InventoryRecovery(S(0));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(0), PlayerInventoryAvailability.Transitioning));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(600), PlayerInventoryAvailability.Transitioning));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(601), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(630), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.TimedOut, wait.Tick(S(631), PlayerInventoryAvailability.Unavailable));
    }

    [Fact]
    public void PostTransitionRecoveryProducesReadyOnlyWithValidInventory()
    {
        var wait = new InventoryRecovery(S(0));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(0), PlayerInventoryAvailability.Transitioning));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(10), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.Ready, wait.Tick(S(11), PlayerInventoryAvailability.Ready));
        wait.Cancel(); // Consuming the continuation invalidates further delivery.
        Assert.Equal(InventoryRecoveryResult.Cancelled, wait.Tick(S(12), PlayerInventoryAvailability.Ready));
    }

    [Fact]
    public void MissingPlayerOrManagerAfterLoadingTimesOutRatherThanCompleting()
    {
        var wait = new InventoryRecovery(S(0));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(0), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(29.9), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.TimedOut, wait.Tick(S(30), PlayerInventoryAvailability.Unavailable));
    }

    [Fact]
    public void RepeatedTransitionsSuspendButDoNotResetRecoveryBudget()
    {
        var wait = new InventoryRecovery(S(0));
        wait.Tick(S(0), PlayerInventoryAvailability.Unavailable);
        wait.Tick(S(10), PlayerInventoryAvailability.Unavailable);
        wait.Tick(S(11), PlayerInventoryAvailability.Transitioning);
        wait.Tick(S(500), PlayerInventoryAvailability.Transitioning);
        wait.Tick(S(501), PlayerInventoryAvailability.Unavailable);
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(520), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.TimedOut, wait.Tick(S(521), PlayerInventoryAvailability.Unavailable));
    }

    [Fact]
    public void PauseTimeDoesNotConsumeRecoveryBudgetOrDeliverContinuation()
    {
        var wait = new InventoryRecovery(S(0));
        wait.Tick(S(0), PlayerInventoryAvailability.Unavailable);
        wait.Tick(S(10), PlayerInventoryAvailability.Unavailable);
        wait.Pause(S(10));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(1000), PlayerInventoryAvailability.Ready));
        wait.Resume(S(1001));
        wait.Tick(S(1001), PlayerInventoryAvailability.Unavailable);
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(1020), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.TimedOut, wait.Tick(S(1021), PlayerInventoryAvailability.Unavailable));
    }

    [Fact]
    public void TimeoutCanBeExplicitlyRetriedWithFreshRecoveryBudget()
    {
        var old = new InventoryRecovery(S(0));
        old.Tick(S(0), PlayerInventoryAvailability.Unavailable);
        Assert.Equal(InventoryRecoveryResult.TimedOut, old.Tick(S(30), PlayerInventoryAvailability.Unavailable));
        old.Cancel();
        var retry = new InventoryRecovery(S(100));
        Assert.Equal(InventoryRecoveryResult.Waiting, retry.Tick(S(100), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.Ready, retry.Tick(S(101), PlayerInventoryAvailability.Ready));
        Assert.Equal(InventoryRecoveryResult.Cancelled, old.Tick(S(101), PlayerInventoryAvailability.Ready));
    }

    [Fact]
    public void ReadyPollingIsBounded()
    {
        var wait = new InventoryRecovery(S(0));
        Assert.Equal(InventoryRecoveryResult.Ready, wait.Tick(S(0), PlayerInventoryAvailability.Ready));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(.1), PlayerInventoryAvailability.Ready));
        Assert.Equal(InventoryRecoveryResult.Ready, wait.Tick(S(.5), PlayerInventoryAvailability.Ready));
    }

    [Fact]
    public void CancelAndResetRejectLateReadySignalsEvenAfterResume()
    {
        var cancelled = new InventoryRecovery(S(0));
        cancelled.Cancel();
        cancelled.Resume(S(1));
        Assert.Equal(InventoryRecoveryResult.Cancelled, cancelled.Tick(S(2), PlayerInventoryAvailability.Ready));
        var nextRun = new InventoryRecovery(S(2));
        Assert.Equal(InventoryRecoveryResult.Ready, nextRun.Tick(S(2), PlayerInventoryAvailability.Ready));
    }

    [Theory]
    [InlineData(PlayerInventoryAvailability.Transitioning, true, true, false, GatherHandoffDecision.WaitForInventory)]
    [InlineData(PlayerInventoryAvailability.Unavailable, true, true, false, GatherHandoffDecision.WaitForInventory)]
    [InlineData(PlayerInventoryAvailability.Ready, true, true, false, GatherHandoffDecision.ReadyToCraft)]
    [InlineData(PlayerInventoryAvailability.Ready, true, false, false, GatherHandoffDecision.PauseGathering)]
    [InlineData(PlayerInventoryAvailability.Ready, true, false, true, GatherHandoffDecision.ContinueGathering)]
    [InlineData(PlayerInventoryAvailability.Ready, false, false, false, GatherHandoffDecision.PauseGathering)]
    [InlineData(PlayerInventoryAvailability.Ready, false, true, false, GatherHandoffDecision.PauseGathering)]
    public void HandoffDoesNotConfuseUnavailableOrDeletedTargetsWithCompletion(PlayerInventoryAvailability availability,
        bool known, bool satisfied, bool enabled, GatherHandoffDecision expected)
        => Assert.Equal(expected, GatherHandoff.Evaluate(availability, known, satisfied, enabled));

    [Fact]
    public void DeletingTemporaryListDataCannotEraseRetainedTargets()
    {
        var listData = new Dictionary<uint, uint> { [10] = 5 };
        var retained = new RetainedGatherTargets(listData);
        listData.Clear();
        Assert.Equal(5u, retained[10]);
        Assert.False(retained.SatisfiedBy(new Dictionary<uint, AcquisitionInventory>()));
        Assert.False(retained.SatisfiedBy(new Dictionary<uint, AcquisitionInventory> { [10] = new(0, 5) }));
        Assert.True(retained.SatisfiedBy(new Dictionary<uint, AcquisitionInventory> { [10] = new(5, 0) }));
    }

    [Fact]
    public void PreCraftRecoveryUsesChangedInventoryInsteadOfOldReadiness()
    {
        var craft = new PendingCraft(1, 100, 1, new Dictionary<uint, IngredientQualityDemand>
            { [10] = IngredientQualityDemand.FromPreferNQ(5) });
        Assert.Empty(CraftReadiness.Missing(craft, new Dictionary<uint, AcquisitionInventory> { [10] = new(5, 0) }));
        var wait = new InventoryRecovery(S(0));
        wait.Tick(S(0), PlayerInventoryAvailability.Transitioning);
        Assert.Equal(InventoryRecoveryResult.Ready, wait.Tick(S(90), PlayerInventoryAvailability.Ready));
        Assert.Equal(5, CraftReadiness.Missing(craft, new Dictionary<uint, AcquisitionInventory>())[10].Total);
    }

    [Fact]
    public void OutputBaselineSurvivesRecoveryWithoutCreditDuringUnavailability()
    {
        var before = 10;
        var wait = new InventoryRecovery(S(0));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(0), PlayerInventoryAvailability.Transitioning));
        Assert.Equal(InventoryRecoveryResult.Waiting, wait.Tick(S(100), PlayerInventoryAvailability.Unavailable));
        Assert.Equal(InventoryRecoveryResult.Ready, wait.Tick(S(101), PlayerInventoryAvailability.Ready));
        Assert.Equal(1, CraftReadiness.ConfirmedCrafts(before, 13, 3, 2));
        wait.Cancel();
        Assert.Equal(InventoryRecoveryResult.Cancelled, wait.Tick(S(102), PlayerInventoryAvailability.Ready));
    }
}
