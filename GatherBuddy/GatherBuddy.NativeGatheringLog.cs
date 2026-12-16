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
    private readonly NativeLogVisibility _gatheringLogVisibility = new();

    private GatheringLogAddon NativeGatheringLog
        => _nativeGatheringLog ??= RegisterNativeWindow(new GatheringLogAddon());

    internal string? NativeLogUnavailable
        => !_kamiToolKitReady ? "KamiToolKit is not ready."
            : !Dalamud.ClientState.IsLoggedIn ? "Log in to open a native log."
            : null;

    internal void RequestNativeGatheringLog()
        => _openNativeGatheringLogRequested = true;

    private unsafe void UpdateGatheringLog()
    {
        var useNative = Config.UseNativeGatherables;
        if (_openNativeGatheringLogRequested)
        {
            _openNativeGatheringLogRequested = false;
            if (NativeLogUnavailable == null)
            {
                NativeGatheringLog.Open();
            }
        }

        if (NativeLogUnavailable != null)
        {
            _gatheringLogVisibility.Reset();
        }
        else
        {
            var log = NativeGatheringLog;
            if (_gatheringLogVisibility.ShouldReopen(log.IsOpen, log.HasNativeInstance))
            {
                log.Open();
            }
        }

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

        var cancelRestore = _gatheringLogVisibility.RestorePending && _nativeGatheringLog is { IsOpen: false };
        _gatheringLogVisibility.Reset();
        if (!useNative)
        {
            Interface.ToggleGatherables();
        }
        else if (!cancelRestore && NativeLogUnavailable == null)
        {
            Interface.CloseGatherables();
            NativeGatheringLog.Toggle();
        }
    }

    private sealed class NativeLogVisibility
    {
        private bool _wasOpen;
        private long _restoreAt;

        public bool RestorePending { get; private set; }

        /// <summary>A zoning, dialog or event has the windows hidden, or the screen is not ready.</summary>
        public static unsafe bool Interrupted()
        {
            var confirmationVisible = GenericHelpers.TryGetAddonByName<AtkUnitBase>("SelectYesno", out var confirmation)
                && confirmation->IsVisible;
            return confirmationVisible || Functions.BetweenAreas() || Dalamud.Conditions[ConditionFlag.OccupiedInEvent]
                || Dalamud.Conditions[ConditionFlag.OccupiedInQuestEvent] || !GenericHelpers.IsScreenReady();
        }

        public void Reset()
        {
            _wasOpen = false;
            RestorePending = false;
        }

        public unsafe bool ShouldReopen(bool isOpen, bool hasNativeInstance)
        {
            var confirmationVisible = GenericHelpers.TryGetAddonByName<AtkUnitBase>("SelectYesno", out var confirmation)
                && confirmation->IsVisible;
            if (confirmationVisible || Functions.BetweenAreas()
                || Dalamud.Conditions[ConditionFlag.OccupiedInEvent]
                || Dalamud.Conditions[ConditionFlag.OccupiedInQuestEvent])
            {
                RestorePending |= _wasOpen || isOpen;
                // Allow loading to start after an accepted prompt disappears.
                _restoreAt = Environment.TickCount64 + 250;
                return false;
            }

            if (!GenericHelpers.IsScreenReady())
            {
                return false;
            }

            if (RestorePending && (Environment.TickCount64 < _restoreAt || (!isOpen && hasNativeInstance)))
            {
                return false;
            }

            var reopen = RestorePending && !isOpen;
            RestorePending = false;
            _wasOpen = isOpen || reopen;
            return reopen;
        }
    }
}
