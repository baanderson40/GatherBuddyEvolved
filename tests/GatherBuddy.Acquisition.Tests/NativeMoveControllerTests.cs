using System.Numerics;
using GatherBuddy.Plugin.Navigation;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class NativeMoveControllerTests
{
    private const uint Zone = 132;

    private sealed class FakeProvider : INativeMovementProvider
    {
        public bool Pathing, PathingForCaller, Moving;
        public int StopCalls;
        public readonly List<(Vector3[] Points, bool Fly)> Moves = [];
        public readonly List<(uint Territory, Vector3 Position, uint BaseId, float Range)> Approaches = [];
        public readonly List<(uint Territory, uint BaseId, float Range)> IndexedApproaches = [];
        public readonly List<TaskCompletionSource> Routes = [];
        public readonly List<(TaskCompletionSource<Vector3[]> Source, CancellationToken Token)> Searches = [];
        public Exception? ThrowOnMove;
        public string? Failure;

        public bool IsPathing() => Pathing;
        public bool IsPathingForCaller() => PathingForCaller;
        public bool IsMoving() => Moving;

        public Task<Vector3[]> CalculatePath(Vector3 from, Vector3 to, bool fly, CancellationToken token)
        {
            var source = new TaskCompletionSource<Vector3[]>(TaskCreationOptions.RunContinuationsAsynchronously);
            Searches.Add((source, token));
            return source.Task;
        }

        public Task MoveAlongPath(Vector3[] points, bool fly)
        {
            if (ThrowOnMove != null)
                throw ThrowOnMove;
            Moves.Add((points, fly));
            var route = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Routes.Add(route);
            Pathing = PathingForCaller = true;
            return route.Task;
        }

        public readonly List<(Vector3 Destination, bool Fly)> NativeMoves = [];

        public Task MoveTo(Vector3 destination, bool fly)
        {
            if (ThrowOnMove != null)
                throw ThrowOnMove;
            NativeMoves.Add((destination, fly));
            var route = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Routes.Add(route);
            Pathing = PathingForCaller = true;
            return route.Task;
        }

        public readonly List<NativeApproachMovement> Movements = [];

        public Task PathToInteractable(uint territory, Vector3 position, uint baseId, float range,
            NativeApproachMovement movement = NativeApproachMovement.Walk)
        {
            Movements.Add(movement);
            if (ThrowOnMove != null)
                throw ThrowOnMove;
            Approaches.Add((territory, position, baseId, range));
            var route = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Routes.Add(route);
            Pathing = PathingForCaller = true;
            return route.Task;
        }

        public Task PathToInteractableById(uint territory, uint baseId, float range)
        {
            IndexedApproaches.Add((territory, baseId, range));
            var route = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            Routes.Add(route);
            Pathing = PathingForCaller = true;
            return route.Task;
        }

        public void Stop() => StopCalls++;
        public string? LastFailure() => Failure;

        /// <summary>The provider finishes the route and releases it from its queue.</summary>
        public void Finish(int index, Exception? fault = null, bool cancelled = false)
        {
            if (cancelled)
                Routes[index].SetCanceled();
            else if (fault != null)
                Routes[index].SetException(fault);
            else
                Routes[index].SetResult();
            Pathing = PathingForCaller = Moving = false;
        }
    }

    private long _now = 1000;
    private readonly FakeProvider _provider = new();
    private readonly NativeMoveController _controller;

    public NativeMoveControllerTests()
        => _controller = new NativeMoveController(_provider, () => _now);

    private static readonly Vector3[] Path = [new(0, 0, 0), new(10, 0, 0), new(20, 0, 0)];

    private void Tick(Vector3? player = null, uint zone = Zone, bool available = true, long advanceMs = 16)
    {
        _now += advanceMs;
        _controller.Update(new NativeMoveContext(_now, zone, player ?? new Vector3(0, 0, 0), available));
    }

    [Fact]
    public void MoveIsRunningFromRequestThroughDelayedFollowerStart()
    {
        _controller.Follow(Path, false, Zone);
        Assert.True(_controller.IsRunning); // Before the provider has even been called.
        Tick();
        Assert.Single(_provider.Moves);
        Assert.False(_provider.Moving); // Follower startup gap: provider not moving yet.
        Tick();
        Assert.True(_controller.IsRunning);
    }

    [Fact]
    public void CompletionEndsTheMoveAndSettlesAfterRelease()
    {
        var id = _controller.Follow(Path, false, Zone);
        Tick();
        _provider.Finish(0);
        Tick();
        Assert.False(_controller.IsRunning);
        Assert.Equal(id, _controller.LastCompletedId);
        Assert.False(_controller.IsBusy);
    }

    [Fact]
    public void CompletedTaskWaitsForTheProviderToReleaseTheRoute()
    {
        _controller.Follow(Path, false, Zone);
        Tick();
        _provider.Routes[0].SetResult(); // Task done, but the route is still queued.
        Tick();
        Assert.False(_controller.IsRunning);
        Assert.True(_controller.IsSettling);
        _provider.Pathing = _provider.PathingForCaller = false;
        Tick();
        Assert.False(_controller.IsSettling);
    }

    [Fact]
    public void ForeignRouteIsNeverTakenOver()
    {
        _provider.Pathing = true; // e.g. a user /mtr route
        _controller.Follow(Path, false, Zone);
        Tick();
        Assert.Empty(_provider.Moves);
        Assert.Equal(0, _provider.StopCalls);
        Assert.False(_controller.IsRunning);
        Assert.Contains("another route", _controller.LastFailure);
    }

    [Fact]
    public void ReplacementWaitsForTheOldRouteToSettle()
    {
        _controller.Follow(Path, true, Zone);
        Tick();
        var second = _controller.Follow([new(5, 0, 5)], false, Zone);
        Assert.Equal(1, _provider.StopCalls);
        Assert.True(_controller.IsRunning);
        Tick();
        Assert.Single(_provider.Moves); // Old route still unwinding: no Busy-provoking start.
        _provider.Finish(0, cancelled: true);
        Tick();
        Tick();
        Assert.Equal(2, _provider.Moves.Count);
        Assert.False(_provider.Moves[1].Fly);
        Assert.Equal(second, _controller.CurrentOperationId);
        Assert.Null(_controller.LastFailure); // A stop we requested is not a failure.
    }

    [Fact]
    public void StaleStopCannotReachANewerMove()
    {
        var first = _controller.Follow(Path, false, Zone);
        Tick();
        var second = _controller.Follow(Path, false, Zone);
        var stops = _provider.StopCalls;
        Assert.False(_controller.StopOperation(first));
        Assert.Equal(stops, _provider.StopCalls);
        Assert.True(_controller.StopOperation(second));
        Assert.False(_controller.IsRunning);
    }

    [Fact]
    public void PlannedMoveSearchesThenFollows()
    {
        _controller.PlanAndMove(new Vector3(30, 0, 0), false, Zone);
        Assert.True(_controller.IsPlanning);
        Tick();
        Assert.Single(_provider.Searches);
        Assert.True(_controller.IsRunning);
        _provider.Searches[0].Source.SetResult(Path);
        Tick();
        Tick();
        Assert.Single(_provider.Moves);
        Assert.False(_controller.IsPlanning);
    }

    [Fact]
    public void SupersededSearchIsCancelledAndItsLateResultDiscarded()
    {
        _controller.PlanAndMove(new Vector3(30, 0, 0), false, Zone);
        Tick();
        _controller.Stop();
        Assert.True(_provider.Searches[0].Token.IsCancellationRequested);
        _provider.Searches[0].Source.SetResult(Path);
        Tick();
        Tick();
        Assert.Empty(_provider.Moves);
        Assert.False(_controller.IsBusy);
    }

    [Fact]
    public void EmptySearchResultIsAFailureNotAMove()
    {
        var id = _controller.PlanAndMove(new Vector3(30, 0, 0), false, Zone);
        Tick();
        _provider.Searches[0].Source.SetResult([]);
        Tick();
        Assert.Empty(_provider.Moves);
        Assert.Equal(id, _controller.LastFailureId);
        Assert.False(_controller.IsRunning);
    }

    [Fact]
    public void SynchronousStartFailureIsReported()
    {
        _provider.ThrowOnMove = new InvalidOperationException("IPC not ready");
        var id = _controller.Follow(Path, false, Zone);
        Tick();
        Assert.False(_controller.IsRunning);
        Assert.Equal(id, _controller.LastFailureId);
        Assert.Contains("IPC not ready", _controller.LastFailure);
    }

    [Fact]
    public void NativeMoveToLetsTheProviderPlanWithoutASearch()
    {
        var destination = new Vector3(40, 2, -7);
        var id = _controller.NativeMoveTo(destination, false, Zone);
        Tick();
        Assert.Empty(_provider.Searches); // No CalculatePath: MTR plans (and keeps jumps) itself.
        Assert.Empty(_provider.Moves);
        Assert.Equal((destination, false), Assert.Single(_provider.NativeMoves));
        Assert.Equal(NativeMoveOutcome.Running, _controller.OutcomeOf(id));
        _provider.Finish(0);
        Tick();
        Tick();
        Assert.Equal(NativeMoveOutcome.Completed, _controller.OutcomeOf(id));
    }

    [Fact]
    public void FailureOfReturnsOnlyThatOperationsFailure()
    {
        _provider.ThrowOnMove = new InvalidOperationException("IPC not ready");
        var first = _controller.Follow(Path, false, Zone);
        Tick();
        Assert.Contains("IPC not ready", _controller.FailureOf(first));
        _provider.ThrowOnMove = null;
        var second = _controller.Follow(Path, false, Zone);
        Tick();
        Assert.Null(_controller.FailureOf(second)); // The earlier text is stale for this operation.
        Assert.Null(_controller.FailureOf(0));
    }

    [Fact]
    public void FaultedRouteReportsTheProviderCode()
    {
        _controller.Follow(Path, false, Zone);
        Tick();
        var fault = new InvalidOperationException("MappingTheRealm is already executing a route.");
        fault.Data["MappingTheRealm.Code"] = "Busy";
        _provider.Finish(0, fault);
        Tick();
        Assert.False(_controller.IsRunning);
        Assert.Contains("(Busy)", _controller.LastFailure);
    }

    [Fact]
    public void TerritoryChangeStopsTheMove()
    {
        _controller.Follow(Path, false, Zone);
        Tick();
        Tick(zone: 133);
        Assert.Equal(1, _provider.StopCalls);
        Assert.False(_controller.IsRunning);
        Assert.True(_controller.IsSettling);
    }

    [Fact]
    public void QueuedMoveForAnotherTerritoryIsDropped()
    {
        _controller.Follow(Path, false, 999);
        Tick();
        Assert.Empty(_provider.Moves);
        Assert.False(_controller.IsRunning);
    }

    [Fact]
    public void ProviderUnloadAbandonsState()
    {
        _controller.Follow(Path, false, Zone);
        Tick();
        Tick(available: false);
        Assert.False(_controller.IsBusy);
    }

    [Fact]
    public void StuckReleaseKeepsHandoffBlockedAndRetriesStop()
    {
        _controller.Follow(Path, false, Zone);
        Tick();
        _controller.Stop();
        _provider.Routes[0].SetCanceled(); // Task cancelled, but MTR still attributes a route to GBE.
        Tick();
        Tick(advanceMs: NativeMoveController.SettleTimeoutMs + 1);
        Assert.True(_controller.IsSettling);
        Assert.True(_provider.StopCalls >= 2);
        _provider.Pathing = _provider.PathingForCaller = false;
        Tick();
        Assert.False(_controller.IsSettling);
    }

    [Fact]
    public void RemainingWaypointsShrinkWithRealPlayerProgress()
    {
        _controller.Follow(Path, false, Zone);
        Assert.Equal(3, _controller.RemainingWaypoints().Count); // Queued: whole path.
        Tick(new Vector3(0, 0, 0));
        Assert.Equal(2, _controller.RemainingWaypoints().Count);
        Tick(new Vector3(10, 0, 0));
        Assert.Single(_controller.RemainingWaypoints());
        _controller.Stop();
        Assert.Empty(_controller.RemainingWaypoints()); // Like vnavmesh, a stop clears the list.
    }

    [Fact]
    public void LeftoverFollowerDelaysStartThenGivesUp()
    {
        _provider.Moving = true; // Local follower still has waypoints from an unowned direct move.
        _controller.Follow(Path, false, Zone);
        Tick();
        Assert.Empty(_provider.Moves);
        Assert.True(_controller.IsRunning);
        Tick(advanceMs: NativeMoveController.PendingStartTimeoutMs + 1);
        Assert.Empty(_provider.Moves);
        Assert.False(_controller.IsRunning);
        Assert.NotNull(_controller.LastFailure);
    }

    [Fact]
    public void EmptyPathIsRefused()
    {
        _controller.Follow([], false, Zone);
        Assert.False(_controller.IsRunning);
        Assert.NotNull(_controller.LastFailure);
    }

    private static readonly Vector3 Vendor = new(-258.1369f, 16.2f, 54.0626f);
    private const uint VendorBaseId = 1001207;

    [Fact]
    public void InteractionApproachUsesGameRangeAndCompletesWithoutAStop()
    {
        var id = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        Assert.Equal(NativeMoveOutcome.Running, _controller.OutcomeOf(id));
        Tick();
        var approach = Assert.Single(_provider.Approaches);
        Assert.Equal((Zone, Vendor, VendorBaseId, 0f), approach);
        Assert.Empty(_provider.Moves);
        Assert.Empty(_controller.RemainingWaypoints()); // No fake waypoints for a provider-planned approach.
        Assert.True(_controller.IsRunning);
        Assert.Equal(id, _controller.CurrentOperationId);

        _provider.Finish(0);
        Tick();
        Assert.Equal(NativeMoveOutcome.Completed, _controller.OutcomeOf(id));
        Assert.Equal(0, _provider.StopCalls); // Normal arrival is never cut short by GBE.
        Assert.False(_controller.IsBusy);
    }

    [Fact]
    public void MovementModeIsPassedThroughAndDefaultsToWalking()
    {
        _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        Tick();
        _provider.Finish(0);
        Tick();
        _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone, NativeApproachMovement.Mount);
        Tick();
        _provider.Finish(1);
        Tick();
        _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone, NativeApproachMovement.Fly);
        Tick();
        Assert.Equal([NativeApproachMovement.Walk, NativeApproachMovement.Mount, NativeApproachMovement.Fly], _provider.Movements);
    }

    [Fact]
    public void ExecutingOnlyWhileHandedToTheProviderAndNotStopping()
    {
        var id = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        Assert.False(_controller.IsExecuting(id)); // Queued until the next update.
        Tick();
        Assert.True(_controller.IsExecuting(id));
        Assert.False(_controller.IsExecuting(id + 1));
        Assert.True(_controller.StopOperation(id));
        Assert.False(_controller.IsExecuting(id));
    }

    [Fact]
    public void IndexedApproachSendsNoCachedPosition()
    {
        // Soemrwyb: GBE's cached point was on the wrong floor (Y 0); MTR resolves the placement from its own index.
        var id = _controller.ApproachInteractableById(1000999, 0, 128);
        Tick(zone: 128);
        Assert.Empty(_provider.Approaches);
        Assert.Equal((128u, 1000999u, 0f), Assert.Single(_provider.IndexedApproaches));
        Assert.True(_controller.IsRunning);
        _provider.Finish(0);
        Tick(zone: 128);
        Assert.Equal(NativeMoveOutcome.Completed, _controller.OutcomeOf(id));
        Assert.Equal(0, _provider.StopCalls);
    }

    [Fact]
    public void InteractionApproachKeepsRunningPastAnyGeometricThreshold()
    {
        // The aethernet leg used to stop at 10.7 yalms; a native approach only ends when MTR completes it.
        var id = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        for (var x = 80f; x >= 0; x -= 10)
            Tick(player: Vendor + new Vector3(x, 0, 0));
        Assert.True(_controller.IsRunning);
        Assert.Equal(NativeMoveOutcome.Running, _controller.OutcomeOf(id));
        Assert.Equal(0, _provider.StopCalls);
    }

    [Fact]
    public void InteractionApproachNeverTakesOverAForeignRoute()
    {
        _provider.Pathing = true;
        var id = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        Tick();
        Assert.Empty(_provider.Approaches);
        Assert.Equal(0, _provider.StopCalls);
        Assert.Equal(NativeMoveOutcome.Failed, _controller.OutcomeOf(id));
    }

    [Fact]
    public void BusyFaultIsAFailureNotAnArrival()
    {
        var id = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        Tick();
        var fault = new InvalidOperationException("MappingTheRealm is already executing a route.");
        fault.Data["MappingTheRealm.Code"] = "Busy";
        _provider.Finish(0, fault);
        Tick();
        Assert.Equal(NativeMoveOutcome.Failed, _controller.OutcomeOf(id));
        Assert.Contains("(Busy)", _controller.LastFailure);
    }

    [Fact]
    public void StoppedApproachSettlesBeforeTheNextMoveAndLateCancelIsNotAFailure()
    {
        var id = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        Tick();
        Assert.True(_controller.StopOperation(id));
        Assert.Equal(1, _provider.StopCalls);
        Assert.True(_controller.IsSettling);
        Assert.NotEqual(NativeMoveOutcome.Completed, _controller.OutcomeOf(id));

        _controller.Follow(Path, false, Zone);
        Tick(advanceMs: 500);
        Assert.Empty(_provider.Moves); // No handoff while the stopped approach is still unwinding.

        _provider.Finish(0, cancelled: true);
        Tick();
        Assert.Equal(NativeMoveOutcome.Stopped, _controller.OutcomeOf(id));
        Assert.Null(_controller.LastFailure);
        Tick();
        Assert.Single(_provider.Moves);
    }

    [Fact]
    public void ApproachWithoutBaseIdIsRefused()
    {
        var id = _controller.ApproachInteractable(Vendor, 0, 0, Zone);
        Tick();
        Assert.Empty(_provider.Approaches);
        Assert.Equal(NativeMoveOutcome.Failed, _controller.OutcomeOf(id));
    }

    [Fact]
    public void SupersededQueuedApproachIsStoppedNotCompleted()
    {
        var first  = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        var second = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        Assert.Equal(NativeMoveOutcome.Stopped, _controller.OutcomeOf(first));
        Tick();
        Assert.Single(_provider.Approaches);
        Assert.Equal(second, _controller.CurrentOperationId);
    }

    [Fact]
    public void TerritoryChangeStopsTheApproach()
    {
        var id = _controller.ApproachInteractable(Vendor, VendorBaseId, 0, Zone);
        Tick();
        Tick(zone: Zone + 1);
        Assert.Equal(1, _provider.StopCalls);
        _provider.Finish(0, cancelled: true);
        Tick(zone: Zone + 1);
        Assert.Equal(NativeMoveOutcome.Stopped, _controller.OutcomeOf(id));
    }
}

