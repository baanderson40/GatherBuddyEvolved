using System;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;

namespace GatherBuddy.Plugin.Navigation;

/// <summary>Native movement provider surface used by <see cref="NativeMoveController"/>. Calls may throw when the provider unloads.</summary>
public interface INativeMovementProvider
{
    /// <summary>Any route is queued or running (any caller, including the provider's own UI).</summary>
    bool IsPathing();

    /// <summary>The current route belongs to this plugin.</summary>
    bool IsPathingForCaller();

    /// <summary>The local waypoint follower has a path.</summary>
    bool IsMoving();

    Task<Vector3[]> CalculatePath(Vector3 from, Vector3 to, bool fly, CancellationToken token);

    /// <summary>Starts a caller-owned route along the given waypoints. The task completes on arrival, fault or cancellation.</summary>
    Task MoveAlongPath(Vector3[] points, bool fly);

    /// <summary>Starts a caller-owned route that the provider plans and follows itself (keeps planned jumps). Completes on arrival,
    /// fault or cancellation.</summary>
    Task MoveTo(Vector3 destination, bool fly);

    /// <summary>Starts a caller-owned, same-zone route into interaction range of a live object (base ID) near
    /// <paramref name="position"/>. Range 0 uses the game's own interaction check. Completes on arrival, fault or cancellation.</summary>
    /// <param name="movement">Walk only, ride a ground mount, or mount and fly.</param>
    Task PathToInteractable(uint territory, Vector3 position, uint baseId, float range, NativeApproachMovement movement = NativeApproachMovement.Walk);

    /// <summary>Like <see cref="PathToInteractable"/>, but the provider resolves the object's placement from its own index
    /// (for objects that are not loaded yet and whose cached position is unreliable).</summary>
    Task PathToInteractableById(uint territory, uint baseId, float range);

    /// <summary>Stops routes owned by this plugin. Plugin-scoped, not operation-scoped.</summary>
    void Stop();

    /// <summary>Caller-scoped last route failure, for context only.</summary>
    string? LastFailure();
}

/// <param name="NowMs">Monotonic milliseconds.</param>
/// <param name="Territory">Current territory.</param>
/// <param name="Player">Player position, or null while unavailable (logout, loading).</param>
/// <param name="ProviderAvailable">The provider is still registered.</param>
public readonly record struct NativeMoveContext(long NowMs, uint Territory, Vector3? Player, bool ProviderAvailable);

/// <summary>How the provider may travel during an interaction approach (always same zone, no teleport/aethernet/warp).</summary>
public enum NativeApproachMovement
{
    /// <summary>On foot; a mounted player is dismounted first.</summary>
    Walk,
    /// <summary>Ground mount allowed (stays mounted, mounts for long legs), no flight.</summary>
    Mount,
    /// <summary>Mount and flight allowed; the provider picks the landing.</summary>
    Fly,
}

/// <summary>Terminal or current state of one GBE movement operation.</summary>
public enum NativeMoveOutcome
{
    /// <summary>Not issued by this controller, or too old to be remembered.</summary>
    Unknown,
    /// <summary>Queued, planning, or running.</summary>
    Running,
    /// <summary>The provider task completed successfully.</summary>
    Completed,
    /// <summary>Refused, faulted, or cancelled by the provider.</summary>
    Failed,
    /// <summary>Stopped or superseded by GBE.</summary>
    Stopped,
}

/// <summary>
/// Owns every GBE movement operation on a native, task-based provider. Starts are serialized: a new move waits until the previous
/// route task completed and the provider released the route. Only the current operation is ever stopped, and a stale stop cannot
/// reach a newer move because stop requests are issued here, from operation state, not by callbacks. Framework-thread driven via
/// <see cref="Update"/>; public members are thread-safe.
/// </summary>
public sealed class NativeMoveController
{
    public const long PendingStartTimeoutMs = 3000;
    public const long SettleTimeoutMs       = 3000;
    public const long StopRetryMs           = 1000;
    public const long WarningIntervalMs     = 5000;

    private enum RequestKind
    {
        Follow,
        Plan,
        Interact,
        /// <summary>Provider plans and follows the route itself (MTR <c>MoveTo</c>).</summary>
        NativeMoveTo,
    }

