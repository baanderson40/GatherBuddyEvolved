using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    // Every Evolved log hosted in a stock window. Unload, bounds and navigation loop over this list.
    private readonly List<StockWindowHost> _nativeWindows = [];

    private T RegisterNativeWindow<T>(T window) where T : StockWindowHost
    {
        _nativeWindows.Add(window);
        window.Start();
        return window;
    }

    private bool HasActiveNativeLog()
        => _nativeWindows.Any(window => window.HasNativeInstance) || _nativeNavigation?.HasNativeInstance == true
            || _nativeWeather?.HasNativeInstance == true;

    private void CloseNativeWindowsForUnload()
    {
        foreach (var window in _nativeWindows)
        {
            window.CloseForUnload();
        }

        _nativeNavigation?.CloseForUnload();
        _nativeWeather?.CloseForUnload();
    }

    private void DisposeNativeWindows()
    {
        foreach (var window in _nativeWindows)
        {
            window.Dispose();
        }

        _nativeWindows.Clear();
        _nativeNavigation?.Dispose();
        _nativeNavigation = null;
        _nativeWeather?.Dispose();
        _nativeWeather = null;
    }

    // The first open Evolved log; the navigation window docks to it.
    private bool TryGetNativeLogBounds(out Vector2 position, out Vector2 size)
    {
        foreach (var window in _nativeWindows)
        {
            if (window.TryGetHostBounds(out position, out size))
            {
                return true;
            }
        }

        position = size = default;
        return false;
    }

    // A navigation page with a native window opens it; false falls back to the ImGui page.
    private bool TryOpenNativePage(string pageId)
    {
        if (pageId == WeatherForecastAddon.PageId)
        {
            return TryOpenNativeWeather();
        }

        var window = _nativeWindows.Find(entry => entry.NavigationPageId == pageId);
        return window != null && NativeLogUnavailable == null && (window.IsOpen || window.Open());
    }

    private string? OpenNativePageId()
        => _nativeWindows.Find(window => window.IsOpen && window.NavigationPageId != null)?.NavigationPageId
            ?? (_nativeWeather?.IsOpen == true ? WeatherForecastAddon.PageId : null);
}
