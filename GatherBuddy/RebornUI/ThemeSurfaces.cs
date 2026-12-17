using System;
using System.Linq;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using RebornMaterial;

namespace GatherBuddy.RebornUI;

internal static class ThemeSurfaces
{
    // Color-Hex 1087443 (Dark Gray) and 1087442 (Heavy Warm Gray), with
    // additional tones for elevation and readable foregrounds.
    private static readonly (string Role, uint Dark, uint Light)[] Colors =
    [
        (nameof(M3Scheme.Surface),                 0x363737, 0xF2EFED),
        (nameof(M3Scheme.SurfaceDim),              0x363737, 0xD7D1C9),
        (nameof(M3Scheme.SurfaceBright),           0x5A5B5B, 0xF8F6F4),
        (nameof(M3Scheme.SurfaceContainerLowest),  0x2E2F2F, 0xF8F6F4),
        (nameof(M3Scheme.SurfaceContainerLow),     0x3D3E3E, 0xEAE7E4),
        (nameof(M3Scheme.SurfaceContainer),        0x444545, 0xE4E0DB),
        (nameof(M3Scheme.SurfaceContainerHigh),    0x4D4E4E, 0xD7D1C9),
        (nameof(M3Scheme.SurfaceContainerHighest), 0x5A5B5B, 0xCAC2B8),
        (nameof(M3Scheme.OnSurface),               0xF3F3F3, 0x25221E),
        (nameof(M3Scheme.OnSurfaceVariant),        0xD3D3D3, 0x47413A),
        (nameof(M3Scheme.Outline),                 0xA8A9A9, 0x635C54),
        (nameof(M3Scheme.OutlineVariant),          0x808181, 0xBDB3A7),
        (nameof(M3Scheme.InverseSurface),          0xD3D3D3, 0x363737),
        (nameof(M3Scheme.InverseOnSurface),        0x363737, 0xF2EFED),
    ];

    private sealed class SchemeState(Vector4[] original)
    {
        public readonly Vector4[] Original = original;
        public bool Patched;
    }

    private static readonly ConditionalWeakTable<M3Scheme, SchemeState> States = new();
    private static FieldInfo[]? _fields;
    private static readonly MethodInfo? SwapWindowOpacity =
        typeof(M3).GetMethod("SwapWindowOpacity", BindingFlags.Static | BindingFlags.NonPublic | BindingFlags.Public);
    private static bool _unavailable;

    public static void Apply()
    {
        if (_unavailable)
        {
            return;
        }

        try
        {
            PatchCurrent();
            PatchContrastVariants();
        }
        catch (Exception ex) when (ex is MissingFieldException or MemberAccessException)
        {
            _unavailable = true;
            GatherBuddy.Log.Warning($"[RebornUI] Could not apply the palette. Using RebornMaterial's generated colors: {ex.Message}");
        }
    }

    private static void PatchCurrent()
    {
        Apply(M3.Scheme);
    }

    // RebornMaterial switches to a different generated scheme once a window's opacity drops far enough, and does that
    // after the frame starts. Build and patch every variant up front so no window ever draws with the unpatched one.
    private static void PatchContrastVariants()
    {
        if (SwapWindowOpacity == null)
        {
            return;
        }

        // The first swap returns the value to put back; later ones only return our own previous step.
        var previous = (float)SwapWindowOpacity.Invoke(null, [1f])!;
        try
        {
            for (var opacity = 1f; opacity >= 0.1f; opacity -= 0.05f)
            {
                SwapWindowOpacity.Invoke(null, [opacity]);
                PatchCurrent();
            }
        }
        finally
        {
            SwapWindowOpacity.Invoke(null, [previous]);
        }
    }

    // Dark Gray keeps RebornMaterial's own dark scheme; Light Gray and Warm Light replace the surfaces with ours.
    private static bool WantsPatch(M3Scheme scheme)
        => scheme.IsLight || GatherBuddy.Config.UiLightGrayTheme;

    internal static void Apply(M3Scheme scheme)
    {
        // RebornMaterial 7.5.8.18 has no surface override API. Resolve all
        // fields before changing this plugin's scheme to avoid partial application
        // if a future package changes the backing fields.
        var fields = _fields ??= Colors.Select(color =>
            typeof(M3Scheme).GetField($"<{color.Role}>k__BackingField", BindingFlags.Instance | BindingFlags.NonPublic)
                is { FieldType: var type } field && type == typeof(Vector4)
                    ? field
                    : throw new MissingFieldException(typeof(M3Scheme).FullName, color.Role)).ToArray();

        if (!States.TryGetValue(scheme, out var state))
        {
            state = new SchemeState(Array.ConvertAll(fields, f => (Vector4)f.GetValue(scheme)!));
            States.Add(scheme, state);
        }

        var patch = WantsPatch(scheme);
        if (state.Patched == patch)
        {
            return;
        }

        for (var i = 0; i < fields.Length; ++i)
        {
            var color = Colors[i];
            fields[i].SetValue(scheme, patch ? M3ColorMath.FromRgb(scheme.IsLight ? color.Light : color.Dark) : state.Original[i]);
        }

        state.Patched = patch;
    }
}