    private sealed record Request(long Id, RequestKind Kind, Vector3[] Points, Vector3 Destination, bool Fly, uint Territory, long CreatedMs,
        uint BaseId = 0, float Range = 0, bool ById = false, NativeApproachMovement Movement = NativeApproachMovement.Walk);

    private const int OutcomeHistory = 32;

    private sealed class Planning(Request request, CancellationTokenSource cancel, Task<Vector3[]> task)
    {
        public readonly Request                 Request = request;
        public readonly CancellationTokenSource Cancel  = cancel;
        public readonly Task<Vector3[]>         Task    = task;
    }

    private sealed class Active(long id, Task task, RouteProgressTracker? tracker, bool fly, uint territory, long startedMs, uint baseId = 0)
    {
        public readonly long                  Id        = id;
        public readonly Task                  Task      = task;
        /// <summary>Null for interaction approaches: the provider plans those itself and reports no waypoints.</summary>
        public readonly RouteProgressTracker? Tracker   = tracker;
        public readonly uint                  BaseId    = baseId;
        public readonly bool                 Fly       = fly;
        public readonly uint                 Territory = territory;
        public readonly long                 StartedMs = startedMs;
        public          bool                 StopRequested;
        public          long                 LastStopMs;
        public          string               StopReason = string.Empty;
    }

    private sealed class Settling(long id, long sinceMs)
    {
        public readonly long Id      = id;
        public readonly long SinceMs = sinceMs;
        public          long LastStopMs;
    }

    private readonly INativeMovementProvider _provider;
    private readonly Func<long>              _clock;
    private readonly Action<string>?         _debug;
    private readonly Action<string>?         _warning;
    private readonly object                  _lock = new();
    private readonly Dictionary<string, long> _warned = new(StringComparer.Ordinal);
    private readonly Dictionary<long, NativeMoveOutcome> _outcomes = new();

    private long      _nextId;
    private Request?  _pending;
    private Planning? _planning;
    private Active?   _active;
    private Settling? _settling;

    public NativeMoveController(INativeMovementProvider provider, Func<long> clock, Action<string>? debug = null, Action<string>? warning = null)
    {
        _provider = provider;
        _clock    = clock;
        _debug    = debug;
        _warning  = warning;
    }

    public string? LastFailure { get; private set; }
    public long LastFailureId { get; private set; }

    /// <summary>The failure recorded for this operation, or null (no failure, or a later operation failed since).</summary>
    public string? FailureOf(long id)
        => id != 0 && LastFailureId == id ? LastFailure : null;
    public long LastCompletedId { get; private set; }

    /// <summary>"My move is active": queued, planning, or following (not stopping).</summary>
    public bool IsRunning
    {
        get
        {
            lock (_lock)
                return _pending != null || _planning != null || _active is { StopRequested: false };
        }
    }

    /// <summary>A planned move is waiting for its path search.</summary>
    public bool IsPlanning
    {
        get
        {
            lock (_lock)
                return _planning != null || _pending is { Kind: RequestKind.Plan };
        }
    }

    /// <summary>A stopped or finished route has not yet been released by the provider; handoffs must wait.</summary>
    public bool IsSettling
    {
        get
        {
            lock (_lock)
                return _active is { StopRequested: true } || _settling != null;
        }
    }

    public bool IsBusy
        => IsRunning || IsSettling;

    /// <summary>The operation has been handed to the provider and is executing (not queued, planning or stopping).</summary>
    public bool IsExecuting(long operationId)
    {
        lock (_lock)
            return operationId != 0 && _active is { StopRequested: false } active && active.Id == operationId;
    }

    /// <summary>Identity of the current (not stopping) operation, 0 when none.</summary>
    public long CurrentOperationId
    {
        get
        {
            lock (_lock)
                return CurrentIdLocked();
        }
    }

    public string Status
    {
        get
        {
            lock (_lock)
            {
                if (_planning != null)
                    return $"Planning #{_planning.Request.Id}";
                if (_active != null)
                    return _active.StopRequested
                        ? $"Stopping #{_active.Id} ({_active.StopReason})"
                        : _active.Tracker is { } tracker
                            ? $"Moving #{_active.Id}, {tracker.RemainingCount}/{tracker.Total} waypoints left"
                            : _active.BaseId != 0 ? $"Approaching interactable {_active.BaseId} (#{_active.Id})"
                            : $"Native MoveTo #{_active.Id}";
                if (_settling != null)
                    return $"Settling #{_settling.Id}";
                if (_pending != null)
                    return $"Queued #{_pending.Id}";
                return "Idle";
            }
        }
    }

