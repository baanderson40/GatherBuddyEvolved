using GatherBuddy.Utility;
using Dalamud.Plugin.Ipc;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using MeshStatus = (uint TerritoryId, bool GroundReady, bool FlightReady, bool JumpsReady, bool IsBuilding, float Progress);

namespace GatherBuddy.Plugin.Navigation;

/// <summary>
/// Native <c>MappingTheRealm.*</c> IPC (API version 1). Signatures follow MTR's checked-in typed client
/// (<c>IPC/MappingTheRealmIpc.cs</c>). The legacy <c>vnavmesh.*</c> bridge is never used.
/// </summary>
internal static class MappingTheRealmNative
{
    public const string InternalName       = "MappingTheRealm";
    public const int    MinimumApiVersion  = 1;
    private const long  AvailabilityTtlMs  = 1000;

    private static readonly ICallGateSubscriber<int>                                                               Version;
    private static readonly ICallGateSubscriber<bool>                                                              ReadyGate;
    private static readonly ICallGateSubscriber<bool>                                                              PathingGate;
    private static readonly ICallGateSubscriber<bool>                                                              PathingForCallerGate;
    private static readonly ICallGateSubscriber<bool>                                                              MovingGate;
    private static readonly ICallGateSubscriber<bool>                                                              PathfindingGate;
    private static readonly ICallGateSubscriber<MeshStatus>                                                        MeshStatusGate;
    private static readonly ICallGateSubscriber<Vector3, float, float, Vector3?>                                   NearestGate;
    private static readonly ICallGateSubscriber<Vector3, bool, float, Vector3?>                                    FloorGate;
    private static readonly ICallGateSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>        PathGate;
    private static readonly ICallGateSubscriber<Vector3[], bool, Task>                                             MoveAlongPathGate;
    private static readonly ICallGateSubscriber<Vector3, bool, Task>                                               MoveToGate;
    private static readonly ICallGateSubscriber<Vector3?>                                                          MapFlagGate;
    private static readonly ICallGateSubscriber<object>                                                            StopGate;
    private static readonly ICallGateSubscriber<(string Code, string Message, string Report)>                       LastFailureGate;
    private static readonly ICallGateSubscriber<string>                                                            NavigationStatusGate;
    private static readonly ICallGateSubscriber<uint, Vector3, uint, float, MtrMovementOptions?, Task>              InteractableGate;
    private static readonly ICallGateSubscriber<uint, uint, float, MtrMovementOptions?, Task>                       InteractableByIdGate;

    private static long    _availabilityChecked;
    private static bool    _available;
    private static string? _problem = "MappingTheRealm has not been checked yet.";
    private static int     _apiVersion;
    private static long    _lastQueryWarning;
    private static int     _outstandingQueries;

    /// <summary>GBE path searches issued through the facade that have not completed yet.</summary>
    public static bool HasOutstandingQueries
        => Volatile.Read(ref _outstandingQueries) > 0;

    public static readonly NativeMoveController Movement;

    static MappingTheRealmNative()
    {
        var pi = Dalamud.PluginInterface;
        Version              = pi.GetIpcSubscriber<int>("MappingTheRealm.ApiVersion");
        ReadyGate            = pi.GetIpcSubscriber<bool>("MappingTheRealm.IsReady");
        PathingGate          = pi.GetIpcSubscriber<bool>("MappingTheRealm.IsPathing");
        PathingForCallerGate = pi.GetIpcSubscriber<bool>("MappingTheRealm.IsPathingForCaller");
        MovingGate           = pi.GetIpcSubscriber<bool>("MappingTheRealm.IsMoving");
        PathfindingGate      = pi.GetIpcSubscriber<bool>("MappingTheRealm.IsPathfinding");
        MeshStatusGate       = pi.GetIpcSubscriber<MeshStatus>("MappingTheRealm.GetMeshStatus");
        NearestGate          = pi.GetIpcSubscriber<Vector3, float, float, Vector3?>("MappingTheRealm.GetNearestPointOnMesh");
        FloorGate            = pi.GetIpcSubscriber<Vector3, bool, float, Vector3?>("MappingTheRealm.GetFloor");
        PathGate             = pi.GetIpcSubscriber<Vector3, Vector3, bool, CancellationToken, Task<Vector3[]>>("MappingTheRealm.CalculatePath");
        MoveAlongPathGate    = pi.GetIpcSubscriber<Vector3[], bool, Task>("MappingTheRealm.MoveAlongPath");
        MoveToGate           = pi.GetIpcSubscriber<Vector3, bool, Task>("MappingTheRealm.MoveTo");
        MapFlagGate          = pi.GetIpcSubscriber<Vector3?>("MappingTheRealm.GetMapFlagPosition");
        StopGate             = pi.GetIpcSubscriber<object>("MappingTheRealm.Stop");
        LastFailureGate      = pi.GetIpcSubscriber<(string Code, string Message, string Report)>("MappingTheRealm.GetLastRouteFailure");
        NavigationStatusGate = pi.GetIpcSubscriber<string>("MappingTheRealm.GetNavigationStatus");
        InteractableGate     = pi.GetIpcSubscriber<uint, Vector3, uint, float, MtrMovementOptions?, Task>("MappingTheRealm.PathToInteractable");
        InteractableByIdGate = pi.GetIpcSubscriber<uint, uint, float, MtrMovementOptions?, Task>("MappingTheRealm.PathToInteractableById");
        Movement = new NativeMoveController(new Provider(), () => Environment.TickCount64,
            message => GatherBuddy.Log.Debug(message), message => GatherBuddy.Log.Warning(message));
    }

