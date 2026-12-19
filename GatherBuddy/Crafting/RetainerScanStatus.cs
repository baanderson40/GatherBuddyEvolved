using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

public enum RetainerScanState
{
    // No retainers known (roster unreadable or the character owns none).
    NoRetainers,
    // Nothing scanned yet: planning would treat stock as unknown.
    NeverScanned,
    // Some owned retainers have no snapshot.
    Partial,
    // Every owned retainer has a snapshot, but at least one is older than the threshold.
    Stale,
    Fresh,
}

internal readonly record struct RetainerScanStatus(
    RetainerScanState State,
    int Owned,
    int Scanned,
    int StaleCount,
    DateTime? OldestUtc)
{
    // One line for the UI; empty when nothing needs the user's attention.
    public string Message(DateTime nowUtc)
    {
        switch (State)
        {
            case RetainerScanState.NeverScanned:
                return "Retainer stock has not been scanned yet. Open each retainer once at a summoning bell so Vulcan can count their items.";
            case RetainerScanState.Partial:
                return $"{Owned - Scanned} of {Owned} retainers have not been scanned. Open them at a summoning bell to include their stock.";
            case RetainerScanState.Stale when OldestUtc is { } oldest:
                var age = nowUtc - oldest;
                var text = age.TotalHours >= 48 ? $"{(int)age.TotalDays} days" : $"{Math.Max(1, (int)age.TotalHours)} hours";
                return $"{StaleCount} retainer(s) were last scanned over the stale threshold ago (oldest {text}). Open them to refresh their stock.";
            default:
                return string.Empty;
        }
    }
}

internal static class RetainerScanStatusCalculator
{
    public static RetainerScanStatus Compute(
        RetainerInventoryCache cache,
        ulong character,
        IReadOnlyCollection<ulong> ownedRetainers,
        DateTime nowUtc,
        TimeSpan staleAfter)
    {
        if (character == 0)
            return new RetainerScanStatus(RetainerScanState.NoRetainers, 0, 0, 0, null);

        // An unreadable roster falls back to what the cache knows, like NativeRetainerStockSource.
        var owned = ownedRetainers.Count > 0
            ? ownedRetainers.Where(id => id != 0).Distinct().ToList()
            : cache.GetSnapshots(character).Select(s => s.RetainerId).ToList();
        if (owned.Count == 0)
            return new RetainerScanStatus(RetainerScanState.NoRetainers, 0, 0, 0, null);

        var captured = owned
            .Select(id => cache.GetSnapshot(character, id)?.CapturedAtUtc)
            .Where(t => t != null)
            .Select(t => t!.Value)
            .ToList();
        DateTime? oldest = captured.Count > 0 ? captured.Min() : null;
        var stale = staleAfter > TimeSpan.Zero ? captured.Count(t => nowUtc - t > staleAfter) : 0;

        var state = captured.Count == 0 ? RetainerScanState.NeverScanned
            : captured.Count < owned.Count ? RetainerScanState.Partial
            : stale > 0 ? RetainerScanState.Stale
            : RetainerScanState.Fresh;
        return new RetainerScanStatus(state, owned.Count, captured.Count, stale, oldest);
    }
}
