using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.Classes;
using GatherBuddy.CustomInfo;
using GatherBuddy.Data;
using GatherBuddy.Helpers;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Plugin.Navigation;
using GatherBuddy.SeFunctions;
using GatherBuddy.Utilities;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using System.Threading;
using System.Threading.Tasks;
using Aetheryte = GatherBuddy.Classes.Aetheryte;

namespace GatherBuddy.AutoGather
{
    public partial class AutoGather
    {
        private unsafe void EnqueueDismount()
        {
            TaskManager.Enqueue(StopNavigation);

            var am = ActionManager.Instance();
            TaskManager.Enqueue(() => { if (Dalamud.Conditions[ConditionFlag.Mounted]) { am->UseAction(ActionType.Mount, 0); } }, "Dismount");

            TaskManager.Enqueue(() => !Dalamud.Conditions[ConditionFlag.InFlight] && CanAct, 1000, "Wait for not in flight");
            TaskManager.Enqueue(() => { if (Dalamud.Conditions[ConditionFlag.Mounted]) { am->UseAction(ActionType.Mount, 0); } }, "Dismount 2");
            TaskManager.Enqueue(() => !Dalamud.Conditions[ConditionFlag.Mounted] && CanAct, 1000, "Wait for dismount");
            TaskManager.Enqueue(() => { if (!Dalamud.Conditions[ConditionFlag.Mounted]) { TaskManager.DelayNextImmediate(500); } });//Prevent "Unable to execute command while jumping."
        }

        private unsafe void EnqueueMountUp()
        {
            const uint MountRouletteGeneralActionId = 9;
            var am = ActionManager.Instance();
            var mount = GatherBuddy.Config.AutoGatherConfig.AutoGatherMountId;
            Action doMount;

            if (IsMountUnlocked(mount) && am->GetActionStatus(ActionType.Mount, mount) == 0)
            {
                doMount = () => am->UseAction(ActionType.Mount, mount);
            }
            else
            {
                if (am->GetActionStatus(ActionType.GeneralAction, MountRouletteGeneralActionId) != 0)
                {
                    return;
                }

                doMount = () => am->UseAction(ActionType.GeneralAction, MountRouletteGeneralActionId);
            }

            EnqueueActionWithDelay(doMount);
            TaskManager.Enqueue(() => Dalamud.Conditions[ConditionFlag.Mounted], 2000);
        }

        private unsafe bool CanMount()
        {
            var am = ActionManager.Instance();
            return am->GetActionStatus(ActionType.Mount, 0) == 0;
        }

        private unsafe bool IsMountUnlocked(uint mount)
        {
            var instance = PlayerState.Instance();
            if (instance == null)
            {
                return false;
            }

            return instance->IsMountUnlocked(mount);
        }

        private void MoveToCloseNode(IGameObject gameObject, Gatherable targetItem, ConfigPreset config)
        {
            if (!Player.Available)
            {
                return;
            }

            // We can open a node with less than 3 vertical and less than 3.5 horizontal separation
            var hSeparation = Vector2.Distance(gameObject.Position.ToVector2(), Player.Position.ToVector2());
            var vSeparation = Math.Abs(gameObject.Position.Y - Player.Position.Y);
            if (TryNativeNodeApproach(gameObject, hSeparation, targetItem.ItemId))
                return;
            if (HandleLandingAfterNativeStall(gameObject))
                return;
            if (HandleLandingRequirement(gameObject))
                return;

            // After a native approach, the game's own interaction check for this exact node decides range.
            var nativeReady = _nodeNativeArrivedObjectId == gameObject.GameObjectId
                && NativeInteractionRange.IsReady(gameObject, gameObject.GameObjectId);
            if (!nativeReady)
                _nodeNativeArrivedObjectId = 0;
            var inInteractionRange = nativeReady || GatherNodeApproachRules.IsWithinInteractionRange(gameObject.Position, Player.Position);
            if (inInteractionRange)
            {
                ResetNodeApproachRecovery();
            }
            else
            {
                var key = (Dalamud.ClientState.TerritoryType, gameObject.BaseId, gameObject.Position);
                if (_nodeApproachRecoveryKey != key)
                {
                    ResetNodeApproachRecovery();
                    _nodeApproachRecoveryKey = key;
                }

                if (_nodeApproachRecoveryKey == key)
                {
                    if (CurrentDestination == gameObject.Position && (IsPathing || IsPathGenerating))
                        _nodeApproachOriginalRouteObserved = true;
                    else if (_nodeApproachOriginalRouteObserved && !IsPathing && !IsPathGenerating
                        && TryRecoverElevatedNodeApproach(gameObject))
                        return;
                }

                if (hSeparation < 3.5f && vSeparation >= 3f
                    && !IsPathing && !IsPathGenerating
                    && TryRecoverElevatedNodeApproach(gameObject))
                    return;
            }

            if (hSeparation < 3.5 || nativeReady)
            {
                var waitGP = targetItem.ItemData.IsCollectable && Player.Object.CurrentGp < config.CollectableMinGP;
                waitGP |= !targetItem.ItemData.IsCollectable && Player.Object.CurrentGp < config.GatherableMinGP;

                if (Dalamud.Conditions[ConditionFlag.Mounted] && (waitGP || GetConsumablesWithCastTime(config) > 0))
                {
                    EnqueueDismount();
                    TaskManager.Enqueue(() =>
                    {
                        if (Dalamud.Conditions[ConditionFlag.Mounted] && Dalamud.Conditions[ConditionFlag.InFlight] && !Dalamud.Conditions[ConditionFlag.Diving])
                        {
                            ForceLandAndDismount();
                        }
                    });
                }
                else if (waitGP)
                {
                    StopNavigation();
                    AutoStatus = "Waiting for GP to regenerate...";
                }
                else
                {
                    // Use consumables with cast time just before gathering a node when player is surely not mounted
                    if (GetConsumablesWithCastTime(config) is var consumable and > 0)
                    {
                        if (IsPathing)
                        {
                            StopNavigation();
                        }
                        else
                        {
                            EnqueueActionWithDelay(() => UseItem(consumable));
                        }
                    }
                    else
                    {
                        // Check perception requirement before interacting with node
                        if (DiscipleOfLand.Perception < targetItem.GatheringData.PerceptionReq)
                        {
                            Communicator.PrintError($"Insufficient Perception to gather this item. Required: {targetItem.GatheringData.PerceptionReq}, current: {DiscipleOfLand.Perception}");
                            AbortAutoGather();
                            return;
                        }

                        // If flying direct path to offset, complete navigation first, since offset is expected to be on the ground.
                        // Otherwise, stop once in range to interact.
                        if ((vSeparation < 3 || nativeReady) && !(_navState.offset && Dalamud.Conditions[ConditionFlag.InFlight] && IsPathing))
                        {
                            StopNavigation();
                            EnqueueNodeInteraction(gameObject, targetItem);
                        }
                        else
                        {
                            Navigate(gameObject.Position, false, nodeId: gameObject.BaseId);
                        }
                    }
                }
            }
            else
            {
                Navigate(gameObject.Position, ShouldFly(gameObject.Position), nodeId: gameObject.BaseId);
            }
        }

        /// <summary>
        /// On MappingTheRealm, the final approach to a loaded node uses <c>PathToInteractable</c> with mount and flight
        /// allowed, so MTR also picks the landing (verified airborne in Northern Thanalan), and finishes without a stop at GBE's
        /// 3.5-yalm threshold. True while the native approach owns this tick. Two failed attempts on one node fall back
        /// to the existing approach for that node.
        /// </summary>
        /// <summary>Loaded nodes farther than this keep the regular route until closer.</summary>
        private const float NativeNodeApproachMaxDistance = 150f;

