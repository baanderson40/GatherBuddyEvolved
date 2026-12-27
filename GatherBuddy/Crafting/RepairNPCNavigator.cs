using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Enums;
using Dalamud.Game.ClientState.Objects.Types;
using GatherBuddy.Plugin;
using GatherBuddy.Plugin.Navigation;
using GatherBuddy.SeFunctions;
using System;
using System.Numerics;

namespace GatherBuddy.Crafting;

public class RepairNPCNavigator
{
    private enum NavigationState
    {
        Idle,
        Teleporting,
        WaitingForTeleport,
        WaitingForZoneLoad,
        Navigating,
        Arrived,
        Failed
    }

    private NavigationState _state = NavigationState.Idle;
    private RepairNPCData? _targetNPC;
    private DateTime _stateStartTime;
    private bool _teleportAttempted;
    private const double TeleportCooldown = 3.0;
    private DateTime _lastMeshWaitLog = DateTime.MinValue;
    private const double ZoneLoadWait = 5.0;
    private const double NavigationTimeout = 60.0;
    private const double MeshWaitTimeout = 300.0;
    private const float  LiveNpcSearchRadius = 15f;

    // MappingTheRealm interaction approach: operation identity, and whether a verified arrival waits for settlement.
    private long _operation;
    private bool _arrivalPending;

    public bool IsComplete => _state == NavigationState.Arrived || _state == NavigationState.Failed;
    public bool IsFailed => _state == NavigationState.Failed;
    public bool IsNavigating => _state != NavigationState.Idle && !IsComplete;

    public void StartNavigation(RepairNPCData targetNPC)
    {
        _targetNPC = targetNPC;
        _state = NavigationState.Idle;
        _teleportAttempted = false;
        _stateStartTime = DateTime.UtcNow;
        _operation = 0;
        _arrivalPending = false;

        GatherBuddy.Log.Information($"[RepairNPCNavigator] Starting navigation to {targetNPC.Name} in territory {targetNPC.TerritoryType}");

        if (Dalamud.ClientState.TerritoryType == targetNPC.TerritoryType)
        {
            var playerPos = Dalamud.Objects.LocalPlayer?.Position ?? Vector3.Zero;
            if (playerPos != Vector3.Zero)
            {
                var distance = Vector3.Distance(playerPos, targetNPC.Position);
                if (distance <= 7f)
                {
                    GatherBuddy.Log.Information($"[RepairNPCNavigator] Already near target NPC ({distance:F1}m)");
                    _state = NavigationState.Arrived;
                    return;
                }
            }

            _state = NavigationState.WaitingForZoneLoad;
            _stateStartTime = DateTime.UtcNow;
        }
        else
        {
            _state = NavigationState.Teleporting;
        }
    }

    public void Update()
    {
        if (_targetNPC == null || _state == NavigationState.Idle || IsComplete)
        {
            return;
        }

        try
        {
            switch (_state)
            {
                case NavigationState.Teleporting:
                    UpdateTeleporting();
                    break;
                case NavigationState.WaitingForTeleport:
                    UpdateWaitingForTeleport();
                    break;
                case NavigationState.WaitingForZoneLoad:
                    UpdateWaitingForZoneLoad();
                    break;
                case NavigationState.Navigating:
                    UpdateNavigating();
                    break;
            }
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[RepairNPCNavigator] Error in Update: {ex.Message}");
            _state = NavigationState.Failed;
        }
    }

    private void UpdateTeleporting()
    {
        if (Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51])
        {
            return;
        }

