namespace GatherBuddy.Crafting;

/// <summary>Quantity scaling for gather-only actions that plan every repeat of a crafting list as one batch.</summary>
public static class CraftingListRepeat
{
    /// <summary>Recipe quantity across <paramref name="repeatCount"/> runs (at least one run), saturating at int.MaxValue.</summary>
    public static int Total(int quantity, int repeatCount)
        => quantity <= 0 ? quantity : (int)System.Math.Min(int.MaxValue, (long)quantity * System.Math.Max(1, repeatCount));
}