        private bool TryNativeNodeApproach(IGameObject node, float hSeparation, uint itemId)
        {
            if (!VNavmesh.Path.CanApproachInteractable())
            {
                if (_nodeNativeOperation != 0)
                {
                    VNavmesh.Path.StopOperation(_nodeNativeOperation);
                    _nodeNativeOperation = 0;
                }

                return false;
            }

            var id = node.GameObjectId;
            var pinnedOther = false;
            if (_nodeNativeOperation != 0)
            {
                if (_nodeNativeObjectId != id && _nodeNativeItemId == itemId && FindPinnedNativeNode() is { } pinned)
                {
                    // Pinned: a newly loaded or closer node for the same item does not interrupt a live native route.
                    if (_nodeNativePinLogged != id)
                    {
                        _nodeNativePinLogged = id;
                        GatherBuddy.Log.Debug($"[AutoGather] Native node approach #{_nodeNativeOperation} stays on node {pinned.BaseId}; "
                          + $"ignoring node {node.BaseId} at {node.Position} until it settles.");
                    }

                    node        = pinned;
                    id          = pinned.GameObjectId;
                    hSeparation = Vector2.Distance(pinned.Position.ToVector2(), Player.Position.ToVector2());
                    pinnedOther = true;
                }

                if (_nodeNativeObjectId != id)
                {
                    // Target changed (other item, or the pinned node is gone): stop only our approach and wait for it to settle.
                    VNavmesh.Path.StopOperation(_nodeNativeOperation);
                    if (!VNavmesh.Path.IsOperationSettled(_nodeNativeOperation))
                        return true;
                    _nodeNativeOperation = 0;
                    _nodeNativeStopReason = null;
                    _nodeNativeStall.Reset();
                    return true;
                }

                var outcome = VNavmesh.Path.OutcomeOf(_nodeNativeOperation);
                if (outcome == NativeMoveOutcome.Running)
                {
                    var now = DateTime.UtcNow;
                    if (_nodeNativeStopReason == null)
                    {
                        // Stall clock runs only while MTR executes our route (not while queued behind an earlier one).
                        var stalled = VNavmesh.Path.IsOperationExecuting(_nodeNativeOperation)
                            && _nodeNativeStall.Update(now, Player.Position, IsMovementTransition());
                        if (stalled || (now - _nodeNativeStarted).TotalSeconds > 60)
                        {
                            _nodeNativeStopReason = stalled ? "stalled" : "timed out";
                            GatherBuddy.Log.Warning($"[AutoGather] Native node approach #{_nodeNativeOperation} {_nodeNativeStopReason}: node={node.BaseId}; "
                              + $"object={id:X}; no progress for {_nodeNativeStall.SinceProgress(now).TotalSeconds:F1}s; "
                              + $"last progress at {_nodeNativeStall.LastProgressPosition}; player={Player.Position}; "
                              + $"running {(now - _nodeNativeStarted).TotalSeconds:F1}s. Stopping it for the coordinate approach.");
                            VNavmesh.Path.StopOperation(_nodeNativeOperation);
                        }
                    }

                    AutoStatus = "Approaching node (MappingTheRealm)...";
                    return true;
                }

                if (!VNavmesh.Path.IsOperationSettled(_nodeNativeOperation))
                    return true;

                var ready  = outcome == NativeMoveOutcome.Completed && NativeInteractionRange.IsReady(node, id);
                var stopReason = _nodeNativeStopReason;
                var operationFailure = outcome == NativeMoveOutcome.Failed ? VNavmesh.Path.FailureOf(_nodeNativeOperation) : null;
                // A GBE stop reports its own reason; LastFailure() can still hold an earlier route's failure.
                var failureText = outcome == NativeMoveOutcome.Completed ? string.Empty
                    : stopReason != null && outcome == NativeMoveOutcome.Stopped ? $"; stopped by GBE ({stopReason})"
                    : $"; failure={VNavmesh.Path.LastFailure() ?? "stopped"}";
                GatherBuddy.Log.Debug($"[AutoGather] Native node approach #{_nodeNativeOperation} {outcome}: node={node.BaseId}; "
                  + $"horizontal={hSeparation:F2}; vertical={Player.Position.Y - node.Position.Y:F2}; native range={NativeInteractionRange.NativeResult(id)}; "
                  + $"grounded={NativeInteractionRange.IsGrounded()}; ready={ready}{failureText}");
                _nodeNativeOperation  = 0;
                _nodeNativePinLogged  = 0;
                _nodeNativeStopReason = null;
                _nodeNativeStall.Reset();
                if (ready)
                {
                    _nodeNativeArrivedObjectId = id;
                    // The regular flow opens the node using the native range; if another node was passed in, reselect next tick.
                    return pinnedOther;
                }

                if (!NativeApproachRules.CountsAsAttempt(outcome, stopReason != null))
                {
                    // Interrupted (AutoRetainer handoff, another stop): retry later without spending an attempt.
                    --_nodeNativeAttempts;
                    GatherBuddy.Log.Debug($"[AutoGather] Native node approach to node {node.BaseId} was interrupted; not counted as an attempt.");
                    return pinnedOther;
                }

                var failure = VNavmesh.Path.LastFailure();
                if (stopReason != null)
                {
                    _nodeNativeFallbackObjectId = id;
                    if (Dalamud.Conditions[ConditionFlag.InFlight] || IsMovementTransition())
                    {
                        // Opening the node now would fail in the air or mid-jump; land first.
                        _nodeStallLandObjectId = id;
                        _nodeStallLandStarted  = _nodeStallLandStall = DateTime.UtcNow;
                        _nodeStallLandStage    = PostStallLandingStage.Pending;
                        _nodeStallLandHow      = "transition";
                    }
                    GatherBuddy.Log.Debug($"[AutoGather] Native node approach to node {node.BaseId} {stopReason}; "
                      + "using the coordinate approach without a second native attempt.");
                }
                else if (LandingFailureRules.IsLandingFailure(operationFailure))
                {
                    // MTR could not land beside the node (31359: 0.15 y away, in range, still flying). Land first, never open in flight.
                    _nodeNativeFallbackObjectId  = id;
                    _nodeLandingRequiredObjectId = id;
                    if (Dalamud.Conditions[ConditionFlag.InFlight] || IsMovementTransition())
                    {
                        _nodeStallLandObjectId = id;
                        _nodeStallLandStarted  = _nodeStallLandStall = DateTime.UtcNow;
                        _nodeStallLandStage    = PostStallLandingStage.Pending;
                        _nodeStallLandHow      = "landing failure";
                    }
                    GatherBuddy.Log.Debug($"[AutoGather] MappingTheRealm failed to land at node {node.BaseId} "
                      + $"(flying={Dalamud.Conditions[ConditionFlag.InFlight]}, native range={NativeInteractionRange.NativeResult(id)}); "
                      + "recovering the landing without a second native attempt.");
                }
                else if (outcome == NativeMoveOutcome.Failed && GatherNodeApproachRules.ShouldSkipNativeRetry(failure, _nodeNativeStart, Player.Position))
                {
                    _nodeNativeFallbackObjectId = id;
                    GatherBuddy.Log.Debug($"[AutoGather] No complete flight path to node {node.BaseId} from the same start; "
                      + "using the coordinate approach without a second native attempt.");
                }
                else if (_nodeNativeAttempts >= 2)
                {
                    _nodeNativeFallbackObjectId = id;
                    GatherBuddy.Log.Warning($"[AutoGather] Native node approach failed twice for node {node.BaseId}; using the regular approach for it.");
                }

                return pinnedOther;
            }

            if (_nodeNativeArrivedObjectId == id || _nodeNativeFallbackObjectId == id)
                return false;
            if (Dalamud.Conditions[ConditionFlag.Diving] || Dalamud.Conditions[ConditionFlag.Jumping])
                return false; // Underwater and mid-jump keep the regular approach.
            if (hSeparation > NativeNodeApproachMaxDistance || GatherNodeApproachRules.IsWithinInteractionRange(node.Position, Player.Position))
                return false;
            if (VNavmesh.IsForeignRouteActive())
            {
                AutoStatus = "Waiting for another MappingTheRealm route to finish...";
                return true;
            }

            if (_nodeNativeAttemptObjectId != id)
            {
                _nodeNativeAttemptObjectId = id;
                _nodeNativeAttempts        = 0;
            }

            if (_nodeNativeAttempts >= 2)
            {
                _nodeNativeFallbackObjectId = id;
                return false;
            }

            StopNavigation(); // Our own coordinate route only; the native approach replaces it after settlement.
            ++_nodeNativeAttempts;
            _nodeNativeObjectId  = id;
            _nodeNativeItemId    = itemId;
            _nodeNativeStart      = Player.Position;
            _nodeNativePinLogged  = 0;
            _nodeNativeStopReason = null;
            _nodeNativeStall.Reset();
            _nodeNativeStarted   = DateTime.UtcNow;
            // Flight only where GBE itself would fly (aether currents, Force Walking, MTR flight volume, mount-up distance);
            // otherwise MTR walks. Already airborne: MTR may keep flying and lands itself.
            var movement = NativeNodeApproachMovement(node.Position);
            _nodeNativeOperation = VNavmesh.Path.ApproachInteractable(node.Position, node.BaseId, movement);
            GatherBuddy.Log.Debug($"[AutoGather] Native node approach #{_nodeNativeOperation} to node {node.BaseId} at {node.Position} "
              + $"({hSeparation:F1}y, attempt {_nodeNativeAttempts}/2, mounted {Dalamud.Conditions[ConditionFlag.Mounted]}, flying {Dalamud.Conditions[ConditionFlag.InFlight]}, "
              + $"movement {movement}).");
            AutoStatus = "Approaching node (MappingTheRealm)...";
            return true;
        }

