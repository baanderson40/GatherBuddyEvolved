using System;

namespace GatherBuddy.Plugin.Navigation;

/// <summary>Saved GBE-wide navigation preference (values are persisted; do not renumber). Auto uses MappingTheRealm, then NavReborn;
/// vnavmesh is an explicit choice only.</summary>
public enum NavigationBackendPreference
{
    Auto = 0,
    NavReborn = 1,
    VNavmesh = 2,
    MappingTheRealm = 3,
}

/// <summary>The provider that actually answers navigation calls.</summary>
public enum NavBackend
{
    None,
    NavReborn,
    VNavmesh,
    MappingTheRealm,
}

/// <summary>Provider presence as observed this tick. <paramref name="MappingTheRealmProblem"/> explains why MTR is unusable.</summary>
public readonly record struct NavigationProviderAvailability(
    bool NavReborn,
    bool VNavmesh,
    bool MappingTheRealm,
    string? MappingTheRealmProblem = null);

/// <param name="Backend">Provider to use now.</param>
/// <param name="Desired">Provider the preference asks for; differs from <paramref name="Backend"/> while a switch is deferred.</param>
/// <param name="SwitchPending">True when owned movement on the current provider must settle before switching.</param>
/// <param name="UnavailableReason">Why the requested provider cannot be used, or null.</param>
public readonly record struct NavigationBackendDecision(
    NavBackend Backend,
    NavBackend Desired,
    bool SwitchPending,
    string? UnavailableReason);

/// <summary>Pure selection rules. Explicit selections are strict: no silent fallback to another provider.</summary>
public static class NavigationBackendSelector
{
    public static NavigationBackendPreference Normalize(NavigationBackendPreference preference)
        => Enum.IsDefined(preference) ? preference : NavigationBackendPreference.Auto;

    public static bool IsAvailable(NavBackend backend, NavigationProviderAvailability availability)
        => backend switch
        {
            NavBackend.NavReborn       => availability.NavReborn,
            NavBackend.VNavmesh        => availability.VNavmesh,
            NavBackend.MappingTheRealm => availability.MappingTheRealm,
            _                          => false,
        };

    public static NavBackend Desired(NavigationBackendPreference preference, NavigationProviderAvailability availability)
        => Normalize(preference) switch
        {
            NavigationBackendPreference.NavReborn       => availability.NavReborn ? NavBackend.NavReborn : NavBackend.None,
            NavigationBackendPreference.VNavmesh        => availability.VNavmesh ? NavBackend.VNavmesh : NavBackend.None,
            NavigationBackendPreference.MappingTheRealm => availability.MappingTheRealm ? NavBackend.MappingTheRealm : NavBackend.None,
            _ => availability.MappingTheRealm ? NavBackend.MappingTheRealm
                : availability.NavReborn ? NavBackend.NavReborn
                : NavBackend.None,
        };

    public static string? UnavailableReason(NavigationBackendPreference preference, NavigationProviderAvailability availability)
        => Normalize(preference) switch
        {
            NavigationBackendPreference.NavReborn when !availability.NavReborn => "NavReborn is selected but not loaded.",
            NavigationBackendPreference.VNavmesh when !availability.VNavmesh => "vnavmesh is selected but not loaded.",
            NavigationBackendPreference.MappingTheRealm when !availability.MappingTheRealm
                => availability.MappingTheRealmProblem ?? "MappingTheRealm is selected but not loaded.",
            NavigationBackendPreference.Auto when !availability.MappingTheRealm && !availability.NavReborn
                => "No navigation plugin available. Auto uses MappingTheRealm, then NavReborn"
                 + (availability.MappingTheRealmProblem is { } problem ? $" ({problem})" : string.Empty)
                 + "; select vnavmesh explicitly to use it.",
            _ => null,
        };

    /// <summary>
    /// Owned work keeps its provider: while <paramref name="currentBusy"/> and the current provider is still loaded,
    /// a preference change is deferred. An unloaded provider cannot hold work, so the switch happens immediately.
    /// </summary>
    public static NavigationBackendDecision Decide(NavigationBackendPreference preference, NavigationProviderAvailability availability,
        NavBackend current, bool currentBusy)
    {
        var desired = Desired(preference, availability);
        var reason  = desired == NavBackend.None ? UnavailableReason(preference, availability) : null;
        if (desired != current && current != NavBackend.None && currentBusy && IsAvailable(current, availability))
            return new NavigationBackendDecision(current, desired, true, reason);
        return new NavigationBackendDecision(desired, desired, false, reason);
    }

    public static string DisplayName(NavBackend backend)
        => backend switch
        {
            NavBackend.NavReborn       => "NavReborn",
            NavBackend.VNavmesh        => "vnavmesh",
            NavBackend.MappingTheRealm => "MappingTheRealm",
            _                          => "None",
        };

    public static string DisplayName(NavigationBackendPreference preference)
        => Normalize(preference) switch
        {
            NavigationBackendPreference.NavReborn       => "NavReborn",
            NavigationBackendPreference.VNavmesh        => "vnavmesh",
            NavigationBackendPreference.MappingTheRealm => "MappingTheRealm",
            _                                           => "Auto (MappingTheRealm, then NavReborn)",
        };

    /// <summary>Order shown in the settings combo: Auto, then the Auto order, then the explicit-only provider.</summary>
    public static readonly NavigationBackendPreference[] DisplayOrder =
    [
        NavigationBackendPreference.Auto,
        NavigationBackendPreference.MappingTheRealm,
        NavigationBackendPreference.NavReborn,
        NavigationBackendPreference.VNavmesh,
    ];
}