    /// <summary>MTR is loaded, reports a supported API version and registers every channel GBE uses.</summary>
    public static bool Available
    {
        get
        {
            Refresh();
            return _available;
        }
    }

    /// <summary>Why MTR cannot be used, or null when available.</summary>
    public static string? Problem
    {
        get
        {
            Refresh();
            return _problem;
        }
    }

    /// <summary>MTR is available and registers <c>PathToInteractable</c>. Checked separately so an MTR build without it still
    /// provides coordinate navigation.</summary>
    public static bool CanApproachInteractables
        => Available && Query(() => InteractableGate.HasFunction, false, "PathToInteractable");

    /// <summary>MTR registers <c>MoveTo</c> (plans and follows its own route). Optional: only the debug ground-route probe uses it.</summary>
    public static bool CanNativeMoveTo
        => Available && Query(() => MoveToGate.HasFunction, false, "MoveTo");

    /// <summary>MTR's ground mesh in this zone has jumps ready and MTR's jump setting allows them.</summary>
    public static bool AreJumpsReady()
        => MeshStatus() is { JumpsReady: true } status && status.TerritoryId == Dalamud.ClientState.TerritoryType;

    /// <summary>Map flag in the current zone, resolved by MTR to a floor point; null without a flag or the IPC.</summary>
    public static Vector3? MapFlagPosition()
        => Available ? Query(() => MapFlagGate.HasFunction ? MapFlagGate.InvokeFunc() : null, null, "GetMapFlagPosition") : null;

    /// <summary>MTR also registers <c>PathToInteractableById</c> (placement from MTR's own NPC/object index).</summary>
    public static bool CanApproachInteractablesById
        => CanApproachInteractables && Query(() => InteractableByIdGate.HasFunction, false, "PathToInteractableById");

    /// <summary>
    /// Same-zone, walking-only options for final approaches: no teleport, aethernet, warp, porter, housing entry, mount or flight,
    /// and never queue behind or take over another route.
    /// </summary>
    internal static readonly MtrMovementOptions LocalApproachOptions = new()
    {
        StayInZone       = true,
        ReplaceOwnRoute  = false,
        QueueIfBusy      = false,
        EnterHouse       = false,
        UseAetherytes    = false,
        UseAethernet     = false,
        UseWarps         = false,
        UseChocoboPorter = false,
        UseMount         = false,
        UseFlight        = false,
    };

    /// <summary>Same as <see cref="LocalApproachOptions"/> but MTR may ride a ground mount (no flight), so a mounted player is not
    /// dismounted before a long ground approach.</summary>
    internal static readonly MtrMovementOptions GroundMountApproachOptions = LocalApproachOptions with
    {
        UseMount = true,
    };

    /// <summary>Same as <see cref="LocalApproachOptions"/> but MTR may mount and fly.</summary>
    internal static readonly MtrMovementOptions FlightApproachOptions = LocalApproachOptions with
    {
        UseMount  = true,
        UseFlight = true,
    };

    public static int ApiVersion
    {
        get
        {
            Refresh();
            return _apiVersion;
        }
    }

    private static void Refresh()
    {
        var now = Environment.TickCount64;
        if (_availabilityChecked != 0 && now - _availabilityChecked < AvailabilityTtlMs)
            return;
        _availabilityChecked = now;
        (_available, _problem) = Probe();
    }

