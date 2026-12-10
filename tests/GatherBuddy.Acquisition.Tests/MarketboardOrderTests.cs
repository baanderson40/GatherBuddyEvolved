using System.Text.Json;
using GatherBuddy.Marketboard;
using GatherBuddy.Plugin;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class MarketboardOrderTests
{
    private static readonly MarketboardOrderWorld Home = new(63, "Gilgamesh", "Aether", 2);
    private static readonly MarketboardOrderWorld SameDc = new(73, "Adamantoise", "Aether", 2);
    private static readonly MarketboardOrderWorld OtherDc = new(55, "Lamia", "Primal", 2);
    private static readonly MarketboardOrderWorld OtherRegion = new(66, "Twintania", "Light", 3);
    private static readonly MarketboardOrderWorld[] Worlds = [Home, SameDc, OtherDc, OtherRegion];
    private static readonly MarketCatalogItem Item = new(5261, "Aqueous Whetstone", 0, true);
    private const string IpcRequest = """
        {"version":1,"caller":"Test","requestId":"first","itemId":5261,"quantity":99,"maximumGil":1200,"scope":"Lamia"}
        """;

    [Theory]
    [InlineData("""buy "Aqueous Whetstone" 99 26000 --hq --scope Lamia""", "Aqueous Whetstone", true, "Lamia")]
    [InlineData("buy 5261 99 26000 --scope world", "5261", false, "world")]
    [InlineData("buy 5261 99 26000", "5261", false, null)]
    public void ParsesCommand(string input, string item, bool hq, string? scope)
    {
        Assert.True(MarketboardOrderCommand.TryParseBuy(input, out var request));
        Assert.Equal(new MarketboardOrderRequest(item, 99, 26000, hq, scope), request);
    }

    [Theory]
    [InlineData("buy 5261 0 26000")]
    [InlineData("buy 5261 99 -1")]
    [InlineData("buy \"Aqueous Whetstone 99 26000")]
    [InlineData("buy \"5261\"99 26000")]
    [InlineData("buy 5261 99 26000 --scope --hq")]
    [InlineData("buy 5261 99 26000 --hq --hq")]
    [InlineData("buy 5261 99 26000 --scope home --scope Lamia")]
    public void RejectsMalformedCommand(string input)
        => Assert.False(MarketboardOrderCommand.TryParseBuy(input, out _));

    [Theory]
    [InlineData("dc", 3, 2)]
    [InlineData("world", 2, 1)]
    [InlineData("home", 1, 1)]
    [InlineData("lAmIa", 1, 1)]
    [InlineData("Twintania", 1, 1)]
    public void ResolvesScopesRelativeToActualHome(string key, int worlds, int targets)
    {
        var scope = MarketboardOrderScope.Resolve(key, Home, Worlds)!;
        Assert.Equal(worlds, scope.Worlds.Count);
        Assert.Equal(targets, scope.Lookup.Targets.Count);
        if (key == "home") Assert.Equal(Home, Assert.Single(scope.Worlds));
        if (key == "dc") Assert.DoesNotContain(OtherRegion, scope.Worlds);
        if (key.Equals("lamia", StringComparison.OrdinalIgnoreCase)) Assert.Equal(OtherDc, Assert.Single(scope.Worlds));
        Assert.Null(MarketboardOrderScope.Resolve("Unknown", Home, Worlds));
    }

    [Fact]
    public void BuysCheaperSplitAndReportsOverbuyWithoutUsingInventory()
    {
        var first = Offer(1, 50, 10);
        var second = Offer(2, 50, 10);
        var port = new Port(first, second, Offer(3, 99, 11), Offer(4, 99, 1, isHq: true),
            Offer(5, 99, 1, world: OtherRegion.Name));
        var order = Start(port, "Lamia", maximumGil: 1200);

        Assert.Equal(50u, port.Started[0].PurchaseAuthorization!.Quantity);
        port.Settle(first);
        Tick(order, 2);
        Assert.Equal(50u, order.View.ConfirmedQuantity);
        Assert.Equal(0, port.CleanupCalls);
        Assert.Equal(675ul, port.Started[1].PurchaseAuthorization!.MaximumStackTotal);
        Assert.Contains(1ul, port.Started[1].PurchaseAuthorization!.UnavailableListingIds!);
        port.Settle(second);
        Tick(order, 1);

        Assert.Equal(MarketboardOrderOutcome.Completed, order.View.Outcome);
        Assert.Equal(100u, order.View.ConfirmedQuantity);
        Assert.Equal(1u, order.View.ExtraQuantity);
        Assert.Equal(1050ul, order.View.ConfirmedGil);
        Assert.Equal(0u, order.View.RemainingQuantity);
        Assert.True(order.View.CleanupSucceeded);
        Assert.Equal(new[] { 1ul, 2ul }, order.View.Stacks!.Select(stack => stack.ListingId));
    }

    [Fact]
    public void RejectsPlansThatOnlyCoverWithWrongQualityOrOverBudget()
    {
        var port = new Port(Offer(1, 50, 10), Offer(2, 49, 10), Offer(3, 99, 1, isHq: true));
        var order = Start(port, "Lamia", maximumGil: 1038);
        Assert.Empty(port.Started);
        Assert.Equal("NoCoveringPlan", order.View.ReasonCode);
        Assert.Equal(MarketboardOrderOutcome.Failed, order.View.Outcome);
    }

    [Fact]
    public void DoesNotUseSuccessfulPartialScopeResults()
    {
        var port = new Port(Offer(1, 99, 10)) { FailedTarget = "Aether" };
        var order = Start(port, "dc");
        Assert.Empty(port.Started);
        Assert.Equal("IncompleteSearch", order.View.ReasonCode);
    }

    [Fact]
    public void WaitsForCleanupBeforeSwitchingWorlds()
    {
        var first = Offer(1, 50, 10);
        var second = Offer(2, 49, 10, world: Home.Name);
        var port = new Port(first, second) { HoldCleanup = true };
        var order = Start(port, "dc");
        Assert.Equal(OtherDc.Name, port.Started[0].WorldName);
        port.Settle(first);
        Tick(order, 3);
        Assert.Equal(MarketboardOrderPhase.CleaningUp, order.View.Phase);
        Assert.Single(port.Started);
        port.HoldCleanup = false;
        Tick(order, 1);
        Assert.Equal(Home.Name, port.Started[1].WorldName);
        port.Settle(second);
        Tick(order, 1);
        Assert.Equal(MarketboardOrderOutcome.Completed, order.View.Outcome);
    }

    [Fact]
    public void ReplansWithinScopeOnlyAfterSettledCongestionAndUsesRemainingBudget()
    {
        var first = Offer(1, 50, 9, world: Home.Name);
        var congested = Offer(2, 49, 10);
        var fallback = Offer(3, 49, 11, world: SameDc.Name);
        var port = new Port(first, congested, fallback, Offer(4, 99, 1, world: OtherRegion.Name)) { World = Home.Name };
        var order = Start(port, "dc", maximumGil: 1100);
        Assert.Equal(Home.Name, Assert.Single(port.Started).WorldName);
        port.Settle(first);
        Tick(order, 4);
        Assert.Equal(OtherDc.Name, port.Started[1].WorldName);
        port.Travelling = true;
        Tick(order, 3); // No terminal attempt while the visit is still draining.
        Assert.Equal(2, port.Started.Count);
        port.Travelling = false;
        port.World = Home.Name;
        port.Attempt = CongestedAttempt();
        Tick(order, 2);

        Assert.Equal(3, port.Started.Count);
        Assert.Equal(SameDc.Name, port.Started[2].WorldName);
        Assert.Equal(628ul, port.Started[2].PurchaseAuthorization!.GilCap);
        Assert.Equal(50u, order.View.ConfirmedQuantity);
        Assert.Equal(472ul, order.View.ConfirmedGil);
    }

    [Fact]
    public void ExactWorldStopsWithCongestionWithoutWideningTheScope()
    {
        var port = new Port(Offer(1, 99, 10), Offer(2, 99, 10, world: Home.Name));
        var order = Start(port, "Lamia");
        port.Attempt = CongestedAttempt();
        Tick(order, 2);
        Assert.Equal("WorldCongested", order.View.ReasonCode);
        Assert.Equal(MarketboardOrderOutcome.Failed, order.View.Outcome);
        Assert.Equal(OtherDc.Name, Assert.Single(port.Started).WorldName);
    }

    [Fact]
    public void CancellationDuringCongestionDoesNotStartAnotherVisit()
    {
        var port = new Port(Offer(1, 99, 10), Offer(2, 99, 11, world: Home.Name));
        var order = Start(port, "dc");
        order.Cancel();
        Tick(order, 1);
        Assert.True(port.CancellationObserved);
        Assert.Null(order.View.Outcome);
        port.Attempt = CongestedAttempt();
        Tick(order, 2);
        Assert.Equal(MarketboardOrderOutcome.Cancelled, order.View.Outcome);
        Assert.Single(port.Started);
    }

    [Fact]
    public void CongestionCannotDiscardAPurchaseAlreadyAwaitingSettlement()
    {
        var port = new Port(Offer(1, 99, 10), Offer(2, 99, 11, world: Home.Name));
        var order = Start(port, "dc");
        Assert.True(Assert.Single(port.Started).PurchaseAuthorization!.CanSubmit!());
        port.Attempt = CongestedAttempt();
        Tick(order, 2);
        Assert.Equal(MarketboardOrderOutcome.Uncertain, order.View.Outcome);
        Assert.Single(port.Started);
    }

    private static MarketboardPurchaseAttempt CongestedAttempt()
        => new(Guid.NewGuid(), false, true, 0, 0, 0, $"{OtherDc.Name} is congested.")
        {
            CongestedWorldId = OtherDc.Id,
        };

    [Fact]
    public void CheaperListingSpendWinsEvenWithAnotherBoardTrip()
    {
        var port = new Port(Offer(1, 99, 10, world: Home.Name), Offer(2, 99, 9));
        var order = Start(port, "dc");
        Assert.Equal(OtherDc.Name, Assert.Single(port.Started).WorldName);
        Assert.Null(order.View.Outcome);
    }

    [Fact]
    public void StaleListingRefreshReplansOnSameWorldAndExcludesExactId()
    {
        var stale = Offer(1, 99, 10);
        var replacement = Offer(2, 99, 10);
        var port = new Port(stale);
        var order = Start(port, "Lamia");
        port.Attempt = new MarketboardPurchaseAttempt(Guid.NewGuid(), false, true, Item.ItemId, 0, 0, "Gone", [replacement])
            { UnavailableListingId = stale.ListingId };
        Tick(order, 2);
        Assert.Equal(2, port.Started.Count);
        Assert.Equal(0, port.CleanupCalls);
        Assert.Contains(stale.ListingId, port.Started[1].PurchaseAuthorization!.UnavailableListingIds!);
        port.Settle(replacement);
        Tick(order, 1);
        Assert.Equal(replacement.ListingId, Assert.Single(order.View.Stacks!).ListingId);
    }

    [Fact]
    public void LiveTaxAboveRemainingStackCeilingFailsValidation()
    {
        var port = new Port(Offer(1, 50, 10), Offer(2, 50, 10));
        var order = Start(port, "Lamia", maximumGil: 1050);
        var auth = Assert.Single(port.Started).PurchaseAuthorization!;
        Assert.True(auth.Matches(50, 10, 25));
        Assert.False(auth.Matches(50, 10, 26));
        Assert.Null(order.View.Outcome);
    }

    [Fact]
    public void CancellationAfterSubmissionKeepsReceiptAndPreventsAnotherStack()
    {
        var first = Offer(1, 50, 10);
        var port = new Port(first, Offer(2, 50, 10));
        var order = Start(port, "Lamia");
        var canSubmit = Assert.Single(port.Started).PurchaseAuthorization!.CanSubmit!;
        Assert.True(canSubmit());
        order.Cancel();
        Assert.False(canSubmit());
        Tick(order, 1);
        Assert.True(port.CancellationObserved);
        Assert.Null(order.View.Outcome);
        port.SettleAfterAdmission(first);
        Tick(order, 2);
        Assert.Single(port.Started);
        Assert.Equal(MarketboardOrderOutcome.Cancelled, order.View.Outcome);
        Assert.Equal(50u, order.View.ConfirmedQuantity);
    }

    [Fact]
    public void SubmissionConflictKeepsInFlightReceiptAndStopsFurtherPurchases()
    {
        var first = Offer(1, 50, 10);
        var port = new Port(first, Offer(2, 50, 10));
        var order = Start(port, "Lamia");
        Assert.True(Assert.Single(port.Started).PurchaseAuthorization!.CanSubmit!());

        const string conflict = "AutoRetainer MultiMode is no longer suppressed.";
        port.SubmissionConflict = conflict;
        Tick(order, 1);
        Assert.Null(order.View.Outcome);
        Assert.Equal(0, port.CleanupCalls);
        port.SettleAfterAdmission(first);
        Tick(order, 2);

        Assert.False(port.Started[1].PurchaseAuthorization!.CanSubmit!());
        port.Attempt = new(Guid.NewGuid(), false, true, Item.ItemId, 0, 0, "Confirmation refused.");
        Tick(order, 3);
        Assert.Equal(2, port.Started.Count);
        Assert.Equal(MarketboardOrderOutcome.PartiallyFulfilled, order.View.Outcome);
        Assert.Equal("Busy", order.View.ReasonCode);
        Assert.Contains(conflict, order.View.Message);
        Assert.Equal(50u, order.View.ConfirmedQuantity);
        Assert.Equal(525ul, order.View.ConfirmedGil);
        Assert.True(order.View.CleanupSucceeded);
    }

    [Fact]
    public void CancellationBeforeTravelPreventsAuthorization()
    {
        var port = new Port(Offer(1, 99, 10));
        var order = new MarketboardOrder(new("5261", 99, 1200, false, "Lamia"), port);
        order.Cancel();
        Assert.Empty(port.Started);
        Tick(order, 1);
        Assert.Equal(MarketboardOrderOutcome.Cancelled, order.View.Outcome);
    }

    [Fact]
    public void CancellationDuringTravelWaitsForFollowupToSettleWithoutSubmitting()
    {
        var port = new Port(Offer(1, 99, 10)) { Travelling = true };
        var order = Start(port, "Lamia");
        var authorization = Assert.Single(port.Started).PurchaseAuthorization!;
        order.Cancel();
        Tick(order, 1);
        Assert.True(port.CancellationObserved);
        Assert.False(authorization.CanSubmit!());
        Assert.Equal(MarketboardOrderPhase.Cancelling, order.View.Phase);
        Assert.Equal(0, port.CleanupCalls);

        port.Travelling = false;
        port.Attempt = new(Guid.NewGuid(), false, true, Item.ItemId, 0, 0, "Travel stopped before purchase.");
        Tick(order, 2);
        Assert.Equal(MarketboardOrderOutcome.Cancelled, order.View.Outcome);
        Assert.Equal(0u, order.View.ConfirmedQuantity);
        Assert.Single(port.Started);
    }

    [Fact]
    public void StopsOnUncertainSecondStackWithoutDiscardingConfirmedProgress()
    {
        var first = Offer(1, 50, 10);
        var port = new Port(first, Offer(2, 50, 10));
        var order = Start(port, "Lamia");
        port.Settle(first);
        Tick(order, 2);
        Assert.True(port.Started[1].PurchaseAuthorization!.CanSubmit!());
        port.Attempt = new(Guid.NewGuid(), false, false, Item.ItemId, 0, 0, "No usable receipt.");
        Tick(order, 3);
        Assert.Equal(MarketboardOrderOutcome.Uncertain, order.View.Outcome);
        Assert.Equal(50u, order.View.ConfirmedQuantity);
        Assert.Equal(525ul, order.View.ConfirmedGil);
        Assert.Equal(2, port.Started.Count);
    }

    [Fact]
    public void StopsPartialWhenRemainderHasNoAffordablePlan()
    {
        var first = Offer(1, 50, 10);
        var port = new Port(first, Offer(2, 50, 10));
        var order = Start(port, "Lamia");
        port.Settle(first);
        Tick(order, 2);
        port.Attempt = new(Guid.NewGuid(), false, true, Item.ItemId, 0, 0, "Not loaded.");
        Tick(order, 2);
        Assert.Equal(MarketboardOrderOutcome.PartiallyFulfilled, order.View.Outcome);
        Assert.Equal(49u, order.View.RemainingQuantity);
        Assert.Equal("NoCoveringPlan", order.View.ReasonCode);
    }

    [Fact]
    public void CleanupFailureDoesNotUndoConfirmedCompletion()
    {
        var offer = Offer(1, 99, 10);
        var port = new Port(offer) { FailCleanup = true };
        var order = Start(port, "Lamia");
        port.Settle(offer);
        Tick(order, 1);
        Assert.Equal(MarketboardOrderOutcome.Completed, order.View.Outcome);
        Assert.False(order.View.CleanupSucceeded);
        Assert.Equal(99u, order.View.ConfirmedQuantity);
    }

    [Fact]
    public void IpcDeduplicatesStartsAndSharesOwnershipWithCommand()
    {
        using var operations = new MarketboardOrderOperations(() => new Port());
        var accepted = Json(operations.Start(IpcRequest));
        Assert.True(accepted.GetProperty("accepted").GetBoolean());
        var id = accepted.GetProperty("operationId").GetString()!;
        var duplicate = Json(operations.Start(IpcRequest));
        Assert.True(duplicate.GetProperty("duplicate").GetBoolean());
        Assert.Equal(id, duplicate.GetProperty("operationId").GetString());
        Assert.Equal("RequestConflict", Json(operations.Start(IpcRequest.Replace("1200", "1300"))).GetProperty("errorCode").GetString());
        Assert.False(operations.StartCommand(new("5261", 1, 10, false, null), out _));
        Assert.False(Json(operations.GetResult(id)).GetProperty("available").GetBoolean());
        Assert.True(Json(operations.Cancel(id)).GetProperty("cancelRequested").GetBoolean());

        operations.Update(_ => { });
        var result = Json(operations.GetResult(id)).GetProperty("result");
        Assert.Equal("Cancelled", result.GetProperty("outcome").GetString());
        Assert.Equal(0u, result.GetProperty("confirmedQuantity").GetUInt32());
        Assert.True(operations.StartCommand(new("5261", 1, 10, false, null), out _));
        Assert.Equal("Busy", Json(operations.Start(IpcRequest.Replace("first", "other"))).GetProperty("errorCode").GetString());
    }

    [Fact]
    public void IpcReportsSettledSplitStacksUnderTheOriginalOperationId()
    {
        var first = Offer(1, 50, 10);
        var second = Offer(2, 50, 10);
        var port = new Port(first, second);
        using var operations = new MarketboardOrderOperations(() => port);
        var id = Json(operations.Start(IpcRequest)).GetProperty("operationId").GetString()!;

        void Update() => operations.Update(_ => Assert.Fail("IPC purchases should not use the command chat callback."));
        Update();
        Update();
        port.Settle(first);
        Update();
        var progress = Json(operations.GetStatus(id)).GetProperty("status");
        Assert.Equal(50u, progress.GetProperty("confirmedQuantity").GetUInt32());
        Assert.Equal(525ul, progress.GetProperty("confirmedGil").GetUInt64());
        Update();
        port.Settle(second);
        Update();

        var result = Json(operations.GetResult(id)).GetProperty("result");
        Assert.Equal(id, result.GetProperty("operationId").GetString());
        Assert.Equal("Completed", result.GetProperty("outcome").GetString());
        Assert.Equal(100u, result.GetProperty("confirmedQuantity").GetUInt32());
        Assert.Equal(1050ul, result.GetProperty("confirmedGil").GetUInt64());
        Assert.Equal(2, result.GetProperty("stacks").GetArrayLength());
        Assert.True(result.GetProperty("cleanupSucceeded").GetBoolean());
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"itemId":5261,"itemId":7}""")]
    [InlineData("""{"version":1,"caller":"Test","requestId":"1","itemId":"5261","quantity":99,"maximumGil":1200}""")]
    [InlineData("""{"version":1,"caller":"Test","requestId":"1","itemId":5261,"quantity":99,"maximumGil":1200,"quality":"any"}""")]
    public void RejectsInvalidIpcRequests(string request)
    {
        using var operations = new MarketboardOrderOperations(() => new Port());
        Assert.Equal("InvalidRequest", Json(operations.Start(request)).GetProperty("errorCode").GetString());
    }

    private static JsonElement Json(string text)
    {
        using var document = JsonDocument.Parse(text);
        return document.RootElement.Clone();
    }

    private static MarketboardOrder Start(Port port, string scope, uint maximumGil = 1200)
    {
        var order = new MarketboardOrder(new("5261", 99, maximumGil, false, scope), port);
        Tick(order, 2);
        return order;
    }

    private static void Tick(MarketboardOrder order, int ticks)
    {
        for (var i = 0; i < ticks; i++) order.Tick(TimeSpan.Zero);
    }

    private static MarketListing Offer(ulong id, int quantity, int unit, bool isHq = false, string? world = null)
        => new() { ListingId = id, Quantity = quantity, PricePerUnit = unit, IsHq = isHq, WorldName = world ?? OtherDc.Name };

    private sealed class Port(params MarketListing[] offers) : IMarketboardOrderPort
    {
        public readonly List<MarketTravelDestination> Started = [];
        public MarketboardPurchaseAttempt? Attempt;
        public string? FailedTarget;
        public string? SubmissionConflict;
        public bool HoldCleanup;
        public bool FailCleanup;
        public bool Travelling;
        public bool CancellationObserved;
        public int CleanupCalls;
        private bool _boardOpen;
        public string World { get; set; } = OtherDc.Name;

        public bool TryPrepare(Guid id, MarketboardOrderRequest request, out MarketboardOrderContext? context, out string code, out string reason)
        {
            context = new(Item, MarketboardOrderScope.Resolve(request.Scope ?? "dc", Home, Worlds)!, request.MaximumGil);
            reason = code = string.Empty;
            return true;
        }

        public void RequestLookup(MarketboardOrderContext context) { }

        public IReadOnlyList<MarketTargetStatus> Lookup(MarketboardOrderContext context)
            => context.Scope.Lookup.Targets.Select(target =>
                new MarketTargetStatus(target, new MarketItemData { ItemId = Item.ItemId, Listings = offers.ToList() },
                    DateTimeOffset.UtcNow, Pending: false, target.Name == FailedTarget ? "Network failure" : null, Stale: false)).ToArray();

        public MarketboardOrderPosition Observe() => new(World, _boardOpen, 50_000);

        public bool TryStartStack(Guid id, MarketTravelDestination destination, out string reason)
        {
            Started.Add(destination);
            World = destination.WorldName;
            _boardOpen = true;
            reason = string.Empty;
            return true;
        }

        public MarketboardOrderStackProgress TickStack(Guid id, bool cancel)
        {
            CancellationObserved |= cancel;
            if (Travelling) return new(MarketboardOrderPhase.Travelling, "Waiting for world travel.");
            var attempt = Attempt;
            Attempt = null;
            return new(MarketboardOrderPhase.Settling, "Waiting for receipt", attempt);
        }

        public string? GetSubmissionConflict(Guid id) => SubmissionConflict;

        public void Settle(MarketListing offer)
        {
            Assert.True(Started[^1].PurchaseAuthorization!.CanSubmit!());
            SettleAfterAdmission(offer);
        }

        public void SettleAfterAdmission(MarketListing offer)
            => Attempt = new MarketboardPurchaseAttempt(Guid.NewGuid(), true, true, Item.ItemId, (uint)offer.Quantity, offer.StackTotalWithTax, "Settled")
                { PurchasedListing = offer };

        public MarketboardPurchaseCleanupState Cleanup(Guid id, out string reason)
        {
            reason = string.Empty;
            if (_boardOpen) CleanupCalls++;
            if (HoldCleanup) return MarketboardPurchaseCleanupState.Waiting;
            if (FailCleanup) { reason = "Board still open."; return MarketboardPurchaseCleanupState.Failed; }
            _boardOpen = false;
            return MarketboardPurchaseCleanupState.Complete;
        }

        public void Release(Guid id) { }
    }
}
