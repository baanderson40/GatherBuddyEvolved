using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private GatherWindowPresetsAddon? _nativeGatherWindowPresets;
    private readonly NativeLogVisibility _gatherWindowPresetsVisibility = new();

    private GatherWindowPresetsAddon NativeGatherWindowPresets
        => _nativeGatherWindowPresets ??= new GatherWindowPresetsAddon(GatherWindowManager, AlarmManager);

    // Opened from the GatherWindowPresets page of Navigation. False falls back to the ImGui page.
    private bool TryOpenNativeGatherWindowPresets()
    {
        if (NativeLogUnavailable != null)
        {
            return false;
        }

        var window = NativeGatherWindowPresets;
        if (!window.IsOpen)
        {
            window.Open();
        }

        return true;
    }

    // Reopens after a zoning or dialog it was open for, like the logs.
    private void UpdateNativeGatherWindowPresets()
    {
        if (NativeLogUnavailable != null)
        {
            _gatherWindowPresetsVisibility.Reset();
            return;
        }

        if (_nativeGatherWindowPresets is not { } window)
        {
            return;
        }

        if (_gatherWindowPresetsVisibility.ShouldReopen(window.IsOpen, window.HasNativeInstance))
        {
            window.Open();
        }
    }
}
