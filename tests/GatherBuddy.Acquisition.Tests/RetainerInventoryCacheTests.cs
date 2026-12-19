using System;
using System.IO;
using System.Linq;
using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Plan section 5, group A: cache model and persistence.
public class RetainerInventoryCacheTests
{
    private static readonly DateTime T0 = new(2026, 12, 19, 10, 0, 0, DateTimeKind.Utc);
    private const ulong CharA = 100, CharB = 200, Ret1 = 11, Ret2 = 12;

    private static RetainerSlot Nq(uint id, int qty) => new(id, qty, false);
    private static RetainerSlot Hq(uint id, int qty) => new(id, qty, true);

    private static RetainerCaptureOutcome Capture(RetainerInventoryCache cache, ulong owner, ulong retainer, params RetainerSlot[] slots)
        => cache.RecordCapture(owner, retainer, true, slots, T0);

    [Fact]
    public void A1_CompleteCaptureReplacesOnlyThatRetainer()
    {
        var cache = new RetainerInventoryCache();
        Capture(cache, CharA, Ret1, Nq(5, 10));
        Capture(cache, CharA, Ret2, Nq(5, 7));

        Capture(cache, CharA, Ret1, Nq(6, 1));

        var first = cache.GetSnapshot(CharA, Ret1)!;
        Assert.Equal(default, first.GetCounts(5));
        Assert.Equal(new RetainerItemCounts(1, 0), first.GetCounts(6));
        Assert.Equal(new RetainerItemCounts(7, 0), cache.GetSnapshot(CharA, Ret2)!.GetCounts(5));
    }

    [Fact]
    public void A2_IncompleteCaptureIsRejectedAndKeepsPreviousSnapshot()
    {
        var cache = new RetainerInventoryCache();
        Capture(cache, CharA, Ret1, Nq(5, 10));

        var outcome = cache.RecordCapture(CharA, Ret1, false, [], T0.AddMinutes(1));

        Assert.Equal(RetainerCaptureOutcome.RejectedIncomplete, outcome);
        var snapshot = cache.GetSnapshot(CharA, Ret1)!;
        Assert.Equal(new RetainerItemCounts(10, 0), snapshot.GetCounts(5));
        Assert.Equal(T0, snapshot.CapturedAtUtc);
    }

    [Fact]
    public void A2_IncompleteFirstCaptureStaysNeverScannedNotZero()
    {
        var cache = new RetainerInventoryCache();
        cache.RecordCapture(CharA, Ret1, false, [], T0);

        Assert.Null(cache.GetSnapshot(CharA, Ret1));
        Assert.Equal(RetainerFreshnessKind.NeverScanned, cache.GetFreshness(CharA, Ret1).Kind);
    }

    [Fact]
    public void A2_UnknownIdentityIsRejected()
    {
        var cache = new RetainerInventoryCache();
        Assert.Equal(RetainerCaptureOutcome.RejectedUnknownIdentity, Capture(cache, 0, Ret1, Nq(5, 1)));
        Assert.Equal(RetainerCaptureOutcome.RejectedUnknownIdentity, Capture(cache, CharA, 0, Nq(5, 1)));
    }

    [Fact]
    public void CompleteEmptyCaptureIsStoredAsVerifiedEmpty()
    {
        var cache = new RetainerInventoryCache();
        Capture(cache, CharA, Ret1);

        Assert.Empty(cache.GetSnapshot(CharA, Ret1)!.Items);
        Assert.Equal(RetainerFreshnessKind.VerifiedThisSession, cache.GetFreshness(CharA, Ret1).Kind);
    }

