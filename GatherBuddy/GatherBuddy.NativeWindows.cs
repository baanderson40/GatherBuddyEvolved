using System;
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
            || _nativeWeather?.HasNativeInstance == true || _nativeLocations?.HasNativeInstance == true
            || _nativeAutoGather?.HasNativeInstance == true || _nativeAlarms?.HasNativeInstance == true
            || _nativeGatherGroups?.HasNativeInstance == true || _nativeGatherWindowPresets?.HasNativeInstance == true
            || _nativeGatherWindow?.HasNativeInstance == true;

    private void CloseNativeWindowsForUnload()
    {
        foreach (var window in _nativeWindows)
        {
            window.CloseForUnload();
        }

        _nativeNavigation?.CloseForUnload();
        _nativeWeather?.CloseForUnload();
        _nativeLocations?.CloseForUnload();
        _nativeAutoGather?.CloseForUnload();
        _nativeAlarms?.CloseForUnload();
        _nativeGatherGroups?.CloseForUnload();
        _nativeGatherWindowPresets?.CloseForUnload();
        _nativeGatherWindow?.CloseForUnload();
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
        _nativeLocations?.Dispose();
        _nativeLocations = null;
        _nativeAutoGather?.Dispose();
        _nativeAutoGather = null;
        _nativeAlarms?.Dispose();
        _nativeAlarms = null;
        _nativeGatherGroups?.Dispose();
        _nativeGatherGroups = null;
        _nativeGatherWindowPresets?.Dispose();
        _nativeGatherWindowPresets = null;
        _nativeGatherWindow?.Dispose();
        _nativeGatherWindow = null;
        AutoGatherAddon.Handoff = null;
    }

    // The active page; the navigation window docks to it.
    private bool TryGetNativeLogBounds(out Vector2 position, out Vector2 size)
    {
        if (_activePage != null && TryGetPageBounds(_activePage, out position, out size))
        {
            return true;
        }

        foreach (var page in NativePageList())
        {
            if (TryGetPageBounds(page, out position, out size))
            {
                return true;
            }
        }

        position = size = default;
        return false;
    }

    // The native pages: every stock-hosted log and the Weather window. Only one is open at a time, beside Navigation.
    private object? _activePage;
    private object? _lastPage;
    private Vector2 _pagePosition;
    private bool _hasPagePosition;
    private List<object> _openPages = [];
    private bool _pairHadPage;
    private bool _navigationWasOpen;
    private bool _pairClosing;
    private bool _autoOpenedPage;

    private IEnumerable<object> NativePageList()
    {
        foreach (var window in _nativeWindows)
        {
            // Crafting has its own Navigation, from Vulcan, so it is not part of this pair.
            if (window is not CraftingLogAddon)
            {
                yield return window;
            }
        }

        if (_nativeWeather != null)
        {
            yield return _nativeWeather;
        }

        if (_nativeLocations != null)
        {
            yield return _nativeLocations;
        }

        if (_nativeAutoGather != null)
        {
            yield return _nativeAutoGather;
        }

        if (_nativeAlarms != null)
        {
            yield return _nativeAlarms;
        }

        if (_nativeGatherGroups != null)
        {
            yield return _nativeGatherGroups;
        }

        if (_nativeGatherWindowPresets != null)
        {
            yield return _nativeGatherWindowPresets;
        }
    }

    private static bool IsPageOpen(object page)
        => page is StockWindowHost host ? host.IsOpen : page is IDockedPage docked && docked.IsOpen;

    private static void ClosePage(object page)
    {
        if (page is StockWindowHost host)
        {
            host.Close();
        }
        else if (page is IDockedPage docked)
        {
            docked.Close();
        }
    }

    private static bool TryGetPageBounds(object page, out Vector2 position, out Vector2 size)
    {
        position = size = default;
        return page is StockWindowHost host ? host.TryGetHostBounds(out position, out size)
            : page is IDockedPage docked && docked.TryGetBounds(out position, out size);
    }

    private static void MovePage(object page, Vector2 position)
    {
        if (page is StockWindowHost host)
        {
            host.MoveTo(position);
        }
        else if (page is IDockedPage docked)
        {
            docked.MoveTo(position);
        }
    }

    private static string? PageId(object page)
        => page is StockWindowHost host ? host.NavigationPageId : (page as IDockedPage)?.NavigationPageId;

    // Kept after the pair closes, in memory and in the configuration, so it opens where it was left.
    private void SavePagePosition()
    {
        if (_hasPagePosition && Config.NativePagePosition != _pagePosition)
        {
            Config.NativePagePosition = _pagePosition;
            Config.Save();
        }
    }

    // Navigation drags the page along.
    private void MoveOpenNativePage(Vector2 position)
    {
        if (_activePage != null && IsPageOpen(_activePage))
        {
            MovePage(_activePage, position);
        }
    }

    /// <summary>
    /// Navigation and one page are a pair. A page that opens (from Navigation, a hotkey or the Tools tab) becomes the
    /// active one at the pair's position and the others close; Navigation opens with it. Closing either window closes the
    /// pair, unless a zoning, dialog or crafting has them hidden.
    /// </summary>
    private void UpdateNativePages(NavigationAddon navigation, bool restorePending)
    {
        var guard = restorePending || NativeLogVisibility.Interrupted();
        var navigationOpen = navigation.IsOpen;
        var open = NativePageList().Where(IsPageOpen).ToList();

        if (_navigationWasOpen && !navigationOpen && !guard)
        {
            _pairClosing = true;
        }

        _navigationWasOpen = navigationOpen;
        if (!navigationOpen && !navigation.HasNativeInstance && open.Count == 0 && !_pairHadPage)
        {
            _autoOpenedPage = false;
        }

        if (_pairClosing)
        {
            foreach (var page in open)
            {
                ClosePage(page);
            }

            if (open.Count == 0)
            {
                _pairClosing = false;
                _pairHadPage = false;
                _autoOpenedPage = false;
                _activePage = null;
                SavePagePosition();
            }

            _openPages = open;
            return;
        }

        if (open.Count > 0)
        {
            var added = open.Where(page => !_openPages.Contains(page)).ToList();
            if (added.Count > 0)
            {
                var next = added[^1];
                if (!_hasPagePosition && Config.NativePagePosition is { } saved)
                {
                    _pagePosition = saved;
                    _hasPagePosition = true;
                }

                // A page opens where the pair was last, whether another page was showing or the pair was closed.
                if (_hasPagePosition && (_activePage == null || next != _activePage))
                {
                    MovePage(next, _pagePosition);
                }

                _activePage = next;
            }
            else if (_activePage == null || !open.Contains(_activePage))
            {
                _activePage = open[0];
            }

            foreach (var page in open)
            {
                if (page != _activePage)
                {
                    ClosePage(page);
                }
            }

            _lastPage = _activePage;
            _pairHadPage = true;
            if (TryGetPageBounds(_activePage, out var position, out _))
            {
                _pagePosition = position;
                _hasPagePosition = true;
            }

            if (!navigationOpen && !navigation.HasNativeInstance)
            {
                _openNativeNavigationRequested = true;
            }
        }
        else if (_pairHadPage)
        {
            // The log closed: Navigation closes with it, unless it is only hidden for now or about to come back.
            if (!guard)
            {
                _pairHadPage = false;
                _autoOpenedPage = false;
                _activePage = null;
                SavePagePosition();
                _navigationWasOpen = false;
                if (navigationOpen)
                {
                    navigation.Close();
                }
            }
        }
        else if (navigationOpen && !guard && !_autoOpenedPage && NativeLogUnavailable == null)
        {
            // Navigation opened on its own: bring up the page it was last beside.
            _autoOpenedPage = true;
            if ((_lastPage ?? NativeGatheringLog) is StockWindowHost host)
            {
                host.Open();
            }
            else if (_lastPage is WeatherForecastAddon)
            {
                TryOpenNativeWeather();
            }
            else if (_lastPage is LocationsAddon)
            {
                TryOpenNativeLocations();
            }
            else if (_lastPage is AutoGatherAddon)
            {
                TryOpenNativeAutoGather();
            }
            else if (_lastPage is AlarmsAddon)
            {
                TryOpenNativeAlarms();
            }
            else if (_lastPage is GatherGroupsAddon)
            {
                TryOpenNativeGatherGroups();
            }
            else if (_lastPage is GatherWindowPresetsAddon)
            {
                TryOpenNativeGatherWindowPresets();
            }
        }

        _openPages = open;
    }

    // A navigation page with a native window opens it; false falls back to the ImGui page.
    private bool TryOpenNativePage(string pageId)
    {
        if (pageId == WeatherForecastAddon.PageId)
        {
            return TryOpenNativeWeather();
        }

        if (pageId == LocationsAddon.PageId)
        {
            return TryOpenNativeLocations();
        }

        if (pageId == AutoGatherAddon.PageId)
        {
            return TryOpenNativeAutoGather();
        }

        if (pageId == AlarmsAddon.PageId)
        {
            return TryOpenNativeAlarms();
        }

        if (pageId == GatherGroupsAddon.PageId)
        {
            return TryOpenNativeGatherGroups();
        }

        if (pageId == GatherWindowPresetsAddon.PageId)
        {
            return TryOpenNativeGatherWindowPresets();
        }

        var window = _nativeWindows.Find(entry => entry.NavigationPageId == pageId);
        return window != null && NativeLogUnavailable == null && (window.IsOpen || window.Open());
    }

    private string? OpenNativePageId()
        => _activePage != null && IsPageOpen(_activePage) ? PageId(_activePage)
            : NativePageList().Where(IsPageOpen).Select(PageId).FirstOrDefault(id => id != null);
}
