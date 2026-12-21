using GatherBuddy.Crafting;
using System.Collections.Generic;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class RetainerNameBookTests
{
    private static Dictionary<ulong, string> Live(params (ulong Id, string Name)[] names)
    {
        var live = new Dictionary<ulong, string>();
        foreach (var (id, name) in names)
            live[id] = name;
        return live;
    }

    [Fact]
    public void SavedNamesFillInWhenTheLiveRosterIsEmpty()
    {
        var book = new RetainerNameBook();
        Assert.True(book.Merge(Live((11, "Alpha"), (12, "Beta"))));

        var resolved = book.Resolve(Live());

        Assert.Equal("Alpha", resolved[11]);
        Assert.Equal("Beta", resolved[12]);
    }

    [Fact]
    public void BlankLiveNamesNeverOverwriteSavedOnes()
    {
        var book = new RetainerNameBook();
        book.Merge(Live((11, "Alpha")));

        Assert.False(book.Merge(Live((11, ""), (12, "  "))));
        Assert.Equal("Alpha", book.Resolve(Live((11, "")))[11]);
        Assert.False(book.Resolve(Live()).ContainsKey(12));
    }

    [Fact]
    public void LiveNameWinsAndIsRemembered()
    {
        var book = new RetainerNameBook();
        book.Merge(Live((11, "Alpha")));

        Assert.True(book.Merge(Live((11, "Renamed"))));
        Assert.Equal("Renamed", book.Resolve(Live())[11]);
    }

    [Fact]
    public void NamesSurviveSerialization()
    {
        var book = new RetainerNameBook();
        book.Merge(Live((11, "Alpha")));

        var loaded = RetainerNameBook.Parse(book.Serialize());

        Assert.Equal("Alpha", loaded.Names[11]);
        Assert.Empty(RetainerNameBook.Parse("not json").Names);
        Assert.Empty(RetainerNameBook.Parse(null).Names);
    }

    [Fact]
    public void PruneDropsRetainersNoLongerOwnedButKeepsEverythingForAnUnreadRoster()
    {
        var book = new RetainerNameBook();
        book.Merge(Live((11, "Alpha"), (12, "Beta")));

        Assert.False(book.Prune([]));
        Assert.True(book.Prune([11]));
        Assert.Equal(["Alpha"], book.Names.Values);
    }
}