        if (!_teleportAttempted)
        {
            var aetheryteId = FindNearestAetheryteForTerritory(_targetNPC!.TerritoryType);
            if (aetheryteId == 0)
            {
                GatherBuddy.Log.Error($"[RepairNPCNavigator] Could not find aetheryte for territory {_targetNPC.TerritoryType}");
                _state = NavigationState.Failed;
                return;
            }

            GatherBuddy.Log.Information($"[RepairNPCNavigator] Teleporting to aetheryte {aetheryteId}");
            if (Teleporter.Teleport(aetheryteId))
            {
                _teleportAttempted = true;
                _stateStartTime = DateTime.UtcNow;
                _state = NavigationState.WaitingForTeleport;
            }
            else
            {
                GatherBuddy.Log.Error($"[RepairNPCNavigator] Failed to teleport");
                _state = NavigationState.Failed;
            }
        }
    }

    private void UpdateWaitingForTeleport()
    {
        if (Lifestream.Enabled && Lifestream.IsBusy())
        {
            return;
        }

        if ((DateTime.UtcNow - _stateStartTime).TotalSeconds < TeleportCooldown)
        {
            return;
        }

        if (Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51])
        {
            return;
        }

        if (Dalamud.ClientState.TerritoryType == _targetNPC!.TerritoryType)
        {
            GatherBuddy.Log.Debug($"[RepairNPCNavigator] Arrived in correct territory, waiting for zone load");
            _state = NavigationState.WaitingForZoneLoad;
            _stateStartTime = DateTime.UtcNow;
        }
        else if ((DateTime.UtcNow - _stateStartTime).TotalSeconds > 30)
        {
            GatherBuddy.Log.Error($"[RepairNPCNavigator] Teleport timeout - still in territory {Dalamud.ClientState.TerritoryType}, expected {_targetNPC.TerritoryType}");
            _state = NavigationState.Failed;
        }
    }

    private void UpdateWaitingForZoneLoad()
    {
        if (Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51])
        {
            return;
        }

        var playerPos = Dalamud.Objects.LocalPlayer?.Position ?? Vector3.Zero;
        if (playerPos == Vector3.Zero)
        {
            return;
        }

        if (Lifestream.Enabled && Lifestream.IsBusy())
        {
            return;
        }

        if ((DateTime.UtcNow - _stateStartTime).TotalSeconds < ZoneLoadWait)
        {
            return;
        }

        // Cold meshes can take minutes to build; wait on readiness rather than starting a doomed path.
        if (!VNavmesh.Nav.IsReady())
        {
            if ((DateTime.UtcNow - _stateStartTime).TotalSeconds > MeshWaitTimeout)
            {
                GatherBuddy.Log.Error($"[RepairNPCNavigator] Navigation mesh not ready after {MeshWaitTimeout:F0}s: {VNavmesh.Nav.ReadinessText()}");
                _state = NavigationState.Failed;
                return;
            }
            if ((DateTime.UtcNow - _lastMeshWaitLog).TotalSeconds >= 10)
            {
                _lastMeshWaitLog = DateTime.UtcNow;
                GatherBuddy.Log.Debug($"[RepairNPCNavigator] {VNavmesh.Nav.ReadinessText()}");
            }
            return;
        }

        GatherBuddy.Log.Information($"[RepairNPCNavigator] Zone loaded, starting navigation");
        StartVNavmeshNavigation();
    }

    private void StartVNavmeshNavigation()
    {
        if (_targetNPC is not { } target)
        {
            GatherBuddy.Log.Warning("[RepairNPCNavigator] Repair target unavailable; navigation not started.");
            _state = NavigationState.Failed;
            return;
        }
        try
        {
            GatherBuddy.Log.Information($"[RepairNPCNavigator] Starting {VNavmesh.ActivePluginName} navigation to {target.Position}");
            // Never take over another MappingTheRealm route; the navigating state restarts once it finishes.
            if (!VNavmesh.IsForeignRouteActive())
                StartMovement(target);
            _state = NavigationState.Navigating;
            _stateStartTime = DateTime.UtcNow;
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[RepairNPCNavigator] Failed to start navigation: {ex.Message}");
            _state = NavigationState.Failed;
        }
    }

    private void UpdateNavigating()
    {
        var playerPos = Dalamud.Objects.LocalPlayer?.Position ?? Vector3.Zero;
        if (playerPos == Vector3.Zero)
        {
            return;
        }

        if (Dalamud.ClientState.TerritoryType != _targetNPC!.TerritoryType)
        {
            GatherBuddy.Log.Warning($"[RepairNPCNavigator] Territory changed during navigation, restarting");
            if (_operation != 0)
                VNavmesh.Path.StopOperation(_operation);
            _operation      = 0;
            _arrivalPending = false;
            _state = NavigationState.Teleporting;
            _teleportAttempted = false;
            return;
        }

        if (_operation != 0)
        {
            UpdateNativeApproach(playerPos);
            return;
        }

        var distance = Vector3.Distance(playerPos, _targetNPC.Position);

        if (distance <= 7f)
        {
            GatherBuddy.Log.Information($"[RepairNPCNavigator] Arrived at repair NPC ({distance:F1}m)");
            VNavmesh.Path.Stop();
            _state = NavigationState.Arrived;
            return;
        }

        if ((DateTime.UtcNow - _stateStartTime).TotalSeconds > NavigationTimeout)
        {
            GatherBuddy.Log.Error($"[RepairNPCNavigator] Navigation timeout - still {distance:F1}m away");
            VNavmesh.Path.Stop();
            _state = NavigationState.Failed;
            return;
        }

        // A path search in progress is not a stopped path; restarting it would churn the request.
        if (!VNavmesh.Path.IsRunning() && !VNavmesh.SimpleMove.PathfindInProgress() && !VNavmesh.IsForeignRouteActive())
        {
            GatherBuddy.Log.Debug($"[RepairNPCNavigator] Path stopped, restarting navigation ({distance:F1}m remaining)"
              + (VNavmesh.Path.LastFailure() is { } failure ? $"; last failure: {failure}" : string.Empty));
            try
            {
                StartMovement(_targetNPC);
            }
            catch (Exception ex)
            {
                GatherBuddy.Log.Error($"[RepairNPCNavigator] Failed to restart navigation: {ex.Message}");
                _state = NavigationState.Failed;
            }
        }
    }

    private void StartMovement(RepairNPCData target)
    {
        if (VNavmesh.Path.CanApproachInteractable() && target.DataId != 0)
        {
            // MTR picks reachable ground in the game's interaction range; the exact NPC point may be behind a counter.
            _operation      = VNavmesh.Path.ApproachInteractable(target.Position, target.DataId);
            _arrivalPending = false;
            _stateStartTime = DateTime.UtcNow;
            GatherBuddy.Log.Debug($"[RepairNPCNavigator] Native interaction approach #{_operation} to {target.Name} (base {target.DataId})");
            return;
        }

        VNavmesh.SimpleMove.PathfindAndMoveTo(target.Position, false);
    }

    private void UpdateNativeApproach(Vector3 playerPos)
    {
        var target = _targetNPC!;
        if (_arrivalPending)
        {
            // Hand off to the repair menu only after MTR released the route.
            if (VNavmesh.Path.IsOperationSettled(_operation))
            {
                _operation = 0;
                _state     = NavigationState.Arrived;
            }
            else if ((DateTime.UtcNow - _stateStartTime).TotalSeconds > NavigationTimeout)
            {
                GatherBuddy.Log.Error("[RepairNPCNavigator] MappingTheRealm did not release the finished approach");
                _state = NavigationState.Failed;
            }
            return;
        }

        switch (VNavmesh.Path.OutcomeOf(_operation))
        {
            case NativeMoveOutcome.Running:
                if ((DateTime.UtcNow - _stateStartTime).TotalSeconds > NavigationTimeout)
                {
                    GatherBuddy.Log.Error($"[RepairNPCNavigator] Native approach timeout - still {Vector3.Distance(playerPos, target.Position):F1}m away");
                    VNavmesh.Path.StopOperation(_operation);
                    _state = NavigationState.Failed;
                }
                return;
            case NativeMoveOutcome.Completed:
                var npc   = FindLiveNpc(target);
                var ready = npc != null && NativeInteractionRange.IsReady(npc, npc.GameObjectId);
                GatherBuddy.Log.Information($"[RepairNPCNavigator] Native approach #{_operation} completed: "
                  + $"{(npc == null ? "NPC not loaded" : $"{Vector3.Distance(playerPos, npc.Position):F1}m, native range {NativeInteractionRange.NativeResult(npc.GameObjectId)}")}; ready={ready}");
                if (!ready)
                {
                    _state = NavigationState.Failed;
                    return;
                }
                _arrivalPending = true;
                _stateStartTime = DateTime.UtcNow;
                return;
            default:
                GatherBuddy.Log.Error($"[RepairNPCNavigator] Native approach #{_operation} failed: {VNavmesh.Path.LastFailure() ?? "stopped"}");
                _state = NavigationState.Failed;
                return;
        }
    }

    /// <summary>Closest live, targetable instance of the repair NPC near its known placement.</summary>
    private static IGameObject? FindLiveNpc(RepairNPCData target)
    {
        IGameObject? best     = null;
        var          bestDist = LiveNpcSearchRadius;
        foreach (var obj in Dalamud.Objects)
        {
            if (obj.ObjectKind != ObjectKind.EventNpc || obj.BaseId != target.DataId || !obj.IsTargetable)
                continue;
            var dist = Vector3.Distance(obj.Position, target.Position);
            if (dist <= bestDist)
            {
                best     = obj;
                bestDist = dist;
            }
        }

        return best;
    }

    private static uint FindNearestAetheryteForTerritory(uint territoryId)
    {
        var territorySheet = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>();
        if (territorySheet == null || !territorySheet.TryGetRow(territoryId, out var territory))
        {
            return 0;
        }

        var aetheryteSheet = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Aetheryte>();
        if (aetheryteSheet == null)
        {
            return 0;
        }

        foreach (var aetheryte in aetheryteSheet)
        {
            if (aetheryte.Territory.RowId == territoryId && aetheryte.IsAetheryte)
            {
                return aetheryte.RowId;
            }
        }

        return 0;
    }

    public void Stop()
    {
        if (_state == NavigationState.Navigating)
        {
            if (_operation != 0)
                VNavmesh.Path.StopOperation(_operation); // Only our own native approach; never a foreign route.
            else
                VNavmesh.Path.Stop();
        }
        _operation      = 0;
        _arrivalPending = false;
        _state = NavigationState.Idle;
        _targetNPC = null;
    }
}