        /// <summary>
        /// After a stalled native approach was stopped while airborne: hovering in the game's interaction range lands in place; out of
        /// range routes to a landable point beside the same node first. A jump or mount transition is waited out, and the node is
        /// opened only once grounded. A landing route that ends or times out still airborne forces a landing (Advanced Unstuck as the
        /// last resort). True while this owns the tick.
        /// </summary>
        private bool HandleLandingAfterNativeStall(IGameObject node)
        {
            if (_nodeStallLandObjectId == 0)
                return false;

            var now     = DateTime.UtcNow;
            var elapsed = now - _nodeStallLandStarted;
            var inRange = NativeInteractionRange.NativeResult(node.GameObjectId) == 1;
            var step = PostStallLandingRules.Next(_nodeStallLandObjectId == node.GameObjectId, Dalamud.Conditions[ConditionFlag.InFlight],
                IsMovementTransition(), inRange, _nodeStallLandStage, IsPathing || IsPathGenerating, elapsed);
            switch (step)
            {
                case PostStallLandingStep.StartLanding:
                    _nodeStallLandStage   = PostStallLandingStage.Routing;
                    _nodeStallLandStarted = now;
                    _nodeStallLandHow     = "coordinate route";
                    GatherBuddy.Log.Debug($"[AutoGather] Stall recovery for node {node.BaseId}: flying out of interaction range; "
                      + "routing to a landable point beside it before opening.");
                    Navigate(node.Position, true, nodeId: node.BaseId);
                    AutoStatus = "Landing near node...";
                    return true;
                case PostStallLandingStep.Wait:
                    AutoStatus = "Landing near node...";
                    return true;
                case PostStallLandingStep.ForceLand:
                    GatherBuddy.Log.Debug(_nodeStallLandStage == PostStallLandingStage.Pending
                        ? $"[AutoGather] Stall recovery for node {node.BaseId}: hovering in interaction range; landing in place."
                        : $"[AutoGather] Stall recovery for node {node.BaseId}: still airborne {elapsed.TotalSeconds:F1}s after the landing route; forcing a landing.");
                    _nodeStallLandHow     = _nodeStallLandStage == PostStallLandingStage.Pending ? "landed in place" : "forced after route";
                    _nodeStallLandStage   = PostStallLandingStage.Forced;
                    _nodeStallLandStarted = now;
                    StopNavigation();
                    ForceLandAndDismount();
                    AutoStatus = "Landing near node...";
                    return true;
                default:
                    if (_nodeStallLandObjectId == node.GameObjectId && NativeInteractionRange.IsGrounded())
                        GatherBuddy.Log.Debug($"[AutoGather] Stall recovery for node {node.BaseId}: grounded {(now - _nodeStallLandStall).TotalSeconds:F1}s "
                          + $"after the stall ({_nodeStallLandHow}); in range={inRange}; opening it.");
                    _nodeStallLandObjectId = 0;
                    return false;
            }
        }

        /// <summary>
        /// After an explicit MTR landing failure and its landing recovery: grounded and in range opens the node, grounded out of range
        /// continues the coordinate approach, a transition is waited out, and still airborne skips the spawn instead of opening it in
        /// flight. True while this owns the tick.
        /// </summary>
        private bool HandleLandingRequirement(IGameObject node)
        {
            if (_nodeLandingRequiredObjectId == 0)
                return false;
            if (_nodeLandingRequiredObjectId != node.GameObjectId)
            {
                _nodeLandingRequiredObjectId = 0;
                return false;
            }

            var inRange = NativeInteractionRange.NativeResult(node.GameObjectId) == 1;
            switch (LandingFailureRules.Next(Dalamud.Conditions[ConditionFlag.InFlight], IsMovementTransition(), inRange))
            {
                case LandingRequirementStep.Wait:
                    AutoStatus = "Landing near node...";
                    return true;
                case LandingRequirementStep.Skip:
                    var territoryId = Dalamud.ClientState.TerritoryType;
                    _failedGatherSpawnCooldown.MarkFailed(territoryId, node.BaseId, node.Position, DateTime.UtcNow);
                    GatherBuddy.Log.Warning($"[AutoGather] Still airborne after landing recovery at node {node.BaseId}; not opening it in flight. "
                      + $"Temporarily skipping spawn: territory={territoryId}; player={Player.Position}; nodePosition={node.Position}; "
                      + $"cooldown={FailedGatherSpawnCooldown.Duration.TotalSeconds:F0}s");
                    _nodeLandingRequiredObjectId = 0;
                    StopNavigation();
                    AutoStatus = "Could not land at node; trying another spawn...";
                    return true;
                case LandingRequirementStep.Approach:
                    GatherBuddy.Log.Debug($"[AutoGather] Landed after the landing failure at node {node.BaseId} but out of interaction range; "
                      + "continuing the coordinate approach.");
                    _nodeLandingRequiredObjectId = 0;
                    return false;
                default:
                    return false; // Open; the final guard keeps the requirement until the command is sent.
            }
        }

