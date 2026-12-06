using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Marketboard;

public sealed record MarketboardStackPlan(uint NeededQuantity, uint PlannedQuantity, ulong EstimatedGil,
    IReadOnlyList<MarketListing> Stacks)
{
    public uint Overage => PlannedQuantity > NeededQuantity ? PlannedQuantity - NeededQuantity : 0;
}

internal sealed record MarketboardRoute(MarketboardStackPlan Plan, int BoardTrips, bool ReturnHome)
{
    internal const ulong EstimatedBoardTripGil = 100;
    public ulong TravelGil => (ulong)BoardTrips * EstimatedBoardTripGil; // Board access, not the world visit command.
    public decimal TotalGil => (decimal)Plan.EstimatedGil + TravelGil;
    public int Stops => BoardTrips + (ReturnHome ? 1 : 0);
    public override string ToString()
        => $"{Plan.EstimatedGil:N0} gil in stacks + {TravelGil:N0} estimated travel, {BoardTrips} board trip(s), return home={ReturnHome}, {Plan.Overage} extra";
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

    internal static bool TryPlanRoute(uint shortage, bool isHq, ulong budget, IEnumerable<MarketListing> offers,
        string? currentWorld, string? homeWorld, bool boardOpen, int fewerStopsPremium, string? liveReplacementWorld,
        int stayPremium, out MarketboardRoute? selected, out string comparison, bool listingCostOnly = false)
    {
        selected = null;
        comparison = "No covering Market Board route within the purchase budget.";
        if (shortage == 0 || budget == 0) return false;

        var candidates = offers.Where(offer => offer.Quantity > 0 && offer.PricePerUnit > 0 && offer.IsHq == isHq
                && !string.IsNullOrWhiteSpace(offer.WorldName) && offer.StackTotalWithTax <= budget)
            .OrderBy(offer => offer.StackTotalWithTax).ThenBy(offer => offer.Quantity)
            .ThenBy(offer => offer.WorldName, StringComparer.OrdinalIgnoreCase).ToArray();
        var states = new Dictionary<RouteState, Node> { [default] = new(0, null, -1) };
        var work = 0L;
        // Within a world, keep separate states for plans that have already paid for this board.
        foreach (var world in Enumerable.Range(0, candidates.Length)
                     .GroupBy(index => candidates[index].WorldName, StringComparer.OrdinalIgnoreCase))
        {
            var current = SameWorld(world.Key, currentWorld);
            var home = SameWorld(world.Key, homeWorld);
            var local = SameWorld(world.Key, liveReplacementWorld);
            var group = states.ToDictionary(pair => (State: pair.Key, UsedWorld: false), pair => pair.Value);
            foreach (var index in world)
            {
                var offer = candidates[index];
                var cost = offer.StackTotalWithTax;
                work += group.Count;
                if (work > 8_000_000)
                {
                    comparison = "Too many Market Board route combinations to safely evaluate.";
                    return false;
                }
                foreach (var (entry, previous) in group.ToArray())
                {
                    var state = entry.State;
                    if (state.Quantity >= shortage || previous.Cost > budget - cost) continue;
                    var quantity = (ulong)state.Quantity + (uint)offer.Quantity;
                    if (quantity > uint.MaxValue) continue;
                    var next = state with
                    {
                        Quantity = (uint)quantity,
                        BoardTrips = state.BoardTrips + (!entry.UsedWorld && !(current && boardOpen) ? 1 : 0),
                        VisitsAway = state.VisitsAway || !home,
                        CanFinishAtHome = state.CanFinishAtHome || home && !current,
                        IncludesReplacementWorld = state.IncludesReplacementWorld || local && offer.TotalTax.HasValue,
                    };
                    var key = (next, true);
                    var total = previous.Cost + cost;
                    if (!group.TryGetValue(key, out var existing) || total < existing.Cost)
                        group[key] = new(total, previous, index);
                }
                if (group.Count > MaximumStates)
                {
                    comparison = "Too many Market Board route combinations to safely evaluate.";
                    return false;
                }
            }
            states.Clear();
            foreach (var (entry, node) in group)
                if (!states.TryGetValue(entry.State, out var existing) || node.Cost < existing.Cost)
                    states[entry.State] = node;
        }

        var covering = states.Where(pair => pair.Key.Quantity >= shortage)
            .Select(pair =>
            {
                var state = pair.Key;
                var returnHome = !string.IsNullOrEmpty(homeWorld) && !state.CanFinishAtHome && state.VisitsAway;
                var total = (decimal)pair.Value.Cost
                    + (listingCostOnly ? 0 : (ulong)state.BoardTrips * MarketboardRoute.EstimatedBoardTripGil);
                return (State: state, Node: pair.Value, ReturnHome: returnHome, Total: total,
                    Stops: state.BoardTrips + (returnHome ? 1 : 0));
            })
            .OrderBy(route => route.Total).ThenBy(route => route.Stops).ThenBy(route => route.State.Quantity).ToArray();
        if (covering.Length == 0) return false;

        var cheapest = covering[0];
        var fewer = covering.Where(route => route.Total * 100 <= cheapest.Total * (100 + fewerStopsPremium))
            .OrderBy(route => route.Stops).ThenBy(route => route.Total).ThenBy(route => route.State.Quantity).First();
        var localReplacement = covering.FirstOrDefault(route => route.State.IncludesReplacementWorld);
        var useReplacement = localReplacement.Node != null && localReplacement.Total * 100 <= cheapest.Total * (100 + stayPremium)
            && localReplacement.Stops <= fewer.Stops;
        var chosen = useReplacement ? localReplacement : fewer;
        var cheapestTravel = (ulong)cheapest.State.BoardTrips * MarketboardRoute.EstimatedBoardTripGil;
        var cheapestDescription = $"{cheapest.Node.Cost:N0} gil in stacks + {cheapestTravel:N0} estimated travel, {cheapest.Stops} stops";
        var fewerAlternative = covering.Where(route => route.Stops < cheapest.Stops)
            .OrderBy(route => route.Total).ThenBy(route => route.Stops).FirstOrDefault();
        var stacks = new List<MarketListing>();
        for (var node = chosen.Node; node is { OfferIndex: >= 0 }; node = node.Previous)
            stacks.Add(candidates[node.OfferIndex]);
        var ordered = stacks.GroupBy(stack => stack.WorldName, StringComparer.OrdinalIgnoreCase)
            .OrderByDescending(world => SameWorld(world.Key, currentWorld))
            .ThenBy(world => SameWorld(world.Key, homeWorld))
            .ThenByDescending(world => world.Sum(stack => (long)stack.Quantity))
            .ThenBy(world => world.Key, StringComparer.OrdinalIgnoreCase)
            .SelectMany(world => world.OrderByDescending(stack => stack.Quantity).ThenBy(stack => stack.StackTotalWithTax))
            .ToArray();
        selected = new(new(shortage, chosen.State.Quantity, chosen.Node.Cost, ordered), chosen.State.BoardTrips, chosen.ReturnHome);
        var alternativeTravel = (ulong)fewerAlternative.State.BoardTrips * MarketboardRoute.EstimatedBoardTripGil;
        var alternative = fewerAlternative.Node == null ? "none"
            : $"{fewerAlternative.Node.Cost:N0} gil in stacks + {alternativeTravel:N0} estimated travel, {fewerAlternative.Stops} stops";
        comparison = $"Cheapest: {cheapestDescription}; best fewer-stop alternative: {alternative}; selected: {selected}"
            + $" ({(useReplacement ? "stay-on-world" : "fewer-stops")} premium {(useReplacement ? stayPremium : fewerStopsPremium)}%).";
        return true;
    }

    private static bool SameWorld(string? left, string? right)
        => string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private readonly record struct RouteState(uint Quantity, int BoardTrips, bool VisitsAway, bool CanFinishAtHome,
        bool IncludesReplacementWorld);
}
