using System;

namespace GatherBuddy.Marketboard;

public enum MarketboardPurchaseScope
{
    CrossDc,
    CrossWorld,
    HomeWorld,
}

/// <summary>Settings for automatic Market Board shortage purchases.</summary>
public sealed class MarketboardPurchaseSettings
{
    public bool Enabled { get; set; }
    public bool RequireApproval { get; set; } = true;
    public bool AllowNonGilVendorFallback { get; set; } = true;
    public bool BuyTimedNodeShortages { get; set; }
    public int TimedNodeWaitMinutes { get; set; } = 15;
    public MarketboardPurchaseScope Scope { get; set; } = MarketboardPurchaseScope.CrossDc;
    public int AllowedPriceOveragePercent { get; set; } = 15;
    public int FewerStopsPremiumPercent { get; set; }
    public ulong? GilCapPerShortage { get; set; }

    public MarketboardPurchaseSettings Clone()
    {
        var copy = (MarketboardPurchaseSettings)MemberwiseClone();
        copy.Normalize();
        return copy;
    }

    public bool Normalize()
    {
        var changed = false;
        var fewerStopsPremium = Math.Clamp(FewerStopsPremiumPercent, 0, 100);
        if (fewerStopsPremium != FewerStopsPremiumPercent)
        {
            FewerStopsPremiumPercent = fewerStopsPremium;
            changed = true;
        }
        var wait = Math.Clamp(TimedNodeWaitMinutes, 1, 1440);
        if (wait != TimedNodeWaitMinutes)
        {
            TimedNodeWaitMinutes = wait;
            changed = true;
        }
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