        /// <summary>
        /// On MappingTheRealm, walk to the Diadem entrance NPC with <c>PathToInteractable</c> (walking only) instead of a projected
        /// coordinate: in the Firmament the coordinate near the NPC returned no route and looped Advanced Unstuck. Waits for the
        /// ground mesh, lets the route settle, and hands over to the duty dialog once the game allows interaction with this exact
        /// NPC. Two failed approaches stop AutoGather with an error. True while the approach owns the tick.
        /// </summary>
        private bool TryNativeDiademNpcApproach(IGameObject npc)
        {
            if (!VNavmesh.Path.CanApproachInteractable())
                return false;
            // Talking to the NPC or waiting on the duty queue: never start a route over the dialog.
            if (_diademNpcOperation == 0 && (Dalamud.Conditions[ConditionFlag.OccupiedInQuestEvent] || _diademQueuingInProgress))
                return false;

            var id = npc.GameObjectId;
            if (_diademNpcObjectId != id)
            {
                if (_diademNpcOperation != 0)
                {
                    VNavmesh.Path.StopOperation(_diademNpcOperation);
                    if (!VNavmesh.Path.IsOperationSettled(_diademNpcOperation))
                        return true;
                }

                _diademNpcOperation = 0;
                _diademNpcObjectId  = id;
                _diademNpcAttempts  = 0;
            }

            if (_diademNpcOperation != 0)
            {
                var outcome = VNavmesh.Path.OutcomeOf(_diademNpcOperation);
                if (outcome == NativeMoveOutcome.Running)
                {
                    if ((DateTime.UtcNow - _diademNpcStarted).TotalSeconds > 60)
                    {
                        GatherBuddy.Log.Warning($"[AutoGather] Diadem NPC approach #{_diademNpcOperation} timed out; stopping it.");
                        _diademNpcTimedOut = true;
                        VNavmesh.Path.StopOperation(_diademNpcOperation);
                    }

                    AutoStatus = "Moving to Diadem NPC (MappingTheRealm)...";
                    return true;
                }

                if (!VNavmesh.Path.IsOperationSettled(_diademNpcOperation))
                    return true;

                var ready = outcome == NativeMoveOutcome.Completed && NativeInteractionRange.IsReady(npc, id);
                GatherBuddy.Log.Debug($"[AutoGather] Diadem NPC approach #{_diademNpcOperation} {outcome}: distance={npc.Position.DistanceToPlayer():F2}; "
                  + $"native range={NativeInteractionRange.NativeResult(id)}; grounded={NativeInteractionRange.IsGrounded()}; ready={ready}"
                  + (outcome == NativeMoveOutcome.Completed ? string.Empty : $"; failure={VNavmesh.Path.LastFailure() ?? "stopped"}"));
                _diademNpcOperation = 0;
                if (ready)
                    return false;
                if (!NativeApproachRules.CountsAsAttempt(outcome, _diademNpcTimedOut))
                {
                    --_diademNpcAttempts;
                    GatherBuddy.Log.Debug("[AutoGather] Diadem NPC approach was interrupted (not by GBE's timeout); not counted as an attempt.");
                    return true;
                }

                if (_diademNpcAttempts >= 2)
                {
                    Communicator.PrintError($"[{GatherBuddy.DisplayName}] Could not reach the Diadem entrance NPC with MappingTheRealm: "
                        + $"{VNavmesh.Path.LastFailure() ?? "not in interaction range after the route"}.");
                    _diademNpcObjectId = 0;
                    AbortAutoGather();
                    return true;
                }

                return true; // Retry on the next tick.
            }

            if (NativeInteractionRange.IsReady(npc, id))
                return false; // In range: the duty dialog flow takes over.

            if (!VNavmesh.Nav.IsReady())
            {
                AutoStatus = VNavmesh.Nav.ReadinessText();
                return true;
            }

            if (VNavmesh.IsForeignRouteActive())
            {
                AutoStatus = "Waiting for another MappingTheRealm route to finish...";
                return true;
            }

            if (_diademNpcAttempts >= 2)
                return true;

            StopNavigation();
            ++_diademNpcAttempts;
            _diademNpcTimedOut  = false;
            _diademNpcStarted   = DateTime.UtcNow;
            _diademNpcOperation = VNavmesh.Path.ApproachInteractable(npc.Position, npc.BaseId);
            GatherBuddy.Log.Debug($"[AutoGather] Diadem NPC approach #{_diademNpcOperation} to {npc.BaseId} at {npc.Position} "
              + $"({npc.Position.DistanceToPlayer():F1}y, attempt {_diademNpcAttempts}/2).");
            AutoStatus = "Moving to Diadem NPC (MappingTheRealm)...";
            return true;
        }

        /// <summary>Mid-jump or mounting: positions are not stall-progress samples.</summary>
        private static bool IsMovementTransition()
            => Dalamud.Conditions[ConditionFlag.Jumping]
            || Dalamud.Conditions[ConditionFlag.Jumping61]
            || Dalamud.Conditions[ConditionFlag.Mounting]
            || Dalamud.Conditions[ConditionFlag.Mounting71]
            || Dalamud.Conditions[ConditionFlag.MountOrOrnamentTransition];

        /// <summary>
        /// Fly where GBE itself would fly. Otherwise ride a ground mount when already mounted (so MTR does not dismount before a long
        /// ground leg; Mor Dhona/Middle La Noscea without flight) or when GBE would mount for this distance; else walk.
        /// </summary>
        private NativeApproachMovement NativeNodeApproachMovement(Vector3 destination)
        {
            if (ShouldFly(destination))
                return NativeApproachMovement.Fly;
            var mounted = Dalamud.Conditions[ConditionFlag.Mounted];
            var wouldMount = !GatherBuddy.Config.AutoGatherConfig.ForceWalking
                && Vector2.Distance(destination.ToVector2(), Player.Position.ToVector2()) >= GatherBuddy.Config.AutoGatherConfig.MountUpDistance
                && CanMount();
            return GatherNodeApproachRules.ChooseNativeMovement(false, mounted, wouldMount);
        }

        /// <summary>The node the running native approach targets, while it is still loaded and targetable.</summary>
        private IGameObject? FindPinnedNativeNode()
        {
            foreach (var obj in Dalamud.Objects)
                if (obj.GameObjectId == _nodeNativeObjectId)
                    return obj.IsTargetable && obj.ObjectKind == global::Dalamud.Game.ClientState.Objects.Enums.ObjectKind.GatheringPoint ? obj : null;
            return null;
        }

        private bool TryRecoverElevatedNodeApproach(IGameObject node)
        {
            var now = DateTime.UtcNow;
            var territoryId = Dalamud.ClientState.TerritoryType;
            var key = (territoryId, node.BaseId, node.Position);
            if (_nodeApproachRecoveryKey != key)
            {
                _nodeApproachRecoveryKey = key;
                _nodeApproachRecoveryDestination = default;
                _nodeApproachRecoveryAttempted = false;
                _nodeApproachRecoveryObservedMovement = false;
                _nodeApproachOriginalRouteObserved = false;
            }

            if (_failedGatherSpawnCooldown.Contains(territoryId, node.BaseId, node.Position, now))
            {
                StopNavigation();
                AutoStatus = "Skipping unreachable node...";
                return true;
            }

            if (_nodeApproachRecoveryAttempted)
            {
                if (IsPathing || IsPathGenerating)
                {
                    _nodeApproachRecoveryObservedMovement = true;
                    AutoStatus = "Trying an alternate approach to elevated node...";
                    return true;
                }

                if (!_nodeApproachRecoveryObservedMovement)
                {
                    _nodeApproachRecoveryObservedMovement = true;
                    AutoStatus = "Trying an alternate approach to elevated node...";
                    return true;
                }

                _failedGatherSpawnCooldown.MarkFailed(territoryId, node.BaseId, node.Position, now);
                GatherBuddy.Log.Warning(
                    $"[AutoGather] Elevated node approach failed; temporarily skipping spawn: territory={territoryId}; node={node.BaseId}; player={Player.Position}; endpoint={_nodeApproachRecoveryDestination}; nodePosition={node.Position}; horizontal={Vector2.Distance(Player.Position.ToVector2(), node.Position.ToVector2()):F2}; vertical={Math.Abs(Player.Position.Y - node.Position.Y):F2}; cooldown={FailedGatherSpawnCooldown.Duration.TotalSeconds:F0}s");
                StopNavigation();
                AutoStatus = "Elevated node unreachable; trying another spawn...";
                ResetNodeApproachRecovery();
                return true;
            }

            if (!TryGetElevatedNodeApproach(node, out var approach))
            {
                _failedGatherSpawnCooldown.MarkFailed(territoryId, node.BaseId, node.Position, now);
                GatherBuddy.Log.Warning(
                    $"[AutoGather] No reachable-height approach point found; temporarily skipping spawn: territory={territoryId}; node={node.BaseId}; player={Player.Position}; nodePosition={node.Position}; horizontal={Vector2.Distance(Player.Position.ToVector2(), node.Position.ToVector2()):F2}; vertical={Math.Abs(Player.Position.Y - node.Position.Y):F2}; cooldown={FailedGatherSpawnCooldown.Duration.TotalSeconds:F0}s");
                StopNavigation();
                AutoStatus = "No safe approach to elevated node; trying another spawn...";
                ResetNodeApproachRecovery();
                return true;
            }

            _nodeApproachRecoveryAttempted = true;
            _nodeApproachRecoveryDestination = approach;
            _nodeApproachRecoveryObservedMovement = IsPathing || IsPathGenerating;
            GatherBuddy.Log.Warning(
                $"[AutoGather] Player is beside node but below interaction height; trying alternate direct approach: territory={territoryId}; node={node.BaseId}; player={Player.Position}; endpoint={approach}; nodePosition={node.Position}; horizontal={Vector2.Distance(Player.Position.ToVector2(), node.Position.ToVector2()):F2}; vertical={Math.Abs(Player.Position.Y - node.Position.Y):F2}");
            Navigate(approach, shouldFly: true, direct: true);
            AutoStatus = "Trying an alternate approach to elevated node...";
            return true;
        }

