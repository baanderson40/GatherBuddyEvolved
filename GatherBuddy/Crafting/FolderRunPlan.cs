using System;
using System.Collections.Generic;

namespace GatherBuddy.Crafting;

/// <summary>Where one entry of an expanded folder run sits: which folder list it is and which of its repeats.</summary>
internal readonly record struct FolderEntry(int ListNumber, int Pass, int Passes);

internal static class FolderRunPlan
{
    /// <summary>Expands each list by its repeat count, in order: counts [3,2] gives A,A,A,B,B.</summary>
    public static FolderEntry[] Expand(IReadOnlyList<int> repeatCounts)
    {
        var entries = new List<FolderEntry>();
        for (var number = 0; number < repeatCounts.Count; number++)
        {
            var passes = Math.Max(1, repeatCounts[number]);
            for (var pass = 1; pass <= passes; pass++)
                entries.Add(new FolderEntry(number + 1, pass, passes));
        }

        return entries.ToArray();
    }
}
