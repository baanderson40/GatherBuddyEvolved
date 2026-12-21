using GatherBuddy.Gui;
using RebornMaterial;
using System;

namespace GatherBuddy.RebornUI.Settings;

/// <summary>
/// Settings rows that both the main window and Vulcan show, so each has one definition and one stored value.
/// </summary>
internal static class SharedSettingsRows
{
    private const string ChatNote = "The message only goes to your own chat log, whatever the channel; nobody else sees it.";

    private static readonly string[] ThemeNames = ["Dark Gray", "Light Gray", "Warm Light"];

    private static Config.Configuration Config
        => GatherBuddy.Config;

    public static void Repair()
    {
        var config = Config.VulcanRepairConfig;
        SettingRows.Switch("Repair gear when needed", "Repair your gear automatically while crafting (Vulcan) and gathering (Auto Gather, including fishing).",
            config.Enabled, v => config.Enabled = v);
        if (!config.Enabled)
            return;

        using var sub = M3SubGroup.Begin();
        SettingRows.Slider("Repair threshold", "Repair when the lowest gear condition drops to this percentage.",
            config.RepairThreshold, 0, 99, v => config.RepairThreshold = v);
        SettingRows.Switch("Prefer NPC mender", "Use a mender first when you have the gil, and repair yourself if that is not possible. Off: repair yourself first (needs the repair job level and Dark Matter), and use a mender if you cannot.",
            config.PrioritizeNPCRepair, v => config.PrioritizeNPCRepair = v);

        var npcs = Crafting.RepairNPCHelper.RepairNPCs;
        var index = 0;
        if (config.PreferredRepairNPC != null)
        {
            var found = npcs.FindIndex(n => n.DataId == config.PreferredRepairNPC.DataId);
            index = found >= 0 ? found + 1 : 0;
        }

        var supporting = npcs.Count == 0
            ? "The list of menders is still loading."
            : "The mender to travel to when a mender is used. Current Zone NPCs uses the nearest mender in this zone.";
        if (global::GatherBuddy.RebornUI.StandardRows.RowCombo("Preferred repair NPC", ref index, npcs.Count + 1,
                i => i == 0 ? "Current Zone NPCs" : $"{npcs[i - 1].Name} - {TerritoryName(npcs[i - 1].TerritoryType)}",
                supporting, search: true))
        {
            if (index <= 0 || index > npcs.Count)
            {
                config.PreferredRepairNPC = null;
                config.PreferredRepairNPCDataId = 0;
            }
            else
            {
                config.PreferredRepairNPC = npcs[index - 1];
                config.PreferredRepairNPCDataId = npcs[index - 1].DataId;
            }

            Config.Save();
        }

        if (config.PreferredRepairNPC != null)
            return;

        // Current Zone NPCs: if this zone has no usable mender, travel to this one instead.
        var fallbackIndex = 0;
        if (config.FallbackRepairNPC != null)
        {
            var found = npcs.FindIndex(n => n.DataId == config.FallbackRepairNPC.DataId);
            fallbackIndex = found >= 0 ? found + 1 : 0;
        }

        if (!global::GatherBuddy.RebornUI.StandardRows.RowCombo("Fallback repair NPC", ref fallbackIndex, npcs.Count + 1,
                i => i == 0 ? "None" : $"{npcs[i - 1].Name} - {TerritoryName(npcs[i - 1].TerritoryType)}",
                "Used when no mender in the current zone can be used. None: stop and run your return command instead.", search: true))
            return;

        if (fallbackIndex <= 0 || fallbackIndex > npcs.Count)
        {
            config.FallbackRepairNPC = null;
            config.FallbackRepairNPCDataId = 0;
        }
        else
        {
            config.FallbackRepairNPC = npcs[fallbackIndex - 1];
            config.FallbackRepairNPCDataId = npcs[fallbackIndex - 1].DataId;
        }

        Config.Save();
    }

    private static string TerritoryName(uint territoryId)
        => Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>()?.TryGetRow(territoryId, out var territory) == true
            ? territory.PlaceName.ValueNullable?.Name.ExtractText() ?? "Unknown"
            : "Unknown";

