using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private AlarmsAddon? _nativeAlarms;
    private readonly NativeLogVisibility _alarmsVisibility = new();

    private AlarmsAddon NativeAlarms
        => _nativeAlarms ??= new AlarmsAddon(AlarmManager, GatherWindowManager);

    // Opened from the Alarms page of Navigation. False falls back to the ImGui page.
    private bool TryOpenNativeAlarms()
    {
        if (NativeLogUnavailable != null)
        {
            return false;
        }

        var window = NativeAlarms;
        if (!window.IsOpen)
        {
            window.Open();
        }

        return true;
    }

    // Reopens after a zoning or dialog it was open for, like the logs.
    private void UpdateNativeAlarms()
    {
        if (NativeLogUnavailable != null)
        {
            _alarmsVisibility.Reset();
            return;
        }

        if (_nativeAlarms is not { } window)
        {
            return;
        }

        if (_alarmsVisibility.ShouldReopen(window.IsOpen, window.HasNativeInstance))
        {
            window.Open();
        }
    }
}
