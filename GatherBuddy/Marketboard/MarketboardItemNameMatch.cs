using System;
using System.Collections.Generic;

namespace GatherBuddy.Marketboard;

/// <summary>The game truncates long names in the search box (40 characters) and in result rows ("..."). Pure matching only.</summary>
public static class MarketboardItemNameMatch
{
    public const int SearchQueryLimit = 40;

    public static bool QueryMatches(string query, string itemName)
    {
        if (string.Equals(query, itemName, StringComparison.OrdinalIgnoreCase)) return true;
        return itemName.Length > SearchQueryLimit
            && string.Equals(query, itemName[..SearchQueryLimit].Trim(), StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>A truncated row label is only trustworthy when the caller also verified the catalog item ID.</summary>
    public static bool RowTextMatches(IEnumerable<string> texts, string itemName, bool catalogIdVerified)
    {
        foreach (var text in texts)
        {
            if (string.Equals(text, itemName, StringComparison.OrdinalIgnoreCase)) return true;
            if (!catalogIdVerified) continue;
            var trimmed = text.EndsWith("...", StringComparison.Ordinal) ? text[..^3]
                : text.EndsWith('…') ? text[..^1] : null;
            if (trimmed is { Length: > 8 } && itemName.StartsWith(trimmed, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }
}
