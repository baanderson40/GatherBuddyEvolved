using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.AutoGather.AtkReaders;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;
using GatherBuddy.Enums;
using GatherBuddy.Helpers;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using LuminaTerritoryType = Lumina.Excel.Sheets.TerritoryType;

namespace GatherBuddy.AutoGather
{
    public partial class AutoGather
    {
        public static bool IsPathing
            => GatherBuddy.Config.AutoGatherConfig.UseNavigation && VNavmesh.Path.IsRunning();

        public bool IsPathGenerating
            => _navState.task != null;

        public static bool NavReady
            => GatherBuddy.Config.AutoGatherConfig.UseNavigation && VNavmesh.Nav.IsReady();

        private bool IsBlacklisted(Vector3 g)
        {
            var blacklist = GatherBuddy.Config.AutoGatherConfig.BlacklistedNodesByTerritoryId;
            return blacklist.TryGetValue(Dalamud.ClientState.TerritoryType, out var points)
                    && points.Contains(g);
        }

        public static bool IsGathering
            => Dalamud.Conditions[ConditionFlag.Gathering] || Dalamud.Conditions[ConditionFlag.ExecutingGatheringAction];

        public static bool IsFishing
            => Dalamud.Conditions[ConditionFlag.Fishing];

        private enum PathfindingStage
        {
            InitialCombinedPathfinding = 0,
            FallbackDirectPathfinding = 1,
            RetryCombinedPathfinding = 2,
            Done = 3
        }
        private (Task<List<Vector3>>? task, CancellationTokenSource? cts, Vector3 destination, bool flying, bool mountingUp, bool direct, bool offset, PathfindingStage stage, long lastTry, int landWP, Vector3 pathTarget, uint nodeId, Vector3[]? targets, int targetIndex) _navState;
        // MappingTheRealm: the route that was moving when a replacement search started; restored if the replacement finds no path.
        private (Task<List<Vector3>>? task, CancellationTokenSource? cts, Vector3 destination, bool flying, bool mountingUp, bool direct, bool offset, PathfindingStage stage, long lastTry, int landWP, Vector3 pathTarget, uint nodeId, Vector3[]? targets, int targetIndex)? _replacedNav;
        private readonly RepeatedPathFailureTracker _pathFailures = new();
        // MappingTheRealm PathToInteractable final approach to a loaded mining/botany node (flight enabled).
        private long     _nodeNativeOperation;
        private ulong    _nodeNativeObjectId;
        private DateTime _nodeNativeStarted;
        private ulong    _nodeNativeArrivedObjectId;
        private ulong    _nodeNativeAttemptObjectId;
        private int      _nodeNativeAttempts;
        private ulong    _nodeNativeFallbackObjectId;
        private Vector3  _nodeNativeStart;      // Player position when the current attempt started.
        private uint     _nodeNativeItemId;     // Item the pinned route gathers; a different item releases the pin.
        private ulong    _nodeNativePinLogged;  // Last other node logged as ignored while pinned.
        private string?  _nodeNativeStopReason; // GBE stopped the approach for this reason (stalled / timed out); falls back without retry.
        private readonly NativeApproachStallTracker _nodeNativeStall = new();
        // MappingTheRealm walking approach to the Diadem entrance NPC in the Firmament.
        private long     _diademNpcOperation;
        private ulong    _diademNpcObjectId;
        private int      _diademNpcAttempts;
        private DateTime _diademNpcStarted;
        private bool     _diademNpcTimedOut;
        // Stalled native approach stopped in flight: land beside this node before opening it.
        private ulong    _nodeStallLandObjectId;
        private DateTime _nodeStallLandStarted;
        private PostStallLandingStage _nodeStallLandStage;
        private DateTime _nodeStallLandStall;   // When the stall was stopped, for stall -> grounded timing.
        private string   _nodeStallLandHow = string.Empty;
        private ulong    _nodeLandingRequiredObjectId; // MTR explicitly failed to land: open only grounded and in range.
        private bool     _nodeInteractionSkipped; // Final guard refused the queued interaction; skip waiting for the gathering window.
        public Vector3 CurrentDestination { get { return _navState.destination; } }

        public bool LureSuccess { get; private set; } = false;

        private DateTime _gatheringWindowReaderLastUpdate = DateTime.MinValue;
        private DateTime _masterpieceReaderLastUpdate = DateTime.MinValue;

        public unsafe GatheringReader? GatheringWindowReader
        {
            get
            {
                var currentUpdate = Dalamud.Framework.LastUpdate;
                if (_gatheringWindowReaderLastUpdate != currentUpdate)
                {
                    _gatheringWindowReaderLastUpdate = currentUpdate;
                    field = null;
                }

                return field ??= (Automation.GenericHelpers.TryGetAddonByName("Gathering", out var addon)
                        ? new GatheringReader(addon)
                        : null);
            }
        }

