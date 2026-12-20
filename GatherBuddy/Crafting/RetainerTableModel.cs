using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

internal enum RetainerTableColumn
{
    Item,
    Retainer,
    NQ,
    HQ,
    Total,
    LastScanned,
}

internal enum RetainerFreshnessFilter
{
    Any,
    Fresh,
    Stale,
}

internal readonly record struct RetainerTableRow(
    uint ItemId,
    string ItemName,
    ulong RetainerId,
    string RetainerName,
    int NQ,
    int HQ,
    DateTime? CapturedAtUtc,
    bool IsStale)
{
    public int Total => NQ + HQ;
}

internal readonly record struct RetainerTableSort(RetainerTableColumn Column, bool Ascending);

// Search, per-column filters and multi-column sort for the Retainers table. Pure: the UI owns the widgets.
internal sealed class RetainerTableQuery
{
    public string Search { get; set; } = string.Empty;
    public string ItemFilter { get; set; } = string.Empty;
    // Null or empty means every retainer.
    public HashSet<ulong>? Retainers { get; set; }
    // A bound of 0 or less means no bound.
    public int NqMin { get; set; }
    public int NqMax { get; set; }
    public int HqMin { get; set; }
    public int HqMax { get; set; }
    public int TotalMin { get; set; }
    public int TotalMax { get; set; }
    public RetainerFreshnessFilter Freshness { get; set; }
    public List<RetainerTableSort> Sorts { get; } = [];

    public bool HasFilters(IReadOnlySet<RetainerTableColumn>? visible = null)
        => !string.IsNullOrWhiteSpace(Search) || ActiveColumns(visible).Count > 0;

    // Columns whose own filter is set and that are visible. A hidden column's filter never excludes rows.
    public IReadOnlyList<RetainerTableColumn> ActiveColumns(IReadOnlySet<RetainerTableColumn>? visible = null)
    {
        var active = new List<RetainerTableColumn>();
        void Add(RetainerTableColumn column, bool set)
        {
            if (set && (visible == null || visible.Contains(column)))
                active.Add(column);
        }

        Add(RetainerTableColumn.Item, !string.IsNullOrWhiteSpace(ItemFilter));
        Add(RetainerTableColumn.Retainer, Retainers is { Count: > 0 });
        Add(RetainerTableColumn.NQ, NqMin > 0 || NqMax > 0);
        Add(RetainerTableColumn.HQ, HqMin > 0 || HqMax > 0);
        Add(RetainerTableColumn.Total, TotalMin > 0 || TotalMax > 0);
        Add(RetainerTableColumn.LastScanned, Freshness != RetainerFreshnessFilter.Any);
        return active;
    }

    public void ClearColumn(RetainerTableColumn column)
    {
        switch (column)
        {
            case RetainerTableColumn.Item: ItemFilter = string.Empty; break;
            case RetainerTableColumn.Retainer: Retainers = null; break;
            case RetainerTableColumn.NQ: NqMin = NqMax = 0; break;
            case RetainerTableColumn.HQ: HqMin = HqMax = 0; break;
            case RetainerTableColumn.Total: TotalMin = TotalMax = 0; break;
            case RetainerTableColumn.LastScanned: Freshness = RetainerFreshnessFilter.Any; break;
        }
    }

    public void ClearAll()
    {
        Search = string.Empty;
        foreach (var column in Enum.GetValues<RetainerTableColumn>())
            ClearColumn(column);
    }

    public IReadOnlyList<RetainerTableRow> Apply(IEnumerable<RetainerTableRow> rows, IReadOnlySet<RetainerTableColumn>? visible = null)
    {
        var active = ActiveColumns(visible).ToHashSet();
        var filtered = rows.Where(row => Matches(row, active)).ToList();
        return Sort(filtered);
    }

    private bool Matches(RetainerTableRow row, HashSet<RetainerTableColumn> active)
    {
        // Global search matches item and retainer names even when those columns are hidden.
        if (!string.IsNullOrWhiteSpace(Search)
            && !Contains(row.ItemName, Search) && !Contains(row.RetainerName, Search))
            return false;

        if (active.Contains(RetainerTableColumn.Item) && !Contains(row.ItemName, ItemFilter))
            return false;
        if (active.Contains(RetainerTableColumn.Retainer) && Retainers != null && !Retainers.Contains(row.RetainerId))
            return false;
        if (active.Contains(RetainerTableColumn.NQ) && !InRange(row.NQ, NqMin, NqMax))
            return false;
        if (active.Contains(RetainerTableColumn.HQ) && !InRange(row.HQ, HqMin, HqMax))
            return false;
        if (active.Contains(RetainerTableColumn.Total) && !InRange(row.Total, TotalMin, TotalMax))
            return false;
        if (active.Contains(RetainerTableColumn.LastScanned))
        {
            if (Freshness == RetainerFreshnessFilter.Stale && !row.IsStale)
                return false;
            if (Freshness == RetainerFreshnessFilter.Fresh && row.IsStale)
                return false;
        }

        return true;
    }

    private static bool Contains(string text, string needle)
        => text.Contains(needle.Trim(), StringComparison.OrdinalIgnoreCase);

    private static bool InRange(int value, int min, int max)
        => (min <= 0 || value >= min) && (max <= 0 || value <= max);