    /// <summary>Remaining waypoints of the current move, shrinking as the player consumes them.</summary>
    public List<Vector3> RemainingWaypoints()
    {
        lock (_lock)
        {
            if (_active is { StopRequested: false, Tracker: { } tracker })
                return tracker.Remaining();
            if (_pending is { Kind: RequestKind.Follow } pending)
                return [.. pending.Points];
            return [];
        }
    }

    /// <summary>Follow a precomputed path. Replaces the current GBE move after it settles.</summary>
    public long Follow(IReadOnlyList<Vector3> points, bool fly, uint territory)
    {
        lock (_lock)
        {
            var id = ++_nextId;
            if (points.Count == 0)
            {
                Fail(id, "Refused an empty path.");
                return id;
            }

            SupersedeLocked("replaced by a new move");
            var copy = new Vector3[points.Count];
            for (var i = 0; i < points.Count; i++)
                copy[i] = points[i];
            _pending = new Request(id, RequestKind.Follow, copy, copy[^1], fly, territory, _clock());
            _outcomes[id] = NativeMoveOutcome.Running;
            TrimOutcomes();
            return id;
        }
    }

    /// <summary>Search a path from the player to <paramref name="destination"/>, then follow it.</summary>
    public long PlanAndMove(Vector3 destination, bool fly, uint territory)
    {
        lock (_lock)
        {
            var id = ++_nextId;
            SupersedeLocked("replaced by a new move");
            _pending = new Request(id, RequestKind.Plan, [], destination, fly, territory, _clock());
            _outcomes[id] = NativeMoveOutcome.Running;
            TrimOutcomes();
            return id;
        }
    }

    /// <summary>
    /// Let the provider plan and follow a route to <paramref name="destination"/> itself (MTR <c>MoveTo</c>), so jumps it plans are
    /// kept; no waypoints are reported. Replaces the current GBE move after it settles.
    /// </summary>
    public long NativeMoveTo(Vector3 destination, bool fly, uint territory)
    {
        lock (_lock)
        {
            var id = ++_nextId;
            SupersedeLocked("replaced by a new move");
            _pending = new Request(id, RequestKind.NativeMoveTo, [], destination, fly, territory, _clock());
            _outcomes[id] = NativeMoveOutcome.Running;
            TrimOutcomes();
            return id;
        }
    }

    /// <summary>
    /// Route into interaction range of the live object with <paramref name="baseId"/> near <paramref name="position"/>, in the
    /// current zone. The provider chooses the stopping point; <paramref name="range"/> 0 uses the game's interaction check.
    /// Replaces the current GBE move after it settles. No waypoints are reported for this operation.
    /// </summary>
    public long ApproachInteractable(Vector3 position, uint baseId, float range, uint territory,
        NativeApproachMovement movement = NativeApproachMovement.Walk)
        => QueueApproach(position, baseId, range, territory, byId: false, movement);

    /// <summary>Same as <see cref="ApproachInteractable"/>, but the provider resolves the placement of <paramref name="baseId"/> itself.</summary>
    public long ApproachInteractableById(uint baseId, float range, uint territory)
        => QueueApproach(Vector3.Zero, baseId, range, territory, byId: true);

    private long QueueApproach(Vector3 position, uint baseId, float range, uint territory, bool byId, NativeApproachMovement movement = NativeApproachMovement.Walk)
    {
        lock (_lock)
        {
            var id = ++_nextId;
            if (baseId == 0)
            {
                Fail(id, "Refused an interaction approach without a base ID.");
                return id;
            }

            SupersedeLocked("replaced by a new move");
            _pending = new Request(id, RequestKind.Interact, [], position, false, territory, _clock(), baseId, System.Math.Max(0, range), byId, movement);
            _outcomes[id] = NativeMoveOutcome.Running;
            TrimOutcomes();
            return id;
        }
    }

