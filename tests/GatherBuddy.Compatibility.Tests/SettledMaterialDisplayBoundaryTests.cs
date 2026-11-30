using GatherBuddy.Crafting;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace GatherBuddy.Compatibility.Tests;

public class SettledMaterialDisplayBoundaryTests
{
    [Fact]
    public void PendingCraftDefersRebuildAndSettledResultRefreshesBothCounts()
    {
        using var file = File.OpenRead(typeof(CraftingQueueProgress).Assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        string[] Calls(string typeName, string methodName)
        {
            var type = Assert.Single(metadata.TypeDefinitions,
                h => metadata.GetString(metadata.GetTypeDefinition(h).Name) == typeName);
            var method = Assert.Single(metadata.GetTypeDefinition(type).GetMethods(),
                h => metadata.GetString(metadata.GetMethodDefinition(h).Name) == methodName);
            return TeleportNativeBoundaryTests.Calls(pe, metadata, method).ToArray();
        }

        var draw = Calls("CraftingMaterialsWindow", "DrawContents");
        Assert.Contains("get_HasUnsettledMaterialConsumption", draw);
        Assert.Contains("get_MaterialResultRevision", draw);
        Assert.Contains("RefreshSettledMaterialDisplay", draw);
        Assert.Equal(2, draw.Count(call => call == "DrawMaterialView"));
        Assert.Contains("Disabled", draw);
        Assert.Contains("EmptyState", Calls("CraftingMaterialsWindow", "DrawMaterialView"));
        Assert.True(Array.IndexOf(draw, "get_HasUnsettledMaterialConsumption") < Array.IndexOf(draw, "RebuildMaterialView"));
        var result = Calls("CraftingQueueProcessor", "UpdateCraftResult");
        Assert.Contains("set_MaterialResultRevision", result);
        Assert.True(Array.IndexOf(result, "ConfirmedCrafts") < Array.IndexOf(result, "set_MaterialResultRevision"));
        Assert.Contains("CaptureRemainingMaterialDisplayDemands", Calls("CraftingMaterialsWindow", "RebuildMaterialView"));
        Assert.Contains("InvalidateMaterialCaches", Calls("CraftingListEditor", "RefreshSettledMaterialDisplay"));
    }
}
