using Dalamud.Interface.Windowing;
using GatherBuddy.GatherHelper;
using RebornMaterial;
using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;

namespace GatherBuddy.RebornUI;

/// <summary>
/// Clears the pin, clickthrough, opacity and blur that Dalamud restores from its saved window presets, once per
/// window. RebornMaterial's own helper does this every frame, which also wipes what the user sets in the window menu.
/// </summary>
internal static class WindowPresetReset
{
    private const BindingFlags InstanceFlags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

    private static readonly FieldInfo? HostsField = typeof(WindowSystem).GetField("windowHosts", InstanceFlags);
    private static readonly Type? HostType = typeof(WindowSystem).Assembly.GetType("Dalamud.Interface.Windowing.WindowHost");
    private static readonly PropertyInfo? HostWindowProperty = HostType?.GetProperty("Window", InstanceFlags);
    private static readonly FieldInfo? InitializedField = HostType?.GetField("hasInitializedFromPreset", InstanceFlags);
    private static readonly FieldInfo? AlphaField = HostType?.GetField("internalAlpha", InstanceFlags);
    private static readonly FieldInfo? BlurField = HostType?.GetField("internalBlurFactorOverride", InstanceFlags);
    private static readonly FieldInfo? DirtyField = HostType?.GetField("presetDirty", InstanceFlags);

    private static readonly HashSet<object> Done = new(ReferenceEqualityComparer.Instance);
    private static readonly Dictionary<Window, SavedWindowSettings> Tracked = new();
    private static bool _failed;

    private static string KeyOf(Window window)
    {
        var name = window.WindowName;
        var at = name.LastIndexOf("##", StringComparison.Ordinal);
        return at >= 0 ? name[(at + 2)..].TrimStart('#') : name;
    }

    private static SavedWindowSettings? Read(Window window)
        => window switch
        {
            M3FoldWindow fold => Snapshot(window, fold.WindowOpacity, fold.BackgroundBlur),
            GatherWindow gather => Snapshot(window, gather.WindowOpacity, gather.BackgroundBlur),
            _ => null,
        };

    private static SavedWindowSettings Snapshot(Window window, float? opacity, float? blur)
        => new()
        {
            Opacity = opacity, Blur = blur, Pinned = window.IsPinned, Clickthrough = window.IsClickthrough,
            TopMost = window.IsTopMost,
        };

    private static bool Same(SavedWindowSettings a, SavedWindowSettings b)
        => a.Opacity == b.Opacity && a.Blur == b.Blur && a.Pinned == b.Pinned && a.Clickthrough == b.Clickthrough
         && a.TopMost == b.TopMost;

    // Plugin settings win over whatever Dalamud's own window presets restored.
    private static void Restore(Window window)
    {
        if (GatherBuddy.Config.SavedWindows.TryGetValue(KeyOf(window), out var saved))
        {
            window.IsPinned = saved.Pinned;
            window.IsClickthrough = saved.Clickthrough;
            window.IsTopMost = saved.TopMost;
            switch (window)
            {
                case M3FoldWindow fold:
                    fold.WindowOpacity = saved.Opacity;
                    fold.BackgroundBlur = saved.Blur;
                    break;
                case GatherWindow gather:
                    gather.WindowOpacity = saved.Opacity;
                    gather.BackgroundBlur = saved.Blur;
                    break;
            }
        }

        if (Read(window) is { } now)
            Tracked[window] = now;
    }

    // Write back whatever the user changed through the window menu since the last frame.
    private static void Save()
    {
        foreach (var (window, last) in Tracked)
        {
            if (Read(window) is not { } now || Same(now, last))
                continue;

            Tracked[window] = now;
            GatherBuddy.Config.SavedWindows[KeyOf(window)] = now;
            GatherBuddy.Config.Save();
            break;
        }
    }

    public static void Apply(WindowSystem windowSystem)
    {
        if (_failed)
            return;

        try
        {
            if (HostsField?.GetValue(windowSystem) is not IList hosts || InitializedField == null)
                return;

            for (var i = 0; i < hosts.Count; i++)
            {
                var host = hosts[i];
                if (host == null || Done.Contains(host) || InitializedField.GetValue(host) is not true)
                    continue;

                Done.Add(host);
                if (HostWindowProperty?.GetValue(host) is not Window hostWindow)
                    continue;

                if (hostWindow is not M3FoldWindow window)
                {
                    Restore(hostWindow);
                    continue;
                }

                window.IsPinned = false;
                window.IsClickthrough = false;
                var changed = false;
                if (AlphaField?.GetValue(host) != null)
                {
                    AlphaField.SetValue(host, null);
                    changed = true;
                }

                if (BlurField?.GetValue(host) != null)
                {
                    BlurField.SetValue(host, null);
                    changed = true;
                }

                if (changed)
                    DirtyField?.SetValue(host, true);
                Restore(window);
            }

            Save();
        }
        catch (Exception ex)
        {
            _failed = true;
            GatherBuddy.Log.Error($"[WindowPresetReset] Unable to reset window presets: {ex}");
        }
    }
}
