using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Vulcan.Vendors;
using Xunit;

namespace GatherBuddy.Compatibility.Tests;

public class VendorConfirmationTests
{
    [Theory]
    [InlineData(2)]  // Shop: Iron Ore
    [InlineData(8)]  // ShopExchangeItem
    [InlineData(16)] // ShopExchangeCurrency
    public void DirectShopSelectionMatchesManualRowClicks(int row)
    {
        var arguments = SelectionArguments("ShopSelectionArguments", row, 1u);

        Assert.Equal(4, arguments.Length);
        Assert.Equal(new[] { 0, row, 1 }, arguments.Take(3).Select(value => Assert.IsType<int>(value)));
        Assert.Equal(AtkValueType.Undefined, Assert.IsType<AtkValue>(arguments[3]).Type);
    }

    [Theory]
    [InlineData(0u, 1u, 1u)]
    [InlineData(4u, 0u, 1u)]
    [InlineData(8u, 7u, 7u)]
    public void InclusionShopSelectionUsesUnsignedLiveRowAndQuantity(uint row, uint requested, uint expected)
    {
        var arguments = SelectionArguments("InclusionShopSelectionArguments", row, requested);

        Assert.Equal(3, arguments.Length);
        Assert.Equal(14, Assert.IsType<int>(arguments[0]));
        Assert.Equal(row, Assert.IsType<uint>(arguments[1]));
        Assert.Equal(expected, Assert.IsType<uint>(arguments[2]));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GrandCompanySelectionKeepsUndefinedSlotsAndQuantityDialogMetadata(bool opensCurrencyExchange)
    {
        var arguments = SelectionArguments("GrandCompanySelectionArguments", 22, 3u, opensCurrencyExchange, 5119u, 26001u, 200u);

        Assert.Equal(9, arguments.Length);
        Assert.Equal(new[] { 0, 22, opensCurrencyExchange ? 1 : 3 },
            arguments.Take(3).Select(value => Assert.IsType<int>(value)));
        Assert.Equal(AtkValueType.Undefined, Assert.IsType<AtkValue>(arguments[3]).Type);
        Assert.True(Assert.IsType<bool>(arguments[4]));
        Assert.Equal(opensCurrencyExchange, Assert.IsType<bool>(arguments[5]));
        if (opensCurrencyExchange)
            Assert.Equal(new[] { 5119u, 26001u, 200u }, arguments.Skip(6).Select(value => Assert.IsType<uint>(value)));
        else
            Assert.All(arguments.Skip(6), value => Assert.Equal(AtkValueType.Undefined, Assert.IsType<AtkValue>(value).Type));
    }

    [Fact]
    public unsafe void DisabledOkDoesNotDispatchConfirmation()
    {
        AtkComponentNode owner = default;
        AtkComponentButton button = default;
        button.AtkComponentBase.OwnerNode = &owner;
        AddonSelectYesno addon = default;
        addon.YesButton = &button;
        var dialog = new AddonMaster.SelectYesno(&addon);

        var tryYes = typeof(AddonMaster.SelectYesno).GetMethod("TryYes", BindingFlags.Instance | BindingFlags.NonPublic)!;
        Assert.False(Assert.IsType<bool>(tryYes.Invoke(dialog, null)));
        Assert.False(button.IsEnabled);
    }

    [Fact]
    public void SubmittedPurchaseOnlyWaitsForSettlement()
    {
        using var file = File.OpenRead(typeof(VendorPurchaseManager).Assembly.Location);
        using var pe = new PEReader(file);
        var metadata = pe.GetMetadataReader();
        var type = Assert.Single(metadata.TypeDefinitions,
            handle => metadata.GetString(metadata.GetTypeDefinition(handle).Name) == nameof(VendorPurchaseManager));
        var method = Assert.Single(metadata.GetTypeDefinition(type).GetMethods(),
            handle => metadata.GetString(metadata.GetMethodDefinition(handle).Name) == "UpdateWaitingForPurchaseComplete");
        var calls = TeleportNativeBoundaryTests.Calls(pe, metadata, method).ToArray();

        Assert.Contains("TryAdvancePurchaseProgress", calls);
        Assert.DoesNotContain("TryConfirmPurchase", calls);
        Assert.DoesNotContain("TryConfirmYesNo", calls);
    }

    private static object[] SelectionArguments(string methodName, params object[] arguments)
        => Assert.IsType<object[]>(typeof(VendorInteractionHelper)
            .GetMethod(methodName, BindingFlags.Static | BindingFlags.NonPublic)!.Invoke(null, arguments));
}
