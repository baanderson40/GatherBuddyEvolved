using System.Collections.Generic;
using System.Linq;
using Dalamud.Game.ClientState.Conditions;
using GatherBuddy.Automation;
using GatherBuddy.Crafting;
using GatherBuddy.Enums;
using GatherBuddy.Interfaces;

namespace GatherBuddy.Plugin;

public partial class Executor
{
    internal bool TryStartGatherTrip(uint itemId, string? mode, out string reason)
    {
        var normalized = mode?.Trim().ToLowerInvariant();
        if (itemId == 0 || normalized is not ("auto" or "btn" or "min" or "fish"))
        {
            reason = "Provide a positive item ID and mode auto, btn, min, or fish.";
            return false;
        }
        if (Dalamud.Objects.LocalPlayer == null || !GenericHelpers.IsScreenReady()
            || Dalamud.Conditions[ConditionFlag.BetweenAreas] || Dalamud.Conditions[ConditionFlag.Occupied]
            || Dalamud.Conditions[ConditionFlag.InCombat] || Dalamud.Conditions[ConditionFlag.Casting]
            || Dalamud.Conditions[ConditionFlag.Gathering] || Dalamud.Conditions[ConditionFlag.Fishing]
            || CraftingGameInterop.CurrentState != CraftingGameInterop.CraftState.IdleNormal)
        {
            reason = "The player is not ready for a gathering trip.";
            return false;
        }
        if (CraftingGatherBridge.LocksGatherWindowActions || CraftingGatherBridge.TrackedCancellationPending
            || GatherBuddy.AutoGather.Enabled || GatherBuddy.AutoGather.TaskManager.IsBusy || GatherBuddy.CollectableManager.IsRunning
            || GatherBuddy.VendorPurchaseManager.AutomationLease.Owner.HasValue || GatherBuddy.VendorPurchaseManager.IsRunning
            || GatherBuddy.VendorBuyListManager.IsBusy || GatherBuddy.VendorNavigator.IsActive
            || GatherBuddy.MarketboardTravel?.BlocksAutoRetainerHandoff == true
            || GatherBuddy.AutoRetainerIntegration?.CanStartAutomation() == false || !_macroManager.CanStart)
        {
            reason = "Another automation, interaction, or macro is active.";
            return false;
        }
        if (Lifestream.Enabled && Lifestream.IsBusy()
            || VNavmesh.Enabled && (VNavmesh.Path.IsRunning() || VNavmesh.SimpleMove.PathfindInProgress() || VNavmesh.Nav.PathfindInProgress()))
        {
            reason = "Travel or navigation is already active.";
            return false;
        }
        IGatherable? target = normalized == "fish"
            ? GatherBuddy.GameData.Fishes.GetValueOrDefault(itemId)
            : GatherBuddy.GameData.Gatherables.GetValueOrDefault(itemId);
        var type = normalized switch
        {
            "btn" => GatheringType.Botanist,
            "min" => GatheringType.Miner,
            _ => (GatheringType?)null,
        };
        if (target == null || type.HasValue && !target.Locations.Any(location => location.GatheringType.ToGroup() == type.Value))
        {
            reason = "The item cannot be gathered in the requested mode.";
            return false;
        }
        if (!target.Locations.Any() || SelectGatherLocation(target, PreferredGatheringType(target, type), next: false).Location == null)
        {
            reason = "No gathering location is available for this item and mode.";
            return false;
        }
        GatherItem(target, type);
        reason = "Gathering trip launched; item acquisition is not tracked by this call.";
        return true;
    }
}
