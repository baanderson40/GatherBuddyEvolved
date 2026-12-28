using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using System;
using System.Numerics;

namespace GatherBuddy.Plugin.Navigation;

/// <summary>
/// Debug-only comparison of two MappingTheRealm ground routes to the same destination, captured once from the targeted gathering
/// node (the ground point GBE's coordinate route to that node would use) or from the map flag:
/// GBE's coordinate routing (<c>CalculatePath</c> then <c>MoveAlongPath</c>, which drops planned jumps) and MTR's own <c>MoveTo</c>
/// (plans and follows inside MTR, keeping jumps). Always <c>fly=false</c>; MTR's settings are not changed. Logs
/// <c>[GroundRouteProbe]</c>. Framework thread only.
/// </summary>
internal static class GroundRouteProbe
{
    private const double TimeoutSeconds = 60;

    public enum Mode
    {
        WaypointFollow,
        NativeMoveTo,
    }

    private static long     _operation;
    private static Mode     _mode;
    private static Vector3  _start;
    private static DateTime _started;
    private static int      _jumps;
    private static bool     _wasJumping;
    private static float    _closest;

    public static Vector3? Destination { get; private set; }
    /// <summary>How the destination was chosen (node and endpoint, or map flag).</summary>
    public static string   DestinationSource { get; private set; } = "none";
    public static uint     DestinationTerritory { get; private set; }
    public static string   Status { get; private set; } = "Idle";

    public static bool IsRunning
        => _operation != 0;

    /// <summary>
    /// Captures the ground point GBE's coordinate route to the targeted, loaded gathering node would use (auto-offset when enabled,
    /// otherwise the landable mesh point beside the node) as the shared destination for both runs.
    /// </summary>
    public static void SetDestinationFromTarget()
    {
        if (_operation != 0)
        {
            Status = "Stop the running probe first.";
            return;
        }

        if (!VNavmesh.IsMappingTheRealm)
        {
            Status = "MappingTheRealm is not the active navigation plugin.";
            return;
        }

        var target = Dalamud.Targets.Target;
        if (target is not { ObjectKind: ObjectKind.GatheringPoint })
        {
            Status = "Target a loaded gathering node first.";
            return;
        }

        var endpoint = global::GatherBuddy.AutoGather.AutoGather.DebugNodeRouteTarget(target.Position, target.BaseId, out var offset);
        Destination          = endpoint;
        DestinationTerritory = Dalamud.ClientState.TerritoryType;
        DestinationSource    = $"node {target.BaseId} at {target.Position}, {(offset ? "auto-offset" : "landable ground point")} "
          + $"{Vector3.Distance(endpoint, target.Position):F2}y from it";
        Status               = $"Destination set: {endpoint}.";
        GatherBuddy.Log.Information($"[GroundRouteProbe] Destination {endpoint} in territory {DestinationTerritory} from {DestinationSource}.");
    }

    /// <summary>Captures the current map flag (floor point from MTR) as the shared destination for both runs.</summary>
    public static void SetDestinationFromFlag()
    {
        if (_operation != 0)
        {
            Status = "Stop the running probe first.";
            return;
        }

        if (!MappingTheRealmNative.Available)
        {
            Status = $"MappingTheRealm unavailable: {MappingTheRealmNative.Problem}";
            return;
        }

        if (MappingTheRealmNative.MapFlagPosition() is not { } flag)
        {
            Status = "No map flag in this zone (or MTR found no floor under it).";
            return;
        }

        Destination          = flag;
        DestinationTerritory = Dalamud.ClientState.TerritoryType;
        DestinationSource    = "map flag";
        Status               = $"Destination set: {flag}.";
        GatherBuddy.Log.Information($"[GroundRouteProbe] Destination {flag} in territory {DestinationTerritory} from the map flag.");
    }

