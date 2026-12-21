using System;
using Dalamud.Bindings.ImGui;
using GatherBuddy.Marketboard;
using GatherBuddy.RebornUI.Settings;

namespace GatherBuddy.Gui;

internal static class MarketboardPurchaseSettingsUi
{
    private static readonly string[] ScopeNames = ["Cross-DC", "Cross-World", "Home World"];

    public static void DrawGlobal()
    {
        if (Draw(GatherBuddy.Config.AutomaticMarketboardPurchases, "GlobalMarketboardPurchases"))
            GatherBuddy.Config.Save();
    }

    internal static bool Draw(MarketboardPurchaseSettings settings, string id)
    {
        var changed = settings.Normalize();
        ImGui.PushID(id);
        if (ImGui.CollapsingHeader("Market Board"))
        {
            // Standard settings rows: same padding as the other pages, and descriptions follow the Inline descriptions setting.
            changed |= SettingRows.Switch("Enable automatic Market Board purchases",
                "Applies to eligible Other-source shortages on the next Gather + Craft run.",
                settings.Enabled, v => settings.Enabled = v);

            var on = settings.Enabled;
            changed |= SettingRows.Switch("Require approval for each stack",
                "When off, Gather + Craft can buy planned stacks without asking. Price, gil cap, and live balance checks still apply. Applies to the next run.",
                settings.RequireApproval, v => settings.RequireApproval = v, on);

            changed |= SettingRows.Switch("Allow fallback for non-gil vendor items",
                "When off, Gather + Craft skips Market Board purchases for items with a known non-gil vendor exchange, even when that currency is disabled or unaffordable. Applies to the next run.",
                settings.AllowNonGilVendorFallback, v => settings.AllowNonGilVendorFallback = v, on);

            changed |= SettingRows.Switch("Buy timed-node shortages",
                "After regular gather targets are fulfilled, consider buying Auto mining and botany shortages if the next timed window is far enough away.",
                settings.BuyTimedNodeShortages, v => settings.BuyTimedNodeShortages = v, on);

            changed |= SettingRows.Number("Minimum wait",
                "Real minutes until the next timed window before shortages are bought.",
                settings.TimedNodeWaitMinutes, 1, 1440, v => settings.TimedNodeWaitMinutes = Math.Clamp(v, 1, 1440), 1, "min",
                on && settings.BuyTimedNodeShortages);

            changed |= SettingRows.Combo("Search scope",
                "Cross-DC searches all supported data centers; Cross-World searches your data center; Home World stays on your home world.",
                (int)settings.Scope, ScopeNames, v => settings.Scope = (MarketboardPurchaseScope)v, enabled: on);

            changed |= SettingRows.Slider("Fewer stops premium",
                "Percent more Vulcan may pay for a covering plan with fewer stops, including estimated board travel. Purchase limits still apply.",
                settings.FewerStopsPremiumPercent, 0, 100, v => settings.FewerStopsPremiumPercent = v, enabled: on);

            changed |= SettingRows.Slider("Stay-on-world premium",
                "Percent more a replacement stack on the current world may cost if a crafting offer is gone. Manual Travel and purchase uses it as its unit-price allowance.",
                settings.AllowedPriceOveragePercent, 0, 100, v => settings.AllowedPriceOveragePercent = v, enabled: on);

            var limited = settings.GilCapPerShortage.HasValue;
            changed |= SettingRows.Switch("Limit cumulative gil per shortage",
                "Off: no cap per shortage. Current available gil still limits each purchase.",
                limited, v => settings.GilCapPerShortage = v ? 1000ul : null, on);
            if (settings.GilCapPerShortage.HasValue)
            {
                var cap = checked((int)Math.Min(settings.GilCapPerShortage.Value, int.MaxValue));
                changed |= SettingRows.Number("Gil cap per shortage", null, cap, 1, int.MaxValue,
                    v => settings.GilCapPerShortage = (ulong)Math.Max(1, v), 100, "gil", on);
            }
        }
        ImGui.PopID();
        return changed;
    }
}
