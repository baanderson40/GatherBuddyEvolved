using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using GatherBuddy.Crafting;
using GatherBuddy.RebornUI;
using Lumina.Excel.Sheets;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImRaii = Dalamud.Interface.Utility.Raii.ImRaii;

namespace GatherBuddy.Gui;

public partial class VulcanWindow
{
    private static readonly (RetainerTableColumn Column, string Label, float Width, string Tooltip)[] RetainerColumns =
    [
        (RetainerTableColumn.Item, "Item", 0f, "Item name"),
        (RetainerTableColumn.Retainer, "Retainer", 130f, "Which retainer holds it"),
        (RetainerTableColumn.NQ, "NQ", 70f, "Normal quality count"),
        (RetainerTableColumn.HQ, "HQ", 70f, "High quality count"),
        (RetainerTableColumn.Total, "Total", 70f, "NQ + HQ"),
        (RetainerTableColumn.LastScanned, "Last scanned", 110f, "When this retainer was last opened"),
    ];

    private readonly RetainerTableQuery _retQuery = new();
    private string _retItemFilter = string.Empty;
    private int _retRowsVersion = -1;
    private DateTime _retRowsAt;
    private IReadOnlyList<RetainerPageRow> _retPages = [];
    private IReadOnlyList<RetainerTableRow> _retRows = [];
    private IReadOnlyDictionary<ulong, string> _retNames = new Dictionary<ulong, string>();
    private readonly Dictionary<uint, string> _retItemNames = [];
    private readonly bool[] _retColumnVisible = [true, true, true, true, true, true];
    private readonly Dictionary<int, bool> _retPendingColumnToggle = [];

    // Read-only searchable table over Vulcan's own retainer scans. Retainers are scanned passively when you open them.
    // Column order, widths, visibility and sort are kept by ImGui's table settings, so they survive reloads.
    private void DrawRetainersPage()
    {
        RetainerInventoryService.EnsureStarted();
        RefreshRetainerRows();

        using var child = ImRaii.Child("##vulcanRetainers", Vector2.Zero);
        if (!child)
        {
            return;
        }

        DrawRetainerScanSummary();
        if (_retPages.Count == 0)
        {
            M3Widgets.EmptyState("##retainers_none", "No retainers found",
                "Log in to a character that has retainers. Open one at a summoning bell to scan it.", FontAwesomeIcon.Boxes);
            return;
        }

        DrawRetainerToolbar();
        DrawRetainerTable();
    }

    private void RefreshRetainerRows()
    {
        var now = DateTime.UtcNow;
        var version = RetainerInventoryService.Revision;
        if (version == _retRowsVersion && (now - _retRowsAt).TotalSeconds < 2)
        {
            return;
        }

        _retRowsVersion = version;
        _retRowsAt = now;
        _retPages = RetainerInventoryService.GetPageRows();
        _retNames = RetainerInventoryService.GetRetainerNames();
        var itemSheet = Dalamud.GameData.GetExcelSheet<Item>();
        _retRows = RetainerTableRows.Build(_retPages,
            id =>
            {
                if (!_retItemNames.TryGetValue(id, out var name))
                {
                    name = itemSheet != null && itemSheet.TryGetRow(id, out var data) ? data.Name.ExtractText() : $"Item {id}";
                    _retItemNames[id] = name;
                }

                return name;
            },
            (id, position) => _retNames.TryGetValue(id, out var n) && !string.IsNullOrWhiteSpace(n) ? n : $"Retainer {position}");
    }

    private void DrawRetainerScanSummary()
    {
        var status = RetainerInventoryService.GetScanStatus();
        if (status is { } s && s.State is not (RetainerScanState.Fresh or RetainerScanState.NoRetainers))
        {
            M3Widgets.Banner("##retainers_scan_hint", s.Message(DateTime.UtcNow),
                s.State == RetainerScanState.Stale ? M3Severity.Info : M3Severity.Warning, FontAwesomeIcon.Boxes);
        }

        // Retainers without item rows would otherwise be invisible in the table.
        foreach (var page in _retPages.Where(p => p.State != RetainerPageState.HasItems || p.IsStale))
        {
            var name = _retNames.TryGetValue(page.RetainerId, out var n) && !string.IsNullOrWhiteSpace(n) ? n : $"Retainer {page.Position}";
            M3Text.Draw($"{name}: {Describe(page)}", page.IsStale ? M3TextStyle.Info : M3TextStyle.Muted, true);
        }
    }