        private static bool TryGetElevatedNodeApproach(IGameObject node, out Vector3 approach)
        {
            const float desiredRadius = 2.5f;
            const float horizontalLimit = 3.25f;
            const float verticalLimit = 2.5f;
            var candidates = new List<Vector3>(16);
            var player = Player.Position;
            var toPlayer = new Vector2(player.X - node.Position.X, player.Z - node.Position.Z);
            var preferredAngle = toPlayer.LengthSquared() > 0.001f ? MathF.Atan2(toPlayer.Y, toPlayer.X) : 0f;

            for (var i = 0; i < 16; i++)
            {
                var angle = preferredAngle + i * (MathF.Tau / 16f);
                var proposed = new Vector3(
                    node.Position.X + MathF.Cos(angle) * desiredRadius,
                    node.Position.Y,
                    node.Position.Z + MathF.Sin(angle) * desiredRadius);
                Vector3? projected = null;
                try
                {
                    projected = VNavmesh.Query.Mesh.NearestPoint(proposed, 2.0f, verticalLimit);
                }
                catch (Exception ex)
                {
                    GatherBuddy.Log.Debug($"[AutoGather] Elevated node approach projection failed at {proposed}: {ex.GetBaseException().Message}");
                }

                if (projected is not { } point
                    || Vector2.Distance(point.ToVector2(), node.Position.ToVector2()) > horizontalLimit
                    || Math.Abs(point.Y - node.Position.Y) >= verticalLimit
                    || Vector3.DistanceSquared(point, player) < 0.25f)
                    continue;

                candidates.Add(point);
            }

            if (candidates.Count == 0)
            {
                approach = default;
                return false;
            }

            approach = candidates.OrderBy(point => Vector3.DistanceSquared(point, player)).First();
            return true;
        }

        private void ResetNodeApproachRecovery()
        {
            _nodeApproachRecoveryKey = null;
            _nodeApproachRecoveryDestination = default;
            _nodeApproachRecoveryAttempted = false;
            _nodeApproachRecoveryObservedMovement = false;
            _nodeApproachOriginalRouteObserved = false;
        }

        private void ForceLandAndDismount()
        {
            var floor = VNavmesh.Query.Mesh.NearestPoint(Player.Position, 5, 5);
            if (floor != null)
            {
                Navigate(floor.Value, true, direct: true);
                TaskManager.Enqueue(() => !IsPathGenerating);
                TaskManager.DelayNext(50);
                TaskManager.Enqueue(() => !IsPathing, 1000);
                EnqueueDismount();
            }
            // If even that fails, do advanced unstuck
            TaskManager.Enqueue(() => { if (Dalamud.Conditions[ConditionFlag.Mounted]) { _advancedUnstuck.Force(); } });
        }

        private void MoveToCloseSpearfishingNode(IGameObject gameObject, Classes.Fish targetFish, FishingSpot expectedSpot)
        {
            var hSeparation = Vector2.Distance(gameObject.Position.ToVector2(), Player.Position.ToVector2());
            var vSeparation = Math.Abs(gameObject.Position.Y - Player.Position.Y);

            if (hSeparation < 3.5 && vSeparation < 3)
            {
                if (Dalamud.Conditions[ConditionFlag.Mounted])
                {
                    EnqueueDismount();
                }
                else
                {
                    EnqueueSpearfishingNodeInteraction(gameObject, targetFish, expectedSpot);
                }

                if (!Dalamud.Conditions[ConditionFlag.Diving])
                {
                    TaskManager.Enqueue(() => { if (!Dalamud.Conditions[ConditionFlag.Gathering]) { Navigate(gameObject.Position, false, nodeId: gameObject.BaseId); } });
                }
            }
            else if (hSeparation < Math.Max(GatherBuddy.Config.AutoGatherConfig.MountUpDistance, 5))
            {
                Navigate(gameObject.Position, false, nodeId: gameObject.BaseId);
            }
            else
            {
                Navigate(gameObject.Position, ShouldFly(gameObject.Position), nodeId: gameObject.BaseId);
            }
        }

        private void StopNavigation()
        {
            // Reset navigation logic here
            StopPathfinding();

            _navState = default;
            _replacedNav = null;
            if (VNavmesh.Enabled)
            {
                VNavmesh.Path.Stop();
            }
        }

        private void StopPathfinding()
        {
            if (_navState.cts != null && _navState.task != null)
            {
                var cts = _navState.cts;
                cts.Cancel();
                _navState.task.ContinueWith(_ => cts.Dispose());
                _navState.task = null;
                _navState.cts = null;
            }
        }

        private unsafe void SetRotation(Angle angle)
        {
            if (!Player.Available)
            {
                return;
            }

            var playerObject = (GameObject*)Player.Object.Address;
            GatherBuddy.Log.Debug($"Setting rotation to {angle.Rad}");
            playerObject->SetRotation(angle.Rad);
        }

        private void Navigate(Vector3 destination, bool shouldFly, bool direct = false, uint? nodeId = null)
        {
            if (!VNavmesh.Nav.IsReady())
            {
                // Mesh builds (cold zones on MappingTheRealm) can take minutes; wait visibly instead of requesting paths that cannot succeed.
                AutoStatus = VNavmesh.Nav.ReadinessText();
                return;
            }

            if (VNavmesh.IsForeignRouteActive())
            {
                // Never take over a user /mtr route or another plugin's route.
                AutoStatus = "Waiting for another MappingTheRealm route to finish...";
                return;
            }

            var canMount = Vector2.Distance(destination.ToVector2(), Player.Position.ToVector2()) >= GatherBuddy.Config.AutoGatherConfig.MountUpDistance && CanMount();
            if (!Dalamud.Conditions[ConditionFlag.Mounted] && canMount)
            {
                EnqueueMountUp();
                if (!GatherBuddy.Config.AutoGatherConfig.MoveWhileMounting)
                {
                    StopNavigation();
                    return;
                }
            }

            var landingDistance = GatherBuddy.Config.AutoGatherConfig.LandingDistance;

            if (_navState.destination == destination && _navState.stage == PathfindingStage.RetryCombinedPathfinding
                && _navState.task == null && Environment.TickCount64 - _navState.lastTry > 1000)
            {
                _navState.lastTry = Environment.TickCount64;
                _navState.cts = new CancellationTokenSource();
                _navState.task = FindCombinedPath(Player.Position, _navState.pathTarget, landingDistance, Dalamud.Conditions[ConditionFlag.InFlight], _navState.cts.Token);
                GatherBuddy.Log.Debug($"Retrying combined pathfinding to {_navState.pathTarget}.");
                return;
            }

            if (_navState.destination == destination && (IsPathing || _navState.task != null))
            {
                return;
            }

            StopPathfinding();

            shouldFly &= canMount || Dalamud.Conditions[ConditionFlag.Mounted];
            shouldFly |= Dalamud.Conditions[ConditionFlag.Diving];

            var offsettedDestination = GetCorrectedDestination(destination, Player.Position, nodeId);
            var pathTarget = destination == offsettedDestination ? GetLandableNodeTarget(destination, nodeId) : offsettedDestination;
            var targets    = GetLandingCandidates(destination, pathTarget, nodeId);

            // MappingTheRealm: keep the route that is moving now until the replacement actually has a path.
            // A pending replacement keeps the originally moving route; only a route that is actually moving is saved.
            _replacedNav = _replacedNav is { } kept && IsPathing
                ? kept
                : VNavmesh.IsMappingTheRealm && IsPathing && _navState.task == null && _navState.destination != default && _navState.destination != destination
                    ? _navState with { cts = null }
                    : null;
            _navState = default;
            _navState.destination = destination;
            _navState.pathTarget  = pathTarget;
            _navState.nodeId      = nodeId ?? 0;
            _navState.targets     = targets;
            _navState.flying = shouldFly;
            _navState.mountingUp = shouldFly && !Dalamud.Conditions[ConditionFlag.Mounted] && !Dalamud.Conditions[ConditionFlag.Diving];
            _navState.direct = direct || !shouldFly || landingDistance == 0 || destination != offsettedDestination || Dalamud.Conditions[ConditionFlag.Diving];
            _navState.offset = destination != offsettedDestination;
            _navState.cts = new CancellationTokenSource();

            if (_navState.direct)
            {
                _navState.task = VNavmesh.Nav.PathfindCancelable(Player.Position, pathTarget, shouldFly, _navState.cts.Token);
                GatherBuddy.Log.Debug($"Starting direct pathfinding to {pathTarget} (original: {destination}), flying: {shouldFly}.");
            }
            else
            {
                _navState.lastTry = Environment.TickCount64;
                _navState.stage = PathfindingStage.InitialCombinedPathfinding;
                _navState.task = FindCombinedPath(Player.Position, pathTarget, landingDistance, Dalamud.Conditions[ConditionFlag.InFlight], _navState.cts.Token);
                GatherBuddy.Log.Debug($"Starting combined pathfinding to {pathTarget}{(pathTarget != destination ? $" (node {destination})" : string.Empty)}.");
            }
        }