        public unsafe GatheringMasterpieceReader? MasterpieceReader
        {
            get
            {
                var currentUpdate = Dalamud.Framework.LastUpdate;
                if (_masterpieceReaderLastUpdate != currentUpdate)
                {
                    _masterpieceReaderLastUpdate = currentUpdate;
                    field = null;
                }

                return field ??= (Automation.GenericHelpers.TryGetAddonByName("GatheringMasterpiece", out var add)
                        ? new GatheringMasterpieceReader(add)
                        : null);
            }
        }

        public static IReadOnlyList<InventoryType> InventoryTypes { get; } =
        [
            InventoryType.Inventory1,
            InventoryType.Inventory2,
            InventoryType.Inventory3,
            InventoryType.Inventory4,
        ];

        public static GatheringType JobAsGatheringType
        {
            get
            {
                var job = Player.Job;
                return job switch
                {
                    16 => GatheringType.Miner,     // MIN
                    17 => GatheringType.Botanist,  // BTN
                    18 => GatheringType.Fisher,    // FSH
                    _ => GatheringType.Unknown
                };
            }
        }

        public static bool ShouldUseFlag
            => !GatherBuddy.Config.AutoGatherConfig.DisableFlagPathing;

        public bool ShouldFly(Vector3 destination)
        {
            if (Dalamud.Conditions[ConditionFlag.InFlight] || Dalamud.Conditions[ConditionFlag.Diving])
            {
                return true;
            }

            return CanFlyHere() && Dalamud.Objects.LocalPlayer is { } player
                && Vector3.Distance(player.Position, destination) >= GatherBuddy.Config.AutoGatherConfig.MountUpDistance;
        }

        /// <summary>
        /// The character may fly in this zone (Force Walking off, MappingTheRealm flight volume ready, Diadem or the zone's aether
        /// currents complete), regardless of distance. Already flying or diving also counts.
        /// </summary>
        public static unsafe bool CanFlyHere()
        {
            if (Dalamud.Conditions[ConditionFlag.InFlight] || Dalamud.Conditions[ConditionFlag.Diving])
            {
                return true;
            }

            if (GatherBuddy.Config.AutoGatherConfig.ForceWalking || Dalamud.Objects.LocalPlayer == null)
            {
                return false;
            }

            // MappingTheRealm builds the flight volume separately from the ground mesh; walk until it is ready.
            if (!VNavmesh.Nav.CanPathInFlight())
            {
                return false;
            }

            if (Diadem.IsInside)
            {
                return true;
            }

            var territory = Dalamud.ClientState.TerritoryType;
            var territoryRow = Dalamud.GameData.GameData.GetExcelSheet<LuminaTerritoryType>();
            if (territoryRow == null)
            {
                return false;
            }

            var playerState = PlayerState.Instance();
            if (playerState == null)
            {
                return false;
            }

            var aetherCurrentComp = territoryRow.GetRow(territory).AetherCurrentCompFlgSet.RowId;
            if (aetherCurrentComp == 0)
            {
                return false;
            }

            return playerState->IsAetherCurrentZoneComplete(aetherCurrentComp);
        }

        public unsafe Vector2? TimedNodePosition
        {
            get
            {
                var map = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentMap.Instance();

                foreach (var marker in map->MiniMapGatheringMarkers)
                {
                    if (marker.MapMarker.X != 0 && marker.MapMarker.Y != 0)
                    {
                        return new Vector2(marker.MapMarker.X / 16f, marker.MapMarker.Y / 16f);
                    }
                }

                return null;
            }
        }

        public string AutoStatus { get; private set; } = "Idle";

        public IGatherable? CurrentGatherItem
            => _activeItemList.IsInitialized ? _activeItemList.CurrentOrDefault.Item : null;

        public int LastCollectability = 0;
        public int LastIntegrity = 0;
        private bool LuckUsed;
        private bool WentHome;

        internal IEnumerable<GatherTarget> ItemsToGather
            => _activeItemList;

        private IGatherable? _currentRequestedTarget;

        public IGatherable? CurrentRequestedTarget
            => Enabled ? _currentRequestedTarget : null;

        internal ReadOnlyDictionary<GatheringNode, TimeInterval> DebugVisitedTimedLocations
            => _activeItemList.DebugVisitedTimedLocations;

        public readonly HashSet<Vector3> FarNodesSeenSoFar = [with(8)];
        private readonly TimedNodeSearchState _timedNodeSearchState = new();
        private readonly FailedGatherSpawnCooldown _failedGatherSpawnCooldown = new();
        public readonly List<uint> VisitedNodes = [with(4)];
        private (uint TerritoryId, uint NodeId, Vector3 Position)? _nodeApproachRecoveryKey;
        private Vector3 _nodeApproachRecoveryDestination;
        private bool _nodeApproachRecoveryAttempted;
        private bool _nodeApproachRecoveryObservedMovement;
        private bool _nodeApproachOriginalRouteObserved;
        // Distance at which a node is expected to become visible, and it is given up on if it does not.
        public const float NodeVisibilityDistance = 50f;

