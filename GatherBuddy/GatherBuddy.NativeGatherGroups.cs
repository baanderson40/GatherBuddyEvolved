using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private GatherGroupsAddon? _nativeGatherGroups;
    private readonly NativeLogVisibility _gatherGroupsVisibility = new();

    private GatherGroupsAddon NativeGatherGroups
        => _nativeGatherGroups ??= new GatherGroupsAddon(GatherGroupManager, AlarmManager, GatherWindowManager, AutoGatherListsManager);

    // Opened from the GatherGroups page of Navigation. False falls back to the ImGui page.
    private bool TryOpenNativeGatherGroups()
    {
        if (NativeLogUnavailable != null)
        {
            return false;
        }

        var window = NativeGatherGroups;
        if (!window.IsOpen)
        {
            window.Open();
        }

        return true;
    }

    // Reopens after a zoning or dialog it was open for, like the logs.
    private void UpdateNativeGatherGroups()
    {
        if (NativeLogUnavailable != null)
        {
            _gatherGroupsVisibility.Reset();
            return;
        }

        if (_nativeGatherGroups is not { } window)
        {
            return;
        }

        if (_gatherGroupsVisibility.ShouldReopen(window.IsOpen, window.HasNativeInstance))
        {
            window.Open();
        }
    }
}