public class NativeApproachRulesTests
{
    private const ulong Unsynrael = 0x400012AB;

    [Fact]
    public void GameRangeAcceptsAStopBeyondTheLegacyWindow()
        // Unsynrael: MTR stopped 6.31 yalms away, the game allowed interaction and the shop opened.
        => Assert.True(NativeApproachRules.IsReady(true, Unsynrael, Unsynrael, grounded: true, nativeResult: 1));

    [Fact]
    public void GeometricProximityAloneIsNotReady()
        => Assert.False(NativeApproachRules.IsReady(true, Unsynrael, Unsynrael, grounded: true, nativeResult: 0));

    [Fact]
    public void UnavailableNativeCheckIsNotReady()
        => Assert.False(NativeApproachRules.IsReady(true, Unsynrael, Unsynrael, grounded: true, nativeResult: -1));

    [Fact]
    public void DifferentInstanceWithTheSameBaseIdIsNotReady()
        => Assert.False(NativeApproachRules.IsReady(true, Unsynrael + 1, Unsynrael, grounded: true, nativeResult: 1));

    [Fact]
    public void AirborneOrUntargetableIsNotReady()
    {
        Assert.False(NativeApproachRules.IsReady(true, Unsynrael, Unsynrael, grounded: false, nativeResult: 1));
        Assert.False(NativeApproachRules.IsReady(false, Unsynrael, Unsynrael, grounded: true, nativeResult: 1));
        Assert.False(NativeApproachRules.IsReady(true, 0, 0, grounded: true, nativeResult: 1));
    }
}