    private void DrawRetainerToolbar()
    {
        var visible = VisibleRetainerColumns();
        ImGui.SetNextItemWidth(260f * M3.Scale);
        var search = _retQuery.Search;
        if (ImGui.InputTextWithHint("##retainerSearch", "Search items and retainers", ref search, 64))
        {
            _retQuery.Search = search;
        }

        ImGui.SameLine(0, M3.Space2);
        if (M3Widgets.Button("##retainerClearFilters", "Clear filters", M3ButtonStyle.Outlined, FontAwesomeIcon.FilterCircleXmark,
                enabled: _retQuery.HasFilters(visible), tooltip: "Clears the search and every column filter."))
        {
            _retQuery.ClearAll();
            _retItemFilter = string.Empty;
        }

        ImGui.SameLine(0, M3.Space2);
        if (M3Widgets.Button("##retainerColumns", "Columns", M3ButtonStyle.Outlined, FontAwesomeIcon.Columns,
                tooltip: "Show or hide columns. You can also drag headers to reorder, drag dividers to resize (double-click to fit), and shift-click headers for a second sort."))
        {
            ImGui.OpenPopup("##retainerColumnsPopup");
        }

        if (ImGui.BeginPopup("##retainerColumnsPopup"))
        {
            for (var i = 0; i < RetainerColumns.Length; i++)
            {
                var shown = _retColumnVisible[i];
                if (ImGui.Checkbox($"{RetainerColumns[i].Label}##col{i}", ref shown))
                {
                    _retPendingColumnToggle[i] = shown;
                }
            }

            ImGui.Separator();
            if (ImGui.Selectable("Reset columns"))
            {
                // A new table id has no saved order, widths or visibility, which resets them.
                GatherBuddy.Config.RetainerTableLayoutVersion++;
                GatherBuddy.Config.Save();
                for (var i = 0; i < _retColumnVisible.Length; i++)
                {
                    _retColumnVisible[i] = true;
                }
            }

            ImGui.EndPopup();
        }
    }

    private HashSet<RetainerTableColumn> VisibleRetainerColumns()
        => RetainerColumns.Where((_, i) => _retColumnVisible[i]).Select(c => c.Column).ToHashSet();

    private void DrawRetainerTable()
    {
        const ImGuiTableFlags flags = ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.Borders
                                    | ImGuiTableFlags.Resizable | ImGuiTableFlags.Reorderable | ImGuiTableFlags.Hideable
                                    | ImGuiTableFlags.Sortable | ImGuiTableFlags.SortMulti | ImGuiTableFlags.PadOuterX;

        using var colors = M3Table.PushStyle();
        if (!ImGui.BeginTable($"##retainerTable{GatherBuddy.Config.RetainerTableLayoutVersion}", RetainerColumns.Length, flags, new Vector2(0, ImGui.GetContentRegionAvail().Y)))
        {
            return;
        }

        try
        {
            ImGui.TableSetupScrollFreeze(0, 2);
            for (var i = 0; i < RetainerColumns.Length; i++)
            {
                var column = RetainerColumns[i];
                var columnFlags = column.Column == RetainerTableColumn.Item
                    ? ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.DefaultSort
                    : ImGuiTableColumnFlags.WidthFixed;
                ImGui.TableSetupColumn(column.Label, columnFlags, column.Width * M3.Scale, (uint)column.Column);
            }

            foreach (var (index, enabled) in _retPendingColumnToggle)
            {
                ImGui.TableSetColumnEnabled(index, enabled);
            }

            _retPendingColumnToggle.Clear();

            ImGui.TableHeadersRow();
            ReadRetainerSortSpecs();

            // A hidden column's filter would silently exclude rows, so hiding clears it.
            for (var i = 0; i < RetainerColumns.Length; i++)
            {
                _retColumnVisible[i] = (ImGui.TableGetColumnFlags(i) & ImGuiTableColumnFlags.IsEnabled) != 0;
                if (!_retColumnVisible[i])
                {
                    _retQuery.ClearColumn(RetainerColumns[i].Column);
                    if (RetainerColumns[i].Column == RetainerTableColumn.Item)
                    {
                        _retItemFilter = string.Empty;
                    }
                }
            }

            DrawRetainerFilterRow();

            var rows = _retQuery.Apply(_retRows, VisibleRetainerColumns());
            var display = RetainerTableRows.Group(rows, _retRows);
            Ui.ClippedDraw(display, DrawRetainerRow, ImGui.GetTextLineHeightWithSpacing());
            if (rows.Count == 0)
            {
                ImGui.TableNextRow();
                ImGui.TableSetColumnIndex(0);
                M3Text.Draw(_retRows.Count == 0 ? "No scanned items yet." : "No items match the search and filters.", M3TextStyle.Muted, true);
            }
        }
        finally
        {
            ImGui.EndTable();
        }
    }

