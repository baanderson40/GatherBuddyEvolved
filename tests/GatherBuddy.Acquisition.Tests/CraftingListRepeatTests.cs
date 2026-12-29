using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class CraftingListRepeatTests
{
    [Theory]
    [InlineData(5, 1, 5)]
    [InlineData(5, 3, 15)]
    [InlineData(5, 0, 5)]    // Repeat is at least one run.
    [InlineData(0, 3, 0)]    // Empty rows stay empty.
    [InlineData(int.MaxValue, 2, int.MaxValue)]
    public void RecipeQuantityCoversEveryRun(int quantity, int repeat, int expected)
        => Assert.Equal(expected, CraftingListRepeat.Total(quantity, repeat));
}
