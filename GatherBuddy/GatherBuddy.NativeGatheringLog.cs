using System;
using Dalamud.Game.ClientState.Conditions;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Gui;
using GatherBuddy.Plugin;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private GatheringLogAddon? _nativeGatheringLog;
    private bool _openNativeGatheringLogRequested;
    private bool _gatherablesKeyDown;
    private bool _gatherablesImGuiTextInput;
    private bool _previousNativeGatherables;
    private bool _nativeGatheringLogWasOpen;
    private bool _restoreNativeGatheringLogAfterHide;
    private long _nativeGatheringLogRestoreAt;

    internal string? NativeGatheringLogUnavailable
        => !_kamiToolKitReady ? "KamiToolKit is not ready."
            : !Dalamud.ClientState.IsLoggedIn ? "Log in to open Gathering Log Evolved."
            : null;

    internal void RequestNativeGatheringLog()
        => _openNativeGatheringLogRequested = true;

    private unsafe void UpdateGatheringLog()
    {
        var useNative = Config.UseNativeGatherables;
        if (_previousNativeGatherables && !useNative)
        {
            _nativeGatheringLogWasOpen = false;
            _restoreNativeGatheringLogAfterHide = false;
            _nativeGatheringLog?.Close();
        }

        _previousNativeGatherables = useNative;
        if (_openNativeGatheringLogRequested)
        {
            _openNativeGatheringLogRequested = false;
            if (NativeGatheringLogUnavailable == null)
            {
                (_nativeGatheringLog ??= new GatheringLogAddon()).Open();
            }
        }

        RestoreGatheringLogAfterHide();

        var keyDown = Functions.CheckKeyState(Config.GatherablesHotkey, false);
        var pressed = keyDown && !_gatherablesKeyDown;
        _gatherablesKeyDown = keyDown;
        if (!pressed || _gatherablesImGuiTextInput || !Dalamud.ClientState.IsLoggedIn)
        {
            return;
        }

        var atk = RaptureAtkModule.Instance();
        if (atk == null || atk->IsTextInputActive())
        {
            return;
        }

        _nativeGatheringLogWasOpen = false;
        var cancelRestore = _restoreNativeGatheringLogAfterHide && _nativeGatheringLog is { IsOpen: false };
        _restoreNativeGatheringLogAfterHide = false;
        if (!useNative)
        {
            _nativeGatheringLog?.Close();
            Interface.ToggleGatherables();
        }
        else if (!cancelRestore && NativeGatheringLogUnavailable == null)
        {
            Interface.CloseGatherables();
            (_nativeGatheringLog ??= new GatheringLogAddon()).Toggle();
        }
    }

    private unsafe void RestoreGatheringLogAfterHide()
    {
        if (_nativeGatheringLog is not { } log || NativeGatheringLogUnavailable != null)
        {
            _nativeGatheringLogWasOpen = false;
            _restoreNativeGatheringLogAfterHide = false;
            return;
        }

        var confirmationVisible = GenericHelpers.TryGetAddonByName<AtkUnitBase>("SelectYesno", out var confirmation)
            && confirmation->IsVisible;
        if (confirmationVisible || Functions.BetweenAreas()
            || Dalamud.Conditions[ConditionFlag.OccupiedInEvent]
            || Dalamud.Conditions[ConditionFlag.OccupiedInQuestEvent])
        {
            _restoreNativeGatheringLogAfterHide |= _nativeGatheringLogWasOpen || log.IsOpen;
            // Allow the loading state to start after an accepted prompt disappears.
            _nativeGatheringLogRestoreAt = Environment.TickCount64 + 250;
            return;
        }

        if (!GenericHelpers.IsScreenReady())
        {
            return;
        }

        if (_restoreNativeGatheringLogAfterHide)
        {
            if (Environment.TickCount64 < _nativeGatheringLogRestoreAt || (!log.IsOpen && log.HasNativeInstance))
            {
                return;
            }

            _restoreNativeGatheringLogAfterHide = false;
            if (!log.IsOpen)
            {
                log.ReopenAfterHide();
            }
        }

        _nativeGatheringLogWasOpen = log.IsOpen;
    }
}
