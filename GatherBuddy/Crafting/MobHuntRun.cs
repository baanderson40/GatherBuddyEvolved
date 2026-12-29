namespace GatherBuddy.Crafting;

internal sealed class MobHuntRun(uint mobId, int target)
{
    public const int KillCap = 999;
    public bool Accepted { get; set; }
    public bool? Completed { get; private set; }
    public bool StopWanted { get; set; }
    public bool StopSent { get; private set; }

    public void ObserveDone(uint id, bool done)
    {
        if (id != mobId || Completed.HasValue) return;
        Accepted = true;
        Completed = done;
    }

    public bool ObserveInventory(int actual, bool inCombat)
    {
        if (actual >= target) StopWanted = true;
        if (!StopWanted || !Accepted || Completed.HasValue || StopSent || inCombat) return false;
        StopSent = true;
        return true;
    }
}

/// <summary>
/// Restarting Hunter after it finishes a patrol short of the target. WahTools gives up after a fixed number of patrol
/// rounds; field mobs respawn about 30 s later, so wait and hunt again until the target is met. A run of rounds that
/// collect nothing ends the loop so a mob that never appears can't hold the queue forever.
/// </summary>
internal static class MobHuntRespawn
{
    public const long WaitMs = 30_000;
    public const int MaxBarrenRounds = 5;

    /// <param name="barrenRounds">Consecutive rounds without a drop, including this one when it gained nothing.</param>
    public static bool ShouldRestart(bool stopWanted, int have, int target, int barrenRounds)
        => !stopWanted && have >= 0 && have < target && barrenRounds < MaxBarrenRounds;

    public static int NextBarrenRounds(int barrenRounds, int gainedThisRound)
        => gainedThisRound > 0 ? 0 : barrenRounds + 1;
}