    public static void Theme()
    {
        if (SettingRows.Combo("Theme", "Changes window backgrounds and text colors. Applies to both windows.",
                Config.UiLightTheme ? 2 : Config.UiLightGrayTheme ? 1 : 0, ThemeNames, index =>
                {
                    Config.UiLightTheme = index == 2;
                    Config.UiLightGrayTheme = index == 1;
                }))
            ThemeSurfaces.Apply();
    }

    public static void TextSize()
        => SettingRows.Slider("Text size", "Scales the text, on top of Dalamud's own font size.",
            Config.UiTextScale, 0.75f, 2f, "%.2fx", v => Config.UiTextScale = MathF.Round(v, 2), 0.05f);

    public static void ControlSize()
        => SettingRows.Slider("Control size", "Scales buttons, switches, fields and the other controls.",
            Config.UiElementScale, 0.75f, 2f, "%.2fx", v => Config.UiElementScale = MathF.Round(v, 2), 0.05f);

    public static void Spacing()
        => SettingRows.Slider("Spacing", "Scales the space around and between things, without resizing them.",
            Config.UiPaddingScale, 0.5f, 2f, "%.2fx", v => Config.UiPaddingScale = MathF.Round(v, 2), 0.05f);

    public static void AnimationLength()
        => SettingRows.Slider("Animation length",
            "How long animations take, such as folding a window or opening a card. 0% turns them off.",
            Config.UiMotionScale * 100f, 0f, 200f, "%.0f%%", v => Config.UiMotionScale = MathF.Round(v) / 100f, 5f);

    public static void CompactLayout()
        => SettingRows.Switch("Compact layout", "Tighter padding and shorter rows, so more fits on screen.",
            Config.UiCompactLayout, v => Config.UiCompactLayout = v);

    public static void InlineDescriptions()
        => SettingRows.Switch("Inline descriptions",
            "Show each setting's description under its name. Turn it off to show descriptions on hover instead.",
            Config.UiInlineDescriptions, v => Config.UiInlineDescriptions = v);

    public static void IconSidebar()
        => SettingRows.Switch("Icons-only sidebar", "Turn the sidebar into a narrow strip of icons. Hover an icon to see its name.",
            Config.UiIconSidebar, v => Config.UiIconSidebar = v);

    /// <summary>Everything under Appearance, for windows that don't use the searchable settings pages.</summary>
    public static void Appearance()
    {
        Theme();
        GatherBuddySettings.AccentColor();
        TextSize();
        GatherBuddySettings.TextContrast();
        ControlSize();
        Spacing();
        AnimationLength();
        CompactLayout();
        InlineDescriptions();
        IconSidebar();
        GatherBuddySettings.ResetSizes();
    }

    public static void Notifications()
    {
        ChatChannels();
        SettingRows.Switch("Print clipboard information",
            "Print to chat whenever you copy something to the clipboard. Failures are always printed.",
            Config.PrintClipboardMessages, v => Config.PrintClipboardMessages = v);
    }

    private static void ChatChannels()
    {
        SettingRows.Combo("Chat type for messages", $"The chat type used for regular messages. {ChatNote}",
            Config.ChatTypeMessage, v => Config.ChatTypeMessage = v, search: true);
        SettingRows.Combo("Chat type for errors", $"The chat type used for error messages. {ChatNote}",
            Config.ChatTypeError, v => Config.ChatTypeError = v, search: true);
    }

    public static void LifestreamCommand()
    {
        var auto = Config.AutoGatherConfig;
        SettingRows.Text("Lifestream command",
            "The command used when going home while idle, after gathering, or before crafting. Do not include '/li'. "
          + "Be careful when changing this; it is not validated. Shared by Auto-Gather and Vulcan.",
            auto.LifestreamCommand, v => auto.LifestreamCommand = string.IsNullOrEmpty(v) ? "auto" : v, "auto", 100);
    }

    public static void ContextMenus()
        => SettingRows.Switch("Enable in-game context menus",
            "Adds the right-click entries for both Gather and Vulcan. Vulcan's own entries can also be turned off separately.",
            Config.AddIngameContextMenus, Interface.SetContextMenusEnabled);

    public static void GcSupplyOverlay()
        => SettingRows.Switch("Add Vulcan overlay to GC supply window",
            "Adds a button to the Grand Company supply window that creates a crafting list from its items.",
            Config.EnableGcSupplyOverlay, v =>
            {
                Config.EnableGcSupplyOverlay = v;
                GatherBuddy.GcSupplyOverlay?.SetEnabled(v);
            });
}
