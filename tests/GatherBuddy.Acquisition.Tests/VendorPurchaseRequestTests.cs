using GatherBuddy.Crafting;
using GatherBuddy.Plugin;
using GatherBuddy.Vulcan.Vendors;
using Xunit;

namespace GatherBuddy.Acquisition.Tests;

public sealed class VendorPurchaseRequestTests
{
    private const string Request = """{"version":1,"caller":"Test","requestId":"one","items":[{"itemId":100,"quantity":20}]}""";

    [Fact]
    public void V1PreservesItsUnbudgetedContract()
    {
        Assert.True(VendorPurchaseRequest.TryParse(Request, budgeted: false, out var request, out var reason), reason);
        Assert.Null(request!.MaximumGil);
        Assert.False(VendorPurchaseRequest.TryParse(WithBudget("200"), budgeted: false, out _, out _));
        Assert.False(VendorPurchaseRequest.TryParse(Request, budgeted: true, out _, out _));
    }

    [Theory]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("\"200\"")]
    [InlineData("null")]
    public void BudgetEndpointRejectsInvalidGilCaps(string budget)
        => Assert.False(VendorPurchaseRequest.TryParse(WithBudget(budget), budgeted: true, out _, out _));

    [Theory]
    [InlineData(199, 200, false)]
    [InlineData(200, 199, false)]
    [InlineData(200, 200, true)]
    public void BudgetedOrderNeedsACompletePlanUnderCapAndBalance(int cap, int balance, bool expected)
    {
        Assert.True(VendorPurchaseRequest.TryParse(WithBudget(cap.ToString()), budgeted: true, out var request, out var reason), reason);
        var policy = ResolvedVendorPurchasePolicy.Resolve(new AutomaticVendorPurchasePolicy
        {
            Enabled = true,
            MaximumGilSpendPerRun = request!.MaximumGil,
        });
        var input = new MaterialAcquisitionPlanningInput(Guid.NewGuid(), policy,
            [new(100, IngredientQualityDemand.FromPreferNQ(20))],
            [new(100, 1, VendorCurrencyGroup.Gil, 10, 1, VendorShopType.GilShop, new(10, "Vendor", 20))],
            new Dictionary<uint, AcquisitionInventory>(), new Dictionary<uint, ulong> { [1] = (ulong)balance },
            new(new Dictionary<uint, ulong>(), new Dictionary<uint, ulong>()));
        var plan = MaterialAcquisitionPlanner.Plan(input);
        Assert.Equal(expected, request.AcceptsPlan(plan));
        Assert.True((request with { MaximumGil = null }).AcceptsPlan(plan));
    }

    private static string WithBudget(string value) => Request[..^1] + ",\"maximumGil\":" + value + "}";
}