    private void ReadRetainerSortSpecs()
    {
        var specs = ImGui.TableGetSortSpecs();
        if (specs.IsNull || !specs.SpecsDirty)
        {
            if (_retQuery.Sorts.Count == 0 && !specs.IsNull)
            {
                ApplySortSpecs(specs);
            }

            return;
        }

        ApplySortSpecs(specs);
        specs.SpecsDirty = false;
    }

    private void ApplySortSpecs(ImGuiTableSortSpecsPtr specs)
    {
        _retQuery.Sorts.Clear();
        for (var i = 0; i < specs.SpecsCount; i++)
        {
            var spec = specs.Specs[i];
            _retQuery.Sorts.Add(new RetainerTableSort((RetainerTableColumn)spec.ColumnUserID, spec.SortDirection == ImGuiSortDirection.Ascending));
        }
    }

    private void DrawRetainerFilterRow()
    {
        ImGui.TableNextRow();
        for (var i = 0; i < RetainerColumns.Length; i++)
        {
            if (!ImGui.TableSetColumnIndex(i))
            {
                continue;
            }

            ImGui.SetNextItemWidth(-1);
            switch (RetainerColumns[i].Column)
            {
                case RetainerTableColumn.Item:
                    if (ImGui.InputTextWithHint("##fItem", "Filter", ref _retItemFilter, 64))
                    {
                        _retQuery.ItemFilter = _retItemFilter;
                    }

                    break;
                case RetainerTableColumn.Retainer:
                    DrawRetainerPicker();
                    break;
                case RetainerTableColumn.NQ:
                    DrawRange("nq", () => (_retQuery.NqMin, _retQuery.NqMax), (min, max) => { _retQuery.NqMin = min; _retQuery.NqMax = max; });
                    break;
                case RetainerTableColumn.HQ:
                    DrawRange("hq", () => (_retQuery.HqMin, _retQuery.HqMax), (min, max) => { _retQuery.HqMin = min; _retQuery.HqMax = max; });
                    break;
                case RetainerTableColumn.Total:
                    DrawRange("total", () => (_retQuery.TotalMin, _retQuery.TotalMax), (min, max) => { _retQuery.TotalMin = min; _retQuery.TotalMax = max; });
                    break;
                default:
                    DrawFreshnessPicker();
                    break;
            }
        }
    }

    private void DrawRetainerPicker()
    {
        var selected = _retQuery.Retainers;
        var preview = selected is { Count: > 0 } ? $"{selected.Count} selected" : "All";
        if (!ImGui.BeginCombo("##fRetainer", preview))
        {
            return;
        }

        if (ImGui.Selectable("All", selected is not { Count: > 0 }, ImGuiSelectableFlags.DontClosePopups))
        {
            _retQuery.Retainers = null;
        }

        foreach (var page in _retPages)
        {
            var name = _retNames.TryGetValue(page.RetainerId, out var n) && !string.IsNullOrWhiteSpace(n) ? n : $"Retainer {page.Position}";
            var on = selected?.Contains(page.RetainerId) == true;
            if (ImGui.Selectable($"{name}##pick{page.RetainerId}", on, ImGuiSelectableFlags.DontClosePopups))
            {
                var set = new HashSet<ulong>(selected ?? []);
                if (!set.Remove(page.RetainerId))
                {
                    set.Add(page.RetainerId);
                }

                _retQuery.Retainers = set.Count == 0 ? null : set;
                selected = _retQuery.Retainers;
            }
        }

        ImGui.EndCombo();
    }

