using GatherBuddy.Marketboard;
using Xunit;

namespace GatherBuddy.Compatibility.Tests;

public class MarketboardItemNameMatchTests
{
    private const string Eyepatch = "The Faces We Wear - Studded Eyepatch (Right)";

    [Fact]
    public void TruncatedSearchQueryMatchesTheFullName()
    {
        Assert.True(MarketboardItemNameMatch.QueryMatches("The Faces We Wear - Studded Eyepatch (Ri", Eyepatch));
        Assert.True(MarketboardItemNameMatch.QueryMatches("Torch", "Torch"));
    }

    [Fact]
    public void QueryForADifferentItemWithTheSamePrefixIsRejected()
    {
        Assert.False(MarketboardItemNameMatch.QueryMatches("The Faces We Wear - Tinted Goggles", Eyepatch));
        Assert.False(MarketboardItemNameMatch.QueryMatches("Torch", "Torchtail"));
    }

    [Fact]
    public void TruncatedRowLabelNeedsAVerifiedCatalogId()
    {
        string[] row = ["8", "The Faces We Wear - Studded Eyepat..."];
        Assert.True(MarketboardItemNameMatch.RowTextMatches(row, Eyepatch, catalogIdVerified: true));
        Assert.False(MarketboardItemNameMatch.RowTextMatches(row, Eyepatch, catalogIdVerified: false));
    }

    [Fact]
    public void TruncatedRowLabelOfAnotherItemIsRejected()
    {
        string[] row = ["The Faces We Wear - Tinted Gog..."];
        Assert.False(MarketboardItemNameMatch.RowTextMatches(row, Eyepatch, catalogIdVerified: true));
    }
}
