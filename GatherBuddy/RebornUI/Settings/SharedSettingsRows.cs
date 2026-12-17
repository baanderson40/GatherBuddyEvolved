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
