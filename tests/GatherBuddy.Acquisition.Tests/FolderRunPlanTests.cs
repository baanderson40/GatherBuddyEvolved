using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class FolderRunPlanTests
{
    [Fact]
    public void ExpandsEachListByItsRepeatCountInOrder()
    {
        var entries = FolderRunPlan.Expand([3, 2]);
        Assert.Equal(
            [new FolderEntry(1, 1, 3), new FolderEntry(1, 2, 3), new FolderEntry(1, 3, 3), new FolderEntry(2, 1, 2), new FolderEntry(2, 2, 2)],
            entries);
    }

    [Fact]
    public void SingleRepeatListsStayOnePass() =>
        Assert.Equal([new FolderEntry(1, 1, 1), new FolderEntry(2, 1, 1)], FolderRunPlan.Expand([1, 1]));

    [Fact]
    public void ZeroOrNegativeCountStillRunsOnce() =>
        Assert.Equal([new FolderEntry(1, 1, 1)], FolderRunPlan.Expand([0]));
}
