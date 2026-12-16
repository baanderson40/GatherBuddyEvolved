using System.Numerics;
using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private NavigationAddon? _nativeNavigation;
    private bool _openNativeNavigationRequested;

    internal void RequestNativeNavigation()
        => _openNativeNavigationRequested = true;

    private void UpdateNativeNavigation()
    {
        if (NativeLogUnavailable != null)
        {
            _openNativeNavigationRequested = false;
            return;
        }

        var navigation = _nativeNavigation ??= new NavigationAddon(TryGetNativeLogBounds,
            new NavigationAddon.NativePages(TryOpenNativePage, OpenNativePageId));
        var hostOpen = TryGetNativeLogBounds(out _, out _);
        navigation.Tick(hostOpen, ref _openNativeNavigationRequested);
    }

    // Gatherables has a native window; its page opens the Evolved Gathering Log. False falls back to the ImGui page.
    private bool TryOpenNativePage(string pageId)
        => pageId == Interface.ItemsPageId && NativeLogUnavailable == null
            && (_nativeGatheringLog?.IsOpen == true || GatheringLogAddon.Open());

    private string? OpenNativePageId()
        => _nativeGatheringLog?.IsOpen == true ? Interface.ItemsPageId : null;

    private bool TryGetNativeLogBounds(out Vector2 position, out Vector2 size)
    {
        if (_nativeCraftingLog?.TryGetHostBounds(out position, out size) == true
            || _nativeGatheringLog?.TryGetHostBounds(out position, out size) == true)
        {
            return true;
        }

        position = size = default;
        return false;
    }
}
