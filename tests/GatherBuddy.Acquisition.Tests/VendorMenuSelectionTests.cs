using GatherBuddy.Vulcan.Vendors;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class VendorMenuSelectionTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void UniqueLiveLabelWinsOverTheStoredPositionOrMissingPath(int fallbackIndex)
    {
        VendorMenuEntry[] entries = [new("Purchase Gear", false), new("  Purchase \u00A0 Items. ", false)];

        Assert.Equal(VendorMenuSelectionResult.Ready,
            VendorMenuSelection.Resolve(new(fallbackIndex, "Purchase Items"), entries, out var index));
        Assert.Equal(1, index);
    }

    [Fact]
    public void DuplicateLabelsAreAmbiguousEvenWhenOneMatchesTheStoredPosition()
    {
        VendorMenuEntry[] entries = [new("Purchase Items", false), new("Purchase Items.", true)];

        Assert.Equal(VendorMenuSelectionResult.Ambiguous,
            VendorMenuSelection.Resolve(new(0, "Purchase Items"), entries, out _));
    }

    [Fact]
    public void MissingKnownLabelDoesNotFallBackToAnotherEntry()
    {
        VendorMenuEntry[] entries = [new("Purchase Gear", false)];

        Assert.Equal(VendorMenuSelectionResult.Missing,
            VendorMenuSelection.Resolve(new(0, "Purchase Items"), entries, out _));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("Purchase Items")]
    public void DisabledEntryIsNotSelectable(string? expectedLabel)
    {
        VendorMenuEntry[] entries = [new("Purchase Items", true)];

        Assert.Equal(VendorMenuSelectionResult.Disabled,
            VendorMenuSelection.Resolve(new(0, expectedLabel), entries, out _));
    }

    [Fact]
    public void UnlabelledPathUsesOnlyAnInRangeEnabledIndex()
    {
        VendorMenuEntry[] entries = [new("Purchase Gear", false), new("Purchase Items", false)];

        Assert.Equal(VendorMenuSelectionResult.Ready,
            VendorMenuSelection.Resolve(new(1, null), entries, out var index));
        Assert.Equal(1, index);
        Assert.Equal(VendorMenuSelectionResult.Missing,
            VendorMenuSelection.Resolve(new(2, null), entries, out _));
    }
}
