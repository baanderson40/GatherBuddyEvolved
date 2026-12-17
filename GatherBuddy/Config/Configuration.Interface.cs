using GatherBuddy.RebornUI;
using Newtonsoft.Json;
using RebornMaterial;
using System.Numerics;

namespace GatherBuddy.Config;

public partial class Configuration : IM3Settings
{
    private Vector4? _uiAccentOverride;

    public Vector4 UiAccentColor
    {
        get => _uiAccentOverride ?? MaterialUI.DefaultAccent(UiLightTheme);
        set => _uiAccentOverride = value;
    }

    public bool ShouldSerializeUiAccentColor()
        => _uiAccentOverride.HasValue;

    internal void UseDefaultUiAccent()
        => _uiAccentOverride = null;

    public bool UiLightTheme { get; set; }
    public float UiTextScale { get; set; } = 1f;
    public float UiElementScale { get; set; } = 1f;
    public float UiPaddingScale { get; set; } = 1f;
    public float UiMotionScale { get; set; } = 1f;
    public bool UiCompactLayout { get; set; } = false;
    public bool UiInlineDescriptions { get; set; } = true;
    public bool UiIconSidebar { get; set; } = false;
    public bool UseNativeGatherables { get; set; }
    public bool UseNativeGatherWindow { get; set; }
    public Vector2? NativeCraftingLogPosition { get; set; }
    public Vector2? NativeNavigationPosition { get; set; }
    public Vector2? NativePagePosition { get; set; }
    public bool NativeCraftingMaterialsDockRight { get; set; } = true;
    public ModifiableHotkey GatherablesHotkey { get; set; } = new();

    [JsonIgnore]
    public bool UiDescriptionTooltips
        => !UiInlineDescriptions;

    private void Migrate18To19()
    {
        if (Version >= 19)
        {
            return;
        }

        if (_uiAccentOverride == MaterialUI.GreenAccent || _uiAccentOverride == MaterialUI.CompassGoldAccent)
        {
            UseDefaultUiAccent();
        }

        Version = 19;
        Save();
    }
}