    /// <summary>State of operation <paramref name="id"/>. <see cref="NativeMoveOutcome.Completed"/> means the provider reported arrival;
    /// callers still verify the target and range themselves, and wait for settlement before handing off.</summary>
    public NativeMoveOutcome OutcomeOf(long id)
    {
        lock (_lock)
            return _outcomes.TryGetValue(id, out var outcome) ? outcome : NativeMoveOutcome.Unknown;
    }

    /// <summary>Stop the current GBE operation only. Settlement continues in <see cref="Update"/>.</summary>
    public void Stop()
    {
        lock (_lock)
            SupersedeLocked("stop requested");
    }

    /// <summary>Stop only if <paramref name="id"/> is still the current operation. Returns false for a stale identity.</summary>
    public bool StopOperation(long id)
    {
        lock (_lock)
        {
            if (id == 0 || CurrentIdLocked() != id)
                return false;
            SupersedeLocked($"stop requested for #{id}");
            return true;
        }
    }

    /// <summary>Drop all state without waiting, e.g. when the provider is gone.</summary>
    public void Abandon(string reason)
    {
        lock (_lock)
            AbandonLocked(reason);
    }

    public void Update(NativeMoveContext context)
    {
        lock (_lock)
        {
            if (!context.ProviderAvailable)
            {
                if (_pending != null || _planning != null || _active != null || _settling != null)
                    AbandonLocked("MappingTheRealm became unavailable.");
                return;
            }

            var now = context.NowMs;
            if (context.Player == null && (_pending != null || _planning != null || _active is { StopRequested: false }))
                SupersedeLocked("player unavailable");

            UpdatePlanning();
            UpdateActive(context, now);
            UpdateSettling(now);
            TryStart(context, now);
        }
    }

    private long CurrentIdLocked()
        => _pending?.Id ?? _planning?.Request.Id ?? (_active is { StopRequested: false } active ? active.Id : 0);

    private void SupersedeLocked(string reason)
    {
        if (_pending != null)
            SetOutcome(_pending.Id, NativeMoveOutcome.Stopped);
        _pending = null;
        if (_planning != null)
            SetOutcome(_planning.Request.Id, NativeMoveOutcome.Stopped);
        CancelPlanning();
        if (_active is { StopRequested: false } active)
            RequestStop(active, reason);
    }

    private void CancelPlanning()
    {
        if (_planning == null)
            return;
        var planning = _planning;
        _planning = null;
        try { planning.Cancel.Cancel(); }
        catch (ObjectDisposedException) { }
        // Late results are discarded; observe faults so they never go unobserved.
        planning.Task.ContinueWith(t => { _ = t.Exception; planning.Cancel.Dispose(); }, TaskScheduler.Default);
    }

    private void RequestStop(Active active, string reason)
    {
        active.StopRequested = true;
        active.StopReason    = reason;
        active.LastStopMs    = _clock();
        _debug?.Invoke($"[Navigation] Stopping native move #{active.Id}: {reason}.");
        StopProvider();
    }

    private void StopProvider()
    {
        try { _provider.Stop(); }
        catch (Exception ex) { _debug?.Invoke($"[Navigation] MappingTheRealm Stop failed: {ex.Message}"); }
    }

    private void AbandonLocked(string reason)
    {
        if (_pending != null)
            SetOutcome(_pending.Id, NativeMoveOutcome.Stopped);
        _pending = null;
        if (_planning != null)
            SetOutcome(_planning.Request.Id, NativeMoveOutcome.Stopped);
        CancelPlanning();
        if (_active is { StopRequested: false })
            StopProvider();
        if (_active != null)
        {
            _ = _active.Task.ContinueWith(t => _ = t.Exception, TaskScheduler.Default);
            if (OutcomeOfLocked(_active.Id) == NativeMoveOutcome.Running)
                SetOutcome(_active.Id, NativeMoveOutcome.Stopped);
        }
        if (_active != null || _settling != null)
            _debug?.Invoke($"[Navigation] Native movement state dropped: {reason}");
        _active   = null;
        _settling = null;
    }