        private int _diademPathIndex = -1;

        private uint _lastTerritory = 0;

        private DateTime _lastAutoHookSetupTime = DateTime.MinValue;
        private bool _autoHookSetupComplete = false;
        private bool _wasGatheringSpearfish = false;

        private IEnumerator<Actions.BaseAction?>? ActionSequence;
        private long _lastNodeInteractionTime = 0;

        private static unsafe T* GetAddon<T>(string name) where T : unmanaged
        {
            var addon = (AtkUnitBase*)(nint)Dalamud.GameGui.GetAddonByName(name);
            if (addon != null && addon->IsFullyLoaded() && addon->IsReady)
            {
                return (T*)addon;
            }
            else
            {
                return null;
            }
        }

        public static unsafe AddonGathering* GatheringAddon
            => GetAddon<AddonGathering>("Gathering");

        public static unsafe AddonGatheringMasterpiece* MasterpieceAddon
            => GetAddon<AddonGatheringMasterpiece>("GatheringMasterpiece");

        public static unsafe AddonMaterializeDialog* MaterializeAddon
            => GetAddon<AddonMaterializeDialog>("Materialize");

        public static unsafe AddonSelectYesno* SelectYesnoAddon
            => GetAddon<AddonSelectYesno>("SelectYesno");

        public static unsafe AtkUnitBase* PurifyItemSelectorAddon
            => GetAddon<AtkUnitBase>("PurifyItemSelector");

        public static unsafe AtkUnitBase* PurifyResultAddon
            => GetAddon<AtkUnitBase>("PurifyResult");

        public static unsafe AddonRepair* RepairAddon
            => GetAddon<AddonRepair>("Repair");

        public IEnumerable<IGatherable> ItemsToGatherInZone
        {
            get
            {
                foreach (var target in _activeItemList)
                {
                    if (target.Node?.Territory.Id == Dalamud.ClientState.TerritoryType && LocationMatchesJob(target.Location))
                    {
                        yield return target.Item;
                    }
                }
            }
        }

        private bool LocationMatchesJob(ILocation loc)
            => loc.GatheringType.ToGroup() == JobAsGatheringType;

        public static bool CanAct
        {
            get
            {
                if (Dalamud.Objects.LocalPlayer == null)
                {
                    return false;
                }

                if (Dalamud.Conditions[ConditionFlag.BetweenAreas]
                 || Dalamud.Conditions[ConditionFlag.BetweenAreas51]
                 || Dalamud.Conditions[ConditionFlag.OccupiedInQuestEvent]
                 || Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell]
                 || Dalamud.Conditions[ConditionFlag.BeingMoved]
                 || Dalamud.Conditions[ConditionFlag.Casting]
                 || Dalamud.Conditions[ConditionFlag.Casting87]
                 || Dalamud.Conditions[ConditionFlag.Jumping]
                 || Dalamud.Conditions[ConditionFlag.Jumping61]
                 || Dalamud.Conditions[ConditionFlag.LoggingOut]
                 || Dalamud.Conditions[ConditionFlag.Occupied]
                 || Dalamud.Conditions[ConditionFlag.Occupied39]
                 || Dalamud.Conditions[ConditionFlag.Unconscious]
                 || Dalamud.Conditions[ConditionFlag.ExecutingGatheringAction]
                 || Dalamud.Conditions[ConditionFlag.MountOrOrnamentTransition] // Protection against Pandora's auto mounting
                                                                                //Node is open? Fades off shortly after closing the node, can't use items (but can mount) while it's set
                 || Dalamud.Conditions[85] && !Dalamud.Conditions[ConditionFlag.Gathering]
                 || Dalamud.Objects.LocalPlayer.IsDead
                 || Player.IsAnimationLocked)
                {
                    return false;
                }

                return true;
            }
        }

        private static unsafe bool HasGivingLandBuff
            => Player.HasStatus(1802);

        public static unsafe bool IsGivingLandOffCooldown
            => ActionManager.Instance()->IsActionOffCooldown(ActionType.Action, Actions.GivingLand.ActionId);

        private static unsafe uint FreeInventorySlots
            => InventoryManager.Instance()->GetEmptySlotsInBag();

        public static TimeStamp AdjustedServerTime
            => GatherBuddy.Time.ServerTime.AddSeconds(GatherBuddy.Config.AutoGatherConfig.TimedNodePrecog);

        private ConfigPreset MatchConfigPreset(Gatherable? item)
            => _plugin.Interface.MatchConfigPreset(item);

        private ConfigPreset MatchConfigPreset(Fish? item)
            => _plugin.Interface.MatchConfigPreset(item);
    }
}