    private static (bool, string?) Probe()
    {
        try
        {
            if (!ReflectionHelpers.IsPluginLoaded(InternalName))
            {
                _apiVersion = 0;
                return (false, "MappingTheRealm is selected but not loaded.");
            }

            if (!Version.HasFunction)
                return (false, "MappingTheRealm is loading; its IPC is not registered yet.");

            _apiVersion = Version.InvokeFunc();
            if (_apiVersion < MinimumApiVersion)
                return (false, $"MappingTheRealm IPC version {_apiVersion} is unsupported; GBE needs version {MinimumApiVersion} or later.");

            var missing = new List<string>();
            void Need(bool registered, string name)
            {
                if (!registered)
                    missing.Add(name);
            }

            Need(ReadyGate.HasFunction, "IsReady");
            Need(PathingGate.HasFunction, "IsPathing");
            Need(PathingForCallerGate.HasFunction, "IsPathingForCaller");
            Need(MovingGate.HasFunction, "IsMoving");
            Need(PathfindingGate.HasFunction, "IsPathfinding");
            Need(MeshStatusGate.HasFunction, "GetMeshStatus");
            Need(NearestGate.HasFunction, "GetNearestPointOnMesh");
            Need(FloorGate.HasFunction, "GetFloor");
            Need(PathGate.HasFunction, "CalculatePath");
            Need(MoveAlongPathGate.HasFunction, "MoveAlongPath");
            Need(StopGate.HasAction, "Stop");
            return missing.Count == 0
                ? (true, null)
                : (false, $"MappingTheRealm is missing IPC {string.Join(", ", missing)}; update MappingTheRealm.");
        }
        catch (Exception ex)
        {
            return (false, $"MappingTheRealm IPC check failed: {ex.Message}");
        }
    }

    public static void Update()
    {
        if (!Movement.IsBusy)
            return;
        var player = Dalamud.Objects.LocalPlayer?.Position;
        Movement.Update(new NativeMoveContext(Environment.TickCount64, Dalamud.ClientState.TerritoryType, player, Available));
    }

    public static void Shutdown()
        => Movement.Abandon("GBE is unloading.");

    private static T Query<T>(Func<T> query, T fallback, string name)
    {
        try
        {
            return query();
        }
        catch (Exception ex)
        {
            var now = Environment.TickCount64;
            if (now - _lastQueryWarning > 5000)
            {
                _lastQueryWarning = now;
                GatherBuddy.Log.Debug($"[Navigation] MappingTheRealm.{name} failed: {ex.Message}");
            }

            return fallback;
        }
    }

    public static MeshStatus? MeshStatus()
        => Query<MeshStatus?>(() => MeshStatusGate.InvokeFunc(), null, "GetMeshStatus");

    /// <summary>Session ready and the current territory's ground mesh is built.</summary>
    public static bool IsGroundReady()
    {
        if (!Query(() => ReadyGate.InvokeFunc(), false, "IsReady"))
            return false;
        return MeshStatus() is { GroundReady: true } status && status.TerritoryId == Dalamud.ClientState.TerritoryType;
    }

    public static bool IsFlightReady()
        => MeshStatus() is { FlightReady: true } status && status.TerritoryId == Dalamud.ClientState.TerritoryType;

    public static float BuildProgress()
        => MeshStatus() is { } status ? status.IsBuilding ? status.Progress : status.GroundReady ? 1f : -1f : -1f;

    public static string ReadinessText()
    {
        if (!Available)
            return Problem ?? "MappingTheRealm is unavailable.";
        if (!Query(() => ReadyGate.InvokeFunc(), false, "IsReady"))
            return "Waiting for MappingTheRealm to finish loading...";
        if (MeshStatus() is not { } status)
            return "Waiting for MappingTheRealm mesh status...";
        if (status.IsBuilding)
            return status.Progress >= 0 ? $"Waiting for MappingTheRealm mesh build ({status.Progress:P0})..." : "Waiting for MappingTheRealm mesh build...";
        if (status.TerritoryId != Dalamud.ClientState.TerritoryType)
            return "Waiting for MappingTheRealm to load this zone...";
        return status.GroundReady ? "MappingTheRealm mesh ready." : "MappingTheRealm has no ground mesh for this zone yet.";
    }

    public static bool IsPathing()
        => Query(() => PathingGate.InvokeFunc(), false, "IsPathing");

    /// <summary>Some route is active and it is not GBE's.</summary>
    public static bool IsForeignRouteActive()
        => IsPathing() && !Query(() => PathingForCallerGate.InvokeFunc(), true, "IsPathingForCaller");

    /// <summary>MTR's local follower is moving the character (any owner, with or without a route).</summary>
    public static bool IsMoving()
        => Query(() => MovingGate.InvokeFunc(), false, "IsMoving");

    /// <summary>
    /// <see cref="IsForeignRouteActive"/>, or MTR moving the character without any route (standalone <c>/mtr moveto</c> and
    /// similar) while GBE owns no movement (<paramref name="ownMovementActive"/>).
    /// </summary>
    public static bool IsForeignMovementActive(bool ownMovementActive)
    {
        var pathing = IsPathing();
        var mine    = Query(() => PathingForCallerGate.InvokeFunc(), true, "IsPathingForCaller");
        var moving  = !pathing && IsMoving();
        return NativeApproachRules.IsForeignMovement(pathing, mine, moving, ownMovementActive);
    }

