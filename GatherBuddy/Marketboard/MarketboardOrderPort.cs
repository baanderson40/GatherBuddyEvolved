using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;
using Lumina.Excel.Sheets;

namespace GatherBuddy.Marketboard;

/// <summary>Framework-thread adapter for standalone command and IPC purchases.</summary>
internal sealed class MarketboardOrderPort : IMarketboardOrderPort
{
    private ulong _character;
    private uint _homeWorld;
    private Guid _attemptId;
    private bool _cleanupStarted;
    private bool _travelStopped;

    public bool TryPrepare(Guid id, MarketboardOrderRequest request, out MarketboardOrderContext? context, out string code, out string reason)
    {
        context = null;
        var settings = GatherBuddy.Config.AutomaticMarketboardPurchases.Clone();
        if (!settings.Enabled)
        {
            code = "Disabled";
            reason = "Enable Market Board purchases in Vulcan settings first.";
            return false;
        }
        if (GatherBuddy.MarketboardService is not { } service || GatherBuddy.MarketboardTravel is not { } travel
            || GatherBuddy.VulcanWindow is not { } window)
        {
            code = "Unavailable";
            reason = "Vulcan Market Board services are unavailable.";
            return false;
        }
        if (!window.MarketboardCaptureAvailable)
        {
            code = "Busy";
            reason = "Finish the active Market Board capture first.";
            return false;
        }
        _character = Dalamud.PlayerState.ContentId;
        _homeWorld = Dalamud.Objects.LocalPlayer?.HomeWorld.RowId ?? 0;
        if (_character == 0 || _homeWorld == 0)
        {
            code = "NotReady";
            reason = "Log in on the purchasing character first.";
            return false;
        }

        var exact = uint.TryParse(request.Item, NumberStyles.None, CultureInfo.InvariantCulture, out var itemId)
            ? service.GetItem(itemId) is { } byId ? new[] { byId } : []
            : service.Search(request.Item).Where(item => item.Name.Equals(request.Item, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (exact.Length != 1)
        {
            code = exact.Length == 0 ? "ItemNotFound" : "AmbiguousItem";
            reason = exact.Length == 0 ? "No marketable item matched; use an exact item name or item ID."
                : "More than one marketable item has that name; use an item ID.";
            return false;
        }
        var item = exact[0];
        if (request.IsHq && !item.CanBeHq)
        {
            code = "InvalidQuality";
            reason = $"{item.Name} cannot be HQ.";
            return false;
        }

        var worldSheet = Dalamud.GameData.GetExcelSheet<World>();
        var worlds = new List<MarketboardOrderWorld>();
        if (worldSheet != null)
            foreach (var world in worldSheet)
            {
                if (!world.IsPublic || world.DataCenter.ValueNullable is not { } dc) continue;
                var name = world.Name.ExtractText();
                var dcName = dc.Name.ExtractText();
                if (name.Length > 0 && dcName.Length > 0)
                    worlds.Add(new(world.RowId, name, dcName, dc.Region.RowId));
            }
        var home = worlds.Find(world => world.Id == _homeWorld);
        var key = request.Scope ?? MarketboardOrderScope.DefaultKey(settings.Scope);
        var scope = home == null ? null : MarketboardOrderScope.Resolve(key, home, worlds);
        if (scope == null)
        {
            code = "InvalidScope";
            reason = $"Could not resolve Market Board scope '{key}'.";
            return false;
        }

        travel.VerifyAvailable();
        var reachable = scope.Worlds.Where(world => travel.CanVisit(world.Destination(item, request.IsHq))).ToArray();
        if (reachable.Length == 0)
        {
            code = "UnreachableScope";
            reason = $"Lifestream cannot visit any world in scope '{key}' from here.";
            return false;
        }
        if (!travel.TryClaimStandalonePurchase(id, out reason))
        {
            code = "Busy";
            return false;
        }
        var targets = scope.Lookup.Targets.Where(target => reachable.Any(world => target.IsWorld
            ? string.Equals(world.Name, target.Name, StringComparison.OrdinalIgnoreCase)
            : string.Equals(world.DataCenter, target.DataCenter, StringComparison.OrdinalIgnoreCase)))
            .Select(target => target with { ListingLimit = 100, HqFilter = request.IsHq }).ToArray();
        context = new(item, new(scope.Lookup with { Targets = targets }, reachable),
            Math.Min(request.MaximumGil, settings.GilCapPerShortage ?? ulong.MaxValue));
        code = string.Empty;
        return true;
    }

    public void RequestLookup(MarketboardOrderContext context)
        => GatherBuddy.MarketboardService!.Request(context.Item.ItemId, context.Scope.Lookup, force: true, remember: false);

    public IReadOnlyList<MarketTargetStatus> Lookup(MarketboardOrderContext context)
        => GatherBuddy.MarketboardService!.Snapshot(context.Item.ItemId, context.Scope.Lookup);

    public unsafe MarketboardOrderPosition? Observe()
    {
        if (!OwnCharacter() || !GenericHelpers.IsScreenReady() || InventoryManager.Instance() == null
            || GatherBuddy.MarketboardTravel is not { } travel
            || Dalamud.Objects.LocalPlayer?.CurrentWorld.ValueNullable is not { } world) return null;
        return new(world.Name.ExtractText(), travel.StandaloneBoardOpen, InventoryManager.Instance()->GetGil());
    }

    public bool TryStartStack(Guid id, MarketTravelDestination destination, out string reason)
    {
        if (!OwnCharacter() || GatherBuddy.VulcanWindow is not { } window)
        {
            reason = "Purchase character or Vulcan window is unavailable.";
            return false;
        }
        _travelStopped = false;
        return window.StartOwnedMarketboardPurchase(destination, id, standalone: true, out _attemptId, out reason);
    }

    public MarketboardOrderStackProgress TickStack(Guid id, bool cancel)
    {
        if (GatherBuddy.MarketboardTravel is not { } travel || GatherBuddy.VulcanWindow is not { } window
            || !travel.OwnsPurchaseBoard(id))
            return new(MarketboardOrderPhase.Reviewing, "Market Board purchase ownership was lost.", TravelFailed: true);

        var coordinator = travel.Coordinator;
        if (cancel) travel.StopStandalonePurchaseFollowup(id);
        _travelStopped |= coordinator.State == MarketTravelState.StoppingFollowup;
        if (coordinator.State == MarketTravelState.Failed && coordinator.SettledCongestedWorldId == 0)
            return new(MarketboardOrderPhase.Travelling, coordinator.Status, TravelFailed: true);
        if (coordinator.BlocksAutomation)
            return new(MarketboardOrderPhase.Travelling, coordinator.Status);

        if (_travelStopped && !cancel)
            return new(MarketboardOrderPhase.Travelling, coordinator.Status, TravelFailed: true);
        if (window.TryTakeOwnedMarketboardPurchase(_attemptId, out var attempt))
            return new(MarketboardOrderPhase.Settling, attempt.Reason, attempt);
        if (_travelStopped)
            return new(MarketboardOrderPhase.Cancelling, coordinator.Status,
                new(_attemptId, false, true, 0, 0, 0, "Travel stopped before purchase."));
        if (coordinator.State == MarketTravelState.Failed)
            return new(MarketboardOrderPhase.Travelling, coordinator.Status, TravelFailed: true);

        var capture = window.OwnedMarketboardPurchaseStatus(_attemptId);
        return capture != null
            ? new(MarketboardOrderPhase.Settling, capture)
            : new(MarketboardOrderPhase.Reviewing, travel.PurchaseReviewStatus);
    }

    public string? GetSubmissionConflict(Guid id)
        => GatherBuddy.MarketboardTravel is { } travel
            ? travel.GetStandaloneSubmissionConflict(id)
            : "Market Board travel service is unavailable.";

    public MarketboardPurchaseCleanupState Cleanup(Guid id, out string reason)
    {
        reason = string.Empty;
        if (GatherBuddy.MarketboardTravel is not { } travel || !travel.OwnsPurchaseBoard(id))
            return MarketboardPurchaseCleanupState.Complete;
        if (!OwnCharacter() || travel.Coordinator.BlocksAutomation)
        {
            reason = "Character changed or travel is still unsettled; board cleanup was not attempted.";
            return MarketboardPurchaseCleanupState.Failed;
        }
        if (travel.StandaloneBoardOpen && Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId != travel.Coordinator.Destination?.WorldId)
        {
            reason = "The open board is no longer on the purchase world.";
            return MarketboardPurchaseCleanupState.Failed;
        }
        if (!_cleanupStarted && !travel.BeginCraftingPurchaseCleanup(id, out reason))
            return MarketboardPurchaseCleanupState.Failed;
        var state = travel.TickCraftingPurchaseCleanup(id, out reason);
        _cleanupStarted = state == MarketboardPurchaseCleanupState.Waiting;
        return state;
    }

    public void Release(Guid id) => GatherBuddy.MarketboardTravel?.ReleaseStandalonePurchase(id);

    private bool OwnCharacter() => _character != 0 && Dalamud.PlayerState.ContentId == _character
        && Dalamud.Objects.LocalPlayer?.HomeWorld.RowId == _homeWorld;
}
