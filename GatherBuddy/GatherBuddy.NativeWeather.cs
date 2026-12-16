using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private WeatherForecastAddon? _nativeWeather;
    private readonly NativeLogVisibility _weatherVisibility = new();

    private WeatherForecastAddon NativeWeather
        => _nativeWeather ??= new WeatherForecastAddon();

    // Opened from the Weather page of Navigation. False falls back to the ImGui page.
    private bool TryOpenNativeWeather()
    {
        if (NativeLogUnavailable != null)
        {
            return false;
        }

        var window = NativeWeather;
        if (!window.IsOpen)
        {
            window.Open();
        }

        return true;
    }

    // Reopens after a zoning or dialog it was open for, like the logs.
    private void UpdateNativeWeather()
    {
        if (NativeLogUnavailable != null)
        {
            _weatherVisibility.Reset();
            return;
        }

        if (_nativeWeather is not { } window)
        {
            return;
        }

        if (_weatherVisibility.ShouldReopen(window.IsOpen, window.HasNativeInstance))
        {
            window.Open();
        }
    }
}
