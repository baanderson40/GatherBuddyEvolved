using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private FishingLogAddon? _nativeFishingLog;
    private readonly NativeLogVisibility _fishingLogVisibility = new();

    private FishingLogAddon NativeFishingLog
        => _nativeFishingLog ??= RegisterNativeWindow(new FishingLogAddon());

    private void UpdateNativeFishingLog()
    {
        if (NativeLogUnavailable != null)
        {
            _fishingLogVisibility.Reset();
            return;
        }

        var log = NativeFishingLog;
        // Reopen after a zoning or confirmation dialog, like the other logs.
        if (_fishingLogVisibility.ShouldReopen(log.IsOpen, log.HasNativeInstance))
        {
            log.Open();
        }
    }
}
