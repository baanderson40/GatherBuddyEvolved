using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private LocationsAddon? _nativeLocations;
    private readonly NativeLogVisibility _locationsVisibility = new();

    private LocationsAddon NativeLocations
        => _nativeLocations ??= new LocationsAddon(LocationManager);

    // Opened from the Locations page of Navigation. False falls back to the ImGui page.
    private bool TryOpenNativeLocations()
    {
        if (NativeLogUnavailable != null)
        {
            return false;
        }

        var window = NativeLocations;
        if (!window.IsOpen)
        {
            window.Open();
        }

        return true;
    }

    // Reopens after a zoning or dialog it was open for, like the logs.
    private void UpdateNativeLocations()
    {
        if (NativeLogUnavailable != null)
        {
            _locationsVisibility.Reset();
            return;
        }

        if (_nativeLocations is not { } window)
        {
            return;
        }

        if (_locationsVisibility.ShouldReopen(window.IsOpen, window.HasNativeInstance))
        {
            window.Open();
        }
    }
}
