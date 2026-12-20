using System;
using System.Collections.Generic;
using System.Linq;
using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

// Retainers table: search, per-column filters, hidden-column behavior and multi-sort.
public class RetainerTableModelTests
{
    private static readonly DateTime T = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private static readonly RetainerTableRow[] Rows =
    [
        new(1, "Copper Ore", 11, "Alpha", 10, 0, T, false),
        new(1, "Copper Ore", 12, "Beta", 3, 2, T.AddHours(-60), true),
        new(2, "Iron Ore", 11, "Alpha", 0, 7, T, false),
        new(3, "Rock Salt", 12, "Beta", 5, 0, T.AddHours(-60), true),
    ];

    private static string[] Names(IEnumerable<RetainerTableRow> rows) => rows.Select(r => $"{r.ItemName}@{r.RetainerName}").ToArray();

    [Fact]
    public void DefaultSortIsItemThenRetainer()
        => Assert.Equal(["Copper Ore@Alpha", "Copper Ore@Beta", "Iron Ore@Alpha", "Rock Salt@Beta"], Names(new RetainerTableQuery().Apply(Rows)));

    [Fact]
    public void GlobalSearchMatchesItemOrRetainerNameCaseInsensitively()
    {
        Assert.Equal(["Copper Ore@Alpha", "Copper Ore@Beta"], Names(new RetainerTableQuery { Search = "copper" }.Apply(Rows)));
        Assert.Equal(["Copper Ore@Beta", "Rock Salt@Beta"], Names(new RetainerTableQuery { Search = "beta" }.Apply(Rows)));
    }

    [Fact]
    public void ColumnFiltersCombineWithSearch()
    {
        var query = new RetainerTableQuery { Search = "ore", NqMin = 5 };
        Assert.Equal(["Copper Ore@Alpha"], Names(query.Apply(Rows)));
    }

    [Fact]
    public void RetainerFilterIsMultiSelect()
        => Assert.Equal(["Copper Ore@Alpha", "Iron Ore@Alpha"], Names(new RetainerTableQuery { Retainers = [11] }.Apply(Rows)));

    [Fact]
    public void QuantityFiltersUseMinAndMaxWithZeroMeaningNoBound()
    {
        Assert.Equal(["Copper Ore@Beta", "Rock Salt@Beta"], Names(new RetainerTableQuery { TotalMin = 5, TotalMax = 5 }.Apply(Rows)));
        Assert.Equal(["Iron Ore@Alpha"], Names(new RetainerTableQuery { HqMin = 6 }.Apply(Rows)));
    }

    [Fact]
    public void FreshnessFilterSplitsFreshAndStale()
    {
        Assert.Equal(2, new RetainerTableQuery { Freshness = RetainerFreshnessFilter.Stale }.Apply(Rows).Count);
        Assert.Equal(2, new RetainerTableQuery { Freshness = RetainerFreshnessFilter.Fresh }.Apply(Rows).Count);
    }

    [Fact]
    public void HiddenColumnFilterDoesNotExcludeRows()
    {
        var query = new RetainerTableQuery { NqMin = 100 };
        var visibleWithoutNq = new HashSet<RetainerTableColumn> { RetainerTableColumn.Item, RetainerTableColumn.Retainer };

        Assert.Empty(query.Apply(Rows));
        Assert.Equal(4, query.Apply(Rows, visibleWithoutNq).Count);
        Assert.False(query.HasFilters(visibleWithoutNq));
    }

    [Fact]
    public void GlobalSearchStillWorksWhenItemAndRetainerColumnsAreHidden()
    {
        var visible = new HashSet<RetainerTableColumn> { RetainerTableColumn.Total };
        Assert.Equal(2, new RetainerTableQuery { Search = "copper" }.Apply(Rows, visible).Count);
    }

