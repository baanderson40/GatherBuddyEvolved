using Dalamud.Interface;
using RebornMaterial;

namespace GatherBuddy.Gui;

public partial class Interface
{
    private void DrawNativePage()
    {
        var unavailable = _plugin.NativeLogUnavailable;
        if (M3Widgets.Button("##open_native_gathering_log", "Open Gathering Log Evolved", M3ButtonStyle.Filled,
                FontAwesomeIcon.WindowMaximize, enabled: unavailable == null, tooltip: unavailable))
        {
            _plugin.RequestNativeGatheringLog();
        }

        if (M3Widgets.Button("##open_native_crafting_log", "Open Crafting Log Evolved", M3ButtonStyle.Filled,
                FontAwesomeIcon.WindowMaximize, enabled: unavailable == null, tooltip: unavailable))
        {
            _plugin.RequestNativeCraftingLog();
        }

        if (M3Widgets.Button("##open_native_fishing_log", "Open Fishing Log Evolved", M3ButtonStyle.Filled,
                FontAwesomeIcon.WindowMaximize, enabled: unavailable == null, tooltip: unavailable))
        {
            _plugin.RequestNativeFishingLog();
        }

        if (M3Widgets.Button("##open_native_navigation", "Open Navigation", M3ButtonStyle.Filled,
                FontAwesomeIcon.WindowMaximize, enabled: unavailable == null, tooltip: unavailable))
        {
            _plugin.RequestNativeNavigation();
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