    private void UpdatePlanning()
    {
        if (_planning is not { Task.IsCompleted: true } planning)
            return;

        _planning = null;
        planning.Cancel.Dispose();
        var id = planning.Request.Id;
        if (planning.Task.IsCanceled)
        {
            Fail(id, "Path search was cancelled.");
            return;
        }

        if (planning.Task.IsFaulted)
        {
            Fail(id, $"Path search failed: {planning.Task.Exception?.GetBaseException().Message}");
            return;
        }

        var path = planning.Task.Result;
        if (path == null || path.Length == 0)
        {
            Fail(id, $"No path found to {planning.Request.Destination}.");
            return;
        }

        _pending = planning.Request with { Kind = RequestKind.Follow, Points = path, CreatedMs = _clock() };
    }

    private void UpdateActive(NativeMoveContext context, long now)
    {
        if (_active == null)
            return;

        var active = _active;
        if (!active.StopRequested)
        {
            if (context.Player is { } player)
                active.Tracker?.Update(player);
            if (context.Territory != active.Territory)
                RequestStop(active, "territory changed");
        }

        if (active.Task.IsCompleted)
        {
            Observe(active);
            _active   = null;
            _settling = new Settling(active.Id, now);
            return;
        }

        if (active.StopRequested && now - active.LastStopMs >= StopRetryMs)
        {
            active.LastStopMs = now;
            StopProvider();
            WarnThrottled("stop", now,
                $"[Navigation] Native move #{active.Id} has not finished {now - active.StartedMs} ms after start; "
              + "waiting for MappingTheRealm to release it before the next move.");
        }
    }

    private void Observe(Active active)
    {
        var task = active.Task;
        if (task.IsCompletedSuccessfully)
        {
            LastCompletedId = active.Id;
            SetOutcome(active.Id, NativeMoveOutcome.Completed);
            _debug?.Invoke($"[Navigation] Native move #{active.Id} completed.");
            return;
        }

        if (active.StopRequested)
        {
            _ = task.Exception;
            SetOutcome(active.Id, NativeMoveOutcome.Stopped);
            _debug?.Invoke($"[Navigation] Native move #{active.Id} stopped ({active.StopReason}).");
            return;
        }

        if (task.IsCanceled)
        {
            Fail(active.Id, "MappingTheRealm cancelled the route.");
            return;
        }

        var error = task.Exception?.GetBaseException();
        var code  = error?.Data["MappingTheRealm.Code"] as string;
        var text  = error?.Message;
        if (string.IsNullOrWhiteSpace(text))
        {
            try { text = _provider.LastFailure(); }
            catch { text = null; }
        }

        Fail(active.Id, $"Route failed{(code != null ? $" ({code})" : string.Empty)}: {text ?? "unknown reason"}");
    }

    private void UpdateSettling(long now)
    {
        if (_settling == null)
            return;

        bool mine, moving, pathing;
        try
        {
            mine    = _provider.IsPathingForCaller();
            moving  = _provider.IsMoving();
            pathing = _provider.IsPathing();
        }
        catch
        {
            _settling = null; // Provider unreachable: nothing of ours can still be running.
            return;
        }

        // Our route is released once the provider no longer attributes a route to us. A follower that is still moving
        // without any route is leftover local movement; a foreign route's follower is not ours to wait for.
        if (!mine && (!moving || pathing))
        {
            _settling = null;
            return;
        }

        if (now - _settling.SinceMs < SettleTimeoutMs)
            return;

        if (!mine)
        {
            _settling = null;
            return;
        }

        if (now - _settling.LastStopMs >= StopRetryMs)
        {
            _settling.LastStopMs = now;
            StopProvider();
        }

        WarnThrottled("settle", now,
            $"[Navigation] MappingTheRealm still reports a GBE route after move #{_settling.Id} finished; next move is blocked until it is released.");
    }