    private static void DrawRange(string id, Func<(int Min, int Max)> get, Action<int, int> set)
    {
        var (min, max) = get();
        var width = (ImGui.GetContentRegionAvail().X - ImGui.GetStyle().ItemSpacing.X) * 0.5f;
        var changed = false;
        ImGui.SetNextItemWidth(width);
        changed |= ImGui.InputInt($"##{id}Min", ref min, 0, 0);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Minimum (0 = no limit)");
        }

        ImGui.SameLine();
        ImGui.SetNextItemWidth(width);
        changed |= ImGui.InputInt($"##{id}Max", ref max, 0, 0);
        if (ImGui.IsItemHovered())
        {
            ImGui.SetTooltip("Maximum (0 = no limit)");
        }

        if (changed)
        {
            set(Math.Max(0, min), Math.Max(0, max));
        }
    }

    private void DrawFreshnessPicker()
    {
        var current = (int)_retQuery.Freshness;
        string[] labels = ["Any", "Fresh", "Stale"];
        if (!ImGui.BeginCombo("##fFresh", labels[current]))
        {
            return;
        }

        for (var i = 0; i < labels.Length; i++)
        {
            if (ImGui.Selectable(labels[i], i == current))
            {
                _retQuery.Freshness = (RetainerFreshnessFilter)i;
            }
        }

        ImGui.EndCombo();
    }

    private void DrawRetainerRow(RetainerDisplayRow display)
    {
        var row = display.Row;
        var detail = display.Kind == RetainerDisplayKind.Detail;
        // Per-retainer lines sit slightly dimmer than the total line above them.
        if (detail)
        {
            var color = ImGui.GetStyle().Colors[(int)ImGuiCol.Text];
            ImGui.PushStyleColor(ImGuiCol.Text, color with { W = color.W * 0.65f });
        }

        ImGui.TableNextRow();
        for (var i = 0; i < RetainerColumns.Length; i++)
        {
            if (!ImGui.TableSetColumnIndex(i))
            {
                continue;
            }

            switch (RetainerColumns[i].Column)
            {
                case RetainerTableColumn.Item:
                    if (detail)
                        ImGui.Indent(14f * M3.Scale);
                    ImGui.TextUnformatted(row.ItemName);
                    if (detail)
                        ImGui.Unindent(14f * M3.Scale);
                    break;
                case RetainerTableColumn.Retainer:
                    ImGui.TextUnformatted(row.RetainerName);
                    break;
                case RetainerTableColumn.NQ:
                    ImGui.TextUnformatted(row.NQ.ToString());
                    break;
                case RetainerTableColumn.HQ:
                    ImGui.TextUnformatted(row.HQ.ToString());
                    break;
                case RetainerTableColumn.Total:
                    ImGui.TextUnformatted(row.Total.ToString());
                    break;
                default:
                    ImGui.TextUnformatted(Ago(row.CapturedAtUtc));
                    if (row.IsStale && ImGui.IsItemHovered())
                    {
                        ImGui.SetTooltip("Older than the stale threshold. Open this retainer to refresh it.");
                    }

                    break;
            }
        }

        if (detail)
            ImGui.PopStyleColor();
    }

    private static string Describe(RetainerPageRow row)
    {
        switch (row.State)
        {
            case RetainerPageState.NeverScanned:
                return "Never scanned. Open this retainer at a summoning bell to count its items.";
            case RetainerPageState.Empty:
                return $"Empty. Scanned {Ago(row.CapturedAtUtc)}.";
            default:
                return $"Last scanned {Ago(row.CapturedAtUtc)}, over the stale threshold. Open it again to refresh.";
        }
    }

    private static string Ago(DateTime? capturedUtc)
    {
        if (capturedUtc is not { } t)
        {
            return "never";
        }

        var age = DateTime.UtcNow - t;
        return age.TotalMinutes < 1 ? "just now"
            : age.TotalHours < 1 ? $"{(int)age.TotalMinutes} min ago"
            : age.TotalDays < 2 ? $"{(int)age.TotalHours} h ago"
            : $"{(int)age.TotalDays} days ago";
    }
}
