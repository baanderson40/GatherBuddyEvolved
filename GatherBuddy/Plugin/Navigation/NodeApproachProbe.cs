using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using System;
using System.Linq;
using System.Numerics;

namespace GatherBuddy.Plugin.Navigation;

/// <summary>
/// Debug-only test of MappingTheRealm's <c>PathToInteractable</c> on the targeted, loaded gathering node. Never gathers; logs how the
/// route ended and whether the game allows interaction with that exact node. Uses MTR flight (UseMount/UseFlight true). Framework thread only.
/// </summary>
internal static class NodeApproachProbe
{
    private const double TimeoutSeconds = 60;

    private static long     _operation;
    private static ulong    _objectId;
    private static uint     _baseId;
    private static Vector3  _start;
    private static DateTime _started;

    public static string Status { get; private set; } = "Idle";

    public static bool IsRunning
        => _operation != 0;

    public static void Start()
    {
        if (_operation != 0)
        {
            Status = "Already running.";
            return;
        }

        var target = Dalamud.Targets.Target;
        if (target is not { ObjectKind: ObjectKind.GatheringPoint, IsTargetable: true })
        {
            Status = "Target a loaded, targetable gathering node first.";
            return;
        }

        if (!VNavmesh.Path.CanApproachInteractable())
        {
            Status = "MappingTheRealm with PathToInteractable is not the active navigation plugin.";
            return;
        }

        if (VNavmesh.IsNavigationBusy())
        {
            Status = "Navigation is busy; stop AutoGather or the current route first.";
            return;
        }

        _objectId  = target.GameObjectId;
        _baseId    = target.BaseId;
        _start     = Dalamud.Objects.LocalPlayer?.Position ?? Vector3.Zero;
        _started   = DateTime.UtcNow;
        // Flight only where the character can fly here (no distance threshold, so short flight approaches can still be probed).
        var movement = global::GatherBuddy.AutoGather.AutoGather.CanFlyHere() ? NativeApproachMovement.Fly
            : Dalamud.Conditions[ConditionFlag.Mounted] ? NativeApproachMovement.Mount : NativeApproachMovement.Walk;
        _operation = VNavmesh.Path.ApproachInteractable(target.Position, target.BaseId, movement);
        Status     = $"Approaching node {_baseId} (#{_operation}).";
        GatherBuddy.Log.Information($"[NodeApproachProbe] #{_operation}: node base {_baseId}, object {_objectId:X}, kind {target.ObjectKind}, "
          + $"position {target.Position}, player {_start} ({Vector3.Distance(_start, target.Position):F1}y), mounted {Dalamud.Conditions[ConditionFlag.Mounted]}, "
          + $"flying {Dalamud.Conditions[ConditionFlag.InFlight]}, movement {movement}.");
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

        var outcome = VNavmesh.Path.OutcomeOf(_operation);
        if (outcome == NativeMoveOutcome.Running)
        {
            if ((DateTime.UtcNow - _started).TotalSeconds > TimeoutSeconds)
            {
                GatherBuddy.Log.Warning($"[NodeApproachProbe] #{_operation}: timed out after {TimeoutSeconds:F0}s; stopping.");
                VNavmesh.Path.StopOperation(_operation);
            }

            return;
        }

        if (!VNavmesh.Path.IsOperationSettled(_operation))
            return;

        var node   = Dalamud.Objects.FirstOrDefault(o => o.GameObjectId == _objectId);
        var player = Dalamud.Objects.LocalPlayer?.Position ?? Vector3.Zero;
        var native = node != null ? NativeInteractionRange.NativeResult(_objectId) : -1;
        var ready  = NativeInteractionRange.IsReady(node, _objectId);
        var text   = node == null
            ? "node no longer loaded"
            : $"horizontal {Vector2.Distance(new(player.X, player.Z), new(node.Position.X, node.Position.Z)):F2}y, "
            + $"vertical {player.Y - node.Position.Y:F2}y, targetable {node.IsTargetable}";
        GatherBuddy.Log.Information($"[NodeApproachProbe] #{_operation} {outcome} after {(DateTime.UtcNow - _started).TotalSeconds:F1}s"
          + (outcome == NativeMoveOutcome.Completed ? string.Empty : $" ({VNavmesh.Path.LastFailure() ?? "stopped"})")
          + $": {text}, native range {native}, grounded {NativeInteractionRange.IsGrounded()}, mounted {Dalamud.Conditions[ConditionFlag.Mounted]}, "
          + $"ready {ready}, moved {Vector3.Distance(_start, player):F1}y.");
        Status     = $"#{_operation} {outcome}; ready {ready}; native range {native}. See log.";
        _operation = 0;
    }
}
