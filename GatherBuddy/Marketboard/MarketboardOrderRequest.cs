using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;

namespace GatherBuddy.Marketboard;

internal sealed record MarketboardOrderRequest(string Item, uint Quantity, uint MaximumGil, bool IsHq, string? Scope);

internal static class MarketboardOrderCommand
{
    internal const string Usage = "/vmb buy <item ID | \"exact item name\"> <quantity> <max gil> [--hq] [--scope <dc|world|home|world name>]";

    public static bool TryParseBuy(string arguments, out MarketboardOrderRequest? request)
    {
        request = null;
        if (!TryTokenize(arguments, out var tokens) || tokens.Count < 4
            || !tokens[0].Equals("buy", StringComparison.OrdinalIgnoreCase)
            || !uint.TryParse(tokens[2], NumberStyles.None, CultureInfo.InvariantCulture, out var quantity) || quantity == 0
            || !uint.TryParse(tokens[3], NumberStyles.None, CultureInfo.InvariantCulture, out var maxGil) || maxGil == 0)
            return false;

        var hq = false;
        string? scope = null;
        for (var i = 4; i < tokens.Count; i++)
        {
            if (tokens[i].Equals("--hq", StringComparison.OrdinalIgnoreCase) && !hq)
                hq = true;
            else if (tokens[i].Equals("--scope", StringComparison.OrdinalIgnoreCase) && scope == null
                && i + 1 < tokens.Count && !tokens[i + 1].StartsWith("--", StringComparison.Ordinal))
                scope = tokens[++i];
            else
                return false;
        }
        request = new(tokens[1], quantity, maxGil, hq, scope);
        return true;
    }

    internal static bool TryTokenize(string input, out List<string> tokens)
    {
        tokens = [];
        for (var start = 0; start < input.Length;)
        {
            if (char.IsWhiteSpace(input[start]))
            {
                start++;
                continue;
            }

            var quoted = input[start] == '"';
            var end = quoted ? ++start : start;
            while (end < input.Length && input[end] != '"' && (quoted || !char.IsWhiteSpace(input[end])))
                end++;

            var token = input[start..end].Trim();
            if (token.Length == 0 || (quoted
                    ? end == input.Length || end + 1 < input.Length && !char.IsWhiteSpace(input[end + 1])
                    : end < input.Length && input[end] == '"'))
                return false;
            tokens.Add(token);
            start = quoted ? end + 1 : end;
        }
        return true;
    }
}

internal sealed record MarketboardOrderWorld(uint Id, string Name, string DataCenter, uint Region)
{
    public MarketTravelDestination Destination(MarketCatalogItem item, bool hq)
        => new(Id, Name, DataCenter, item.ItemId, item.Name, hq);
}

internal sealed record MarketboardOrderScope(MarketScope Lookup, IReadOnlyList<MarketboardOrderWorld> Worlds)
{
    public static MarketboardOrderScope? Resolve(string key, MarketboardOrderWorld home, IReadOnlyList<MarketboardOrderWorld> worlds)
    {
        var name = key.Trim();
        var preset = name.ToLowerInvariant();
        var matching = worlds.Where(world => preset switch
        {
            "dc" => world.Region == home.Region,
            "world" => string.Equals(world.DataCenter, home.DataCenter, StringComparison.OrdinalIgnoreCase),
            "home" => world.Id == home.Id,
            _ => string.Equals(world.Name, name, StringComparison.OrdinalIgnoreCase),
        }).ToArray();
        if (matching.Length == 0) return null;

        MarketTarget[] targets;
        if (preset is "world" or "dc")
        {
            targets = matching.Select(world => world.DataCenter).Distinct(StringComparer.OrdinalIgnoreCase)
                .Select(dc => new MarketTarget(dc, dc, dc)).ToArray();
        }
        else
        {
            targets = matching.Select(world => new MarketTarget(world.Id.ToString(CultureInfo.InvariantCulture),
                world.Name, world.DataCenter, IsWorld: true)).ToArray();
        }
        var label = preset is "dc" or "world" or "home" ? preset : matching[0].Name;
        return new(new MarketScope($"order:{label}", label, targets), matching);
    }

    public static string DefaultKey(MarketboardPurchaseScope configured) => configured switch
    {
        MarketboardPurchaseScope.HomeWorld => "home",
        MarketboardPurchaseScope.CrossWorld => "world",
        _ => "dc",
    };
}
