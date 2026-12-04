using GatherBuddy.Crafting;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public class CraftingFolderInventoryTests
{
    [Fact]
    public void RepeatedDeliverablesAccumulateWhileSpareStockRemainsUsable()
    {
        var folder = new CraftingFolderInventory();
        const uint plates = 1;
        const uint ingots = 2;
        var beforeFirst = new AcquisitionInventory(3, 2);
        var afterFirst = new AcquisitionInventory(33, 2);
        Assert.True(folder.TryReserve(plates, 30, 30, beforeFirst, afterFirst));
        Assert.Equal(beforeFirst, folder.Available(plates, afterFirst));
        Assert.Equal(new AcquisitionInventory(2, 0), folder.Available(ingots, new(2, 0)));

        var afterSecond = new AcquisitionInventory(53, 12);
        Assert.True(folder.TryReserve(plates, 30, 30, afterFirst, afterSecond));
        Assert.Equal(new AcquisitionInventory(50, 10), folder.Reserved(plates));
        Assert.Equal(beforeFirst, folder.Available(plates, afterSecond));
    }

    [Fact]
    public void ReservedOutputsDoNotSatisfyLaterCraftIngredientRequirements()
    {
        const uint plates = 1;
        var folder = new CraftingFolderInventory();
        Assert.True(folder.TryReserve(plates, 30, 30, default, new(20, 10)));
        var craft = new PendingCraft(10, 2, 1, new Dictionary<uint, IngredientQualityDemand>
        {
            [plates] = IngredientQualityDemand.FromPreferHQ(10),
        });
        var inventory = new Dictionary<uint, AcquisitionInventory> { [plates] = folder.Available(plates, new(26, 10)) };
        Assert.Equal(4, CraftReadiness.Missing(craft, inventory)[plates].Total);
        Assert.Equal(0, folder.LimitQuickSynth(plates, new(30, 10), 10, 1, allowHQ: true));
        Assert.Equal(1, folder.LimitQuickSynth(plates, new(30, 10), 10, 4, allowHQ: false));
    }

    [Fact]
    public void ConflictingQualityChangesDoNotCreateAnOutputReservation()
    {
        var folder = new CraftingFolderInventory();
        Assert.False(folder.TryReserve(1, 3, 3, new(10, 0), new(8, 5)));
        Assert.False(folder.TryReserve(1, 3, 3, new(10, 0), new(14, 0)));
        Assert.Equal(default, folder.Reserved(1));
    }

    [Fact]
    public void PendingTurnInDoesNotCountAsSupplyForARecipeThatUsesTheSameItem()
    {
        var deliverable = new PendingCraft(10, 1, 3, new Dictionary<uint, IngredientQualityDemand>());
        var consumer = new PendingCraft(20, 2, 1, new Dictionary<uint, IngredientQualityDemand>
        {
            [1] = IngredientQualityDemand.FromPreferHQ(2),
        });
        Assert.Equal(2, CraftReadiness.ExternalRequirements([deliverable, consumer])[1].Total);
        Assert.Empty(CraftReadiness.ExternalRequirements([deliverable with { IsPrecraft = true }, consumer]));
    }
}
