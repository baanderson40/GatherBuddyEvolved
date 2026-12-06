using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using GatherBuddy.Crafting;

namespace GatherBuddy.Plugin;

internal sealed record VendorPurchaseItemRequest(uint ItemId, uint Quantity);

internal sealed record VendorPurchaseRequest(string Caller, string RequestId, IReadOnlyList<VendorPurchaseItemRequest> Items, ulong? MaximumGil)
{
    private const int RequestVersion = 1;
    private const int MaximumItemsPerRequest = 50;

    // The original endpoint permits partial plans; a capped order must be coverable in full before execution.
    public bool AcceptsPlan(MaterialAcquisitionPlan plan)
        => !MaximumGil.HasValue || Items.All(item => plan.Allocations
            .Where(allocation => allocation.ItemId == item.ItemId)
            .Sum(allocation => (long)allocation.RequestedOutputQuantity) >= item.Quantity);

    public static bool TryParse(string json, bool budgeted, out VendorPurchaseRequest? request, out string error)
    {
        request = null;
        error = "Request JSON is required.";
        if (string.IsNullOrWhiteSpace(json) || json.Length > 32_768) return false;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) { error = "Request must be a JSON object."; return false; }
            var allowed = new HashSet<string>(StringComparer.Ordinal) { "version", "caller", "requestId", "currency", "items" };
            if (budgeted) allowed.Add("maximumGil");
            var unknown = root.EnumerateObject().Select(property => property.Name).FirstOrDefault(name => !allowed.Contains(name));
            if (unknown != null)
            {
                error = budgeted ? $"Unsupported request field '{unknown}'."
                    : $"Unsupported request field '{unknown}'. No budgets or other currencies are accepted.";
                return false;
            }

            if (!root.TryGetProperty("version", out var version) || !version.TryGetInt32(out var versionValue) || versionValue != RequestVersion)
            { error = $"Request version must be {RequestVersion}."; return false; }
            if (!root.TryGetProperty("caller", out var callerElement) || callerElement.ValueKind != JsonValueKind.String)
            { error = "Caller name is required."; return false; }
            var caller = callerElement.GetString()?.Trim() ?? string.Empty;
            if (caller.Length is < 1 or > 128 || caller.Any(char.IsControl)) { error = "Caller name must be 1–128 printable characters."; return false; }
            if (!root.TryGetProperty("requestId", out var requestIdElement) || requestIdElement.ValueKind != JsonValueKind.String)
            { error = "Caller requestId is required for idempotency."; return false; }
            var requestId = requestIdElement.GetString()?.Trim() ?? string.Empty;
            if (requestId.Length is < 1 or > 128 || requestId.Any(char.IsControl)) { error = "requestId must be 1–128 printable characters."; return false; }
            if (root.TryGetProperty("currency", out var currencyElement)
                && (currencyElement.ValueKind != JsonValueKind.String || !string.Equals(currencyElement.GetString(), "gil", StringComparison.OrdinalIgnoreCase)))
            { error = "Only gil purchases are supported."; return false; }
            if (!root.TryGetProperty("items", out var itemsElement) || itemsElement.ValueKind != JsonValueKind.Array)
            { error = "Items array is required."; return false; }
            ulong? maximumGil = null;
            if (budgeted)
            {
                if (!root.TryGetProperty("maximumGil", out var maximum) || maximum.ValueKind != JsonValueKind.Number
                    || !maximum.TryGetUInt64(out var cap) || cap == 0)
                { error = "maximumGil must be a positive unsigned integer."; return false; }
                maximumGil = cap;
            }
            var items = new List<VendorPurchaseItemRequest>();
            foreach (var element in itemsElement.EnumerateArray())
            {
                if (element.ValueKind != JsonValueKind.Object
                    || !element.TryGetProperty("itemId", out var itemIdElement) || !itemIdElement.TryGetUInt32(out var itemId) || itemId == 0
                    || !element.TryGetProperty("quantity", out var quantityElement) || !quantityElement.TryGetUInt32(out var quantity)
                    || quantity == 0 || quantity > int.MaxValue)
                { error = "Each item needs a nonzero itemId and quantity between 1 and 2147483647."; return false; }
                if (element.EnumerateObject().Any(property => property.Name is not ("itemId" or "quantity")))
                { error = "Item entries accept only itemId and quantity."; return false; }
                items.Add(new(itemId, quantity));
                if (items.Count > MaximumItemsPerRequest) { error = $"At most {MaximumItemsPerRequest} item rows are allowed."; return false; }
            }
            if (items.Count == 0) { error = "At least one item is required."; return false; }
            if (items.Select(item => item.ItemId).Distinct().Count() != items.Count)
            { error = "Duplicate item IDs are not allowed; combine quantities into one row."; return false; }

            request = new(caller, requestId, items.AsReadOnly(), maximumGil);
            error = string.Empty;
            return true;
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            error = $"Malformed request JSON: {ex.Message}";
            return false;
        }
    }
}
