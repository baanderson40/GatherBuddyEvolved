using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

public enum MobDropSource { BicolorGemstones, Hunter, MarketBoard }

public sealed class MobHuntSettings
{
    public bool Enabled { get; set; }
    public List<MobDropSource> Priority { get; set; } = [.. Enum.GetValues<MobDropSource>()];

    internal static MobHuntSettings Resolve(VendorPurchaseOverrideMode mode, MobHuntSettings global, MobHuntSettings? custom)
        => mode switch
        {
            VendorPurchaseOverrideMode.Disabled => new(),
            VendorPurchaseOverrideMode.Custom when custom != null => custom.Snapshot(),
            _ => global.Snapshot(),
        };

    public MobHuntSettings Snapshot() => new()
    {
        Enabled = Enabled,
        Priority = (Priority ?? []).Where(Enum.IsDefined).Concat(Enum.GetValues<MobDropSource>()).Distinct().ToList(),
    };
}