    public static bool IsPathfinding()
        => Query(() => PathfindingGate.InvokeFunc(), false, "IsPathfinding");

    public static string NavigationStatus()
        => NavigationStatusGate.HasFunction ? Query(() => NavigationStatusGate.InvokeFunc(), "Unknown", "GetNavigationStatus") : "Unknown";

    public static Vector3? NearestPoint(Vector3 point, float halfExtentXZ, float halfExtentY)
        => Query(() => NearestGate.InvokeFunc(point, halfExtentXZ, halfExtentY), null, "GetNearestPointOnMesh");

    public static Vector3? PointOnFloor(Vector3 point, bool allowUnreachable, float halfExtentXZ)
        => Query(() => FloorGate.InvokeFunc(point, allowUnreachable, halfExtentXZ), null, "GetFloor");

    /// <summary>Path query in vnavmesh's shape: cancellation propagates; other failures become an empty path.</summary>
    public static async Task<List<Vector3>> CalculatePath(Vector3 from, Vector3 to, bool fly, CancellationToken token)
    {
        Interlocked.Increment(ref _outstandingQueries);
        try
        {
            var path = await PathGate.InvokeFunc(from, to, fly, token).ConfigureAwait(false);
            return path?.ToList() ?? [];
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Debug($"[Navigation] MappingTheRealm.CalculatePath {from} -> {to} (fly={fly}) failed: {ex.Message}");
            return [];
        }
        finally
        {
            Interlocked.Decrement(ref _outstandingQueries);
        }
    }

    private sealed class Provider : INativeMovementProvider
    {
        public bool IsPathing()
            => PathingGate.InvokeFunc();

        public bool IsPathingForCaller()
            => PathingForCallerGate.InvokeFunc();

        public bool IsMoving()
            => MovingGate.InvokeFunc();

        public Task<Vector3[]> CalculatePath(Vector3 from, Vector3 to, bool fly, CancellationToken token)
            => PathGate.InvokeFunc(from, to, fly, token);

        public Task MoveAlongPath(Vector3[] points, bool fly)
            => MoveAlongPathGate.InvokeFunc(points, fly);

        public Task MoveTo(Vector3 destination, bool fly)
            => MoveToGate.InvokeFunc(destination, fly);

        public Task PathToInteractable(uint territory, Vector3 position, uint baseId, float range,
            NativeApproachMovement movement = NativeApproachMovement.Walk)
            => InteractableGate.InvokeFunc(territory, position, baseId, range, movement switch
            {
                NativeApproachMovement.Fly   => FlightApproachOptions,
                NativeApproachMovement.Mount => GroundMountApproachOptions,
                _                            => LocalApproachOptions,
            });

        public Task PathToInteractableById(uint territory, uint baseId, float range)
            => InteractableByIdGate.InvokeFunc(territory, baseId, range, LocalApproachOptions);

        public void Stop()
            => StopGate.InvokeAction();

        public string? LastFailure()
        {
            if (!LastFailureGate.HasFunction)
                return null;
            var (code, message, _) = LastFailureGate.InvokeFunc();
            return string.IsNullOrWhiteSpace(message) ? null : string.IsNullOrWhiteSpace(code) ? message : $"{code}: {message}";
        }
    }
}

/// <summary>
/// Mirror of MTR's <c>MappingTheRealm.Ipc.MovementOptions</c> (<c>IPC/MovementOptions.cs</c>). Dalamud converts IPC payloads between
/// plugins by member name, so the property names must match; null means "use the player's MTR setting".
/// </summary>
public sealed record MtrMovementOptions
{
    public bool?   ReplaceOwnRoute                 { get; init; }
    public bool?   QueueIfBusy                     { get; init; }
    public bool?   EnterHouse                      { get; init; }
    public bool?   StayInZone                      { get; init; }
    public string? Profile                         { get; init; }
    public bool?   PreferCheapest                  { get; init; }
    public bool?   PreferFastest                   { get; init; }
    public int?    MinimumPaidTravelSavingsSeconds { get; init; }
    public bool?   UseMount                        { get; init; }
    public bool?   UseMountRoulette                { get; init; }
    public uint?   MountId                         { get; init; }
    public bool?   LandAndDismount                 { get; init; }
    public bool?   UseFlight                       { get; init; }
    public bool?   UseSprint                       { get; init; }
    public uint?   MinMountDistance                { get; init; }
    public uint?   MinRunDistance                  { get; init; }
    public bool?   UseAetherytes                   { get; init; }
    public bool?   UseAethernet                    { get; init; }
    public bool?   UseWarps                        { get; init; }
    public bool?   UseChocoboPorter                { get; init; }
    public bool?   UseConnectionCheck              { get; init; }
    public int?    MinimumGilReserve               { get; init; }
    public uint[]? ExcludedAetheryteIds            { get; init; }
}
