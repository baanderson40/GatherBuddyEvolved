using GatherBuddy.Crafting;
using GatherBuddy.Vulcan.Vendors;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class TransientExecutionTests
{
    private static readonly Guid Session = Guid.NewGuid();
    private static readonly DateTime Now = new(2026, 11, 3, 0, 0, 0, DateTimeKind.Utc);
    private static VendorPurchaseAllocation Allocation(uint quantity = 5, uint item = 100, ulong cost = 10, uint vendor = 10)
        => new(Session, item, quantity, 1, 1, VendorCurrencyGroup.Gil, cost, VendorShopType.GilShop, new(vendor, "Vendor", 20));
    private static ResolvedVendorPurchasePolicy Policy(ulong? cap = null)
        => ResolvedVendorPurchasePolicy.Resolve(new() { Enabled = true, MaximumGilSpendPerRun = cap,
            CurrencyReservesByItemId = new() { [1] = 50 } });
    private static TransientVendorExecution Start(FakePort port, VendorPurchaseAllocation[]? allocations = null,
        uint target = 5, ulong? cap = null)
    {
        var batch = allocations ?? [Allocation()];
        var execution = new TransientVendorExecution(port);
        Assert.Equal(TransientVendorStartResult.Started, execution.Start(Session, Policy(cap), batch,
            batch.Select(a => a.ItemId).Distinct().ToDictionary(id => id, _ => target)));
        return execution;
    }
    private static void Settle(TransientVendorExecution execution, FakePort port, uint quantity, ulong? spend,
        bool interrupted = false, bool fatal = false, uint? submitted = null)
    {
        var allocation = port.Requests.Last().Allocation;
        port.Inventory[allocation.ItemId] = port.ReadItemCount(allocation.ItemId) + quantity;
        port.Receipts.Enqueue(new(Session, allocation.AllocationId, quantity, spend, interrupted, fatal, "Receipt")
        { SubmittedOutputQuantity = submitted });
        execution.Tick(Now);
        execution.Tick(Now);
    }

    [Theory]
    [InlineData(0u, new uint[] { 100, 102, 101, 103, 104 }, new uint[] { 128, 133, 180 })]
    [InlineData(133u, new uint[] { 101, 103, 100, 102, 104 }, new uint[] { 128, 180 })]
    public void ClearsLocalVendorsAndReusesCompatibleShopBeforeTravel(uint startingTerritory,
        uint[] expectedItems, uint[] expectedTravel)
    {
        var port = new FakePort { Territory = startingTerritory, AllowShopReuse = true };
        port.VendorTerritories[10] = [128];
        port.VendorTerritories[11] = [133, 200];
        port.VendorTerritories[12] = [128];
        port.VendorTerritories[13] = [180];
        var execution = Start(port, [Allocation(item: 100), Allocation(item: 101, vendor: 11),
            Allocation(item: 102, vendor: 12), Allocation(item: 103, vendor: 11), Allocation(item: 104, vendor: 13)], cap: 250);

        execution.Tick(Now);
        foreach (var item in expectedItems)
        {
            Assert.Equal(item, port.Requests.Last().Allocation.ItemId);
            Settle(execution, port, 5, 50);
            execution.Tick(Now);
        }

        Assert.Equal(expectedTravel, port.Travel);
        Assert.Equal(new ulong[] { 200, 150, 100, 50, 0 }, port.Requests.Select(r => r.Budget.OtherCommitments));
        Assert.All(port.Requests, request => Assert.Equal(50ul, request.Budget.MaximumSpend));
        Assert.Equal(4, port.CleanupCalls);
        Assert.Equal(250ul, execution.LastResult!.SettledSpending[1]);
    }

    [Fact]
    public void LocalOfferCannotOvertakeEarlierOfferForSameItem()
    {
        var port = new FakePort { Territory = 133 };
        port.VendorTerritories[10] = [128];
        port.VendorTerritories[11] = [133];
        var preferred = Allocation(quantity: 2);
        var local = Allocation(quantity: 3, vendor: 11);
        var execution = Start(port, [preferred, local, Allocation(item: 101, vendor: 11)]);

        execution.Tick(Now);
        Assert.Equal(101u, Assert.Single(port.Requests).Allocation.ItemId);
        Settle(execution, port, 5, 50);
        execution.Tick(Now);
        Assert.Equal(preferred.AllocationId, port.Requests.Last().Allocation.AllocationId);
        Settle(execution, port, 1, 10);
        execution.Tick(Now);
        Assert.Equal(local.AllocationId, port.Requests.Last().Allocation.AllocationId);
        Settle(execution, port, 3, 30);

        Assert.Equal(new uint[] { 128, 133 }, port.Travel);
        Assert.Equal(90ul, execution.LastResult!.SettledSpending[1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void SettledOrInterruptedShopIsCleanedBeforeAnotherVendorStarts(bool pause)
    {
        var port = new FakePort { Territory = 128, AllowShopReuse = true };
        port.VendorTerritories[10] = [128];
        port.VendorTerritories[11] = [133];
        var execution = Start(port, [Allocation(), Allocation(item: 101, vendor: 11), Allocation(item: 102)]);
        execution.Tick(Now);
        Settle(execution, port, 5, 50);
        Assert.Equal(102u, port.Requests.Last().Allocation.ItemId);

        if (pause) execution.Pause();
        else execution.Cancel();
        port.CleanupReady = false;
        Settle(execution, port, 2, 20, interrupted: true);
        Assert.Equal(TransientVendorState.CleaningUp, execution.State);
        Assert.Equal(2, port.Requests.Count);
        Assert.Empty(port.Travel);

        port.CleanupReady = true;
        execution.Tick(Now);
        if (pause)
        {
            Assert.Equal(TransientVendorState.Paused, execution.State);
            execution.Resume();
            execution.Tick(Now);
            Assert.Equal(102u, port.Requests.Last().Allocation.ItemId);
            Assert.Equal(3u, port.Requests.Last().Quantity);
        }
        else
        {
            Assert.Equal(MaterialAcquisitionCompletion.Cancelled, execution.LastResult!.Completion);
            Assert.Equal(70ul, execution.LastResult.SettledSpending[1]);
        }
        Assert.Empty(port.Travel);
    }

    [Fact]
    public void SatisfiedTargetAtRetainedShopCleansUpBeforeLeaving()
    {
        var port = new FakePort { Territory = 128, AllowShopReuse = true };
        port.VendorTerritories[10] = [128];
        port.VendorTerritories[11] = [133];
        port.Inventory[102] = 5;
        var execution = Start(port, [Allocation(), Allocation(item: 101, vendor: 11), Allocation(item: 102)]);

        execution.Tick(Now);
        Settle(execution, port, 5, 50);

        Assert.Equal(TransientVendorState.CleaningUp, execution.State);
        Assert.Single(port.Requests);
        execution.Tick(Now);
        Assert.Equal(1, port.CleanupCalls);
        execution.Tick(Now);
        Assert.Equal(101u, port.Requests.Last().Allocation.ItemId);
    }

    [Fact]
    public void LeaseRejectsForeignStaleAndOwnerlessCalls()
    {
        var lease = new VendorAutomationLease();
        Assert.True(lease.Allows(null));
        Assert.False(lease.TryAcquire(Guid.Empty));
        Assert.True(lease.TryAcquire(Session));
        Assert.False(lease.Allows(null));
        Assert.False(lease.Allows(Guid.NewGuid()));
        Assert.True(lease.Allows(Session));
        Assert.False(lease.TryAcquire(Session));
        Assert.False(lease.Release(Guid.NewGuid()));
        Assert.True(lease.Release(Session));
        Assert.False(lease.Allows(Session));
    }

    [Theory]
    [InlineData(100ul, 20ul, 30ul, 80ul, 10ul, 50ul)]
    [InlineData(10ul, 20ul, 30ul, 80ul, 10ul, 0ul)]
    [InlineData(100ul, 20ul, 30ul, 40ul, 50ul, 0ul)]
    [InlineData(100ul, 20ul, 30ul, 40ul, 10ul, 30ul)]
    [InlineData(ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, ulong.MaxValue, 0ul, 0ul)]
    public void BudgetSaturatesAndDoesNotDoubleSubtractSettledSpend(ulong balance, ulong reserve,
        ulong commitments, ulong cap, ulong spent, ulong expected)
        => Assert.Equal(expected, new TransientPurchaseBudget(reserve, commitments, cap).Spendable(balance, spent));

    [Fact]
    public void UnlimitedBudgetStillProtectsReserveAndCommitments()
        => Assert.Equal(50ul, new TransientPurchaseBudget(20, 30, null).Spendable(100, 99));

    [Theory]
    [InlineData(20u)]
    [InlineData(21u)]
    [InlineData(22u)]
    public void SealExecutorUsesUnifiedReserve(uint currency)
    {
        var policy = ResolvedVendorPurchasePolicy.Resolve(new() { Enabled = true, GrandCompanySealReserve = 1234 });
        var allocation = new VendorPurchaseAllocation(Session, 100, 1, 1, currency, VendorCurrencyGroup.GrandCompanySeals,
            10, VendorShopType.GrandCompanySeals, new(10, "Vendor", 20, VendorMenuShopType.GrandCompanyShop));
        var port = new FakePort();
        var execution = new TransientVendorExecution(port);
        Assert.Equal(TransientVendorStartResult.Started, execution.Start(Session, policy, [allocation], new Dictionary<uint, uint> { [100] = 1 }));
        execution.Tick(Now);
        Assert.Equal(1234ul, Assert.Single(port.Requests).Budget.Reserve);
    }

    [Fact]
    public void ScripAllocationUsesItsOwnReserveAndRunCapBudget()
    {
        var policy = ResolvedVendorPurchasePolicy.Resolve(new()
        {
            Enabled = true,
            AllowedCurrencyItemIds = [33913],
            CurrencyReservesByItemId = new() { [33913] = 15 },
            MaximumSpendPerRunByCurrencyItemId = new() { [33913] = 60 },
        });
        var allocation = new VendorPurchaseAllocation(Session, 100, 10, 1, 33913, VendorCurrencyGroup.Scrips,
            10, VendorShopType.SpecialCurrency,
            new(10, "Scrip vendor", 20, VendorMenuShopType.SpecialShop, ShopItemIndex: 0, SourceShopId: 20, SourceItemIndex: 0));
        var port = new FakePort();
        var execution = new TransientVendorExecution(port);
        Assert.Equal(TransientVendorStartResult.Started, execution.Start(Session, policy, [allocation], new Dictionary<uint, uint> { [100] = 10 }));

        execution.Tick(Now);

        var budget = Assert.Single(port.Requests).Budget;
        Assert.Equal(15ul, budget.Reserve);
        Assert.Equal(60ul, budget.MaximumSpend);
    }

    [Fact]
    public void SuccessfulPurchaseWaitsForCleanupThenReleases()
    {
        var port = new FakePort { CleanupReady = false };
        var execution = Start(port);
        execution.Tick(Now);
        Settle(execution, port, 5, 50);
        Assert.Equal(TransientVendorState.CleaningUp, execution.State);
        Assert.False(port.Released);
        Assert.Null(execution.LastResult);
        port.CleanupReady = true;
        execution.Tick(Now);
        Assert.Equal(MaterialAcquisitionCompletion.Completed, execution.LastResult!.Completion);
        Assert.Equal(50ul, execution.LastResult.SettledSpending[1]);
        Assert.True(port.Released);
    }

    [Fact]
    public void SuccessfulNinetyNineTransactionBatchContinuesWithRemainingQuantity()
    {
        var port = new FakePort();
        var allocation = Allocation(quantity: 150);
        var execution = Start(port, [allocation], target: 150);

        execution.Tick(Now);
        Assert.Equal(99u, Assert.Single(port.Requests).Quantity);
        Settle(execution, port, quantity: 99, spend: 990, submitted: 99);

        execution.Tick(Now);
        Assert.Equal(51u, port.Requests[^1].Quantity);
        Assert.Equal(TransientVendorState.Purchasing, execution.State);
    }

    [Fact]
    public void CertainZeroSubmissionFailureDoesNotPoisonFollowingAllocations()
    {
        var port = new FakePort();
        var first = Allocation(quantity: 1, item: 100);
        var second = Allocation(quantity: 1, item: 200);
        var execution = Start(port, [first, second], target: 1);
        execution.Tick(Now);

        Settle(execution, port, quantity: 0, spend: null, submitted: 0);
        Assert.True(execution.State == TransientVendorState.Ready,
            $"state={execution.State}; {string.Join(" | ", execution.Trace!.Events.Select(entry => entry.Detail))}");
        execution.Tick(Now);

        Assert.Equal(2, port.Requests.Count);
        Assert.Equal(200u, port.Requests[^1].Allocation.ItemId);
        Assert.Equal(TransientVendorState.Purchasing, execution.State);
    }

    [Fact]
    public void PausedZeroSubmissionReceiptCleansUpAndResumesAgainstFreshInventory()
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(quantity: 5)], target: 5);
        execution.Tick(Now);
        execution.Pause();

        Settle(execution, port, quantity: 0, spend: 0, interrupted: true, submitted: 0);

        Assert.Equal(TransientVendorState.Paused, execution.State);
        Assert.Null(execution.LastResult);
        Assert.False(port.Released);

        port.Inventory[100] = 3;
        execution.Resume();
        execution.Tick(Now.AddSeconds(1));

        Assert.Equal(2u, port.Requests[^1].Quantity);
        Assert.Equal(TransientVendorState.Purchasing, execution.State);
    }

    [Fact]
    public void PausedZeroSubmissionKeepsPreviouslyConfirmedSpendAgainstRunCap()
    {
        var port = new FakePort();
        var first = Allocation(quantity: 5, item: 100, cost: 10);
        var second = Allocation(quantity: 5, item: 200, cost: 10);
        var execution = Start(port, [first, second], target: 5, cap: 60);
        execution.Tick(Now);
        Settle(execution, port, quantity: 5, spend: 50, submitted: 5);

        execution.Tick(Now.AddSeconds(1));
        Assert.Equal(10ul, port.Requests[^1].Budget.MaximumSpend);
        execution.Pause();
        Settle(execution, port, quantity: 0, spend: 0, interrupted: true, submitted: 0);

        Assert.Equal(TransientVendorState.Paused, execution.State);
        execution.Resume();
        execution.Tick(Now.AddSeconds(2));

        Assert.Equal(10ul, port.Requests[^1].Budget.MaximumSpend);
        Assert.Equal(200u, port.Requests[^1].Allocation.ItemId);
    }

    [Fact]
    public void InterruptedZeroSubmissionWithoutPauseRemainsUncertain()
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(quantity: 1)], target: 1);
        execution.Tick(Now);

        Settle(execution, port, quantity: 0, spend: 0, interrupted: true, submitted: 0);

        Assert.Equal(MaterialAcquisitionCompletion.Failed, execution.LastResult!.Completion);
        Assert.False(execution.LastResult.AccountingCertain);
    }

    [Fact]
    public void AcquiredOutputWithoutSubmittedQuantityRemainsUncertain()
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(quantity: 1)], target: 1);
        execution.Tick(Now);

        Settle(execution, port, quantity: 1, spend: 10, submitted: 0);

        Assert.Equal(MaterialAcquisitionCompletion.Failed, execution.LastResult!.Completion);
        Assert.False(execution.LastResult.AccountingCertain);
        Assert.Contains(execution.Trace!.Events, entry => entry.Action == "ReceiptRejected"
            && entry.Detail.Contains("acquired output without verified submission quantity", StringComparison.Ordinal));
    }

    [Fact]
    public void LargeAllocationUsesSeparateBatchesAndRemainingBudget()
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(205)], 205, 2050);
        execution.Tick(Now);
        Assert.Equal(99u, port.Requests.Last().Quantity);
        Settle(execution, port, 99, 990);
        execution.Tick(Now);
        Assert.Equal(1060ul, port.Requests.Last().Budget.MaximumSpend);
        Settle(execution, port, 99, 990);
        execution.Tick(Now);
        Assert.Equal(7u, port.Requests.Last().Quantity);
        Settle(execution, port, 7, 70);
        Assert.Equal(MaterialAcquisitionCompletion.Completed, execution.LastResult!.Completion);
        Assert.Equal(2050ul, execution.LastResult.SettledSpending[1]);
    }

    [Fact]
    public void SharedBudgetProtectsFutureAllocationsAndRunCap()
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(), Allocation(item: 101)], cap: 80);
        execution.Tick(Now);
        var budget = port.Requests.Single().Budget;
        Assert.Equal(50ul, budget.Reserve);
        Assert.Equal(50ul, budget.OtherCommitments);
        Assert.Equal(30ul, budget.MaximumSpend);
    }

    [Fact]
    public void AlreadyOwnedTargetRequiresNoPurchaseAndReportsNoRemainingWork()
    {
        var port = new FakePort();
        port.Inventory[100] = 5;
        var execution = Start(port);
        execution.Tick(Now);
        execution.Tick(Now);
        execution.Tick(Now);
        Assert.Empty(port.Requests);
        Assert.Equal(MaterialAcquisitionCompletion.Completed, execution.LastResult!.Completion);
        Assert.Equal(0u, execution.LastResult.Allocations.Single().AcquiredQuantity);
        Assert.Equal(0u, execution.LastResult.Allocations.Single().RemainingQuantity);
    }

    [Fact]
    public void InventoryChangeReducesSubmittedQuantity()
    {
        var port = new FakePort();
        var execution = Start(port);
        port.Inventory[100] = 3;
        execution.Tick(Now);
        Assert.Equal(2u, port.Requests.Single().Quantity);
        Settle(execution, port, 2, 20);
        execution.Tick(Now);
        execution.Tick(Now);
        execution.Tick(Now);
        Assert.Equal(MaterialAcquisitionCompletion.Completed, execution.LastResult!.Completion);
    }

    [Fact]
    public void PartialPurchaseContinuesOtherAllocationsWithoutClaimingSuccess()
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(), Allocation(item: 101)]);
        execution.Tick(Now);
        Settle(execution, port, 2, 20);
        execution.Tick(Now);
        Assert.Equal(101u, port.Requests.Last().Allocation.ItemId);
        Assert.Equal(0ul, port.Requests.Last().Budget.OtherCommitments);
        Settle(execution, port, 5, 50);
        Assert.Equal(MaterialAcquisitionCompletion.PartiallyFulfilled, execution.LastResult!.Completion);
        Assert.Equal(3u, execution.LastResult.Allocations[0].RemainingQuantity);
    }

    [Fact]
    public void PauseAllowsReceiptAndCleanupButNoNextBatchUntilResume()
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(105)], 105);
        execution.Tick(Now);
        execution.Pause();
        Settle(execution, port, 99, 990);
        Assert.Equal(TransientVendorState.Paused, execution.State);
        execution.Tick(Now);
        Assert.Single(port.Requests);
        execution.Resume();
        execution.Tick(Now);
        Assert.Equal(6u, port.Requests.Last().Quantity);
    }

    [Fact]
    public void CancelPreservesConfirmedSpendingAndNeverStartsNextAllocation()
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(), Allocation(item: 101)]);
        execution.Tick(Now);
        execution.Cancel();
        Settle(execution, port, 2, 20, interrupted: true);
        execution.Tick(Now);
        Assert.Single(port.Requests);
        Assert.Equal(MaterialAcquisitionCompletion.Cancelled, execution.LastResult!.Completion);
        Assert.Equal(20ul, execution.LastResult.SettledSpending[1]);
        Assert.Equal(5u, execution.LastResult.Allocations[1].RemainingQuantity);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(49ul)]
    public void UnknownOrMismatchedAccountingStopsBatch(ulong? spend)
    {
        var port = new FakePort();
        var execution = Start(port, [Allocation(), Allocation(item: 101)]);
        execution.Tick(Now);
        Settle(execution, port, 5, spend);
        Assert.Single(port.Requests);
        Assert.False(execution.LastResult!.AccountingCertain);
        Assert.Empty(execution.LastResult.SettledSpending);
        Assert.Equal(MaterialAcquisitionCompletion.Failed, execution.LastResult.Completion);
    }

    [Fact]
    public void UnsafeStateBeforeSubmissionStopsWithoutSpending()
    {
        var port = new FakePort();
        var execution = Start(port);
        port.Safe = false;
        execution.Tick(Now);
        execution.Tick(Now);
        Assert.Empty(port.Requests);
        Assert.Equal(MaterialAcquisitionCompletion.Failed, execution.LastResult!.Completion);
        Assert.True(port.Released);
    }

    [Theory]
    [InlineData(TransientPurchaseStart.Skipped, MaterialAcquisitionCompletion.PartiallyFulfilled)]
    [InlineData(TransientPurchaseStart.Unsafe, MaterialAcquisitionCompletion.Failed)]
    public void RejectedSubmissionStillCleansUp(TransientPurchaseStart start, MaterialAcquisitionCompletion completion)
    {
        var port = new FakePort { StartResult = start };
        var execution = Start(port);
        execution.Tick(Now);
        Assert.False(port.Released);
        execution.Tick(Now);
        Assert.Equal(completion, execution.LastResult!.Completion);
        Assert.True(port.Released);
        Assert.Equal(5u, execution.LastResult.Allocations.Single().RemainingQuantity);
    }

    [Fact]
    public void ExcessInventoryReceiptCannotBeCountedAsAuthorizedSpending()
    {
        var port = new FakePort();
        var execution = Start(port);
        execution.Tick(Now);
        Settle(execution, port, 6, 60);
        Assert.False(execution.LastResult!.AccountingCertain);
        Assert.Empty(execution.LastResult.SettledSpending);
        Assert.Equal(5u, execution.LastResult.Allocations.Single().AcquiredQuantity);
    }

    [Fact]
    public void StaleReceiptCannotAdvanceCurrentSession()
    {
        var port = new FakePort();
        var execution = Start(port);
        execution.Tick(Now);
        port.Receipts.Enqueue(new(Guid.NewGuid(), port.Requests.Single().Allocation.AllocationId, 5, 50, false, false, "Stale"));
        execution.Tick(Now);
        Assert.Equal(TransientVendorState.Purchasing, execution.State);
        Settle(execution, port, 5, 50);
        Assert.Equal(MaterialAcquisitionCompletion.Completed, execution.LastResult!.Completion);
    }

    [Fact]
    public void CleanupTimeoutRetainsOwnershipAndCannotStartNewRun()
    {
        var port = new FakePort { CleanupReady = false };
        var execution = Start(port);
        execution.Tick(Now);
        Settle(execution, port, 5, 50);
        execution.Tick(Now.AddSeconds(16));
        Assert.Equal(TransientVendorState.CleanupBlocked, execution.State);
        Assert.False(port.Released);
        Assert.Null(execution.LastResult);
        Assert.Equal(TransientVendorStartResult.Busy, execution.Start(Session, Policy(), [Allocation()], new Dictionary<uint, uint> { [100] = 5 }));
        port.CleanupReady = true;
        execution.Tick(Now.AddSeconds(17));
        Assert.Equal(MaterialAcquisitionCompletion.Failed, execution.LastResult!.Completion);
        Assert.True(port.Released);
        Assert.False(execution.LastResult.CleanupSucceeded);
    }

    [Fact]
    public void InvalidBatchAndDisabledPolicyDoNotAcquireOwnership()
    {
        var port = new FakePort();
        var execution = new TransientVendorExecution(port);
        var allocation = Allocation();
        Assert.Equal(TransientVendorStartResult.InvalidBatch, execution.Start(Session, Policy(), [allocation, allocation], new Dictionary<uint, uint> { [100] = 5 }));
        Assert.Equal(TransientVendorStartResult.InvalidBatch, execution.Start(Guid.NewGuid(), Policy(), [allocation], new Dictionary<uint, uint> { [100] = 5 }));
        Assert.Equal(TransientVendorStartResult.PurchasingDisabled, execution.Start(Session,
            ResolvedVendorPurchasePolicy.Resolve(new()), [allocation], new Dictionary<uint, uint> { [100] = 5 }));
        Assert.False(port.Acquired);
    }

    [Fact]
    public void UnavailablePortDoesNotTouchOrReleaseOtherWork()
    {
        var port = new FakePort { Available = false };
        var execution = new TransientVendorExecution(port);
        Assert.Equal(TransientVendorStartResult.Unavailable, execution.Start(Session, Policy(), [Allocation()], new Dictionary<uint, uint> { [100] = 5 }));
        Assert.False(port.Acquired);
        Assert.False(port.Released);
        Assert.Empty(port.Requests);
    }

    [Fact]
    public void FinishedSessionIdCannotBeReused()
    {
        var port = new FakePort();
        var execution = Start(port);
        execution.Tick(Now);
        Settle(execution, port, 5, 50);
        Assert.Equal(TransientVendorStartResult.InvalidBatch, execution.Start(Session, Policy(), [Allocation()],
            new Dictionary<uint, uint> { [100] = 10 }));
        Assert.Single(port.Requests);
    }

    private sealed class FakePort : ITransientVendorPort
    {
        public bool Available = true, Safe = true, CleanupReady = true, Acquired, Released;
        public bool AllowShopReuse;
        public uint Territory;
        public int CleanupCalls;
        public TransientPurchaseStart StartResult = TransientPurchaseStart.Started;
        public Dictionary<uint, uint[]> VendorTerritories { get; } = new();
        public List<uint> Travel { get; } = new();
        public Dictionary<uint, uint> Inventory { get; } = new();
        public List<(VendorPurchaseAllocation Allocation, uint Quantity, TransientPurchaseBudget Budget)> Requests { get; } = new();
        public Queue<TransientPurchaseReceipt> Receipts { get; } = new();
        public bool TryAcquire(Guid sessionId, out string reason) { reason = "Ownership"; return Acquired = Available; }
        public bool IsSafe(out string reason) { reason = "Safety"; return Safe; }
        public uint ReadItemCount(uint itemId) => Inventory.GetValueOrDefault(itemId);
        public bool IsVendorInCurrentTerritory(VendorPurchaseAllocation allocation)
            => VendorTerritories.GetValueOrDefault(allocation.Vendor.NpcId)?.Contains(Territory) == true;
        public bool CanContinueInteraction(Guid sessionId, VendorPurchaseAllocation previous, VendorPurchaseAllocation next)
            => AllowShopReuse && previous.CanShareShopWith(next);
        public TransientPurchaseStart TryStart(Guid sessionId, VendorPurchaseAllocation allocation, uint quantity,
            uint inventoryTarget, TransientPurchaseBudget budget, out string reason)
        {
            Requests.Add((allocation, quantity, budget));
            if (StartResult == TransientPurchaseStart.Started && !IsVendorInCurrentTerritory(allocation)
                && VendorTerritories.TryGetValue(allocation.Vendor.NpcId, out var destinations))
            {
                Territory = destinations.Min();
                Travel.Add(Territory);
            }
            reason = "Started";
            return StartResult;
        }
        public TransientPurchaseReceipt? Poll(Guid sessionId) => Receipts.TryDequeue(out var receipt) ? receipt : null;
        public void Pause(Guid sessionId) { }
        public void Cancel(Guid sessionId) { }
        public bool TryCleanup(Guid sessionId)
        {
            CleanupCalls++;
            return CleanupReady;
        }
        public void Release(Guid sessionId) => Released = true;
    }
}
