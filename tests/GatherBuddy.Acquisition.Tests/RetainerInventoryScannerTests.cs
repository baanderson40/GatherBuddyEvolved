using System;
using System.Collections.Generic;
using System.Linq;
using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Plan section 5, group B: scanner against a fake port.
public class RetainerInventoryScannerTests
{
    private const ulong CharA = 100, CharB = 200, Ret1 = 11, Ret2 = 12, Ret3 = 13;

    private sealed class FakePort : IRetainerInventoryPort
    {
        public ulong Character = CharA;
        public ulong ActiveRetainer;
        public bool Bell = true;
        public bool Menu;
        public List<ulong> Owned = [Ret1, Ret2];
        public List<RetainerSlot>? Slots = [];
        public int SlotReads;
        public Action? OnReadSlots;

        public RetainerFrameState ReadState() => new(Character, ActiveRetainer, Bell, Menu, Owned);

        public IReadOnlyList<RetainerSlot>? ReadSlots()
        {
            SlotReads++;
            OnReadSlots?.Invoke();
            return Slots;
        }
    }

    private static readonly DateTime Now = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);

    private static (RetainerInventoryScanner Scanner, FakePort Port, List<string> Log) Create()
    {
        var port = new FakePort();
        var log = new List<string>();
        var scanner = new RetainerInventoryScanner(port, new RetainerInventoryCache(), () => Now, log.Add);
        scanner.OnFrame(); // establish the character
        return (scanner, port, log);
    }

    // Selects a retainer, lets the menu be absent for a frame, then shows it and runs the frames.
    private static void Select(RetainerInventoryScanner scanner, FakePort port, ulong retainer, params RetainerSlot[] slots)
    {
        port.ActiveRetainer = retainer;
        port.Menu = false;
        port.Slots = slots.ToList();
        scanner.OnFrame();
        scanner.OnFrame();
        port.Menu = true;
        scanner.OnFrame();
    }

    private static void Leave(RetainerInventoryScanner scanner, FakePort port)
    {
        port.ActiveRetainer = 0;
        port.Menu = false;
        scanner.OnFrame();
    }

    [Fact]
    public void B1_CompleteContainersWithStableRetainerAreAccepted()
    {
        var (scanner, port, _) = Create();
        Select(scanner, port, Ret1, new RetainerSlot(5, 10, false), new RetainerSlot(5, 2, true));

        var snapshot = scanner.Cache.GetSnapshot(CharA, Ret1)!;
        Assert.Equal(new RetainerItemCounts(10, 2), snapshot.GetCounts(5));
        Assert.Equal(RetainerFreshnessKind.VerifiedThisSession, scanner.Cache.GetFreshness(CharA, Ret1).Kind);
    }

    [Fact]
    public void B2_UnreadableContainerIsRejectedLogsReasonAndKeepsOldData()
    {
        var (scanner, port, log) = Create();
        Select(scanner, port, Ret1, new RetainerSlot(5, 10, false));
        Leave(scanner, port);

        port.ActiveRetainer = Ret1;
        port.Menu = false;
        scanner.OnFrame();
        port.Menu = true;
        port.Slots = null;
        scanner.OnFrame();

        Assert.Contains(log, l => l.Contains("not readable"));
        Assert.Equal(10, scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
    }

    [Fact]
    public void B2_RejectedReadIsRetriedWhileTheMenuStaysUp()
    {
        var (scanner, port, _) = Create();
        port.ActiveRetainer = Ret1;
        scanner.OnFrame();
        port.Menu = true;
        port.Slots = null;
        scanner.OnFrame();
        Assert.Null(scanner.Cache.GetSnapshot(CharA, Ret1));

        port.Slots = [new RetainerSlot(5, 3, false)];
        scanner.OnFrame();
        Assert.Equal(3, scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
    }

    [Fact]
    public void B3_RetainerChangesMidReadDiscardsCaptureForBothRetainers()
    {
        var (scanner, port, log) = Create();
        port.ActiveRetainer = Ret1;
        scanner.OnFrame();
        scanner.OnFrame();
        port.Menu = true;
        port.Slots = [new RetainerSlot(5, 10, false)];
        port.OnReadSlots = () => port.ActiveRetainer = Ret2;

        scanner.OnFrame();

        Assert.Null(scanner.Cache.GetSnapshot(CharA, Ret1));
        Assert.Null(scanner.Cache.GetSnapshot(CharA, Ret2));
        Assert.Contains(log, l => l.Contains("identity changed"));
    }

    [Fact]
    public void B3_SelectionEndingBeforeTheMenuAppearsCapturesNothing()
    {
        var (scanner, port, log) = Create();
        port.ActiveRetainer = Ret1;
        port.Slots = [new RetainerSlot(5, 10, false)];
        scanner.OnFrame();
        scanner.OnFrame();
        Leave(scanner, port);
        port.Menu = true; // a later unrelated menu with no selection must not capture
        scanner.OnFrame();

        Assert.Null(scanner.Cache.GetSnapshot(CharA, Ret1));
        Assert.Equal(0, port.SlotReads);
        Assert.Contains(log, l => l.Contains("cancelled"));
    }

    [Fact]
    public void B4_StockedToEmptyRecordsEmptyRetainerNotPreviousStock()
    {
        var (scanner, port, _) = Create();
        Select(scanner, port, Ret1, new RetainerSlot(5, 10, false));
        Leave(scanner, port);

        Select(scanner, port, Ret2);

        Assert.Empty(scanner.Cache.GetSnapshot(CharA, Ret2)!.Items);
        Assert.Equal(10, scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
    }

    [Fact]
    public void B4_StaleMenuFromPreviousRetainerNeverCapturesTheNewOne()
    {
        var (scanner, port, _) = Create();
        Select(scanner, port, Ret1, new RetainerSlot(5, 10, false));

        // Switch straight to another retainer while the old menu is still reported ready: containers still show
        // the old stock for a moment, so nothing may be captured until the menu has been seen absent.
        port.ActiveRetainer = Ret2;
        port.Menu = true;
        scanner.OnFrame();
        scanner.OnFrame();
        scanner.OnFrame();
        Assert.Null(scanner.Cache.GetSnapshot(CharA, Ret2));

        port.Menu = false;
        scanner.OnFrame();
        port.Menu = true;
        port.Slots = [];
        scanner.OnFrame();
        Assert.Empty(scanner.Cache.GetSnapshot(CharA, Ret2)!.Items);
    }

    [Fact]
    public void B5_ZeroActiveRetainerNeverCaptures()
    {
        var (scanner, port, _) = Create();
        port.ActiveRetainer = 0;
        port.Menu = true;
        scanner.OnFrame();
        scanner.OnFrame();

        Assert.Equal(0, port.SlotReads);
        Assert.Empty(scanner.Cache.GetSnapshots(CharA));
    }

    [Fact]
    public void BellConditionIsRequired()
    {
        var (scanner, port, _) = Create();
        port.Bell = false;
        Select(scanner, port, Ret1, new RetainerSlot(5, 1, false));

        Assert.Null(scanner.Cache.GetSnapshot(CharA, Ret1));
    }

    [Fact]
    public void InitialCaptureHappensOncePerSelectionEvenWhenTheMenuReturns()
    {
        var (scanner, port, _) = Create();
        Select(scanner, port, Ret1, new RetainerSlot(5, 1, false));
        var attempts = scanner.CaptureAttempts;

        port.Menu = false;
        scanner.OnFrame();
        port.Menu = true;
        scanner.OnFrame();

        Assert.Equal(attempts, scanner.CaptureAttempts);
    }

    [Fact]
    public void B6_CharacterSwitchKeepsDataClearsVerificationAndNotifiesHost()
    {
        var (scanner, port, _) = Create();
        var changes = new List<ulong>();
        scanner.CharacterChanged += changes.Add;
        Select(scanner, port, Ret1, new RetainerSlot(5, 10, false));

        port.Character = 0; // logout
        scanner.OnFrame();
        port.Character = CharB;
        port.ActiveRetainer = 0;
        scanner.OnFrame();

        Assert.Equal([0UL, CharB], changes);
        Assert.Equal(10, scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
        Assert.Equal(RetainerFreshnessKind.LastSeen, scanner.Cache.GetFreshness(CharA, Ret1).Kind);
        Assert.Empty(scanner.Cache.GetSnapshots(CharB));
    }

    [Fact]
    public void B6_CharacterSwitchMidSelectionDiscardsPendingCapture()
    {
        var (scanner, port, _) = Create();
        port.ActiveRetainer = Ret1;
        scanner.OnFrame();
        scanner.OnFrame();

        port.Character = CharB;
        port.Menu = true;
        port.Slots = [new RetainerSlot(5, 1, false)];
        scanner.OnFrame();

        Assert.Empty(scanner.Cache.GetSnapshots(CharA));
        Assert.Empty(scanner.Cache.GetSnapshots(CharB));
    }

    [Fact]
    public void B7_EventStormTriggersAtMostOneReReadPerFrame()
    {
        var (scanner, port, _) = Create();
        Select(scanner, port, Ret1, new RetainerSlot(5, 10, false));
        var reads = port.SlotReads;

        for (var i = 0; i < 50; i++)
            scanner.OnRetainerInventoryEvent();
        scanner.OnFrame();
        scanner.OnFrame();

        Assert.Equal(reads + 1, port.SlotReads);
    }

    [Fact]
    public void B7_EventsBeforeTheInitialCaptureDoNotCauseExtraReads()
    {
        var (scanner, port, _) = Create();
        port.ActiveRetainer = Ret1;
        scanner.OnFrame();
        for (var i = 0; i < 7; i++)
            scanner.OnRetainerInventoryEvent();
        scanner.OnFrame();

        Assert.Equal(0, port.SlotReads);
    }

    [Fact]
    public void B8_CaptureAfterWithdrawalAndDepositShowsPostTransferState()
    {
        var (scanner, port, _) = Create();
        Select(scanner, port, Ret1, new RetainerSlot(5, 81, false));

        port.Slots = [new RetainerSlot(5, 57, false)]; // withdrawal; no SelectString needed
        port.Menu = false;
        scanner.OnRetainerInventoryEvent();
        scanner.OnFrame();
        Assert.Equal(57, scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);

        port.Slots = [new RetainerSlot(5, 81, false)]; // deposit
        scanner.OnRetainerInventoryEvent();
        scanner.OnFrame();
        Assert.Equal(81, scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
    }

    [Fact]
    public void B8_RefreshIsDroppedWhenTheSelectionEndedFirst()
    {
        var (scanner, port, _) = Create();
        Select(scanner, port, Ret1, new RetainerSlot(5, 81, false));
        Leave(scanner, port);
        var reads = port.SlotReads;

        port.Slots = [new RetainerSlot(5, 1, false)];
        scanner.OnRetainerInventoryEvent();
        scanner.OnFrame();

        Assert.Equal(reads, port.SlotReads);
        Assert.Equal(81, scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
    }

    [Fact]
    public void S8_RosterChangeDropsDismissedRetainerAndNotifiesHost()
    {
        var (scanner, port, log) = Create();
        var accepted = 0;
        scanner.CaptureAccepted += _ => accepted++;
        Select(scanner, port, Ret1, new RetainerSlot(5, 10, false));
        Leave(scanner, port);
        Select(scanner, port, Ret2, new RetainerSlot(6, 3, false));
        Leave(scanner, port);
        accepted = 0;

        port.Owned = [Ret2, Ret3];
        port.ActiveRetainer = Ret2;
        scanner.OnFrame();

        Assert.Null(scanner.Cache.GetSnapshot(CharA, Ret1));
        Assert.NotNull(scanner.Cache.GetSnapshot(CharA, Ret2));
        Assert.Equal(1, accepted);
        Assert.Contains(log, l => l.Contains("no longer owned"));
    }
}
