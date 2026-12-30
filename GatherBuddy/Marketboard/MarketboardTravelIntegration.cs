using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Dalamud.Game.Addon.Lifecycle;
using Dalamud.Game.Addon.Lifecycle.AddonArgTypes;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Chat;
using Dalamud.Utility;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Info;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Crafting;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;
using GatherBuddy.Vulcan.Vendors;
using Lumina.Excel.Sheets;

namespace GatherBuddy.Marketboard;

/// <summary>Framework-thread adapter using public IPC.</summary>
public sealed class MarketboardTravelIntegration : IMarketTravelPort, IDisposable
{
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private bool _disposed;
    private MarketTravelDestination? _purchaseReviewDestination;
    private Guid _purchaseReviewRequestId;
    private bool _purchaseReviewPending;
    private bool _purchaseReviewActivationSent;
    private bool _purchaseSearchWaitStarted;
    private int _purchaseSearchRetries;
    private bool _sellerResultsLifecycleSeen;
    private string _sellerResultsStableSignature = string.Empty;
    private int _sellerResultsStableSamples;
    private TimeSpan _sellerResultsStableSince;
    private int _purchaseReviewStableRow = -1;
    private int _purchaseReviewStableSamples;
    private string _purchaseReviewStableSignature = string.Empty;
    private TimeSpan _purchaseReviewStableSince;
    private bool _purchaseReviewReady;
    private TimeSpan _purchaseReviewDeadline;
    private Guid _craftingPurchaseOwner;
    private Guid _craftingTravelRequestId;
    private Guid _standalonePurchaseOwner;
    private bool _standaloneReleasePending;
    private bool _startingCraftingRequest;
    private Guid _startingCraftingSession;
    private Guid _craftingCleanupSession;
    private Guid _craftingCleanupRequestId;
    private TimeSpan _craftingCleanupDeadline;
    private TimeSpan _craftingCleanupNextPoll;
    private MarketboardCleanupWindow[] _craftingCleanupWindows = [];
    private bool _keepCraftingBoardOpen;
    private bool _reuseSellerResults;
    private bool _refreshingRejectedListing;
    private bool _refreshSellerSearchStarted;
    private int _sellerScrollRow = -1;
    public MarketboardPurchaseCleanupState CraftingPurchaseCleanupState { get; private set; }
    public string CraftingPurchaseCleanupStatus { get; private set; } = string.Empty;
    public string PurchaseReviewStatus { get; private set; } = string.Empty;
    private bool IsOwnedTravel => _craftingPurchaseOwner != Guid.Empty
        && _craftingTravelRequestId != Guid.Empty && _craftingTravelRequestId == Coordinator.RequestId
        && Coordinator.BlocksAutomation;
    public bool IsCraftingOwnedTravel => _standalonePurchaseOwner == Guid.Empty && IsOwnedTravel;
    internal bool HasStandalonePurchase => _standalonePurchaseOwner != Guid.Empty;
    internal bool StandaloneBoardOpen => IsAddonVisible("ItemSearch");
    internal bool BlocksAutoRetainerHandoff => Coordinator.BlocksAutomation
        || HasStandalonePurchase
        || _craftingCleanupSession != Guid.Empty && CraftingPurchaseCleanupState == MarketboardPurchaseCleanupState.Waiting
        || IsAddonVisible("ItemSearch") || IsAddonVisible("ItemSearchResult")
        || CraftingPurchaseCleanupState == MarketboardPurchaseCleanupState.Failed && IsAddonVisible("ItemDetail");
    public MarketboardTravelCoordinator Coordinator { get; }
    public MarketboardTravelIntegration()
    {
        Coordinator = new(this);
        Dalamud.Chat.LogMessage += OnWorldVisitLogMessage;
    }

    private void OnWorldVisitLogMessage(ILogMessage message)
        => Coordinator.ObserveWorldVisitLogMessage(message.LogMessageId);

    public static bool CanStartAutomation(bool reportError = true)
    {
        bool Reject(string message)
        {
            if (reportError) Communicator.PrintError(message);
            return false;
        }

        if (Crafting.RetainerBellNavigator.CleanupPending)
            return Reject("Wait for Vulcan bell movement to settle before starting automation.");
        if (GatherBuddy.AutoGather?.HasFeeshTrip == true)
            return Reject("Wait for WahTools fishing to settle before starting other automation.");
        if (GatherBuddy.MobHunt.Active)
            return Reject("Wait for WahTools Hunter to settle before starting other automation.");
        if (GatherBuddy.AutoRetainerIntegration?.Withdrawal.Owner.HasValue == true)
            return Reject("Wait for Vulcan retainer interaction cleanup before starting other automation.");
        if (GatherBuddy.MarketboardTravel is not { } travel
            || !travel.Coordinator.BlocksAutomation && !travel.HasStandalonePurchase) return true;
        return Reject("Finish, stop follow-up, or recover Marketboard travel before starting automation.");
    }

    public MarketTravelDestination? ResolveDestination(MarketListing listing, uint itemId, string name, out string reason)
    {
        reason = string.Empty;
        var worlds = Dalamud.GameData.GetExcelSheet<World>();
        if (worlds != null)
            foreach (var world in worlds)
            {
                if (!world.IsPublic || !string.Equals(world.Name.ExtractText(), listing.WorldName, StringComparison.OrdinalIgnoreCase)) continue;
                var dc = world.DataCenter.ValueNullable?.Name.ExtractText();
                if (!string.IsNullOrEmpty(dc)) return new(world.RowId, world.Name.ExtractText(), dc, itemId, name, listing.IsHq);
            }
        reason = "Listing world could not be resolved to a public game world.";
        return null;
    }