        private void HandlePathfinding()
        {
            if (_navState.destination == default)
            {
                return;
            }

            var landingDistance = GatherBuddy.Config.AutoGatherConfig.LandingDistance;
            var player = Player.Position;
            List<Vector3> path;

            if (_navState.flying && _navState.stage == PathfindingStage.Done
                && !Dalamud.Conditions[ConditionFlag.Diving]
                && (path = VNavmesh.Path.ListWaypoints()).Count < _navState.landWP)
            {
                // Switch vnavmesh to no-fly mode when close to landing point
                path = [.. path]; // Clone, because Stop() clears the list
                VNavmesh.Path.Stop();
                VNavmesh.Path.MoveTo(path, false);
                _navState.flying = false;
                Dismount(); // Try to land (not dismount)
                GatherBuddy.Log.Debug($"Switching to ground movement, {path.Count} waypoints left.");
                return;
            }

            if (_navState.flying && _navState.mountingUp && Dalamud.Conditions[ConditionFlag.Mounted] && _navState.task == null)
            {
                // Switch vnavmesh to fly mode when mounted up. A search still pending is handled first (below); its result starts
                // on the ground and is switched on a later tick.
                var waypoints = VNavmesh.Path.ListWaypoints();
                // Remove waypoints that are too close.
                var skip = 0;
                while (skip < waypoints.Count && Vector2.DistanceSquared(player.AsVector2(), waypoints[skip].AsVector2()) < 16f)
                {
                    skip++;
                }

                path = waypoints.GetRange(skip, waypoints.Count - skip);
                if (path.Count == 0)
                {
                    // Nothing left to fly: never stop a route just to submit an empty one.
                    _navState.mountingUp = false;
                    GatherBuddy.Log.Debug($"Mounted with {waypoints.Count} waypoints left, none ahead; keeping the current movement.");
                    return;
                }

                VNavmesh.Path.Stop();
                VNavmesh.Path.MoveTo(path, true);
                _navState.mountingUp = false;
                GatherBuddy.Log.Debug($"Switching to flying movement, {path.Count} waypoints left.");
                return;
            }

            if (_navState.task == null || _navState.cts == null || !_navState.task.IsCompleted)
            {
                return;
            }

            try
            {
                path = _navState.task.Result;
            }
            catch (Exception ex)
            {
                GatherBuddy.Log.Error($"Pathfinding task threw an exception: {ex.Message}");
                StopNavigation();
                _advancedUnstuck.Force();
                return;
            }
            _navState.cts.Dispose();
            _navState.task = null;
            _navState.cts = null;

            if (path.Count == 0)
            {
                if (_navState.direct || _navState.stage == PathfindingStage.FallbackDirectPathfinding)
                {
                    var failedNode   = _navState.nodeId;
                    var failedTarget = _navState.destination;
                    var candidates   = _navState.targets?.Length ?? 1;
                    GatherBuddy.Log.Error($"{VNavmesh.ActivePluginName} failed to find a path to {_navState.pathTarget}"
                      + (candidates > 1 ? $" (landing candidate {_navState.targetIndex + 1}/{candidates})." : "."));
                    if (TryNextLandingCandidate(player, landingDistance))
                        return;

                    var exhausted = failedNode != 0 && candidates > 1;
                    if (_replacedNav is { } previous && IsPathing)
                    {
                        // The replacement has no route; the route already moving stays in charge.
                        _navState    = previous;
                        _replacedNav = null;
                        if (failedNode != 0 && (exhausted || _pathFailures.RecordFailure(failedNode, failedTarget)))
                            _failedGatherSpawnCooldown.MarkFailed(Dalamud.ClientState.TerritoryType, failedNode, failedTarget, DateTime.UtcNow);
                        GatherBuddy.Log.Debug($"[AutoGather] No route to {failedTarget}; keeping the current route to {previous.destination}.");
                        return;
                    }

                    StopNavigation();
                    if (exhausted)
                    {
                        _failedGatherSpawnCooldown.MarkFailed(Dalamud.ClientState.TerritoryType, failedNode, failedTarget, DateTime.UtcNow);
                        GatherBuddy.Log.Warning($"[AutoGather] No route to any of {candidates} landing points; skipping gathering spawn for {FailedGatherSpawnCooldown.Duration.TotalSeconds:F0}s: territory={Dalamud.ClientState.TerritoryType}; node={failedNode}; position={failedTarget}; player={player}");
                        AutoStatus = "No route to this spawn; trying another...";
                        return;
                    }

                    if (failedNode != 0 && _pathFailures.RecordFailure(failedNode, failedTarget))
                    {
                        // Same spawn failed repeatedly: skip it for a while instead of looping searches and unstuck.
                        _failedGatherSpawnCooldown.MarkFailed(Dalamud.ClientState.TerritoryType, failedNode, failedTarget, DateTime.UtcNow);
                        GatherBuddy.Log.Warning($"[AutoGather] No route to gathering spawn after {RepeatedPathFailureTracker.Limit} attempts; skipping it for {FailedGatherSpawnCooldown.Duration.TotalSeconds:F0}s: territory={Dalamud.ClientState.TerritoryType}; node={failedNode}; position={failedTarget}; player={player}");
                        AutoStatus = "No route to this spawn; trying another...";
                        return;
                    }

                    // An empty search is "no route", not "stuck": on MappingTheRealm a node target retries or cools down instead.
                    if (failedNode == 0 || !VNavmesh.IsMappingTheRealm)
                        _advancedUnstuck.Force();
                }
                else if (_navState.stage == PathfindingStage.InitialCombinedPathfinding)
                {
                    GatherBuddy.Log.Debug($"VNavmesh failed to find a combined path, falling back to direct path.");
                    _navState.stage++;
                    _navState.cts = new CancellationTokenSource();
                    _navState.task = VNavmesh.Nav.PathfindCancelable(player, _navState.pathTarget, _navState.flying, _navState.cts.Token);
                }
                else if (_navState.stage != PathfindingStage.RetryCombinedPathfinding)
                {
                    GatherBuddy.Log.Error($"BUG: Pathfinding failure at unexpected stage {_navState.stage}.");
                    AbortAutoGather();
                }
            }
            else
            {
                _pathFailures.Reset();
                _replacedNav = null;
                var pathtype = "unknown";
                if (_navState.direct)
                {
                    pathtype = "direct";
                }
                else
                {
                    switch (_navState.stage)
                    {
                        case PathfindingStage.InitialCombinedPathfinding:
                        case PathfindingStage.RetryCombinedPathfinding:
                            pathtype = "combined";
                            _navState.stage = PathfindingStage.Done;
                            // Extract landing waypoint that is passed at the end of the list by FindCombinedPath()
                            var landWP = path[^1];
                            path.RemoveAt(path.Count - 1);
                            _navState.landWP = path.Count - path.FindLastIndex(x => x == landWP);
                            break;
                        case PathfindingStage.FallbackDirectPathfinding:
                            pathtype = "fallback direct";
                            _navState.stage++;
                            break;
                    }
                }

                if (_nodeApproachRecoveryKey is { } recovery
                    && recovery.Position == _navState.destination
                    && !_nodeApproachRecoveryAttempted)
                {
                    var hasEndpoint = _navState.direct
                        ? path.Count > 0
                        : GatherNodeApproachRules.TryGetCombinedPathGroundEndpoint(path, out _);
                    var endpoint = _navState.direct
                        ? (path.Count > 0 ? path[^1] : default)
                        : (GatherNodeApproachRules.TryGetCombinedPathGroundEndpoint(path, out var groundEndpoint)
                            ? groundEndpoint
                            : default);
                    if (!hasEndpoint || !GatherNodeApproachRules.IsPathEndpointReachable(recovery.Position, endpoint))
                    {
                        _nodeApproachOriginalRouteObserved = true;
                        GatherBuddy.Log.Warning(
                            $"[AutoGather] Rejecting gathering-node path ending outside interaction range: territory={recovery.TerritoryId}; node={recovery.NodeId}; player={Player.Position}; endpoint={endpoint}; nodePosition={recovery.Position}; horizontal={Vector2.Distance(endpoint.ToVector2(), recovery.Position.ToVector2()):F2}; vertical={Math.Abs(endpoint.Y - recovery.Position.Y):F2}; combined={!_navState.direct}");
                        StopNavigation();
                        return;
                    }
                }

                if (IsPathing)
                {
                    RemovePassedWaypoints(path);
                }

                VNavmesh.Path.Stop();
                if (!_navState.flying)
                {
                    // Plain ground leg: on MappingTheRealm with jumps ready, MTR re-plans to the same endpoint and keeps its jumps.
                    var native = VNavmesh.Path.MoveToGroundEndpoint(path);
                    GatherBuddy.Log.Debug(native
                        ? $"MappingTheRealm MoveTo started to {path[^1]} via {pathtype} path endpoint ({path.Count} searched waypoints; jumps kept)."
                        : $"VNavmesh started moving via {pathtype} path, {path.Count} waypoints.");
                }
                else
                {
                    VNavmesh.Path.MoveTo(path, !_navState.mountingUp);
                    GatherBuddy.Log.Debug($"VNavmesh started moving via {pathtype} path, {path.Count} waypoints.");
                }
            }

            static void RemovePassedWaypoints(List<Vector3> path)
            {
                var p = Player.Position;
                var t = path[^1];
                var fwd = new Vector3(t.X - p.X, 0f, t.Z - p.Z);
                if (fwd.LengthSquared() < 1f)
                {
                    return;
                }

                fwd = Vector3.Normalize(fwd);

                var n = 0;
                while (n < path.Count)
                {
                    var next = new Vector3(path[n].X - p.X, 0f, path[n].Z - p.Z);
                    if (Vector3.Dot(fwd, next) > 0)
                    {
                        break;
                    }

                    n++;
                }
                path.RemoveRange(0, n);
            }
        }