    [Fact]
    public void A3_CharactersNeverShareData()
    {
        var cache = new RetainerInventoryCache();
        Capture(cache, CharA, Ret1, Nq(5, 10));
        Capture(cache, CharB, Ret1, Nq(5, 3));

        Assert.Equal(10, cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
        Assert.Equal(3, cache.GetSnapshot(CharB, Ret1)!.GetCounts(5).Total);
        Assert.Single(cache.GetSnapshots(CharA));
    }

    [Fact]
    public void A4_RetainerNoLongerOwnedIsRemovedOthersUntouched()
    {
        var cache = new RetainerInventoryCache();
        Capture(cache, CharA, Ret1, Nq(5, 10));
        Capture(cache, CharA, Ret2, Nq(5, 7));

        var removed = cache.SyncOwnedRetainers(CharA, [Ret2]);

        Assert.Equal([Ret1], removed);
        Assert.Null(cache.GetSnapshot(CharA, Ret1));
        Assert.NotNull(cache.GetSnapshot(CharA, Ret2));
    }

    [Fact]
    public void A4_EmptyRosterMeansUnreadableAndRemovesNothing()
    {
        var cache = new RetainerInventoryCache();
        Capture(cache, CharA, Ret1, Nq(5, 10));

        Assert.Empty(cache.SyncOwnedRetainers(CharA, []));
        Assert.NotNull(cache.GetSnapshot(CharA, Ret1));
    }

    [Fact]
    public void A5_FreshnessTransitions()
    {
        var cache = new RetainerInventoryCache();
        Assert.Equal(RetainerFreshnessKind.NeverScanned, cache.GetFreshness(CharA, Ret1).Kind);

        Capture(cache, CharA, Ret1, Nq(5, 1));
        Assert.Equal(RetainerFreshnessKind.VerifiedThisSession, cache.GetFreshness(CharA, Ret1).Kind);

        // Session restart: the data is reloaded from disk and is only "last seen".
        var json = RetainerInventoryStore.Serialize(CharA, cache.GetSnapshots(CharA));
        var restarted = new RetainerInventoryCache();
        var load = RetainerInventoryStore.Parse(json);
        restarted.LoadSnapshots(load.OwnerContentId, load.Snapshots);

        var freshness = restarted.GetFreshness(CharA, Ret1);
        Assert.Equal(RetainerFreshnessKind.LastSeen, freshness.Kind);
        Assert.Equal(T0, freshness.CapturedAtUtc);

        cache.ResetSessionVerification();
        Assert.Equal(RetainerFreshnessKind.LastSeen, cache.GetFreshness(CharA, Ret1).Kind);
    }

    [Fact]
    public void LoadedSnapshotDoesNotOverwriteLiveCapture()
    {
        var cache = new RetainerInventoryCache();
        Capture(cache, CharA, Ret1, Nq(5, 10));

        cache.LoadSnapshots(CharA, [new RetainerSnapshot(Ret1, T0.AddDays(-1), new System.Collections.Generic.Dictionary<uint, RetainerItemCounts> { [5] = new(99, 0) })]);

        Assert.Equal(10, cache.GetSnapshot(CharA, Ret1)!.GetCounts(5).Total);
        Assert.Equal(RetainerFreshnessKind.VerifiedThisSession, cache.GetFreshness(CharA, Ret1).Kind);
    }

    [Fact]
    public void A6_JsonRoundTripPreservesCountsTimestampsAndVersion()
    {
        var cache = new RetainerInventoryCache();
        Capture(cache, CharA, Ret1, Nq(5, 10), Hq(5, 4), Nq(5, 2), Nq(6, 1));
        Capture(cache, CharA, Ret2);

        var json = RetainerInventoryStore.Serialize(CharA, cache.GetSnapshots(CharA));
        var load = RetainerInventoryStore.Parse(json);

        Assert.Equal(RetainerInventoryLoadStatus.Ok, load.Status);
        Assert.Equal(CharA, load.OwnerContentId);
        Assert.Equal(2, load.Snapshots.Count);
        var first = load.Snapshots.Single(s => s.RetainerId == Ret1);
        Assert.Equal(new RetainerItemCounts(12, 4), first.GetCounts(5));
        Assert.Equal(new RetainerItemCounts(1, 0), first.GetCounts(6));
        Assert.Equal(T0, first.CapturedAtUtc);
        Assert.Contains($"\"Version\": {RetainerInventoryStore.CurrentVersion}", json);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void A7_EmptyContentLoadsAsNeverScanned(string? json)
        => Assert.Equal(RetainerInventoryLoadStatus.Empty, RetainerInventoryStore.Parse(json).Status);

    [Theory]
    [InlineData("{\"Version\":1,\"OwnerContentId\":100,\"Retainers\":[{\"RetainerId\":1")]
    [InlineData("not json at all")]
    [InlineData("[1,2,3]")]
    [InlineData("{\"Version\":0,\"OwnerContentId\":100}")]
    [InlineData("{\"Version\":1}")]
    public void A7_CorruptContentLoadsAsNeverScannedWithoutThrowing(string json)
    {
        var load = RetainerInventoryStore.Parse(json);
        Assert.Equal(RetainerInventoryLoadStatus.Corrupt, load.Status);
        Assert.Empty(load.Snapshots);
    }

    [Fact]
    public void A7_NewerVersionIsIgnored()
    {
        var load = RetainerInventoryStore.Parse("{\"Version\":99,\"OwnerContentId\":100,\"Retainers\":[]}");
        Assert.Equal(RetainerInventoryLoadStatus.NewerVersion, load.Status);
        Assert.Empty(load.Snapshots);
    }

    [Fact]
    public void A7_BadEntriesAreSkippedNotFatal()
    {
        var load = RetainerInventoryStore.Parse(
            "{\"Version\":1,\"OwnerContentId\":100,\"Retainers\":[{\"RetainerId\":0,\"Items\":[]},"
            + "{\"RetainerId\":5,\"CapturedAtUtc\":\"2026-12-19T10:00:00Z\",\"Items\":[{\"ItemId\":0,\"NQ\":1,\"HQ\":0},{\"ItemId\":7,\"NQ\":-1,\"HQ\":0},{\"ItemId\":8,\"NQ\":2,\"HQ\":1}]}]}");

        Assert.Equal(RetainerInventoryLoadStatus.Ok, load.Status);
        var snapshot = Assert.Single(load.Snapshots);
        Assert.Equal(new RetainerItemCounts(2, 1), Assert.Single(snapshot.Items).Value);
    }

    [Fact]
    public void A7_LoadMissingFileReportsMissingAndDoesNotCreateIt()
    {
        var path = Path.Combine(Path.GetTempPath(), "gbe-retainer-" + Guid.NewGuid() + ".json");
        Assert.Equal(RetainerInventoryLoadStatus.Missing, RetainerInventoryStore.Load(path).Status);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void A7_LoadingCorruptFileLeavesItUntouched()
    {
        var path = Path.Combine(Path.GetTempPath(), "gbe-retainer-" + Guid.NewGuid() + ".json");
        try
        {
            File.WriteAllText(path, "{ truncated");
            Assert.Equal(RetainerInventoryLoadStatus.Corrupt, RetainerInventoryStore.Load(path).Status);
            Assert.Equal("{ truncated", File.ReadAllText(path));
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void A8_InterruptedWriteLeavesPreviousFileLoadable()
    {
        var directory = Path.Combine(Path.GetTempPath(), "gbe-retainer-" + Guid.NewGuid());
        var path = Path.Combine(directory, RetainerInventoryStore.FileName(CharA));
        try
        {
            var cache = new RetainerInventoryCache();
            Capture(cache, CharA, Ret1, Nq(5, 10));
            Assert.True(RetainerInventoryStore.TrySave(path, RetainerInventoryStore.Serialize(CharA, cache.GetSnapshots(CharA))));

            Capture(cache, CharA, Ret1, Nq(5, 99));
            var ok = RetainerInventoryStore.TrySave(
                path,
                RetainerInventoryStore.Serialize(CharA, cache.GetSnapshots(CharA)),
                (temp, _) =>
                {
                    File.WriteAllText(temp, "{ partial");
                    throw new IOException("disk full");
                });

            Assert.False(ok);
            var load = RetainerInventoryStore.Load(path);
            Assert.Equal(RetainerInventoryLoadStatus.Ok, load.Status);
            Assert.Equal(10, load.Snapshots.Single().GetCounts(5).Total);
            Assert.False(File.Exists(path + ".tmp"));
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A8_SuccessfulSaveReplacesTheFile()
    {
        var directory = Path.Combine(Path.GetTempPath(), "gbe-retainer-" + Guid.NewGuid());
        var path = Path.Combine(directory, RetainerInventoryStore.FileName(CharA));
        try
        {
            var cache = new RetainerInventoryCache();
            Capture(cache, CharA, Ret1, Nq(5, 10));
            RetainerInventoryStore.TrySave(path, RetainerInventoryStore.Serialize(CharA, cache.GetSnapshots(CharA)));
            Capture(cache, CharA, Ret1, Nq(5, 99));
            Assert.True(RetainerInventoryStore.TrySave(path, RetainerInventoryStore.Serialize(CharA, cache.GetSnapshots(CharA))));

            Assert.Equal(99, RetainerInventoryStore.Load(path).Snapshots.Single().GetCounts(5).Total);
        }
        finally
        {
            if (Directory.Exists(directory))
                Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void A9_PerItemCountsSumAcrossPagesAndCrystalsAndHqNeverExceedsTotal()
    {
        var cache = new RetainerInventoryCache();
        // Same item split across several pages/stacks, plus crystals and an ignored empty slot.
        Capture(cache, CharA, Ret1, Nq(5, 99), Nq(5, 50), Hq(5, 20), Hq(5, 5), Nq(8, 2885), new RetainerSlot(0, 5, false), Nq(9, 0));

        var snapshot = cache.GetSnapshot(CharA, Ret1)!;
        var counts = snapshot.GetCounts(5);
        Assert.Equal(new RetainerItemCounts(149, 25), counts);
        Assert.Equal(174, counts.Total);
        Assert.True(counts.HQ <= counts.Total);
        Assert.Equal(2885, snapshot.GetCounts(8).Total);
        Assert.Equal(2, snapshot.Items.Count);
    }
}
