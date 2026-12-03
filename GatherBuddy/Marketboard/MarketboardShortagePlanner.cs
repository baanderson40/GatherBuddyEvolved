using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Marketboard;

public sealed record MarketboardStackPlan(uint NeededQuantity, uint PlannedQuantity, ulong EstimatedGil,
    IReadOnlyList<MarketListing> Stacks)
{
    public uint Overage => PlannedQuantity > NeededQuantity ? PlannedQuantity - NeededQuantity : 0;
}

/// <summary>Finds the lowest-cost whole-stack combination covering a shortage.</summary>
public static class MarketboardShortagePlanner
{
    private const int MaximumStates = 100_000;

    public static bool TryPlan(uint shortage, bool isHq, ulong maximumGil, IEnumerable<MarketListing> offers,
        out MarketboardStackPlan? plan, out string reason, string? localWorld = null, int stayPremiumPercent = 0)
    {
        plan = null;
        reason = string.Empty;
        if (shortage == 0) { reason = "No shortage remains."; return false; }
        if (stayPremiumPercent is < 0 or > 100) { reason = "Stay-on-world premium is outside 0–100%."; return false; }
        if (maximumGil == 0) { reason = "No Market Board gil budget remains."; return false; }

        var candidates = offers
            .Where(offer => offer.Quantity > 0 && offer.PricePerUnit > 0
                && offer.IsHq == isHq
                && !string.IsNullOrWhiteSpace(offer.WorldName))
            // Process away stacks first so an already-covered shortage never gains a
            // redundant local stack just to qualify for the stay-on-world premium.
            .OrderBy(offer => string.Equals(offer.WorldName, localWorld, StringComparison.OrdinalIgnoreCase))
            .ThenBy(offer => offer.StackTotalWithTax)
            .ThenBy(offer => offer.Quantity)
            .ThenBy(offer => offer.WorldName, StringComparer.Ordinal)
            .ToArray();
        if (candidates.Length == 0)
        {
            reason = $"No eligible {(isHq ? "HQ" : "NQ")} stacks.";
            return false;
        }

        var maxQuantity = candidates.Max(offer => offer.Quantity);
        var quantityLimit = Math.Min((ulong)int.MaxValue, (ulong)shortage + (uint)maxQuantity - 1);
        var states = new Dictionary<(uint Quantity, bool IncludesLocal), Node> { [(0, false)] = new(0, null, -1) };
        for (var index = 0; index < candidates.Length; index++)
        {
            var offer = candidates[index];
            var cost = offer.StackTotalWithTax;
            var local = string.Equals(offer.WorldName, localWorld, StringComparison.OrdinalIgnoreCase);
            if (cost > maximumGil) continue;
            foreach (var (state, previous) in states.ToArray())
            {
                if (state.Quantity >= shortage) continue;
                var nextQuantity = (ulong)state.Quantity + (uint)offer.Quantity;
                if (nextQuantity > quantityLimit) continue;
                if (previous.Cost > maximumGil - cost) continue;
                var nextCost = previous.Cost + cost;
                var key = ((uint)nextQuantity, state.IncludesLocal || local);
                if (!states.TryGetValue(key, out var existing) || nextCost < existing.Cost)
                    states[key] = new(nextCost, previous, index);
            }
            if (states.Count > MaximumStates)
            {
                reason = "Too many stack combinations to safely evaluate.";
                return false;
            }
        }

        var covering = states.Where(pair => pair.Key.Quantity >= shortage)
            .OrderBy(pair => pair.Value.Cost)
            .ThenBy(pair => pair.Key.Quantity)
            .ToArray();
        var chosen = covering.FirstOrDefault();
        if (chosen.Value == null)
        {
            reason = $"No whole-stack combination covers {shortage} units within {maximumGil} gil.";
            return false;
        }

        var localPlan = covering.FirstOrDefault(pair => pair.Key.IncludesLocal);
        if (localPlan.Value != null && (localPlan.Value.Cost == chosen.Value.Cost
                ? localPlan.Key.Quantity <= chosen.Key.Quantity
                : (decimal)localPlan.Value.Cost * 100 <= (decimal)chosen.Value.Cost * (100 + stayPremiumPercent)))
            chosen = localPlan;

        var stacks = new List<MarketListing>();
        for (var node = chosen.Value; node.OfferIndex >= 0; node = node.Previous!)
            stacks.Add(candidates[node.OfferIndex]);
        stacks.Reverse();
        if (chosen.Key.IncludesLocal)
            stacks = stacks.OrderByDescending(stack => string.Equals(stack.WorldName, localWorld, StringComparison.OrdinalIgnoreCase)).ToList();
        plan = new(shortage, chosen.Key.Quantity, chosen.Value.Cost, stacks.AsReadOnly());
        return true;
    }

    private sealed record Node(ulong Cost, Node? Previous, int OfferIndex);
}