    [Fact]
    public void MultiColumnSortAppliesInOrderWithDirection()
    {
        var query = new RetainerTableQuery();
        query.Sorts.Add(new(RetainerTableColumn.Retainer, true));
        query.Sorts.Add(new(RetainerTableColumn.Total, false));

        // Beta's rows tie on total (5 each) and fall back to item name.
        Assert.Equal(["Copper Ore@Alpha", "Iron Ore@Alpha", "Copper Ore@Beta", "Rock Salt@Beta"], Names(query.Apply(Rows)));
    }

    [Fact]
    public void LastScannedSortPutsNeverScannedFirstWhenAscending()
    {
        var rows = new[] { Rows[0], Rows[1] };
        var query = new RetainerTableQuery();
        query.Sorts.Add(new(RetainerTableColumn.LastScanned, true));

        Assert.Equal(["Copper Ore@Beta", "Copper Ore@Alpha"], Names(query.Apply(rows)));
    }

    [Fact]
    public void ClearAllResetsSearchAndEveryFilter()
    {
        var query = new RetainerTableQuery { Search = "x", ItemFilter = "y", Retainers = [11], NqMin = 1, HqMax = 2, TotalMin = 3, Freshness = RetainerFreshnessFilter.Stale };

        query.ClearAll();

        Assert.False(query.HasFilters());
        Assert.Equal(4, query.Apply(Rows).Count);
    }

    [Fact]
    public void ClearColumnOnlyClearsThatColumn()
    {
        var query = new RetainerTableQuery { ItemFilter = "ore", NqMin = 2 };

        query.ClearColumn(RetainerTableColumn.NQ);

        Assert.Equal([RetainerTableColumn.Item], query.ActiveColumns());
    }

    [Fact]
    public void FlatteningSkipsRetainersWithoutItems()
    {
        var pages = new RetainerPageRow[]
        {
            new(11, 1, RetainerPageState.HasItems, T, false, [new RetainerPageItem(1, 4, 1)]),
            new(12, 2, RetainerPageState.Empty, T, false, []),
            new(13, 3, RetainerPageState.NeverScanned, null, false, []),
        };

        var rows = RetainerTableRows.Build(pages, id => $"Item {id}", (id, pos) => $"Retainer {pos}");

        var row = Assert.Single(rows);
        Assert.Equal(("Item 1", "Retainer 1", 4, 1), (row.ItemName, row.RetainerName, row.NQ, row.HQ));
    }
}

public class RetainerGroupingTests
{
    private static readonly DateTime T = new(2026, 12, 19, 12, 0, 0, DateTimeKind.Utc);

    private static readonly RetainerTableRow[] All =
    [
        new(1, "Copper Ore", 11, "Alpha", 10, 0, T, false),
        new(1, "Copper Ore", 12, "Beta", 5, 3, T.AddHours(-60), true),
        new(2, "Rock Salt", 11, "Alpha", 7, 0, T, false),
    ];

    [Fact]
    public void MultiRetainerItemGetsTotalThenDetailsAndSingleStaysSingle()
    {
        var rows = RetainerTableRows.Group(new RetainerTableQuery().Apply(All), All);

        Assert.Equal([RetainerDisplayKind.Total, RetainerDisplayKind.Detail, RetainerDisplayKind.Detail, RetainerDisplayKind.Single], rows.Select(r => r.Kind).ToArray());
        var total = rows[0].Row;
        Assert.Equal((15, 3, 18, "All retainers", true), (total.NQ, total.HQ, total.Total, total.RetainerName, total.IsStale));
        Assert.Equal(T.AddHours(-60), total.CapturedAtUtc);
    }

    [Fact]
    public void RetainerFilterNarrowsDetailsButTotalCountsEveryRetainer()
    {
        var filtered = new RetainerTableQuery { Retainers = [12] }.Apply(All);

        var rows = RetainerTableRows.Group(filtered, All);

        Assert.Equal(2, rows.Count);
        Assert.Equal(18, rows[0].Row.Total);
        Assert.Equal("Beta", rows[1].Row.RetainerName);
    }
}
