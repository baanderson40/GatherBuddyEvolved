using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Gui;

namespace GatherBuddy;

public partial class GatherBuddy
{
    private AutoGatherAddon? _nativeAutoGather;
    private readonly NativeLogVisibility _autoGatherVisibility = new();

    private AutoGatherAddon NativeAutoGather
        => _nativeAutoGather ??= new AutoGatherAddon();

    // Opened from the AutoGather page of Navigation. False falls back to the ImGui page.
    private bool TryOpenNativeAutoGather()
    {
        if (NativeLogUnavailable != null)
        {
            return false;
        }

        var window = NativeAutoGather;
        if (!window.IsOpen)
        {
            window.Open();
        }

        return true;
    }

    // Vulcan's Start Gather and other handoffs show their list here instead of on the ImGui page.
    private bool TryShowNativeAutoGather(AutoGatherList list)
    {
        if (!TryOpenNativeAutoGather())
        {
            return false;
        }

        AutoGatherAddon.RequestSelect(list);
        return true;
    }

    // Reopens after a zoning or dialog it was open for, like the logs.
    private void UpdateNativeAutoGather()
    {
        AutoGatherAddon.Handoff ??= TryShowNativeAutoGather;
        if (NativeLogUnavailable != null)
        {
            _autoGatherVisibility.Reset();
            return;
        }

        if (_nativeAutoGather is not { } window)
        {
            return;
        }

        if (_autoGatherVisibility.ShouldReopen(window.IsOpen, window.HasNativeInstance))
        {
            window.Open();
        }
    }
}