        private unsafe void Dismount()
        {
            ActionManager.Instance()->UseAction(ActionType.GeneralAction, 23); // Hotkey Z
        }

        private static async Task<List<Vector3>> FindCombinedPath(Vector3 player, Vector3 target, float landingDistance, bool flying, CancellationToken token)
        {
            var point = flying ? VNavmesh.Query.Mesh.PointOnFloor(player, false, 5f) : player;
            if (point == null)
            {
                return [];
            }

            var groundPath = await VNavmesh.Nav.PathfindCancelable(point.Value, target, false, token);
            if (groundPath.Count == 0)
            {
                return [];
            }

            var n = FindIntersection(groundPath, target, landingDistance);
            var landingWP = GetPointAtRadius(groundPath[n], groundPath[n + 1], target, landingDistance);
            var meshWP = VNavmesh.Query.Mesh.NearestPoint(landingWP, landingDistance, 10f); // Diadem fix
            if (meshWP == null)
            {
                return [];
            }

            if (Math.Abs(target.Y - meshWP.Value.Y) > 10f)
            {
                return []; // Sanity check
            }

            var flyPath = await VNavmesh.Nav.PathfindCancelable(player, meshWP.Value, true, token);
            if (flyPath.Count == 0)
            {
                return [];
            }

            if (flyPath.Count > 1 && Vector3.DistanceSquared(flyPath[^1], flyPath[^2]) < 0.01f)
            {
                flyPath.RemoveAt(flyPath.Count - 1);
            }

            landingWP = flyPath[^1];
            flyPath.AddRange(groundPath.GetRange(n + 1, groundPath.Count - n - 1));
            flyPath.Add(landingWP); // Pass landing waypoint at the end of the list; it will be handled separately.
            return flyPath;

            int FindIntersection(List<Vector3> wp, Vector3 p, float radius)
            {
                var r2 = radius * radius;
                for (var i = wp.Count - 2; i > 0; i--)
                {
                    if (Vector3.DistanceSquared(wp[i], p) > r2)
                    {
                        return i;
                    }
                }
                return 0;
            }

            Vector3 GetPointAtRadius(Vector3 p1, Vector3 p2, Vector3 target, float radius)
            {
                var d = (p2 - p1).ToVector2();        // Segment direction vector.
                var f = (p1 - target).ToVector2();    // Vector from target to segment start.

                // Quadratic coefficients: at^2 + bt + c = 0.
                var a = Vector2.Dot(d, d);
                var b = 2 * Vector2.Dot(f, d);
                var c = Vector2.Dot(f, f) - radius * radius;

                var discriminant = b * b - 4 * a * c;

                // If discriminant < 0, there is no intersection (math safety).
                if (discriminant < 0)
                {
                    return p1;
                }

                discriminant = (float)Math.Sqrt(discriminant);

                // Calculate the two possible intersection points on the infinite line.
                var t1 = (-b - discriminant) / (2 * a);
                var t2 = (-b + discriminant) / (2 * a);

                // Since one point is inside and one is outside, one 't' will be between 0 and 1.
                var t = (t1 >= 0 && t1 <= 1) ? t1 : t2;

                // Final point on the segment.
                return p1 + (p2 - p1) * t;
            }
        }

