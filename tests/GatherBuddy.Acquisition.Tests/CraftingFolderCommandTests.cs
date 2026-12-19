using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class CraftingFolderCommandTests
{
    [Theory]
    [InlineData("Workshops/Sub Stuff", "Workshops/Sub Stuff", false)]
    [InlineData("--include-subfolders Workshops/Sub Stuff", "Workshops/Sub Stuff", true)]
    [InlineData("  --INCLUDE-SUBFOLDERS   Root  ", "Root", true)]
    [InlineData("-- --odd", "--odd", false)]
    [InlineData("--include-subfolders -- --odd", "--odd", true)]
    public void ParsesOptionsThenTakesTheRestAsPath(string argument, string path, bool include)
    {
        Assert.True(CraftingFolderCommand.TryParse(argument, out var parsedPath, out var parsedInclude, out _));
        Assert.Equal(path, parsedPath);
        Assert.Equal(include, parsedInclude);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("--include-subfolders")]
    [InlineData("--")]
    public void EmptyPathIsRejected(string argument)
        => Assert.False(CraftingFolderCommand.TryParse(argument, out _, out _, out _));

    [Fact]
    public void UnknownOptionIsRejectedWithItsName()
    {
        Assert.False(CraftingFolderCommand.TryParse("--recursive Work", out _, out _, out var error));
        Assert.Contains("--recursive", error);
    }

    [Theory]
    [InlineData("Workshops/Sub Stuff", false)]
    [InlineData("Workshops/Sub Stuff", true)]
    [InlineData("-odd", false)]
    [InlineData("--odd/Inner", true)]
    public void CopiedCommandParsesBackToTheSameFolder(string path, bool include)
    {
        var command = CraftingFolderCommand.FormatFolder(path, include);
        const string prefix = "/vulcan craft-folder ";
        Assert.StartsWith(prefix, command);
        Assert.True(CraftingFolderCommand.TryParse(command[prefix.Length..], out var parsedPath, out var parsedInclude, out _));
        Assert.Equal(path, parsedPath);
        Assert.Equal(include, parsedInclude);
    }

    [Fact]
    public void ListCommandUsesTheListId()
        => Assert.Equal("/vulcan craft-list 42", CraftingFolderCommand.FormatList(42));
}
