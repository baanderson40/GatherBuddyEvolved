using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.InteropServices;

namespace GatherBuddy.RebornUI;

/// <summary>
/// Lets the user hide pages in a window's navigation sidebar. Each window has its own saved list.
/// </summary>
internal sealed class SidebarCustomizer(string key)
{
    private sealed record Entry(string Id, string Label, FontAwesomeIcon Icon, string Section, Func<bool>? Available);

    private readonly List<Entry> _entries = [];
    private string? _revealed;
    private string? _pending;

    private string PopupId
        => $"##customize_sidebar_{key}";

    private HashSet<string>? Hidden
        => GatherBuddy.Config.HiddenSidebarPages.GetValueOrDefault(key);

    private bool IsHidden(string id)
        => Hidden?.Contains(id) == true;

    /// <summary>Same arguments as <see cref="M3Page"/>; the page also follows the saved sidebar choices.</summary>
    public M3Page Page(string id, string label, FontAwesomeIcon icon, string section, string? description, Action draw,
        bool scrolls = true, Func<bool>? visible = null, Func<string?>? badge = null, bool tool = false, string? tooltip = null)
    {
        _entries.Add(new Entry(id, label, icon, section, visible));
        return new M3Page(id, label, icon, section, description, draw, scrolls,
            () => (visible?.Invoke() ?? true) && (!IsHidden(id) || _revealed == id), badge, tool, tooltip);
    }

    /// <summary>Show a hidden page until the user moves to another one, without changing the saved choice.</summary>
    public void Reveal(string id)
    {
        if (!IsHidden(id))
            return;

        _revealed = id;
        _pending = id;
    }

    /// <summary>Page to switch to once the sidebar has refreshed, after <see cref="Reveal"/>.</summary>
    public string? TakePending()
    {
        var id = _pending;
        _pending = null;
        return id;
    }

    public void PageChanged(string id)
    {
        if (_revealed != null && _revealed != id)
            _revealed = null;
    }

    // The shell draws its own sidebar rows, so find the hovered one by recomputing each row's ImGui id.
    private static readonly FieldInfo? NavItemsIdField =
        typeof(M3ShellWindow).GetField("_navItemsId", BindingFlags.Instance | BindingFlags.NonPublic);

    private static readonly FieldInfo? NavListIdField =
        typeof(M3ShellWindow).GetField("_navListId", BindingFlags.Instance | BindingFlags.NonPublic);

    private static bool _unavailableLogged;

    /// <summary>Footer slot the shell gives us after the page list; only used to run <see cref="DrawContextMenu"/>.</summary>
    public const float FooterHeight = 1f;

    public unsafe void DrawContextMenu(M3ShellWindow shell, IReadOnlyList<M3Page> visible)
    {
        if (_target == null && ImGui.IsMouseClicked(ImGuiMouseButton.Right) && FindHoveredPage(shell, visible) is { } hovered)
        {
            _target = hovered;
            ImGui.OpenPopup(PopupId);
        }

        using var alpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, 1f);
        using var menu = M3Menu.Begin(PopupId);
        if (!menu.IsOpen)
        {
            _target = null;
            return;
        }

        var hidden = Hidden;
        var canHide = _target != null && CountShown() > 1;
        if (_target != null && M3Menu.Item($"##sidebar_hide_{key}", "Hide this page", FontAwesomeIcon.EyeSlash, enabled: canHide))
            SetShown(_target, false);

        var hiddenEntries = _entries.FindAll(e => hidden?.Contains(e.Id) == true && e.Available?.Invoke() != false);
        // M3Menu.BeginSub pops the parent's ID after switching windows (ImGui ID-stack assertions), so use the plain ImGui submenu.
        string? toShow = null;
        using (var sub = ImRaii.Menu($"Show hidden pages##sidebar_unhide_{key}", hiddenEntries.Count > 0))
        {
            if (sub)
            {
                foreach (var entry in hiddenEntries)
                {
                    if (M3Menu.Item($"##sidebar_show_{key}_{entry.Id}", entry.Label, entry.Icon))
                        toShow = entry.Id;
                }
            }
        }

        // Apply after the submenu scope closes so the page list does not change mid-menu.
        if (toShow != null)
            SetShown(toShow, true);

        M3Menu.Divider();
        if (M3Menu.Item($"##sidebar_reset_{key}", "Reset sidebar", FontAwesomeIcon.Undo, enabled: hiddenEntries.Count > 0))
        {
            GatherBuddy.Config.HiddenSidebarPages.Remove(key);
            GatherBuddy.Config.Save();
        }
    }

    private string? _target;

    private int CountShown()
    {
        var count = 0;
        foreach (var entry in _entries)
        {
            if (!IsHidden(entry.Id) && entry.Available?.Invoke() != false)
                count++;
        }

        return count;
    }

    private static unsafe string? FindHoveredPage(M3ShellWindow shell, IReadOnlyList<M3Page> visible)
    {
        if (NavItemsIdField?.GetValue(shell) is not string itemsId || NavListIdField?.GetValue(shell) is not string listId)
        {
            if (!_unavailableLogged)
            {
                _unavailableLogged = true;
                GatherBuddy.Log.Warning("[SidebarCustomizer] RebornMaterial's sidebar fields changed; right-click hiding is unavailable.");
            }

            return null;
        }

        var hovered = ImGuiP.GetHoveredID();
        if (hovered == 0)
            return null;

        // Child windows are named "<parent>/<id>_<hash of id>"; the rows' ids are seeded from that window's id.
        var parent = ImGuiP.GetCurrentWindow();
        var parentName = Marshal.PtrToStringUTF8((nint)parent.Name) ?? string.Empty;
        var window = ImGuiP.FindWindowByName($"{parentName}/{listId}_{ImGui.GetID(listId):X8}");
        if (window.IsNull)
            return null;

        foreach (var page in visible)
        {
            ImGuiP.PushOverrideID(window.ID);
            ImGui.PushID(itemsId);
            ImGui.PushID(page.Id);
            var id = ImGui.GetID("##nav");
            ImGui.PopID();
            ImGui.PopID();
            ImGui.PopID();
            if (id == hovered)
                return page.Id;
        }

        return null;
    }

    private void SetShown(string id, bool shown)
    {
        var hidden = GatherBuddy.Config.HiddenSidebarPages;
        if (!hidden.TryGetValue(key, out var set))
            hidden[key] = set = new HashSet<string>(StringComparer.Ordinal);

        if (shown)
        {
            set.Remove(id);
        }
        else
        {
            // Never leave the sidebar empty.
            var remaining = 0;
            foreach (var entry in _entries)
            {
                if (entry.Id != id && !set.Contains(entry.Id) && entry.Available?.Invoke() != false)
                    remaining++;
            }

            if (remaining == 0)
                return;

            set.Add(id);
        }

        if (set.Count == 0)
            hidden.Remove(key);
    }
}