    public void VerifyAvailable()
    {
        if (_disposed || !IPCSubscriber.IsReady("Lifestream")) throw new InvalidOperationException("Lifestream is unavailable.");
        if (!Dalamud.PluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy").HasFunction
         || !Dalamud.PluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.ChangeWorldById").HasFunction
         || !Dalamud.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitSameDC").HasFunction
         || !Dalamud.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitCrossDC").HasFunction
         || !Dalamud.PluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand").HasAction)
            throw new InvalidOperationException("Required Lifestream travel IPC is missing; update Lifestream.");
    }

    public string? ConflictReason => GetConflictReason(allowSuppressedMultiMode: HasStandalonePurchase);

    private string? GetConflictReason(bool allowSuppressedMultiMode)
    {
        if (Crafting.RetainerBellNavigator.CleanupPending) return "Wait for Vulcan bell movement to settle.";
        if (GatherBuddy.AutoRetainerIntegration?.Withdrawal.Owner.HasValue == true)
            return "Finish Vulcan retainer interaction cleanup before Marketboard travel.";
        if (GatherBuddy.AutoGather.Enabled || GatherBuddy.AutoGather.TaskManager.IsBusy)
            return "Stop gathering/fishing and let queued GBR actions settle first.";
        var ownsCraftingSession = _startingCraftingRequest
            ? _startingCraftingSession != Guid.Empty
                && CraftingGatherBridge.IsAcquiringMaterialsFor(_startingCraftingSession)
            : IsCraftingOwnedTravel
                && _craftingPurchaseOwner != Guid.Empty
                && CraftingGatherBridge.IsAcquiringMaterialsFor(_craftingPurchaseOwner);
        if (HasStandalonePurchase
            && !(_startingCraftingRequest && _startingCraftingSession == _standalonePurchaseOwner)
            && !(IsOwnedTravel && _craftingPurchaseOwner == _standalonePurchaseOwner))
            return "A standalone Market Board purchase owns the board.";
        if ((CraftingGatherBridge.AutoRetainerOwner != null && !ownsCraftingSession)
            || (CraftingGatherBridge.HasAcquisitionOwnership && !ownsCraftingSession)
            || CraftingGatherBridge.WaitingForGatherComplete || CraftingGatherBridge.RecipeToCraft != 0)
            return "Stop the Vulcan queue/material acquisition first.";
        if (CraftingGameInterop.CurrentState is not (CraftingGameInterop.CraftState.IdleNormal or CraftingGameInterop.CraftState.IdleBetween))
            return "Finish or stop the current crafting operation first.";
        if (GatherBuddy.VendorNavigator.IsActive || GatherBuddy.VendorPurchaseManager.IsRunning
            || GatherBuddy.VendorPurchaseManager.AutomationLease.Owner.HasValue || GatherBuddy.VendorBuyListManager.IsBusy
            || GatherBuddy.TransientVendorPurchases.Execution.IsBusy || GatherBuddy.CollectableManager.IsRunning)
            return "Stop vendor/collectable automation and let its interaction settle first.";
        var ownsTravel = Coordinator.BlocksAutomation
            && (!allowSuppressedMultiMode || Coordinator.State != MarketTravelState.Validating);
        return GetAutoRetainerConflict(allowSuppressedMultiMode, ownsTravel);
    }

    internal string? GetStandaloneSubmissionConflict(Guid session)
        => !HasStandalonePurchase || _standalonePurchaseOwner != session || !OwnsPurchaseBoard(session)
            ? "Standalone purchase lost Market Board ownership."
            : GetAutoRetainerConflict(allowSuppressedMultiMode: true, ownsTravel: false);

    private static string? GetAutoRetainerConflict(bool allowSuppressedMultiMode, bool ownsTravel)
    {
        if (GatherBuddy.AutoRetainerIntegration?.Coordinator.YieldRequested == true)
            return "Finish/recover the AutoRetainer handoff first.";
        if (!IPCSubscriber.IsReady("AutoRetainer")) return null;

        try
        {
            var busy = Dalamud.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.IsBusy");
            var multi = Dalamud.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.PluginState.GetMultiModeStatus");
            if (!busy.HasFunction || !multi.HasFunction) return "Cannot verify AutoRetainer idle state.";
            var multiMode = multi.InvokeFunc();
            bool? suppressed = null;
            if (multiMode && allowSuppressedMultiMode)
            {
                var suppression = Dalamud.PluginInterface.GetIpcSubscriber<bool>("AutoRetainer.GetSuppressed");
                if (suppression.HasFunction) suppressed = suppression.InvokeFunc();
            }
            if (!MarketTravelConflictPolicy.AutoRetainerBlocks(ownsTravel, multiMode, !ownsTravel && busy.InvokeFunc(), suppressed))
                return null;
            if (!allowSuppressedMultiMode) return "Stop AutoRetainer processing before manual Marketboard travel.";
            return multiMode && suppressed != true
                ? "AutoRetainer MultiMode must be suppressed for a standalone Market Board order."
                : "Wait for AutoRetainer processing to settle before the Market Board purchase.";
        }
        catch (Exception)
        {
            return "Cannot verify AutoRetainer idle or suppression state.";
        }
    }

    public unsafe MarketTravelObservation Observe()
    {
        var player = Dalamud.Objects.LocalPlayer;
        var loggedIn = Dalamud.ClientState.IsLoggedIn && player != null;
        var marketOpen = GenericHelpers.TryGetAddonByName<AtkUnitBase>("ItemSearch", out var search) && search->IsVisible
            && !Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell];
        var (blocker, transient) = FindTravelBlocker(loggedIn, marketOpen);
        return new(loggedIn ? Dalamud.PlayerState.ContentId : 0, loggedIn ? player!.HomeWorld.RowId : 0,
            loggedIn ? player!.CurrentWorld.RowId : 0, blocker == null,
            Dalamud.PluginInterface.GetIpcSubscriber<bool>("Lifestream.IsBusy").InvokeFunc(), marketOpen, blocker, transient);
    }

    private static readonly (ConditionFlag Flag, string Reason, bool Transient)[] TravelBlockingConditions =
    [
        (ConditionFlag.BetweenAreas, "Zoning is in progress", true),
        (ConditionFlag.BetweenAreas51, "Zoning is in progress", true),
        (ConditionFlag.InCombat, "In combat", true),
        (ConditionFlag.BoundByDuty, "Bound by duty", false),
        (ConditionFlag.Crafting, "Crafting is active", true),
        (ConditionFlag.PreparingToCraft, "Crafting is active", true),
        (ConditionFlag.ExecutingCraftingAction, "Crafting is active", true),
        (ConditionFlag.Gathering, "Gathering is active", true),
        (ConditionFlag.Fishing, "Fishing is active", true),
        (ConditionFlag.OccupiedSummoningBell, "Summoning bell is in use", false),
    ];

    private static readonly (string Addon, string Name)[] TravelBlockingDialogs =
    [
        ("SelectYesno", "A Yes/No dialog"), ("SelectString", "A selection dialog"), ("SelectIconString", "A selection dialog"),
        ("Talk", "NPC dialogue"), ("Shop", "A shop window"), ("RecipeNote", "Crafting Log"), ("WorldTravelSelect", "World Visit"),
    ];

    /// <summary>First reason travel isn't safe, and whether it should clear on its own; (null, false) when ready.</summary>
    private static unsafe (string? Reason, bool Transient) FindTravelBlocker(bool loggedIn, bool marketOpen)
    {
        // A logged-in client with no player object is mid-zone.
        if (!loggedIn) return Dalamud.ClientState.IsLoggedIn ? ("Player is loading", true) : ("Not logged in", false);
        foreach (var (flag, reason, transient) in TravelBlockingConditions)
            if (Dalamud.Conditions[flag]) return (reason, transient);
        if (!GenericHelpers.IsScreenReady()) return ("Screen is not ready", true);
        if (!marketOpen && new[] { ConditionFlag.Occupied, ConditionFlag.Occupied39, ConditionFlag.OccupiedInEvent,
                ConditionFlag.OccupiedInQuestEvent }.Any(flag => Dalamud.Conditions[flag]))
            return ("Player is occupied by an interaction", true);
        foreach (var (addon, name) in TravelBlockingDialogs)
            if (GenericHelpers.TryGetAddonByName<AtkUnitBase>(addon, out var dialog) && dialog->IsVisible)
                return ($"{name} is open; close it", false);
        if (VNavmesh.IsNavigationBusy()) return ("Navigation is still moving", true);
        return (null, false);
    }

