using System;

namespace GatherBuddy.Crafting;

internal enum WithdrawalConfirmation
{
    // The bag count rose by at least the expected amount.
    Confirmed,
    // Not there yet; the transfer may still be in flight.
    Waiting,
    // Timed out with fewer items than expected. Gained says how many actually arrived.
    Short,
}

public enum RestockOutcomeKind
{
    SkippedBagsCover,
    NoMatchingStock,
    Complete,
    Partial,
    RetrievalFailed,
}

internal static class RestockOutcome
{
    public static RestockOutcomeKind Classify(bool hadTargets, int withdrawn, int unmet)
        => !hadTargets ? RestockOutcomeKind.NoMatchingStock
            : unmet <= 0 ? RestockOutcomeKind.Complete
            : withdrawn > 0 ? RestockOutcomeKind.Partial
            : RestockOutcomeKind.RetrievalFailed;

    public static string Describe(RestockOutcomeKind kind, int withdrawn, int unmet)
        => kind switch
        {
            RestockOutcomeKind.SkippedBagsCover => "Restock skipped: bags already cover the craft.",
            RestockOutcomeKind.NoMatchingStock => "Restock: no matching stock on retainers.",
            RestockOutcomeKind.Complete => $"Restock complete: {withdrawn} item(s) withdrawn.",
            RestockOutcomeKind.Partial => $"Restock partial: {withdrawn} withdrawn, {unmet} still missing.",
            _ => $"Restock failed: nothing could be withdrawn ({unmet} item(s) missing).",
        };
}

// Pure rule for "did the withdrawal reach the bags" (plan section 9, item 1). The executor used to reduce the remaining
// target when it sent the command; a rejected transfer (full bags, changed stock) then looked like success.
internal static class WithdrawalConfirmationRule
{
    public static WithdrawalConfirmation Decide(int expected, int bagBefore, int bagNow, TimeSpan elapsed, TimeSpan timeout, out int gained)
    {
        gained = Math.Max(0, bagNow - bagBefore);
        if (expected <= 0 || gained >= expected)
            return WithdrawalConfirmation.Confirmed;

        return elapsed >= timeout ? WithdrawalConfirmation.Short : WithdrawalConfirmation.Waiting;
    }

    // Targets unmet when the retainer is left: remaining HQ + NQ summed over targets.
    public static int UnmetTotal(System.Collections.Generic.IEnumerable<(int RemainingHQ, int RemainingNQ)> targets)
    {
        var unmet = 0;
        foreach (var (hq, nq) in targets)
            unmet += Math.Max(0, hq) + Math.Max(0, nq);
        return unmet;
    }
}
