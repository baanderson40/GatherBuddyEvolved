using Dalamud.Interface;
using RebornMaterial;

namespace GatherBuddy.Gui;

public partial class Interface
{
    private void DrawNativePage()
    {
        var unavailable = _plugin.NativeGatheringLogUnavailable;
        if (M3Widgets.Button("##open_native_gathering_log", "Open Gathering Log Evolved", M3ButtonStyle.Filled,
                FontAwesomeIcon.WindowMaximize, enabled: unavailable == null, tooltip: unavailable))
        {
            _plugin.RequestNativeGatheringLog();
        }

        if (unavailable != null)
        {
            M3Text.Draw(unavailable, M3TextStyle.Muted);
        }
    }

    internal void ToggleGatherables()
    {
        if (!IsMinimized && CloseGatherables())
        {
            return;
        }

        Open(ItemsPageId);
    }

    internal bool CloseGatherables()
    {
        if (!IsOpen || CurrentPage?.Id != ItemsPageId)
        {
            return false;
        }

        IsOpen = false;
        return true;
    }
}