    private void TryStart(NativeMoveContext context, long now)
    {
        if (_active != null || _settling != null || _planning != null || _pending == null)
            return;

        var request = _pending;
        if (request.Territory != context.Territory)
        {
            _pending = null;
            Fail(request.Id, "Territory changed before the move started.");
            return;
        }

        if (context.Player is not { } player)
            return;

        bool pathing, mine, moving;
        try
        {
            pathing = _provider.IsPathing();
            mine    = _provider.IsPathingForCaller();
            moving  = _provider.IsMoving();
        }
        catch (Exception ex)
        {
            _pending = null;
            Fail(request.Id, $"MappingTheRealm state unavailable: {ex.Message}");
            return;
        }

        if (pathing && !mine)
        {
            _pending = null;
            Fail(request.Id, "MappingTheRealm is running another route; GBE will not take it over.");
            return;
        }

        if (request.Kind == RequestKind.Plan)
        {
            var cancel = new CancellationTokenSource();
            try
            {
                var task = _provider.CalculatePath(player, request.Destination, request.Fly, cancel.Token);
                _pending  = null;
                _planning = new Planning(request, cancel, task);
            }
            catch (Exception ex)
            {
                cancel.Dispose();
                _pending = null;
                Fail(request.Id, $"Path search could not start: {ex.Message}");
            }

            return;
        }

        if (moving || mine)
        {
            if (now - request.CreatedMs < PendingStartTimeoutMs)
                return;
            _pending = null;
            Fail(request.Id, "Local movement did not become idle; move was not started.");
            return;
        }

        if (request.Kind == RequestKind.Interact)
        {
            try
            {
                var task = request.ById
                    ? _provider.PathToInteractableById(request.Territory, request.BaseId, request.Range)
                    : _provider.PathToInteractable(request.Territory, request.Destination, request.BaseId, request.Range, request.Movement);
                _pending = null;
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _active = new Active(request.Id, task, null, false, request.Territory, now, request.BaseId);
                _debug?.Invoke($"[Navigation] Native interaction approach #{request.Id} started: base ID {request.BaseId} "
                  + $"{(request.ById ? "at its indexed placement" : $"near {request.Destination}")}, range {(request.Range > 0 ? $"{request.Range:F2}y" : "game interaction")}{request.Movement switch { NativeApproachMovement.Fly => ", flight allowed", NativeApproachMovement.Mount => ", ground mount allowed", _ => string.Empty }}.");
            }
            catch (Exception ex)
            {
                _pending = null;
                Fail(request.Id, $"Interaction approach could not start: {ex.Message}");
            }

            return;
        }

        if (request.Kind == RequestKind.NativeMoveTo)
        {
            try
            {
                var task = _provider.MoveTo(request.Destination, request.Fly);
                _pending = null;
                _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
                _active = new Active(request.Id, task, null, request.Fly, request.Territory, now);
                _debug?.Invoke($"[Navigation] Native MoveTo #{request.Id} started: {request.Destination}, fly={request.Fly}.");
            }
            catch (Exception ex)
            {
                _pending = null;
                Fail(request.Id, $"MoveTo could not start: {ex.Message}");
            }

            return;
        }

        try
        {
            var task = _provider.MoveAlongPath(request.Points, request.Fly);
            _pending = null;
            _ = task.ContinueWith(t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            _active = new Active(request.Id, task, new RouteProgressTracker(request.Points, request.Fly), request.Fly, request.Territory, now);
            _active.Tracker!.Update(player);
            _debug?.Invoke($"[Navigation] Native move #{request.Id} started: {request.Points.Length} waypoints, fly={request.Fly}.");
        }
        catch (Exception ex)
        {
            _pending = null;
            Fail(request.Id, $"Move could not start: {ex.Message}");
        }
    }

    private void SetOutcome(long id, NativeMoveOutcome outcome)
    {
        if (id != 0)
            _outcomes[id] = outcome;
    }

    private NativeMoveOutcome OutcomeOfLocked(long id)
        => _outcomes.TryGetValue(id, out var outcome) ? outcome : NativeMoveOutcome.Unknown;

    private void TrimOutcomes()
    {
        if (_outcomes.Count <= OutcomeHistory)
            return;
        var cutoff = _nextId - OutcomeHistory;
        var stale  = new List<long>();
        foreach (var key in _outcomes.Keys)
            if (key <= cutoff)
                stale.Add(key);
        foreach (var key in stale)
            _outcomes.Remove(key);
    }

    private void Fail(long id, string message)
    {
        SetOutcome(id, NativeMoveOutcome.Failed);
        LastFailure   = message;
        LastFailureId = id;
        WarnThrottled(message, _clock(), $"[Navigation] Native move #{id}: {message}");
    }

    private void WarnThrottled(string key, long now, string message)
    {
        if (_warned.TryGetValue(key, out var last) && now - last < WarningIntervalMs)
        {
            _debug?.Invoke(message);
            return;
        }

        if (_warned.Count > 64)
            _warned.Clear();
        _warned[key] = now;
        _warning?.Invoke(message);
    }
}
