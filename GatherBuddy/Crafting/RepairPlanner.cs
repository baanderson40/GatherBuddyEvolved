using FFXIVClientStructs.FFXIV.Client.Game;
using System;
using System.Collections.Generic;
using System.Numerics;

namespace GatherBuddy.Crafting;

internal readonly record struct RepairChoice(RepairMethod Method, RepairNPCData? NavigateTo, string Reason);

// Game-side facts for the shared repair workflow. Used by the crafting queue and Auto Gather.
internal static unsafe class RepairPlanner
{
    public static RepairChoice Choose(bool selfPossible)
    {
        var config = GatherBuddy.Config.VulcanRepairConfig;
        var npc = ResolveNpc(config.PreferredRepairNPC, out var navigateTo, out var problem);
        var method = RepairSelection.Choose(config.PrioritizeNPCRepair, selfPossible, npc);
        var reason = method == RepairMethod.None
            ? RepairSelection.NoneReason(selfPossible, config.PrioritizeNPCRepair, problem)
            : string.Empty;
        var target = method == RepairMethod.Npc ? navigateTo?.Name ?? "mender in reach" : "-";
        var message = $"[Repair] Choice: {method} (prefer {(config.PrioritizeNPCRepair ? "NPC" : "self")}, self-repair possible: {selfPossible}, "
          + $"NPC possible: {npc}, territory {Dalamud.ClientState.TerritoryType}, preferred mender: {config.PreferredRepairNPC?.Name ?? "Current Zone NPCs"}, "
          + $"known menders: {RepairNPCHelper.RepairNPCs.Count}, target: {target})"
          + (method == RepairMethod.None ? $" - {reason}" : string.Empty);
        if (method == RepairMethod.None)
            GatherBuddy.Log.Warning(message);
        else
            GatherBuddy.Log.Information(message);
        return new RepairChoice(method, method == RepairMethod.Npc ? navigateTo : null, reason);
    }

    // True when a mender can be used now: nearby, or reachable by navigation, and the gil covers the price.
    private static bool ResolveNpc(RepairNPCData? preferred, out RepairNPCData? navigateTo, out string problem)
    {
        navigateTo = null;
        problem = "";
        if (RepairNPCHelper.RepairNPCs.Count == 0)
        {
            problem = "the mender list is still loading or empty";
            return false;
        }

        var nearby = RepairManager.RepairNPCNearby(out var near) && near != null;
        if (preferred != null)
        {
            if (!(nearby && near!.BaseId == preferred.DataId))
                navigateTo = preferred;
        }
        else if (!nearby)
        {
            navigateTo = FindNearestInCurrentZone();
            if (navigateTo == null)
            {
                var fallback = GatherBuddy.Config.VulcanRepairConfig.FallbackRepairNPC;
                if (fallback == null)
                {
                    problem = $"no known mender in this zone (territory {Dalamud.ClientState.TerritoryType}) and no fallback mender is set";
                    return false;
                }

                GatherBuddy.Log.Information($"[Repair] No mender in this zone; using fallback mender {fallback.Name} (territory {fallback.TerritoryType})");
                navigateTo = fallback;
            }
        }

        var price = RepairManager.GetNPCRepairPrice();
        var gil = InventoryManager.Instance()->GetInventoryItemCount(1);
        if (gil < price)
        {
            problem = $"not enough gil ({gil}/{price})";
            GatherBuddy.Log.Warning($"[Repair] Not enough gil for NPC repair ({gil}/{price})");
            navigateTo = null;
            return false;
        }

        return true;
    }

    public static RepairNPCData? FindNearestInCurrentZone()
    {
        var territory = Dalamud.ClientState.TerritoryType;
        if (Dalamud.Objects.LocalPlayer?.Position is not { } position) return null;
        RepairNPCData? nearest = null;
        var best = float.MaxValue;
        foreach (var npc in RepairNPCHelper.RepairNPCs)
        {
            if (npc.TerritoryType != territory) continue;
            var distance = Vector3.Distance(position, npc.Position);
            if (distance < best) { best = distance; nearest = npc; }
        }

        return nearest;
    }
}
