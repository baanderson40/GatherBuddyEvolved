using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class SettledMaterialDemandTests
{
    [Theory]
    [InlineData(1, 1, 1, 32, 32, 0)] // Normal success: need advances before the next craft.
    [InlineData(1, 0, 1, 32, 34, 2)] // Failed synthesis: spent ingredients are genuinely missing.
    [InlineData(3, 2, 2, 30, 30, 0)] // Partial quick synthesis: unattempted entry did not spend ingredients.
    [InlineData(3, 2, 3, 28, 30, 2)] // One attempted entry failed.
    public void OnlyConfirmedResultsRemoveIngredientDemand(
        int requested, int produced, int spentCrafts, int have, int need, int missing)
    {
        var queue = Enumerable.Repeat(new PendingCraft(1, 2, 1,
            new Dictionary<uint, IngredientQualityDemand> { [3] = IngredientQualityDemand.FromPreferNQ(2) }), 17).ToArray();
        var confirmed = CraftReadiness.ConfirmedCrafts(0, produced, 1, requested);
        var remaining = CraftReadiness.ExternalRequirements(queue[confirmed..])[3];
        Assert.Equal(34 - 2 * spentCrafts, have);
        Assert.Equal(need, remaining.Total);
        Assert.Equal(missing, remaining.ConsumeSplit(have, 0, out _, out _).Total);
    }
}