        /// <summary>
        /// On MappingTheRealm, a node's coordinate is rarely on the mesh and flight landings off the mesh are rejected; route to the nearest
        /// ground mesh point that still allows interaction. Legacy backends keep the exact coordinate.
        /// </summary>
        /// <summary>MappingTheRealm only: the preferred endpoint plus up to two other ground points beside the node.</summary>
        private static Vector3[] GetLandingCandidates(Vector3 node, Vector3 preferred, uint? nodeId)
        {
            if (nodeId is null or 0 || !VNavmesh.IsMappingTheRealm)
                return [preferred];

            var projections = new List<Vector3?>(8);
            const float radius = 2f;
            for (var i = 0; i < 8; i++)
            {
                var angle = i * MathF.Tau / 8f;
                var probe = new Vector3(node.X + MathF.Cos(angle) * radius, node.Y, node.Z + MathF.Sin(angle) * radius);
                try
                {
                    projections.Add(VNavmesh.Query.Mesh.NearestPoint(probe, 1f, GatherNodeApproachRules.VerticalInteractionLimit - 0.5f));
                }
                catch (Exception ex)
                {
                    GatherBuddy.Log.Debug($"[AutoGather] Landing candidate projection failed at {probe}: {ex.GetBaseException().Message}");
                }
            }

            return GatherNodeApproachRules.SelectLandingCandidates(node, preferred, projections, Player.Position);
        }

        /// <summary>Restart the search with the next landing point of the same node; false when none is left.</summary>
        private bool TryNextLandingCandidate(Vector3 player, float landingDistance)
        {
            if (_navState.targets is not { } targets || _navState.targetIndex + 1 >= targets.Length)
                return false;

            _navState.targetIndex++;
            _navState.pathTarget = targets[_navState.targetIndex];
            _navState.cts        = new CancellationTokenSource();
            if (_navState.direct)
            {
                _navState.task = VNavmesh.Nav.PathfindCancelable(player, _navState.pathTarget, _navState.flying, _navState.cts.Token);
            }
            else
            {
                _navState.stage   = PathfindingStage.InitialCombinedPathfinding;
                _navState.lastTry = Environment.TickCount64;
                _navState.task    = FindCombinedPath(player, _navState.pathTarget, landingDistance, Dalamud.Conditions[ConditionFlag.InFlight], _navState.cts.Token);
            }

            GatherBuddy.Log.Debug($"[AutoGather] Trying landing candidate {_navState.targetIndex + 1}/{targets.Length} {_navState.pathTarget} for node at {_navState.destination}.");
            return true;
        }

        /// <summary>
        /// Debug probe: the ground point a coordinate route to this node would target, chosen as in <see cref="Navigate"/> (auto-offset
        /// when enabled, else the landable mesh point beside the node).
        /// </summary>
        internal static Vector3 DebugNodeRouteTarget(Vector3 node, uint baseId, out bool usesOffset)
        {
            var offsetted = GetCorrectedDestination(node, Player.Position, baseId);
            usesOffset = offsetted != node;
            return usesOffset ? offsetted : GetLandableNodeTarget(node, baseId);
        }

        private static Vector3 GetLandableNodeTarget(Vector3 destination, uint? nodeId)
        {
            if (nodeId is null or 0 || !VNavmesh.IsMappingTheRealm)
                return destination;

            Vector3? mesh = null;
            try
            {
                mesh = VNavmesh.Query.Mesh.NearestPoint(destination, GatherNodeApproachRules.HorizontalInteractionLimit - 0.5f,
                    GatherNodeApproachRules.VerticalInteractionLimit - 0.5f);
            }
            catch (Exception ex)
            {
                GatherBuddy.Log.Debug($"[AutoGather] Node landing projection failed at {destination}: {ex.GetBaseException().Message}");
            }

            if (GatherNodeApproachRules.TryGetLandableEndpoint(destination, mesh, out var endpoint))
            {
                if (endpoint != destination)
                    GatherBuddy.Log.Debug($"[AutoGather] Routing to ground mesh {endpoint} beside node {nodeId} at {destination} ({Vector3.Distance(endpoint, destination):F2}y).");
                return endpoint;
            }

            return destination;
        }

        private static Vector3 GetCorrectedDestination(in Vector3 destination, in Vector3 player, uint? nodeId)
        {
            const float MaxHorizontalSeparation = 3.0f;
            const float MaxVerticalSeparation = 2.5f;

            if (!GatherBuddy.Config.AutoGatherConfig.DisableRandomLandingPositions
                && nodeId.HasValue
                && AutoOffsets.TryGetRandomOffset(nodeId.Value, destination, player, out var offset))
            {
                GatherBuddy.Log.Debug($"Using auto-offset for node {nodeId.Value}: {offset}. Distance to node: {Vector2.Distance(offset.ToVector2(), destination.ToVector2()):F2}y, angle: {Math.Acos(Vector2.Dot(Vector2.Normalize((player - destination).ToVector2()), Vector2.Normalize((offset - destination).ToVector2()))) * 180.0 / Math.PI:F1}°");
                return offset;
            }

            try
            {
                float separation;
                if (WorldData.NodeOffsets.TryGetValue(destination, out offset))
                {
                    offset = VNavmesh.Query.Mesh.NearestPoint(offset, MaxHorizontalSeparation, MaxVerticalSeparation).GetValueOrDefault(offset);
                    if ((separation = Vector2.Distance(offset.ToVector2(), destination.ToVector2())) > MaxHorizontalSeparation)
                    {
                        GatherBuddy.Log.Warning($"Offset is ignored because the horizontal separation {separation} is too large after correcting for mesh. Maximum allowed is {MaxHorizontalSeparation}.");
                    }
                    else if ((separation = Math.Abs(offset.Y - destination.Y)) > MaxVerticalSeparation)
                    {
                        GatherBuddy.Log.Warning($"Offset is ignored because the vertical separation {separation} is too large after correcting for mesh. Maximum allowed is {MaxVerticalSeparation}.");
                    }
                    else
                    {
                        return offset;
                    }
                }

                // There was code that corrected the destination to the nearest point on the mesh, but testing showed that
                // navigating directly to the node yields better results, and points within landing distance are on the mesh anyway.
            }
            catch (Exception) { }

            return destination;
        }

        private unsafe void MoveToFishingSpot(Vector3 position, Angle angle)
        {
            Navigate(position, ShouldFly(position));
        }

        public static Aetheryte? FindClosestAetheryte(ILocation location)
        {
            var aetheryte = location.ClosestAetheryte;

            var territory = location.Territory;
            var forcedIndex = Array.FindIndex(ForcedAetherytes.ZonesWithoutAetherytes, x => x.ZoneId == territory.Id);
            if (forcedIndex >= 0 && ForcedAetherytes.ZonesWithoutAetherytes[forcedIndex].AetheryteId is var alt && alt > 0)
            {
                territory = GatherBuddy.GameData.Aetherytes[alt].Territory;
            }

            if (aetheryte == null || !Teleporter.IsAttuned(aetheryte.Id) || aetheryte.Territory != territory)
            {
                aetheryte = null;
                var bestDistance = 0;
                foreach (var a in territory.Aetherytes)
                {
                    if (!Teleporter.IsAttuned(a.Id))
                    {
                        continue;
                    }

                    var distance = a.WorldDistance(territory.Id, location.IntegralXCoord, location.IntegralYCoord);
                    if (aetheryte == null || distance < bestDistance)
                    {
                        aetheryte = a;
                        bestDistance = distance;
                    }
                }
            }

            return aetheryte;
        }

        private bool MoveToTerritory(ILocation location)
        {
            var aetheryte = FindClosestAetheryte(location);
            if (aetheryte == null)
            {
                Communicator.PrintError("Couldn't find an attuned aetheryte to teleport to.");
                return false;
            }

            GatherBuddy.Log.Debug($"[MoveToTerritory] Teleporting to {aetheryte.Name}");
            EnqueueActionWithDelay(() => Teleporter.Teleport(aetheryte.Id));
            // Arrival is the destination territory with no zoning in progress. Waiting for BetweenAreas to flip would miss a
            // transition that finished while the task manager was paused for player readiness.
            var destination = aetheryte.Territory.Id;
            var destinationName = aetheryte.Name;
            TaskManager.Enqueue(() =>
            {
                if (Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.BetweenAreas51])
                    return false;
                return Dalamud.ClientState.TerritoryType == destination ? true : false;
            }, 45000, $"Arrive at {destinationName} (territory {destination})");
            TaskManager.DelayNext(1500);

            return true;
        }
    }
}
