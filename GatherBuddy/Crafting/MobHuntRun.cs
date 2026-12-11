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
