using System;

namespace GatherBuddy.Marketboard;

public enum MarketboardPurchaseScope
{
    CrossDc,
    CrossWorld,
    HomeWorld,
}

/// <summary>Global settings for Market Board shortage purchases.</summary>
public sealed class MarketboardPurchaseSettings
{
    public bool Enabled { get; set; }
    public bool RequireApproval { get; set; } = true;
    public MarketboardPurchaseScope Scope { get; set; } = MarketboardPurchaseScope.CrossDc;
    public int AllowedPriceOveragePercent { get; set; } = 15;
    public ulong? GilCapPerShortage { get; set; }

    public bool Normalize()
    {
        var changed = false;
        if (!Enum.IsDefined(Scope))
        {
            Scope = MarketboardPurchaseScope.CrossDc;
            changed = true;
        }

        var overage = Math.Clamp(AllowedPriceOveragePercent, 0, 100);
        if (overage != AllowedPriceOveragePercent)
        {
            AllowedPriceOveragePercent = overage;
            changed = true;
        }

        if (GilCapPerShortage == 0)
        {
            GilCapPerShortage = null;
            changed = true;
        }

        return changed;
    }
}
