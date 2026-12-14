using GatherBuddy.Crafting;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using Xunit;

namespace GatherBuddy.Compatibility.Tests;

public class GatherableSourceBoundaryTests
{
    [Fact]
    public void FishingAlternativeKeepsTheCanonicalDemandUsedByFeesh()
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

        Assert.Contains("Canonical", Calls("AutoGatherListsManager", "GetInventoryDemandProgress"));
        Assert.Contains("Canonical", Calls("AutoGatherListsManager", "HasActiveDemand"));
        var select = Calls("ActiveItemList", "UpdateItemsToGather");
        Assert.Contains("CanUseAlternativeFishingSource", select);
        Assert.Contains("SameLocation", select);
        Assert.Contains("IntersectMoochUptime", select);
        Assert.Contains("IntersectPredatorUptime", select);
        Assert.Contains("GetRemainingDemand", Calls("AutoGather", "StartFeeshTrip"));
    }
}
