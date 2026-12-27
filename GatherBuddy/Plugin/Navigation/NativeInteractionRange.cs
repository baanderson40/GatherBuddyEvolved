using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using System;

namespace GatherBuddy.Plugin.Navigation;

/// <summary>
/// The game's own interaction-range check, as used by MappingTheRealm for arrivals (<c>ClientStructsRuntime.IsObjectInInteractRange</c>):
/// <c>EventFramework.CheckInteractRange(player, target, 1, false)</c> on a targetable object. Read-only; framework thread only.
/// </summary>
internal static unsafe class NativeInteractionRange
{
    /// <summary>Outdoor housing districts. MTR's interaction route may change ward there, so GBE keeps its legacy approach.</summary>
    private static readonly uint[] HousingDistricts = [339, 340, 341, 641, 979];

    public static bool IsHousingDistrict(uint territory)
        => Array.IndexOf(HousingDistricts, territory) >= 0;

    /// <summary>1 when the game allows interaction from here, 0 when not, -1 when the check could not run.</summary>
    public static int NativeResult(ulong gameObjectId)
    {
        try
        {
            var manager = GameObjectManager.Instance();
            var events  = EventFramework.Instance();
            var player  = (GameObject*)Control.GetLocalPlayer();
            if (manager == null || events == null || player == null)
                return -1;

            var target = manager->Objects.GetObjectByGameObjectId(gameObjectId);
            if (target == null || !target->GetIsTargetable())
                return 0;
            return events->CheckInteractRange(player, target, 1, false) ? 1 : 0;
        }
        catch
        {
            return -1;
        }
    }

    /// <summary>Grounded: not flying, jumping, diving or mid-transition.</summary>
    public static bool IsGrounded()
        => !Dalamud.Conditions[ConditionFlag.InFlight]
         && !Dalamud.Conditions[ConditionFlag.Jumping]
         && !Dalamud.Conditions[ConditionFlag.Diving]
         && !Dalamud.Conditions[ConditionFlag.BetweenAreas]
         && !Dalamud.Conditions[ConditionFlag.BetweenAreas51];

    /// <summary>The intended live object is still present, targetable, and the game allows interaction from a grounded player.</summary>
    public static bool IsReady(IGameObject? target, ulong expectedGameObjectId)
        => target != null
         && NativeApproachRules.IsReady(target.IsTargetable, target.GameObjectId, expectedGameObjectId, IsGrounded(),
                NativeResult(target.GameObjectId));
}