    public bool CanVisit(MarketTravelDestination destination)
    {
        var sheet = Dalamud.GameData.GetExcelSheet<World>();
        if (sheet?.TryGetRow(destination.WorldId, out var world) != true || !world.IsPublic
            || world.Name.ExtractText() != destination.WorldName) return false;
        if (Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId == destination.WorldId) return true;
        return Dalamud.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitSameDC").InvokeFunc(destination.WorldName)
            || Dalamud.PluginInterface.GetIpcSubscriber<string, bool>("Lifestream.CanVisitCrossDC").InvokeFunc(destination.WorldName);
    }
    public bool ChangeWorld(uint worldId) => Dalamud.PluginInterface.GetIpcSubscriber<uint, bool>("Lifestream.ChangeWorldById").InvokeFunc(worldId);
    public void AbortWorldVisit()
    {
        var abort = Dalamud.PluginInterface.GetIpcSubscriber<object>("Lifestream.Abort");
        if (!abort.HasAction) throw new InvalidOperationException("Lifestream.Abort is unavailable.");
        abort.InvokeAction();
    }
    public void GoToMarketboard() => Dalamud.PluginInterface.GetIpcSubscriber<string, object>("Lifestream.ExecuteCommand").InvokeAction("mb");

    public unsafe bool TrySearchItem(MarketTravelDestination destination, out string reason)
    {
        reason = string.Empty;
        if (_reuseSellerResults && _purchaseReviewRequestId == Coordinator.RequestId
            && IsSellerResultsOpen() && GetSearchedItemId() == destination.ItemId)
        {
            _sellerResultsLifecycleSeen = true;
            _purchaseReviewActivationSent = true;
            Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] Reusing open seller listings for item {destination.ItemId}; checking stability again.");
            return true;
        }
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearch>("ItemSearch", out var addon) || addon == null
            || !addon->IsVisible || addon->SearchTextInput == null)
        {
            reason = "Marketboard search input is unavailable.";
            return false;
        }

        var item = Dalamud.GameData.GetExcelSheet<Item>()?.GetRowOrDefault(destination.ItemId);
        if (item == null)
        {
            reason = $"Item {destination.ItemId} could not be resolved.";
            return false;
        }

        var itemName = item.Value.Name.ExtractText();
        if (string.IsNullOrWhiteSpace(itemName))
        {
            reason = $"Item {destination.ItemId} has no localized name.";
            return false;
        }

        addon->SearchTextInput->SetText(itemName);
        addon->RunSearch();
        return true;
    }

    public bool Start(MarketTravelDestination destination, out string reason) => Coordinator.Start(destination, _clock.Elapsed, out reason);
    public bool StartPurchaseReview(MarketTravelDestination destination, out string reason)
        => StartPurchaseReview(destination, reuseSellerResults: false, out reason);

    private bool StartPurchaseReview(MarketTravelDestination destination, bool reuseSellerResults, out string reason)
    {
        if (destination.PurchaseAuthorization is not { Quantity: > 0 } authorization
            || (authorization.MaximumStackTotal is { } total ? total == 0 : authorization.MaximumUnitPrice == 0))
        {
            reason = "A valid one-stack purchase authorization is required.";
            return false;
        }
        if (_purchaseReviewPending || _purchaseReviewReady || _refreshingRejectedListing)
        {
            reason = "Finish the active guided Marketboard purchase review first.";
            return false;
        }
        if (IsSellerResultsOpen() && !reuseSellerResults)
        {
            reason = "Close the current seller listing window before starting a guided purchase review.";
            return false;
        }
        if (!Start(destination, out reason)) return false;
        _purchaseReviewDestination = destination;
        _purchaseReviewRequestId = Coordinator.RequestId;
        _reuseSellerResults = reuseSellerResults;
        _sellerScrollRow = -1;
        _purchaseReviewPending = true;
        _purchaseReviewActivationSent = false;
        _purchaseSearchWaitStarted = false;
        _purchaseSearchRetries = 0;
        _sellerResultsLifecycleSeen = false;
        ResetSellerResultsStability();
        ResetPurchaseReviewCandidate();
        _purchaseReviewReady = false;
        _purchaseReviewDeadline = TimeSpan.MaxValue;
        PurchaseReviewStatus = $"Authorized one stack of {destination.ItemName}; travelling to {destination.WorldName}.";
        Dalamud.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "ItemSearchResult", OnSellerResultsLifecycle);
        Dalamud.AddonLifecycle.RegisterListener(AddonEvent.PostShow, "ItemSearchResult", OnSellerResultsLifecycle);
        return true;
    }

    public bool StartPurchaseReviewForCrafting(MarketTravelDestination destination, Guid session, out string reason)
        => StartForOwnedPurchase(destination, session, returningHome: false, out reason);

    internal bool TryClaimStandalonePurchase(Guid session, out string reason)
    {
        if (session == Guid.Empty || _craftingPurchaseOwner != Guid.Empty || HasStandalonePurchase
            || CraftingGatherBridge.TrackedCancellationPending
            || Coordinator.BlocksAutomation || _purchaseReviewPending || _purchaseReviewReady
            || _refreshingRejectedListing || IsSellerResultsOpen())
        {
            reason = "Finish the active purchase/travel or close the current seller results first.";
            return false;
        }
        if (GetConflictReason(allowSuppressedMultiMode: true) is { } conflict)
        {
            reason = conflict;
            return false;
        }
        if (Observe() is not { Ready: true, Busy: false })
        {
            reason = "Wait for the player to be ready and for Lifestream to be idle.";
            return false;
        }

        _standalonePurchaseOwner = session;
        reason = string.Empty;
        return true;
    }

    internal bool StartPurchaseReviewForStandalone(MarketTravelDestination destination, Guid session, out string reason)
    {
        if (session == Guid.Empty || _standalonePurchaseOwner != session)
        {
            reason = "Standalone purchase lost Market Board ownership.";
            return false;
        }
        return StartForOwnedPurchase(destination, session, returningHome: false, out reason);
    }

    internal bool OwnsPurchaseBoard(Guid session)
        => session != Guid.Empty && _craftingPurchaseOwner == session && _craftingTravelRequestId == Coordinator.RequestId;

    /// <summary>Market Board tab Cancel: stop a standalone purchase's review and follow-up travel.</summary>
    internal void CancelStandalonePurchase()
    {
        if (HasStandalonePurchase) StopOwnedPurchaseFollowup(_standalonePurchaseOwner);
    }

    internal void StopStandalonePurchaseFollowup(Guid session)
    {
        if (_standalonePurchaseOwner == session) StopOwnedPurchaseFollowup(session);
    }

    internal void StopOwnedPurchaseFollowup(Guid session)
    {
        if (!OwnsPurchaseBoard(session)) return;
        if (_purchaseReviewPending || _purchaseReviewReady)
            FailPurchaseReview("Market Board purchase cancelled before seller review.", reportToOwner: true);
        if (Coordinator.BlocksAutomation && Coordinator.State != MarketTravelState.Failed)
            StopFollowup();
    }

    internal void ReleaseStandalonePurchase(Guid session)
    {
        if (_standalonePurchaseOwner != session || session == Guid.Empty) return;
        if (_purchaseReviewPending || _purchaseReviewReady)
            FailPurchaseReview("Standalone purchase ended before seller review.");
        ReleaseCraftingPurchaseOwner(session, stopTravel: false);
        // A failed Lifestream trip retains its movement lock until manual recovery.
        // Update releases the order's lease after that trip settles.
        if (!Coordinator.BlocksAutomation) _standalonePurchaseOwner = Guid.Empty;
        else _standaloneReleasePending = true;
    }

    private bool IsPurchaseSessionActive(Guid session)
        => session != Guid.Empty && (_standalonePurchaseOwner == session || CraftingGatherBridge.IsAcquiringMaterialsFor(session));

    public bool StartReturnHomeForCrafting(uint homeWorld, Guid session, out string reason)
    {
        if (Dalamud.GameData.GetExcelSheet<World>()?.TryGetRow(homeWorld, out var world) != true
            || world.DataCenter.ValueNullable?.Name.ExtractText() is not { Length: > 0 } dc)
        {
            reason = "Could not resolve the character's home world.";
            return false;
        }
        return StartForOwnedPurchase(new(homeWorld, world.Name.ExtractText(), dc, 0, string.Empty, false),
            session, returningHome: true, out reason);
    }

    private bool StartForOwnedPurchase(MarketTravelDestination destination, Guid session, bool returningHome, out string reason)
    {
        if (session == Guid.Empty)
        {
            reason = "Market Board purchase has no owning session.";
            return false;
        }
        if (HasStandalonePurchase && _standalonePurchaseOwner != session
            || _craftingPurchaseOwner != Guid.Empty && _craftingPurchaseOwner != session)
        {
            reason = "Another session owns Market Board purchasing.";
            return false;
        }

        _startingCraftingRequest = true;
        _startingCraftingSession = session;
        try
        {
            var previousRequest = Coordinator.RequestId;
            var reuseSellerResults = _craftingPurchaseOwner == session
                && Coordinator.Destination is { } previous
                && previous.WorldId == destination.WorldId && previous.ItemId == destination.ItemId
                && Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId == destination.WorldId
                && GetSearchedItemId() == destination.ItemId;
            var started = returningHome
                ? Coordinator.StartReturnHome(destination, _clock.Elapsed, out reason)
                : StartPurchaseReview(destination, reuseSellerResults, out reason);
            if (started || Coordinator.RequestId != previousRequest && Coordinator.BlocksAutomation)
            {
                _craftingPurchaseOwner = session;
                _craftingTravelRequestId = Coordinator.RequestId;
            }
            return started;
        }
        finally
        {
            _startingCraftingRequest = false;
            _startingCraftingSession = Guid.Empty;
        }
    }

    public void ReleaseCraftingPurchaseOwner(Guid session, bool stopTravel)
    {
        if (session == Guid.Empty || _craftingPurchaseOwner != session) return;
        if (stopTravel && Coordinator.BlocksAutomation)
        {
            Coordinator.StopFollowup(_clock.Elapsed);
            return;
        }
        if (Coordinator.BlocksAutomation) return;
        _craftingPurchaseOwner = Guid.Empty;
        _craftingTravelRequestId = Guid.Empty;
        if (_craftingCleanupSession == session
            && (CraftingPurchaseCleanupState is MarketboardPurchaseCleanupState.Complete or MarketboardPurchaseCleanupState.Failed))
        {
            _craftingCleanupSession = Guid.Empty;
            _craftingCleanupRequestId = Guid.Empty;
            _craftingCleanupWindows = [];
        }
    }

    public bool BeginCraftingPurchaseCleanup(Guid session, out string reason, bool keepBoardOpen = false)
    {
        if (session == Guid.Empty || _craftingPurchaseOwner != session
            || _craftingTravelRequestId == Guid.Empty || _craftingTravelRequestId != Coordinator.RequestId)
        {
            reason = "Crafting session does not own the Market Board attempt.";
            return false;
        }

        if (_craftingCleanupSession == session && _craftingCleanupRequestId == _craftingTravelRequestId
            && CraftingPurchaseCleanupState is MarketboardPurchaseCleanupState.Waiting or MarketboardPurchaseCleanupState.Failed)
        {
            if (!keepBoardOpen && _keepCraftingBoardOpen && CraftingPurchaseCleanupState == MarketboardPurchaseCleanupState.Waiting)
            {
                _keepCraftingBoardOpen = false;
                _craftingCleanupWindows = [.. _craftingCleanupWindows, new MarketboardCleanupWindow("ItemSearch")];
            }
            reason = string.Empty;
            return true;
        }

        _craftingCleanupSession = session;
        _craftingCleanupRequestId = _craftingTravelRequestId;
        _craftingCleanupDeadline = _clock.Elapsed + TimeSpan.FromSeconds(10);
        _craftingCleanupNextPoll = _clock.Elapsed;
        _craftingCleanupWindows = keepBoardOpen
            ? [new("ItemDetail"), new("ItemSearchResult")]
            : [new("ItemDetail"), new("ItemSearchResult"), new("ItemSearch")];
        _keepCraftingBoardOpen = keepBoardOpen;
        CraftingPurchaseCleanupState = MarketboardPurchaseCleanupState.Waiting;
        CraftingPurchaseCleanupStatus = "Closing crafting-owned Market Board windows.";
        reason = string.Empty;
        return true;
    }

    public unsafe MarketboardPurchaseCleanupState TickCraftingPurchaseCleanup(Guid session, out string status)
    {
        if (_craftingCleanupSession != session || session == Guid.Empty)
        {
            status = "Crafting Market Board cleanup ownership was lost.";
            CraftingPurchaseCleanupState = MarketboardPurchaseCleanupState.Failed;
            return CraftingPurchaseCleanupState;
        }

        var now = _clock.Elapsed;
        status = CraftingPurchaseCleanupStatus;
        if (CraftingPurchaseCleanupState != MarketboardPurchaseCleanupState.Waiting || now < _craftingCleanupNextPoll)
            return CraftingPurchaseCleanupState;
        _craftingCleanupNextPoll = now + MarketboardCleanupWindow.PollInterval;

        MarketboardCleanupWindow? nextWindow = null;
        foreach (var window in _craftingCleanupWindows)
        {
            var addon = (AtkUnitBase*)Dalamud.GameGui.GetAddonByName(window.Name).Address;
            var visible = addon != null && addon->IsVisible;
            window.Observe(now, visible ? (nint)addon : 0, visible && GenericHelpers.IsAddonReady(addon));
            if (nextWindow == null && !window.IsStablyClosed(now))
                nextWindow = window;
        }

        var confirmationOpen = IsAddonVisible("SelectYesno");
        var blocker = confirmationOpen ? "confirmation still open"
            : nextWindow != null ? $"{nextWindow.Name} closure not verified ({nextWindow.Attempts} close attempts)"
            : _keepCraftingBoardOpen && IsAddonVisible("ItemSearch") ? null
            : VendorInteractionHelper.GetVendorExitBlocker();
        if (now >= _craftingCleanupDeadline)
            return FailCraftingCleanup($"Market Board cleanup timed out: {blocker ?? "closure was not verified before the deadline"}.", out status);

        if (!confirmationOpen && nextWindow != null)
        {
            if (nextWindow.Exhausted(now))
                return FailCraftingCleanup($"Market Board cleanup failed: {nextWindow.Name} still visible after {nextWindow.Attempts} close attempts.", out status);

            if (nextWindow.CanClose(now))
            {
                if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>(nextWindow.Name, out var addon)
                    || addon == null || !addon->IsVisible || !nextWindow.Matches((nint)addon))
                    return MarketboardPurchaseCleanupState.Waiting;
                nextWindow.RecordAttempt(now);
                var nativeClose = nextWindow.Name == "ItemDetail";
                status = $"Closing {nextWindow.Name} (attempt {nextWindow.Attempts}/{MarketboardCleanupWindow.MaxAttempts}).";
                CraftingPurchaseCleanupStatus = status;
                GatherBuddy.Log.Information($"[Marketboard cleanup][{session}] {status} Action: {(nativeClose ? "native close" : "callback -1")}.");
                if (nativeClose) addon->Close(true);
                else Callback.Fire(addon, true, -1);
                return MarketboardPurchaseCleanupState.Waiting;
            }
        }

        if (blocker != null)
        {
            status = $"Waiting for Market Board cleanup: {blocker}.";
            CraftingPurchaseCleanupStatus = status;
            return MarketboardPurchaseCleanupState.Waiting;
        }

        status = _keepCraftingBoardOpen
            ? "Seller listings closed; keeping the Market Board search open."
            : "Market Board windows closed and player interaction settled.";
        CraftingPurchaseCleanupStatus = status;
        CraftingPurchaseCleanupState = MarketboardPurchaseCleanupState.Complete;
        return CraftingPurchaseCleanupState;
    }

    private MarketboardPurchaseCleanupState FailCraftingCleanup(string reason, out string status)
    {
        status = CraftingPurchaseCleanupStatus = reason;
        GatherBuddy.Log.Warning($"[Marketboard cleanup][{_craftingCleanupSession}] {reason}");
        return CraftingPurchaseCleanupState = MarketboardPurchaseCleanupState.Failed;
    }

    private static unsafe bool IsAddonVisible(string addonName)
    {
        var addon = (AtkUnitBase*)Dalamud.GameGui.GetAddonByName(addonName).Address;
        return addon != null && addon->IsVisible;
    }

    public bool TryTakePurchaseReview(out MarketTravelDestination destination)
    {
        if (!_purchaseReviewReady || _purchaseReviewDestination == null)
        {
            destination = null!;
            return false;
        }
        destination = _purchaseReviewDestination;
        _purchaseReviewReady = false;
        _purchaseReviewDestination = null;
        PurchaseReviewStatus = string.Empty;
        return true;
    }

    internal bool BeginRejectedListingRefresh(out string reason)
    {
        if (_refreshingRejectedListing || _purchaseReviewPending || _purchaseReviewReady
            || Coordinator.State != MarketTravelState.Complete || !IsAddonVisible("ItemSearch"))
        {
            reason = "The original Market Board search is unavailable for refresh.";
            return false;
        }
        if (!BeginCraftingPurchaseCleanup(_craftingPurchaseOwner, out reason, keepBoardOpen: true))
            return false;
        _refreshingRejectedListing = true;
        _refreshSellerSearchStarted = false;
        return true;
    }

    // Never hands off to purchase capture: reopen the exact item and read the complete list.
    internal unsafe MarketboardPurchaseCleanupState TickRejectedListingRefresh(
        out IReadOnlyList<MarketListing>? offers, out string reason)
    {
        offers = null;
        if (!_refreshingRejectedListing || _craftingTravelRequestId != Coordinator.RequestId
            || !IsPurchaseSessionActive(_craftingPurchaseOwner)
            || Coordinator.Destination is not { } destination
            || Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId != destination.WorldId
            || !IsAddonVisible("ItemSearch"))
        {
            reason = "The original Market Board search changed during refresh.";
            return MarketboardPurchaseCleanupState.Failed;
        }
        if (!_refreshSellerSearchStarted)
        {
            var cleanup = TickCraftingPurchaseCleanup(_craftingPurchaseOwner, out reason);
            if (cleanup != MarketboardPurchaseCleanupState.Complete) return cleanup;
            _refreshSellerSearchStarted = true;
            _purchaseReviewActivationSent = false;
            ResetSellerResultsStability();
            ResetPurchaseReviewCandidate();
            Dalamud.AddonLifecycle.RegisterListener(AddonEvent.PostSetup, "ItemSearchResult", OnSellerResultsLifecycle);
        }

        if (!_purchaseReviewActivationSent && IsSellerResultsOpen())
        {
            reason = "Seller results reopened before the refresh was requested.";
            return MarketboardPurchaseCleanupState.Failed;
        }
        if (IsAddonVisible("SelectYesno"))
        {
            reason = "Waiting for the confirmation window to close before refreshing seller results.";
            return MarketboardPurchaseCleanupState.Waiting;
        }
        var opened = TryOpenSellerListings(destination with { PurchaseAuthorization = null }, out reason);
        if (opened != SellerListingOpenResult.Opened)
            return opened == SellerListingOpenResult.Pending ? MarketboardPurchaseCleanupState.Waiting : MarketboardPurchaseCleanupState.Failed;

        var info = InfoModule.Instance();
        var search = (InfoProxyItemSearch*)(info == null ? null : info->GetInfoProxyById(InfoProxyId.ItemSearch));
        if (search == null || search->SearchItemId != destination.ItemId || search->ListingCount is 0 or > 100)
        {
            reason = "Seller results changed before the refreshed listings could be read.";
            return MarketboardPurchaseCleanupState.Failed;
        }
        var listings = (MarketBoardListing*)((byte*)search + 0x30);
        var listingCount = (int)search->ListingCount;
        var refreshed = new List<MarketListing>(listingCount);
        for (var row = 0; row < listingCount; row++)
        {
            var listing = listings[row];
            if (listing.ListingId == 0 || listing.ItemId != destination.ItemId
                || listing.Quantity is 0 or > int.MaxValue || listing.UnitPrice is 0 or > int.MaxValue)
            {
                reason = "Refreshed seller listing values are invalid.";
                return MarketboardPurchaseCleanupState.Failed;
            }
            refreshed.Add(new MarketListing
            {
                ListingId = listing.ListingId, WorldName = destination.WorldName, DataCenter = destination.DataCenter,
                IsHq = listing.IsHqItem, Quantity = (int)listing.Quantity, PricePerUnit = (int)listing.UnitPrice, TotalTax = listing.TotalTax,
            });
        }
        offers = refreshed;
        reason = $"Verified {refreshed.Count} refreshed seller listings on {destination.WorldName}.";
        return MarketboardPurchaseCleanupState.Complete;
    }

    internal void EndRejectedListingRefresh()
    {
        if (!_refreshingRejectedListing) return;
        _refreshingRejectedListing = false;
        StopSellerResultsObservation();
    }

    public void StopFollowup() => Coordinator.StopFollowup(_clock.Elapsed);
    internal bool DeferTimedOutPurchaseReview()
    {
        if (!_purchaseReviewPending || _purchaseReviewRequestId != Coordinator.RequestId
            || !Coordinator.BlocksAutomation) return false;
        if (Coordinator.State != MarketTravelState.Failed)
            Coordinator.StopFollowup(_clock.Elapsed, "Guided travel trace timed out; submitted travel has settled.");
        return true;
    }
    public bool Recover() => Coordinator.Recover(_clock.Elapsed);
    public void Update()
    {
        if (_disposed) return;
        Coordinator.Tick(_clock.Elapsed);
        if (_standaloneReleasePending && !Coordinator.BlocksAutomation)
        {
            _standaloneReleasePending = false;
            ReleaseStandalonePurchase(_standalonePurchaseOwner);
        }
        if (_craftingPurchaseOwner != Guid.Empty && _craftingCleanupSession == Guid.Empty
            && !Coordinator.BlocksAutomation && !IsPurchaseSessionActive(_craftingPurchaseOwner))
            ReleaseCraftingPurchaseOwner(_craftingPurchaseOwner, stopTravel: false);
        try
        {
            TickPurchaseReview();
            if (_craftingCleanupSession != Guid.Empty
                && !IsPurchaseSessionActive(_craftingCleanupSession))
            {
                var cleanup = TickCraftingPurchaseCleanup(_craftingCleanupSession, out var status);
                if (cleanup is MarketboardPurchaseCleanupState.Complete or MarketboardPurchaseCleanupState.Failed)
                {
                    CraftingPurchaseCleanupStatus = status;
                    ReleaseCraftingPurchaseOwner(_craftingCleanupSession, stopTravel: false);
                }
            }
        }
        catch (Exception ex)
        {
            FailPurchaseReview($"Could not safely open exact item results: {ex.GetBaseException().Message}");
        }
    }

    private void TickPurchaseReview()
    {
        if (!_purchaseReviewPending || _purchaseReviewDestination is not { } destination) return;
        if (Coordinator.RequestId != _purchaseReviewRequestId)
        {
            FailPurchaseReview("Travel request changed; guided purchase review cancelled.");
            return;
        }
        if (Coordinator.BlocksAutomation) return;
        if (Coordinator.SettledCongestedWorldId is > 0 and var congestedWorldId)
        {
            FailPurchaseReview(Coordinator.Status, reportToOwner: true, congestedWorldId: congestedWorldId);
            return;
        }
        if (Coordinator.State == MarketTravelState.Failed)
        {
            FailPurchaseReview("Travel did not complete; guided purchase review was not opened.");
            return;
        }
        if (Coordinator.State != MarketTravelState.Complete) return;
        if (!Coordinator.SearchStarted)
        {
            FailPurchaseReview(Coordinator.Status);
            return;
        }
        if (!_purchaseSearchWaitStarted)
        {
            _purchaseReviewDeadline = _clock.Elapsed + TimeSpan.FromSeconds(45);
            _purchaseSearchWaitStarted = true;
        }
        if (_clock.Elapsed >= _purchaseReviewDeadline)
        {
            if (TryRetryPurchaseSearch(destination)) return;
            FailPurchaseReview(_purchaseReviewActivationSent
                ? _sellerResultsLifecycleSeen
                    ? $"Seller-results review did not finish before timeout: {PurchaseReviewStatus.TrimEnd('.')}. No purchase was submitted."
                    : "Fired the exact Fast Item Search row callback, but seller results did not open before timeout. No purchase was submitted."
                : "Timed out waiting for the exact item search result/listing window. No purchase was submitted.");
            return;
        }

        var result = TryOpenSellerListings(destination, out var reason);
        if (result == SellerListingOpenResult.Pending)
        {
            PurchaseReviewStatus = reason;
            return;
        }
        if (result == SellerListingOpenResult.Failed)
        {
            FailPurchaseReview(reason);
            return;
        }

        _purchaseReviewPending = false;
        _purchaseReviewReady = true;
        StopSellerResultsObservation();
        PurchaseReviewStatus = $"Live seller listings ready for authorized {destination.ItemName} stack on {destination.WorldName}.";
        Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] Verified seller listings for item {destination.ItemId}.");
    }

    /// <summary>
    /// One fresh search after a review timed out before seller results opened. Nothing was submitted at this stage;
    /// the retried review repeats the exact-row, seller-stability and authorization checks.
    /// </summary>
    private bool TryRetryPurchaseSearch(MarketTravelDestination destination)
    {
        var onWorld = Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId == destination.WorldId;
        if (!MarketboardSearchRetryPolicy.CanRetry(_purchaseSearchRetries, _sellerResultsLifecycleSeen || IsSellerResultsOpen(),
                onWorld, IsAddonVisible("ItemSearch")))
            return false;
        _purchaseSearchRetries++;
        _reuseSellerResults = false;
        _purchaseReviewActivationSent = false;
        _sellerScrollRow = -1;
        ResetSellerResultsStability();
        ResetPurchaseReviewCandidate();
        if (!TrySearchItem(destination, out var reason))
        {
            Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] Search retry could not start: {reason}");
            return false;
        }
        _purchaseReviewDeadline = _clock.Elapsed + TimeSpan.FromSeconds(45);
        PurchaseReviewStatus = $"Item search timed out; searching for {destination.ItemName} again " +
            $"(retry {_purchaseSearchRetries}/{MarketboardSearchRetryPolicy.MaxRetries}).";
        Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] {PurchaseReviewStatus} No purchase was submitted.");
        return true;
    }

    private enum SellerListingOpenResult { Pending, Opened, Failed }

    private unsafe SellerListingOpenResult TryOpenSellerListings(MarketTravelDestination destination, out string reason)
    {
        reason = "Waiting for exact Fast Item Search results.";
        if (Dalamud.Objects.LocalPlayer?.CurrentWorld.RowId != destination.WorldId)
        {
            reason = "Destination world changed before opening item listings.";
            return SellerListingOpenResult.Failed;
        }
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearch>("ItemSearch", out var addon) || addon == null
            || !addon->IsVisible || addon->ResultsList == null)
            return SellerListingOpenResult.Pending;

        if (_sellerResultsLifecycleSeen)
        {
            var current = GetSearchedItemId();
            if (current != destination.ItemId)
            {
                reason = $"Seller results opened for item {current}, expected {destination.ItemId}.";
                return SellerListingOpenResult.Failed;
            }

            if (!TryBuildSellerResultsSignature(destination, out var signature, out reason))
            {
                ResetSellerResultsStability();
                return SellerListingOpenResult.Pending;
            }

            if (!string.Equals(signature, _sellerResultsStableSignature, StringComparison.Ordinal))
            {
                _sellerResultsStableSignature = signature;
                _sellerResultsStableSamples = 1;
                _sellerResultsStableSince = _clock.Elapsed;
                reason = "Live offers populated; waiting for stable rows (1/3).";
                return SellerListingOpenResult.Pending;
            }

            _sellerResultsStableSamples++;
            var stableFor = _clock.Elapsed - _sellerResultsStableSince;
            if (_sellerResultsStableSamples < 3 || stableFor < TimeSpan.FromMilliseconds(250))
            {
                reason = $"Live offers stable for {stableFor.TotalMilliseconds:F0} ms ({_sellerResultsStableSamples}/3); waiting for 250 ms.";
                return SellerListingOpenResult.Pending;
            }

            reason = string.Empty;
            Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] Seller offers stable for {stableFor.TotalMilliseconds:F0} ms across {_sellerResultsStableSamples} samples: {signature}");
            return SellerListingOpenResult.Opened;
        }

        var info = InfoModule.Instance();
        var proxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.CatalogSearch);
        var catalog = (InfoProxyCatalogSearch*)proxy;
        if (catalog == null) return SellerListingOpenResult.Pending;
        var query = catalog->Query.ToString().Trim();
        if (!MarketboardItemNameMatch.QueryMatches(query, destination.ItemName))
        {
            reason = $"Waiting for exact item query; current query is \"{query}\".";
            return SellerListingOpenResult.Pending;
        }

        var list = addon->ResultsList;
        var count = Math.Min((int)list->GetItemCount(), 20);
        if (count <= 0)
        {
            reason = "Exact item query is active; waiting for Fast Item Search rows.";
            return SellerListingOpenResult.Pending;
        }

        var entries = (InfoProxyCatalogSearch.Entry*)((byte*)catalog + 0x90);
        var hasCatalogEntries = catalog->EntryCount > 0;
        var matchingRows = new List<int>();
        var rowDetails = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            var renderer = list->GetItemRenderer(index);
            if (renderer == null)
            {
                rowDetails.Add($"{index}=<renderer unavailable>");
                continue;
            }
            var texts = ReadRowTexts(renderer);
            var rowText = string.Join("|", texts);
            var catalogItemId = hasCatalogEntries && index < catalog->EntryCount ? entries[index].ItemId : 0;
            rowDetails.Add($"{index}/renderer={renderer->ListItemIndex}/catalogItem={catalogItemId}/text={rowText}");
            if (renderer->ListItemIndex != index
                || hasCatalogEntries && (index >= catalog->EntryCount || catalogItemId != destination.ItemId))
                continue;
            if (MarketboardItemNameMatch.RowTextMatches(texts, destination.ItemName, hasCatalogEntries))
                matchingRows.Add(index);
        }

        if (matchingRows.Count == 0)
        {
            ResetPurchaseReviewCandidate();
            reason = $"No exact row for {destination.ItemName} yet; query=\"{query}\", rows={count}: {string.Join("; ", rowDetails)}.";
            return SellerListingOpenResult.Pending;
        }
        if (matchingRows.Count != 1)
        {
            ResetPurchaseReviewCandidate();
            reason = $"Fast Item Search returned {matchingRows.Count} exact rows for item {destination.ItemId}; refusing ambiguous selection.";
            return SellerListingOpenResult.Failed;
        }
        if (_purchaseReviewActivationSent)
        {
            reason = $"Fired ItemSearch callback for exact row {matchingRows[0]}; waiting for seller-results window.";
            return SellerListingOpenResult.Pending;
        }

        var targetRow = matchingRows[0];
        var targetRenderer = list->GetItemRenderer(targetRow);
        var targetTexts = targetRenderer == null ? string.Empty : string.Join("|", ReadRowTexts(targetRenderer));
        var catalogItemIdForTarget = hasCatalogEntries && targetRow < catalog->EntryCount ? entries[targetRow].ItemId : 0;
        var stableSignature = $"{targetRow}|{count}|{catalogItemIdForTarget}|{targetTexts}|{list->SelectedItemIndex}|{list->HoveredItemIndex}";
        if (_purchaseReviewStableRow != targetRow
            || !string.Equals(_purchaseReviewStableSignature, stableSignature, StringComparison.Ordinal))
        {
            _purchaseReviewStableRow = targetRow;
            _purchaseReviewStableSignature = stableSignature;
            _purchaseReviewStableSamples = 1;
            _purchaseReviewStableSince = _clock.Elapsed;
            reason = $"Exact row {targetRow} found; waiting for stable list state (1/3).";
            return SellerListingOpenResult.Pending;
        }

        _purchaseReviewStableSamples++;
        if (_purchaseReviewStableSamples < 3 || _clock.Elapsed - _purchaseReviewStableSince < TimeSpan.FromMilliseconds(100))
        {
            reason = $"Exact row {targetRow} found; waiting for stable list state ({_purchaseReviewStableSamples}/3).";
            return SellerListingOpenResult.Pending;
        }

        Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] Exact item row stable: item={destination.ItemId}, row={targetRow}, " +
            $"text={targetTexts}, selected={list->SelectedItemIndex}, hovered={list->HoveredItemIndex}; " +
            $"firing ItemSearch addon callback values=[5,{targetRow}], updateVisibility=true.");
        _purchaseReviewActivationSent = true;
        _purchaseReviewDeadline = _clock.Elapsed + TimeSpan.FromSeconds(10);
        Callback.Fire((AtkUnitBase*)addon, true, 5, targetRow);
        reason = $"Fired ItemSearch callback [5,{targetRow}] for {destination.ItemName}; verifying seller results.";
        return SellerListingOpenResult.Pending;
    }

    private void ResetPurchaseReviewCandidate()
    {
        _purchaseReviewStableRow = -1;
        _purchaseReviewStableSamples = 0;
        _purchaseReviewStableSignature = string.Empty;
        _purchaseReviewStableSince = TimeSpan.Zero;
    }

    private static unsafe uint GetSearchedItemId()
    {
        var info = InfoModule.Instance();
        var proxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.ItemSearch);
        return proxy == null ? 0 : ((InfoProxyItemSearch*)proxy)->SearchItemId;
    }

    private static unsafe bool IsSellerResultsOpen()
        => GenericHelpers.TryGetAddonByName<AtkUnitBase>("ItemSearchResult", out var addon)
            && addon != null && addon->IsVisible;

    private unsafe bool TryBuildSellerResultsSignature(MarketTravelDestination destination, out string signature, out string reason)
    {
        var expectedItemId = destination.ItemId;
        signature = string.Empty;
        reason = "Seller-results list is not ready.";
        if (!GenericHelpers.TryGetAddonByName<AddonItemSearchResult>("ItemSearchResult", out var addon)
            || addon == null || !addon->AtkUnitBase.IsVisible || addon->Results == null)
            return false;

        var info = InfoModule.Instance();
        var proxy = info == null ? null : info->GetInfoProxyById(InfoProxyId.ItemSearch);
        var search = (InfoProxyItemSearch*)proxy;
        if (search == null || search->SearchItemId != expectedItemId)
        {
            reason = $"Waiting for live item data; proxy item={(search == null ? 0 : search->SearchItemId)}, expected={expectedItemId}.";
            return false;
        }

        var listingCount = (int)Math.Min(search->ListingCount, 100);
        if (_refreshingRejectedListing && search->ListingCount > listingCount)
        {
            reason = "Refreshed seller results exceed the readable listing limit.";
            return false;
        }
        var list = addon->Results;
        var rowCount = Math.Min(list->GetItemCount(), listingCount);
        if (listingCount <= 0 || rowCount <= 0)
        {
            reason = $"Seller-results window open; waiting for live offers (proxy={listingCount}, rows={list->GetItemCount()}).";
            return false;
        }

        var listings = (MarketBoardListing*)((byte*)search + 0x30);
        var rows = new List<string>(rowCount);
        var excludedListing = destination.PurchaseAuthorization?.MaximumStackTotal != null
            ? GatherBuddy.VulcanWindow?.LastSettledCraftingMarketboardListingId : null;
        var review = new MarketboardSellerReview(destination, excludedListing);
        for (var row = 0; row < rowCount; row++)
        {
            var listing = listings[row];
            if (listing.ListingId == 0 || listing.ItemId != expectedItemId || listing.Quantity == 0 || listing.UnitPrice == 0)
            {
                reason = $"Waiting for live seller data at row {row}.";
                return false;
            }

            var renderer = list->GetItemRenderer(row);
            var component = renderer == null || renderer->ComponentNode == null
                ? null : renderer->ComponentNode->Component;
            var rendered = renderer != null && renderer->ListItemIndex == row && component != null;
            var verified = rendered
                && ParseMarketDigits(ReadText(component->GetTextNodeById(5))) == listing.UnitPrice
                && ParseMarketDigits(ReadText(component->GetTextNodeById(6))) == listing.Quantity;
            rows.Add($"{row}:{listing.ListingId}:{listing.IsHqItem}:{listing.UnitPrice}:{listing.Quantity}:{listing.TotalTax}:{verified}");
            review.ObserveRow(row, listing.ListingId, listing.IsHqItem, listing.Quantity, listing.UnitPrice, listing.TotalTax, verified);
        }

        var state = review.GetState(rowCount, listingCount, requireComplete: _refreshingRejectedListing);
        if (state == MarketboardSellerReviewState.ScrollToMatch)
        {
            var bestRow = review.BestRow;
            if (_sellerScrollRow != bestRow)
            {
                _sellerScrollRow = bestRow;
                list->ScrollToItem((short)bestRow);
                Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] Bringing eligible seller row {bestRow} into view.");
            }
            reason = $"Waiting for eligible seller row {bestRow} to render and match live data.";
            return false;
        }
        if (state == MarketboardSellerReviewState.WaitingForRenderer)
        {
            reason = "Waiting for rendered seller rows to match live data.";
            return false;
        }
        if (state == MarketboardSellerReviewState.WaitingForRows)
        {
            reason = $"Waiting for the rest of the seller list ({rowCount}/{listingCount} rows loaded).";
            return false;
        }

        signature = $"{expectedItemId}|{listingCount}|{rowCount}|{string.Join(";", rows)}";
        reason = string.Empty;
        return true;
    }

    private static unsafe string ReadText(AtkTextNode* node)
        => node == null ? string.Empty : node->NodeText.AsDalamudSeString().TextValue;

    private static uint ParseMarketDigits(string value)
    {
        Span<char> digits = stackalloc char[value.Length];
        var count = 0;
        foreach (var c in value)
            if (char.IsDigit(c)) digits[count++] = c;
        return uint.TryParse(digits[..count], out var result) ? result : 0;
    }

    private void ResetSellerResultsStability()
    {
        _sellerResultsStableSignature = string.Empty;
        _sellerResultsStableSamples = 0;
        _sellerResultsStableSince = TimeSpan.Zero;
    }

    private void OnSellerResultsLifecycle(AddonEvent eventType, AddonArgs args)
    {
        if ((!_purchaseReviewPending && !(_refreshingRejectedListing && _purchaseReviewActivationSent)) || args.AddonName != "ItemSearchResult"
            || eventType is not (AddonEvent.PostSetup or AddonEvent.PostShow))
            return;
        if (!_sellerResultsLifecycleSeen)
            _purchaseReviewDeadline = _clock.Elapsed + TimeSpan.FromSeconds(30);
        _sellerResultsLifecycleSeen = true;
        ResetSellerResultsStability();
        PurchaseReviewStatus = "Seller-results window opened; verifying item identity.";
        Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] ItemSearchResult {eventType} observed.");
    }

    private static unsafe HashSet<string> ReadRowTexts(AtkComponentListItemRenderer* renderer)
    {
        var texts = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (renderer == null) return texts;
        var visited = new HashSet<nint>();
        Span<nint> pending = stackalloc nint[128];
        var pendingCount = 0;
        if (renderer->RowTemplateNodeCountByte == 1 && renderer->RowTemplateNode != null)
            pending[pendingCount++] = (nint)renderer->RowTemplateNode;
        else if (renderer->RowTemplateNodeCountByte > 1 && renderer->RowTemplateNodeList != null)
        {
            for (var i = 0; i < renderer->RowTemplateNodeCountByte && pendingCount < pending.Length; i++)
                if (renderer->RowTemplateNodeList[i] != null)
                    pending[pendingCount++] = (nint)renderer->RowTemplateNodeList[i];
        }
        if (pendingCount == 0 && renderer->ComponentNode != null)
            pending[pendingCount++] = (nint)renderer->ComponentNode;
        while (pendingCount > 0 && visited.Count < pending.Length)
        {
            var node = (AtkResNode*)pending[--pendingCount];
            if (node == null || !visited.Add((nint)node)) continue;
            if (node->Type == NodeType.Text)
            {
                var text = ((AtkTextNode*)node)->NodeText.AsDalamudSeString().TextValue.Trim();
                if (!string.IsNullOrEmpty(text)) texts.Add(text);
            }
            for (var child = node->ChildNode; child != null; child = child->NextSiblingNode)
                if (pendingCount < pending.Length) pending[pendingCount++] = (nint)child;
        }
        return texts;
    }

    private void FailPurchaseReview(string message, bool reportToOwner = false, uint congestedWorldId = 0)
    {
        var wasPending = _purchaseReviewPending || _purchaseReviewReady;
        _purchaseReviewPending = false;
        _purchaseReviewReady = false;
        StopSellerResultsObservation();
        PurchaseReviewStatus = message;
        Log($"[Marketboard purchase review][{_purchaseReviewRequestId}] Failed safely: {message}");
        if (wasPending && _craftingPurchaseOwner != Guid.Empty
            && _craftingTravelRequestId == _purchaseReviewRequestId
            && (reportToOwner || Coordinator.State == MarketTravelState.Complete || HasStandalonePurchase)
            && GatherBuddy.VulcanWindow?.ReportOwnedMarketboardReviewFailure(message, congestedWorldId) == true)
            return;
        Communicator.PrintError(message);
    }
    private void StopSellerResultsObservation()
    {
        Dalamud.AddonLifecycle.UnregisterListener(OnSellerResultsLifecycle);
        _sellerResultsLifecycleSeen = false;
    }
    public void Log(string message) => GatherBuddy.Log.Information(message);
    public void Notify(string message, bool error)
    {
        var text = $"Marketboard travel ({Coordinator.Destination?.WorldName}): {message}";
        // Routine steps (arrival, search start) go to the log only; the purchase announces its own start and result.
        if (error) Communicator.PrintError(text); else GatherBuddy.Log.Debug(text);
    }
    public void Dispose()
    {
        _disposed = true;
        Dalamud.Chat.LogMessage -= OnWorldVisitLogMessage;
        StopSellerResultsObservation();
    } // No follow-up and no global Lifestream abort on unload.
}
