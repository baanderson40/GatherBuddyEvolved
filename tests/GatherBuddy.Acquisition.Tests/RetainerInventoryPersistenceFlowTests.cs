using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Out-of-game stand-ins for in-game scenarios S7 (two characters) and S8 (roster changes): the real scanner,
// cache and store, a fake port, and temp files wired the way RetainerInventoryService wires them.
// Limit: this does not prove how Dalamud reports a real character switch or roster change.
public sealed class RetainerInventoryPersistenceFlowTests : IDisposable
{
    private const ulong CharA = 100, CharB = 200, Ret1 = 11, Ret2 = 12, Ret3 = 13;
    private static readonly DateTime Now = new(2026, 12, 19, 11, 0, 0, DateTimeKind.Utc);
    private readonly string _directory = Path.Combine(Path.GetTempPath(), "gbe-retainer-flow-" + Guid.NewGuid());

    public void Dispose()
    {
        if (Directory.Exists(_directory))
            Directory.Delete(_directory, true);
    }

    private sealed class FakePort : IRetainerInventoryPort
    {
        public ulong Character, ActiveRetainer;
        public bool Menu;
        public List<ulong> Owned = [Ret1, Ret2];
        public List<RetainerSlot> Slots = [];

        public RetainerFrameState ReadState() => new(Character, ActiveRetainer, true, Menu, Owned);
        public IReadOnlyList<RetainerSlot>? ReadSlots() => Slots;
    }

    private string PathFor(ulong character) => Path.Combine(_directory, RetainerInventoryStore.FileName(character));

    // One "plugin session": scanner + host wiring (load on character change, save on accepted capture).
    private sealed class Session
    {
        public required FakePort Port;
        public required RetainerInventoryScanner Scanner;
    }

    private Session StartSession(ulong character)
    {
        var port = new FakePort { Character = character };
        var scanner = new RetainerInventoryScanner(port, new RetainerInventoryCache(), () => Now);
        scanner.CharacterChanged += c =>
        {
            if (c == 0)
                return;

            var load = RetainerInventoryStore.Load(PathFor(c));
            if (load.Status == RetainerInventoryLoadStatus.Ok && load.OwnerContentId == c)
                scanner.Cache.LoadSnapshots(c, load.Snapshots);
        };
        scanner.CaptureAccepted += c =>
            RetainerInventoryStore.TrySave(PathFor(c), RetainerInventoryStore.Serialize(c, scanner.Cache.GetSnapshots(c)));
        scanner.OnFrame();
        return new Session { Port = port, Scanner = scanner };
    }

    private static void Scan(Session s, ulong retainer, params RetainerSlot[] slots)
    {
        s.Port.ActiveRetainer = retainer;
        s.Port.Menu = false;
        s.Port.Slots = slots.ToList();
        s.Scanner.OnFrame();
        s.Scanner.OnFrame();
        s.Port.Menu = true;
        s.Scanner.OnFrame();
        s.Port.ActiveRetainer = 0;
        s.Port.Menu = false;
        s.Scanner.OnFrame();
    }

    [Fact]
    public void S7_TwoCharactersWithOverlappingIdsStaySeparateAcrossRestart()
    {
        var first = StartSession(CharA);
        Scan(first, Ret1, new RetainerSlot(5, 10, false));

        // Same retainer id and item id under another character (ids can collide in tests; counts must not).
        first.Port.Character = CharB;
        first.Scanner.OnFrame();
        Scan(first, Ret1, new RetainerSlot(5, 3, true));

        var restartedB = StartSession(CharB);
        Assert.Equal(new RetainerItemCounts(0, 3), restartedB.Scanner.Cache.GetSnapshot(CharB, Ret1)!.GetCounts(5));
        Assert.Null(restartedB.Scanner.Cache.GetSnapshot(CharA, Ret1));
        Assert.Equal(RetainerFreshnessKind.LastSeen, restartedB.Scanner.Cache.GetFreshness(CharB, Ret1).Kind);

        var restartedA = StartSession(CharA);
        Assert.Equal(new RetainerItemCounts(10, 0), restartedA.Scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5));
        Assert.Null(restartedA.Scanner.Cache.GetSnapshot(CharB, Ret1));
        Assert.Equal(RetainerFreshnessKind.LastSeen, restartedA.Scanner.Cache.GetFreshness(CharA, Ret1).Kind);
        Assert.True(File.Exists(PathFor(CharA)) && File.Exists(PathFor(CharB)));
    }

    [Fact]
    public void S7_SwitchingCharactersInOneSessionLoadsTheOtherCharactersFile()
    {
        var a = StartSession(CharA);
        Scan(a, Ret1, new RetainerSlot(5, 10, false));
        a.Port.Character = CharB;
        a.Scanner.OnFrame();
        Scan(a, Ret2, new RetainerSlot(6, 2, false));

        a.Port.Character = CharA;
        a.Scanner.OnFrame();

        Assert.Equal(10, a.Scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
        Assert.Equal(RetainerFreshnessKind.LastSeen, a.Scanner.Cache.GetFreshness(CharA, Ret1).Kind);
        Assert.Equal(2, a.Scanner.Cache.GetSnapshot(CharB, Ret2)!.GetCounts(6).Total);
    }

    [Fact]
    public void S8_DismissedRetainerStaysGoneAfterReloadAndNewRetainerIsNeverScanned()
    {
        var session = StartSession(CharA);
        Scan(session, Ret1, new RetainerSlot(5, 10, false));
        Scan(session, Ret2, new RetainerSlot(6, 3, false));

        // Ret1 dismissed, Ret3 hired. The roster is synced when the next selection starts and the file is saved.
        session.Port.Owned = [Ret2, Ret3];
        session.Port.ActiveRetainer = Ret2;
        session.Scanner.OnFrame();
        session.Port.ActiveRetainer = 0;
        session.Scanner.OnFrame();

        var restarted = StartSession(CharA);
        Assert.Null(restarted.Scanner.Cache.GetSnapshot(CharA, Ret1));
        Assert.NotNull(restarted.Scanner.Cache.GetSnapshot(CharA, Ret2));
        Assert.Equal(RetainerFreshnessKind.NeverScanned, restarted.Scanner.Cache.GetFreshness(CharA, Ret3).Kind);
        Assert.Null(restarted.Scanner.Cache.GetSnapshot(CharA, Ret3));
    }

    [Fact]
    public void S8_UnreadableRosterLeavesSnapshotsIntact()
    {
        var session = StartSession(CharA);
        Scan(session, Ret1, new RetainerSlot(5, 10, false));

        session.Port.Owned = [];
        session.Port.ActiveRetainer = Ret1;
        session.Scanner.OnFrame();
        session.Port.ActiveRetainer = 0;
        session.Scanner.OnFrame();

        var restarted = StartSession(CharA);
        Assert.Equal(10, restarted.Scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
    }

    [Fact]
    public void S7_CorruptFileForOneCharacterDoesNotAffectAnother()
    {
        var a = StartSession(CharA);
        Scan(a, Ret1, new RetainerSlot(5, 10, false));
        File.WriteAllText(PathFor(CharB), "{ garbage");

        var b = StartSession(CharB);
        Assert.Empty(b.Scanner.Cache.GetSnapshots(CharB));
        Assert.Equal("{ garbage", File.ReadAllText(PathFor(CharB)));

        var restartedA = StartSession(CharA);
        Assert.Equal(10, restartedA.Scanner.Cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
    }
}
