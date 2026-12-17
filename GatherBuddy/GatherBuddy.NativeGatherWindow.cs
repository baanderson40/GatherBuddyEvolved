using System;
using GatherBuddy.Gui;
using GatherBuddy.Plugin;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private GatherWindowAddon? _nativeGatherWindow;
    private bool _gatherWindowWasOpen;
    private bool _gatherWindowClosedByUs;
    private long _gatherWindowNextCheck;
    private long _gatherWindowNextToggle;

    private GatherWindowAddon NativeGatherWindow
        => _nativeGatherWindow ??= new GatherWindowAddon(GatherWindowManager);

    // The native Gather Window, when it is the one in use. The settings decide whether it is up: the toggle and hotkey, holding
    // a key, being in a duty, and having something to show. Hiding it for those never turns the saved setting off; closing
    // it with its own close button does.
    private void UpdateNativeGatherWindow()
    {
        if (!Config.UseNativeGatherWindow || NativeLogUnavailable != null)
        {
            if (_nativeGatherWindow is { IsOpen: true } open)
            {
                _gatherWindowClosedByUs = true;
                open.Close();
            }

            _gatherWindowWasOpen = false;
            return;
        }

        var now = Environment.TickCount64;
        if (now >= _gatherWindowNextToggle && Functions.CheckKeyState(Config.GatherWindowHotkey, false))
        {
            _gatherWindowNextToggle = now + 500;
            Config.ShowGatherWindow = !Config.ShowGatherWindow;
            Config.Save();
        }

        var window = NativeGatherWindow;
        var open2 = window.IsOpen;
        // It was up and is not, and we did not close it: the player used its close button.
        if (_gatherWindowWasOpen && !open2 && !window.HasNativeInstance && !_gatherWindowClosedByUs)
        {
            Config.ShowGatherWindow = false;
            Config.Save();
        }

        if (!open2)
        {
            _gatherWindowClosedByUs = false;
        }

        if (now >= _gatherWindowNextCheck || open2 != _gatherWindowWasOpen)
        {
            _gatherWindowNextCheck = now + 500;
            var shouldShow = Config.ShowGatherWindow && window.Refresh();
            if (shouldShow && !open2 && !window.HasNativeInstance)
            {
                window.Open();
            }
            else if (!shouldShow && open2)
            {
                _gatherWindowClosedByUs = true;
                window.Close();
            }
        }

        _gatherWindowWasOpen = window.IsOpen;
    }
}