    private IReadOnlyList<RetainerTableRow> Sort(List<RetainerTableRow> rows)
    {
        if (Sorts.Count == 0)
            return rows.OrderBy(r => r.ItemName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.RetainerName, StringComparer.OrdinalIgnoreCase).ToList();

        IOrderedEnumerable<RetainerTableRow>? ordered = null;
        foreach (var sort in Sorts)
        {
            ordered = ordered == null ? OrderBy(rows, sort) : ThenBy(ordered, sort);
        }

        // Stable, readable tiebreak so equal rows do not jump around between frames.
        return ordered!.ThenBy(r => r.ItemName, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.RetainerName, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static IOrderedEnumerable<RetainerTableRow> OrderBy(IEnumerable<RetainerTableRow> rows, RetainerTableSort sort)
        => sort.Column switch
        {
            RetainerTableColumn.Item => Dir(rows, r => r.ItemName, sort.Ascending, StringComparer.OrdinalIgnoreCase),
            RetainerTableColumn.Retainer => Dir(rows, r => r.RetainerName, sort.Ascending, StringComparer.OrdinalIgnoreCase),
            RetainerTableColumn.NQ => Dir(rows, r => r.NQ, sort.Ascending, Comparer<int>.Default),
            RetainerTableColumn.HQ => Dir(rows, r => r.HQ, sort.Ascending, Comparer<int>.Default),
            RetainerTableColumn.Total => Dir(rows, r => r.Total, sort.Ascending, Comparer<int>.Default),
            _ => Dir(rows, r => r.CapturedAtUtc ?? DateTime.MinValue, sort.Ascending, Comparer<DateTime>.Default),
        };

    private static IOrderedEnumerable<RetainerTableRow> ThenBy(IOrderedEnumerable<RetainerTableRow> rows, RetainerTableSort sort)
        => sort.Column switch
        {
            RetainerTableColumn.Item => DirThen(rows, r => r.ItemName, sort.Ascending, StringComparer.OrdinalIgnoreCase),
            RetainerTableColumn.Retainer => DirThen(rows, r => r.RetainerName, sort.Ascending, StringComparer.OrdinalIgnoreCase),
            RetainerTableColumn.NQ => DirThen(rows, r => r.NQ, sort.Ascending, Comparer<int>.Default),
            RetainerTableColumn.HQ => DirThen(rows, r => r.HQ, sort.Ascending, Comparer<int>.Default),
            RetainerTableColumn.Total => DirThen(rows, r => r.Total, sort.Ascending, Comparer<int>.Default),
            _ => DirThen(rows, r => r.CapturedAtUtc ?? DateTime.MinValue, sort.Ascending, Comparer<DateTime>.Default),
        };

    private static IOrderedEnumerable<RetainerTableRow> Dir<TKey>(IEnumerable<RetainerTableRow> rows, Func<RetainerTableRow, TKey> key, bool asc, IComparer<TKey> cmp)
        => asc ? rows.OrderBy(key, cmp) : rows.OrderByDescending(key, cmp);

    private static IOrderedEnumerable<RetainerTableRow> DirThen<TKey>(IOrderedEnumerable<RetainerTableRow> rows, Func<RetainerTableRow, TKey> key, bool asc, IComparer<TKey> cmp)
        => asc ? rows.ThenBy(key, cmp) : rows.ThenByDescending(key, cmp);
}

internal enum RetainerDisplayKind
{
    // The only retainer holding the item.
    Single,
    // Sum over every scanned retainer holding an item that several retainers hold.
    Total,
    // One retainer's share under a total row.
    Detail,
}

internal readonly record struct RetainerDisplayRow(RetainerTableRow Row, RetainerDisplayKind Kind);

internal static class RetainerTableRows
{
    public const string AllRetainersLabel = "All retainers";

    // Groups already filtered and sorted rows by item, in order of first appearance. An item held by several retainers gets a
    // total line (counting every scanned retainer, not just the filtered ones) followed by its detail lines.
    public static IReadOnlyList<RetainerDisplayRow> Group(IReadOnlyList<RetainerTableRow> filtered, IReadOnlyList<RetainerTableRow> all)
    {
        var byItemAll = all.GroupBy(r => r.ItemId).ToDictionary(g => g.Key, g => g.ToList());
        var result = new List<RetainerDisplayRow>();
        foreach (var group in filtered.GroupBy(r => r.ItemId))
        {
            var holders = byItemAll.TryGetValue(group.Key, out var list) ? list : group.ToList();
            if (holders.Count <= 1)
            {
                foreach (var row in group)
                    result.Add(new(row, RetainerDisplayKind.Single));
                continue;
            }

            var first = group.First();
            var captured = holders.Select(r => r.CapturedAtUtc).Where(t => t.HasValue).DefaultIfEmpty(null).Min();
            result.Add(new(new RetainerTableRow(first.ItemId, first.ItemName, 0, AllRetainersLabel,
                holders.Sum(r => r.NQ), holders.Sum(r => r.HQ), captured, holders.Any(r => r.IsStale)), RetainerDisplayKind.Total));
            foreach (var row in group)
                result.Add(new(row, RetainerDisplayKind.Detail));
        }

        return result;
    }

    // Flattens page rows into one row per (retainer, item). Retainers with no items (empty or never scanned) have no rows.
    public static IReadOnlyList<RetainerTableRow> Build(
        IEnumerable<RetainerPageRow> pages,
        Func<uint, string> itemName,
        Func<ulong, int, string> retainerName)
    {
        var rows = new List<RetainerTableRow>();
        foreach (var page in pages)
        {
            var name = retainerName(page.RetainerId, page.Position);
            foreach (var item in page.Items)
                rows.Add(new RetainerTableRow(item.ItemId, itemName(item.ItemId), page.RetainerId, name, item.NQ, item.HQ, page.CapturedAtUtc, page.IsStale));
        }

        return rows;
    }
}
