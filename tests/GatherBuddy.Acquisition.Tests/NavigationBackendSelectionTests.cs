using GatherBuddy.Plugin.Navigation;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class NavigationBackendSelectionTests
{
    private static readonly NavigationProviderAvailability All = new(true, true, true);

    [Fact]
    public void AutoKeepsPreMigrationOrderAndNeverPicksMappingTheRealm()
    {
        Assert.Equal(NavBackend.NavReborn, NavigationBackendSelector.Desired(NavigationBackendPreference.Auto, All));
        Assert.Equal(NavBackend.VNavmesh, NavigationBackendSelector.Desired(NavigationBackendPreference.Auto, new(false, true, true)));
        Assert.Equal(NavBackend.None, NavigationBackendSelector.Desired(NavigationBackendPreference.Auto, new(false, false, true)));
        Assert.Contains("MappingTheRealm explicitly",
            NavigationBackendSelector.UnavailableReason(NavigationBackendPreference.Auto, new(false, false, true)));
    }

    [Theory]
    [InlineData(NavigationBackendPreference.NavReborn, NavBackend.NavReborn)]
    [InlineData(NavigationBackendPreference.VNavmesh, NavBackend.VNavmesh)]
    [InlineData(NavigationBackendPreference.MappingTheRealm, NavBackend.MappingTheRealm)]
    public void ExplicitSelectionUsesOnlyThatProvider(NavigationBackendPreference preference, NavBackend expected)
    {
        Assert.Equal(expected, NavigationBackendSelector.Desired(preference, All));
        var onlyOthers = new NavigationProviderAvailability(
            expected != NavBackend.NavReborn, expected != NavBackend.VNavmesh, expected != NavBackend.MappingTheRealm, "MTR missing");
        var decision = NavigationBackendSelector.Decide(preference, onlyOthers, NavBackend.None, false);
        Assert.Equal(NavBackend.None, decision.Backend);
        Assert.NotNull(decision.UnavailableReason);
    }

    [Fact]
    public void MappingTheRealmProblemIsReportedVerbatim()
    {
        var availability = new NavigationProviderAvailability(true, true, false, "MappingTheRealm IPC version 0 is unsupported.");
        var decision = NavigationBackendSelector.Decide(NavigationBackendPreference.MappingTheRealm, availability, NavBackend.None, false);
        Assert.Equal(NavBackend.None, decision.Backend);
        Assert.Equal("MappingTheRealm IPC version 0 is unsupported.", decision.UnavailableReason);
    }

    [Fact]
    public void UnknownSavedValueResolvesToAuto()
    {
        Assert.Equal(NavigationBackendPreference.Auto, NavigationBackendSelector.Normalize((NavigationBackendPreference)99));
        Assert.Equal(NavBackend.NavReborn, NavigationBackendSelector.Desired((NavigationBackendPreference)99, All));
    }

    [Fact]
    public void SwitchIsDeferredWhileOwnedMovementIsActive()
    {
        var busy = NavigationBackendSelector.Decide(NavigationBackendPreference.MappingTheRealm, All, NavBackend.VNavmesh, currentBusy: true);
        Assert.Equal(NavBackend.VNavmesh, busy.Backend);
        Assert.Equal(NavBackend.MappingTheRealm, busy.Desired);
        Assert.True(busy.SwitchPending);

        var settled = NavigationBackendSelector.Decide(NavigationBackendPreference.MappingTheRealm, All, NavBackend.VNavmesh, currentBusy: false);
        Assert.Equal(NavBackend.MappingTheRealm, settled.Backend);
        Assert.False(settled.SwitchPending);
    }

    [Fact]
    public void UnloadedProviderCannotHoldASwitch()
    {
        var decision = NavigationBackendSelector.Decide(NavigationBackendPreference.VNavmesh, new(false, true, false),
            NavBackend.MappingTheRealm, currentBusy: true);
        Assert.Equal(NavBackend.VNavmesh, decision.Backend);
        Assert.False(decision.SwitchPending);
    }
}
