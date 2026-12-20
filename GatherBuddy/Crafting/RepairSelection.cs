namespace GatherBuddy.Crafting;

public enum RepairMethod
{
    None,
    Self,
    Npc,
}

// Pure ordering rule shared by Vulcan crafting and Auto Gather: the preferred method first, the other as fallback.
internal static class RepairSelection
{
    public static RepairMethod Choose(bool npcFirst, bool selfPossible, bool npcPossible)
    {
        if (npcFirst)
            return npcPossible ? RepairMethod.Npc : selfPossible ? RepairMethod.Self : RepairMethod.None;
        return selfPossible ? RepairMethod.Self : npcPossible ? RepairMethod.Npc : RepairMethod.None;
    }

    public static string NoneReason(bool selfPossible, bool npcFirst, string npcProblem)
        => selfPossible ? "" : $"no repair method available (self-repair needs the repair job level and Dark Matter; NPC repair: {npcProblem})";
}
