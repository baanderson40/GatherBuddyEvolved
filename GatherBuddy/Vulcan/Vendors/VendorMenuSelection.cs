using System;
using System.Collections.Generic;
using System.Text.RegularExpressions;

namespace GatherBuddy.Vulcan.Vendors;

internal readonly record struct VendorMenuStep(int FallbackIndex, string? ExpectedLabel);
internal readonly record struct VendorMenuEntry(string Label, bool Disabled);
internal enum VendorMenuSelectionResult { Ready, Missing, Ambiguous, Disabled }

internal static class VendorMenuSelection
{
    private static readonly Regex Whitespace = new(@"\s+");

    internal static VendorMenuSelectionResult Resolve(VendorMenuStep step, IReadOnlyList<VendorMenuEntry> entries,
        out int index)
    {
        index = step.FallbackIndex;
        if (!string.IsNullOrWhiteSpace(step.ExpectedLabel))
        {
            var expected = Normalize(step.ExpectedLabel);
            index = -1;
            if (expected.Length == 0) return VendorMenuSelectionResult.Missing;
            for (var i = 0; i < entries.Count; i++)
            {
                if (!string.Equals(expected, Normalize(entries[i].Label), StringComparison.OrdinalIgnoreCase)) continue;
                if (index >= 0) return VendorMenuSelectionResult.Ambiguous;
                index = i;
            }
        }

        if (index < 0 || index >= entries.Count) return VendorMenuSelectionResult.Missing;
        return entries[index].Disabled ? VendorMenuSelectionResult.Disabled : VendorMenuSelectionResult.Ready;
    }

    private static string Normalize(string? label)
        => label == null ? string.Empty : Whitespace.Replace(label, " ").Trim().TrimEnd('.', '。').TrimEnd();
}