    public static void Start(Mode mode)
    {
        if (_operation != 0)
        {
            Status = "Already running.";
            return;
        }

        if (Destination is not { } destination || DestinationTerritory != Dalamud.ClientState.TerritoryType)
        {
            Status = "Set the destination from a target node or map flag in this zone first.";
            return;
        }

        if (global::GatherBuddy.GatherBuddy.AutoGather?.Enabled == true)
        {
            Status = "Stop AutoGather first.";
            return;
        }

        if (!VNavmesh.IsMappingTheRealm)
        {
            Status = "MappingTheRealm is not the active navigation plugin.";
            return;
        }

        if (mode == Mode.NativeMoveTo && !MappingTheRealmNative.CanNativeMoveTo)
        {
            Status = "This MappingTheRealm build does not register MoveTo.";
            return;
        }

        if (VNavmesh.IsNavigationBusy())
        {
            Status = "Navigation is busy; stop the current route first.";
            return;
        }

        if (Dalamud.Conditions[ConditionFlag.InFlight] || Dalamud.Conditions[ConditionFlag.Diving]
         || Dalamud.Conditions[ConditionFlag.Jumping] || Dalamud.Conditions[ConditionFlag.Jumping61])
        {
            Status = "Start on the ground (not flying, diving or jumping).";
            return;
        }

        var player = Dalamud.Objects.LocalPlayer;
        if (player == null)
        {
            Status = "Player unavailable.";
            return;
        }

        _mode       = mode;
        _start      = player.Position;
        _started    = DateTime.UtcNow;
        _jumps      = 0;
        _wasJumping = false;
        _closest    = Vector3.Distance(_start, destination);
        var territory = Dalamud.ClientState.TerritoryType;
        _operation = mode == Mode.NativeMoveTo
            ? MappingTheRealmNative.Movement.NativeMoveTo(destination, false, territory)
            : MappingTheRealmNative.Movement.PlanAndMove(destination, false, territory);
        Status = $"{mode} #{_operation} running.";
        GatherBuddy.Log.Information($"[GroundRouteProbe] {mode} #{_operation}: start {_start}, destination {destination} ({DestinationSource}) "
          + $"({Vector3.Distance(_start, destination):F1}y), mounted {Dalamud.Conditions[ConditionFlag.Mounted]}, fly=false.");
    }

    public static void Stop()
    {
        if (_operation == 0)
            return;
        VNavmesh.Path.StopOperation(_operation);
        Status = $"Stop requested for #{_operation}.";
    }

    public static void Update()
    {
        if (_operation == 0)
            return;

        var player = Dalamud.Objects.LocalPlayer?.Position;
        var jumping = Dalamud.Conditions[ConditionFlag.Jumping] || Dalamud.Conditions[ConditionFlag.Jumping61];
        if (jumping && !_wasJumping)
        {
            ++_jumps;
            GatherBuddy.Log.Information($"[GroundRouteProbe] #{_operation}: jump {_jumps} observed at {player}.");
        }

        _wasJumping = jumping;
        if (player is { } p && Destination is { } d)
            _closest = MathF.Min(_closest, Vector3.Distance(p, d));

        var outcome = MappingTheRealmNative.Movement.OutcomeOf(_operation);
        if (outcome == NativeMoveOutcome.Running)
        {
            if ((DateTime.UtcNow - _started).TotalSeconds > TimeoutSeconds)
            {
                GatherBuddy.Log.Warning($"[GroundRouteProbe] #{_operation}: timed out after {TimeoutSeconds:F0}s; stopping.");
                VNavmesh.Path.StopOperation(_operation);
            }

            Status = $"{_mode} #{_operation} running {(DateTime.UtcNow - _started).TotalSeconds:F0}s, jumps {_jumps}.";
            return;
        }

        if (!VNavmesh.Path.IsOperationSettled(_operation))
            return;

        var end = player ?? Vector3.Zero;
        var dest = Destination ?? end;
        var horizontal = Vector2.Distance(new(end.X, end.Z), new(dest.X, dest.Z));
        var failure = outcome == NativeMoveOutcome.Completed ? string.Empty
            : $" ({MappingTheRealmNative.Movement.FailureOf(_operation) ?? "stopped"})";
        GatherBuddy.Log.Information($"[GroundRouteProbe] {_mode} #{_operation} {outcome}{failure} after {(DateTime.UtcNow - _started).TotalSeconds:F1}s: "
          + $"end {end}, to destination horizontal {horizontal:F2}y, vertical {end.Y - dest.Y:F2}y, closest {_closest:F2}y, "
          + $"jumps observed {_jumps}, moved {Vector3.Distance(_start, end):F1}y, start {_start}.");
        Status     = $"{_mode} #{_operation} {outcome}; {horizontal:F1}y from destination; jumps {_jumps}. See log.";
        _operation = 0;
    }
}
