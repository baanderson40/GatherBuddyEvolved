using System.Numerics;
using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private NavigationAddon? _nativeNavigation;
    private bool _openNativeNavigationRequested;
    private readonly NativeLogVisibility _navigationVisibility = new();

    internal void RequestNativeNavigation()
        => _openNativeNavigationRequested = true;

    private void UpdateNativeNavigation()
    {
        if (NativeLogUnavailable != null)
        {
            _openNativeNavigationRequested = false;
            _navigationVisibility.Reset();
            return;
        }

        var navigation = _nativeNavigation ??= new NavigationAddon(TryGetNativeLogBounds,
            new NavigationAddon.NativePages(TryOpenNativePage, OpenNativePageId, MoveOpenNativePage));
        var hostRestorePending = _gatheringLogVisibility.RestorePending
            || _fishingLogVisibility.RestorePending;
        // Always observe, so a zoning or dialog is seen while a log is also waiting to come back.
        var visibilityReopen = _navigationVisibility.ShouldReopen(navigation.IsOpen, navigation.HasNativeInstance);
        UpdateNativePages(navigation, hostRestorePending || _navigationVisibility.RestorePending);
        navigation.Tick(hostRestorePending, visibilityReopen, ref _openNativeNavigationRequested);
    }
}
