using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private FishingLogAddon? _nativeFishingLog;
    private bool _openNativeFishingLogRequested;
    private readonly NativeLogVisibility _fishingLogVisibility = new();

    private FishingLogAddon NativeFishingLog
        => _nativeFishingLog ??= RegisterNativeWindow(new FishingLogAddon());

    internal void RequestNativeFishingLog()
        => _openNativeFishingLogRequested = true;

    private void UpdateNativeFishingLog()
    {
        if (NativeLogUnavailable != null)
        {
            _openNativeFishingLogRequested = false;
            _fishingLogVisibility.Reset();
            return;
        }

        var log = NativeFishingLog;
        if (_openNativeFishingLogRequested)
        {
            _openNativeFishingLogRequested = false;
            log.Open();
        }

        // Reopen after a zoning or confirmation dialog, like the other logs.
        if (_fishingLogVisibility.ShouldReopen(log.IsOpen, log.HasNativeInstance))
        {
            log.Open();
        }
    }
}