public class NativeApproachAttemptTests
{
    // Dec 27 20:33: an AutoRetainer handoff stopped the Diadem NPC approach after 2 s, and that stop spent one of two attempts.
    [Theory]
    [InlineData(NativeMoveOutcome.Stopped, false, false)]
    [InlineData(NativeMoveOutcome.Stopped, true, true)]
    [InlineData(NativeMoveOutcome.Failed, false, true)]
    [InlineData(NativeMoveOutcome.Completed, false, true)]
    public void OnlyGbeOwnStopsAndRealOutcomesSpendAnAttempt(NativeMoveOutcome outcome, bool stoppedByApproach, bool expected)
        => Assert.Equal(expected, NativeApproachRules.CountsAsAttempt(outcome, stoppedByApproach));
}

public class NativeGroundMoveToTests
{
    // MoveAlongPath follows plain points and drops MTR's planned jumps; MoveTo plans and follows inside MTR and keeps them.
    [Theory]
    [InlineData(true, true, true, false, 5, true)]
    [InlineData(false, true, true, false, 5, false)] // Other backends keep the waypoint follow.
    [InlineData(true, false, true, false, 5, false)] // MTR build without MoveTo.
    [InlineData(true, true, false, false, 5, false)] // Jumps off or not ready: nothing to keep.
    [InlineData(true, true, true, true, 5, false)]   // Flight and flight-to-landing legs follow their points.
    [InlineData(true, true, true, false, 0, false)]  // No endpoint.
    public void OnlyPlainGroundLegsWithJumpsUseNativeMoveTo(bool mtr, bool moveTo, bool jumps, bool fly, int count, bool expected)
        => Assert.Equal(expected, NativeApproachRules.UseNativeGroundMoveTo(mtr, moveTo, jumps, fly, count));

    [Theory]
    [InlineData(true, false, false, false, true)]  // Another caller's route (/mtr travel, another plugin).
    [InlineData(true, true, true, true, false)]    // GBE's own route.
    [InlineData(false, false, true, false, true)]  // Standalone /mtr moveto: moving with no route, GBE idle.
    [InlineData(false, false, true, true, false)]  // GBE's own MoveAlongPath or a stopped move still settling.
    [InlineData(false, true, true, false, false)]  // MTR still attributes the movement to GBE.
    [InlineData(false, false, false, false, false)] // Nothing moving.
    public void ForeignMovementIncludesStandaloneMtrMovementOnlyWhileGbeOwnsNone(bool pathing, bool mine, bool moving, bool own,
        bool expected)
        => Assert.Equal(expected, NativeApproachRules.IsForeignMovement(pathing, mine, moving, own));
}
