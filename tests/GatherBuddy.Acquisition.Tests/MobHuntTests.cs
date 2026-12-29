using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class MobHuntTests
{
    [Fact]
    public void LootTargetWaitsForCombatAndStopsOnlyOnce()
    {
        var run = new MobHuntRun(12, 4) { Accepted = true };
        Assert.False(run.ObserveInventory(3, inCombat: false));
        Assert.False(run.ObserveInventory(4, inCombat: true));
        Assert.True(run.StopWanted);
        Assert.True(run.ObserveInventory(4, inCombat: false));
        Assert.False(run.ObserveInventory(4, inCombat: false));
    }

    [Fact]
    public void CancellationDoesNotStopUnacceptedOrFinishedHunts()
    {
        var run = new MobHuntRun(12, 4) { StopWanted = true };
        Assert.False(run.ObserveInventory(0, inCombat: false));
        run.ObserveDone(13, true);
        Assert.Null(run.Completed);
        run.ObserveDone(12, false);
        Assert.False(run.Completed);
        Assert.False(run.ObserveInventory(0, inCombat: false));
    }

    [Fact]
    public void PriorityDefaultsAndCopiesAreStable()
    {
        var settings = new MobHuntSettings();
        Assert.False(settings.Enabled);
        Assert.Equal(new[] { MobDropSource.BicolorGemstones, MobDropSource.Hunter, MobDropSource.MarketBoard }, settings.Priority);
        settings.Priority = [MobDropSource.MarketBoard, (MobDropSource)99, MobDropSource.MarketBoard];
        Assert.Equal(new[] { MobDropSource.MarketBoard, MobDropSource.BicolorGemstones, MobDropSource.Hunter }, settings.Snapshot().Priority);
    }

    [Fact]
    public void ListOverridesRespectPolicyModeAndSnapshotThePriority()
    {
        var global = new MobHuntSettings { Enabled = true };
        var custom = new MobHuntSettings { Priority = [MobDropSource.MarketBoard] };

        Assert.True(MobHuntSettings.Resolve(VendorPurchaseOverrideMode.Custom, global, null).Enabled);
        Assert.False(MobHuntSettings.Resolve(VendorPurchaseOverrideMode.Disabled, global, global).Enabled);

        var captured = MobHuntSettings.Resolve(VendorPurchaseOverrideMode.Custom, global, custom);
        custom.Enabled = true;
        custom.Priority.Clear();
        Assert.False(captured.Enabled);
        Assert.Equal(MobDropSource.MarketBoard, captured.Priority[0]);
    }

    [Theory]
    [InlineData(false, 28, 36, 0, true)]     // finished short: wait and hunt again
    [InlineData(false, 36, 36, 0, false)]    // target met
    [InlineData(true, 28, 36, 0, false)]     // stopped (user, AutoRetainer, cancel)
    [InlineData(false, -1, 36, 0, false)]    // inventory unreadable
    [InlineData(false, 28, 36, 4, true)]
    [InlineData(false, 28, 36, 5, false)]    // five empty rounds in a row
    public void RespawnRestartPolicy(bool stopWanted, int have, int target, int barrenRounds, bool expected)
        => Assert.Equal(expected, MobHuntRespawn.ShouldRestart(stopWanted, have, target, barrenRounds));

    [Fact]
    public void AnyDropResetsTheEmptyRoundCount()
    {
        Assert.Equal(0, MobHuntRespawn.NextBarrenRounds(3, 1));
        Assert.Equal(4, MobHuntRespawn.NextBarrenRounds(3, 0));
        Assert.Equal(30_000, MobHuntRespawn.WaitMs);
    }
}
