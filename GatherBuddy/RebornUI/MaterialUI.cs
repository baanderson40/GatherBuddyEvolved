using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Plugin;
using GatherBuddy.Config;
using GatherBuddy.Time;
using RebornMaterial;
using System;
using System.Numerics;

namespace GatherBuddy.RebornUI;

internal static class MaterialUI
{
    public const string ProductName = GatherBuddy.DisplayName;
    public const FontAwesomeIcon ProductIcon = FontAwesomeIcon.Compass;

    private const string LogoResource = "GatherBuddy.RebornUI.Images.Logo.png";

    private const float LogoCornerFraction = 0.047f;

    private static readonly Vector4 DarkBlueAccent = M3ColorMath.FromRgb(0x2972B6);
    private static readonly Vector4 LightBlueAccent = M3ColorMath.FromRgb(0x002B54);
    public static readonly Vector4 CompassGoldAccent = M3ColorMath.FromRgb(0xB88A43);
    public static readonly Vector4 GreenAccent = M3ColorMath.FromRgb(0x117C1E);

    private static readonly M3ColorChoice[] CustomAccentPresets =
    [
        new("Compass Gold", CompassGoldAccent),
        new("Green", GreenAccent),
        new("Teal", M3ColorMath.FromRgb(0x00897B)),
        new("Amber", M3ColorMath.FromRgb(0xC98A00)),
        new("Violet", M3ColorMath.FromRgb(0x7E57C2)),
        new("Crimson", M3.DefaultSeed),
    ];

    private static readonly M3ColorChoice[] DarkAccentPresets = [new("Blue (default)", DarkBlueAccent), ..CustomAccentPresets];
    private static readonly M3ColorChoice[] LightAccentPresets = [new("Blue (default)", LightBlueAccent), ..CustomAccentPresets];

    private static bool _frameFailed;

    public static Vector4 DefaultAccent(bool light)
        => light ? LightBlueAccent : DarkBlueAccent;

    public static ReadOnlySpan<M3ColorChoice> AccentPresets(bool light)
        => light ? LightAccentPresets : DarkAccentPresets;

    public static bool UsesDefaultWindowBackground(ColorId color)
        => color.Value() == color.Data().DefaultColor;

    public static uint WindowBackground(ColorId color)
        => UsesDefaultWindowBackground(color)
            ? ImGui.ColorConvertFloat4ToU32(M3.Alpha(M3.Scheme.Surface, 0.97f))
            : color.Value();

    public static uint TextColor(ColorId color, Vector4 themeColor)
    {
        var configured = color.Value();
        return configured == color.Data().DefaultColor ? M3.U32(themeColor) : configured;
    }

    private static readonly Vector4 NodeOpenAmber = M3ColorMath.FromRgb(0xF5A623);
    private static readonly Vector4 NodeUpcomingMustard = M3ColorMath.FromRgb(0xB49A54);

    /// <summary>Item-name color shared by the Auto-Gather page and window: blue gathering, green done, amber open, mustard upcoming.</summary>
    public static uint GatherItemNameColor(TimeInterval time, bool gathering, bool complete)
    {
        var scheme = M3.Scheme;
        if (gathering)
            return M3.U32(scheme.Info);
        if (complete)
            return M3.U32(scheme.Success);
        if (time == TimeInterval.Always)
            return TextColor(ColorId.GatherWindowText, scheme.OnSurface);
        return time.Start > GatherBuddy.Time.ServerTime
            ? TextColor(ColorId.GatherWindowUpcoming, NodeUpcomingMustard)
            : TextColor(ColorId.GatherWindowAvailable, NodeOpenAmber);
    }

    public static uint UptimeColor(bool active, bool dependsOnPredator)
    {
        var scheme = M3.Scheme;
        return (active, dependsOnPredator) switch
        {
            (true, true) => TextColor(ColorId.DependentAvailableFish, scheme.Error),
            (true, false) => TextColor(ColorId.AvailableItem, scheme.Success),
            (false, true) => TextColor(ColorId.DependentUpcomingFish, scheme.Warning),
            (false, false) => TextColor(ColorId.UpcomingItem, scheme.Info),
        };
    }

    public static void Initialize(IDalamudPluginInterface pluginInterface, IM3Settings settings)
    {
        M3.ElementBaseline = 0.75f;
        M3.Initialize(pluginInterface, settings);

        M3Brand.Name = ProductName;
        M3Brand.Version = GatherBuddy.Version;
        M3Brand.FallbackIcon = ProductIcon;
        M3Brand.LogoCornerFraction = LogoCornerFraction;
        M3Brand.SetLogoResource(typeof(MaterialUI).Assembly, LogoResource);
    }

    public static void BeginFrame()
    {
        if (_frameFailed || !M3.IsInitialized)
        {
            return;
        }

        try
        {
            M3Window.DefaultDensity = GatherBuddy.Config.UiCompactLayout ? M3Density.Tight : M3Density.Compact;
            ThemeSurfaces.Apply();
            M3.BeginFrame();
        }
        catch (Exception ex)
        {
            _frameFailed = true;
            GatherBuddy.Log.Error($"[RebornUI] Per-frame update failed; it stays off until the plugin reloads.\n{ex}");
        }
    }

    public static void Dispose()
    {
        if (!M3.IsInitialized)
        {
            return;
        }

        try
        {
            M3.Dispose();
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[RebornUI] Cleanup failed.\n{ex}");
        }
    }
}
