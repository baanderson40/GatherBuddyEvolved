using System;
using Dalamud.Bindings.ImGui;
using GatherBuddy.Marketboard;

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
            var enabled = settings.Enabled;
            if (ImGui.Checkbox("Enable automatic Market Board purchases", ref enabled))
            {
                settings.Enabled = enabled;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Applies to eligible Other-source shortages on the next Gather + Craft run.");

            ImGui.BeginDisabled(!settings.Enabled);
            var requireApproval = settings.RequireApproval;
            if (ImGui.Checkbox("Require approval for each stack", ref requireApproval))
            {
                settings.RequireApproval = requireApproval;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("When off, Gather + Craft can buy planned stacks without asking. Price, gil cap, and live balance checks still apply. Changes apply to the next run.");

            var allowNonGilVendorFallback = settings.AllowNonGilVendorFallback;
            if (ImGui.Checkbox("Allow fallback for non-gil vendor items", ref allowNonGilVendorFallback))
            {
                settings.AllowNonGilVendorFallback = allowNonGilVendorFallback;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("When off, Gather + Craft skips Market Board purchases for items with a known non-gil vendor exchange, even when that currency is disabled or unaffordable. Changes apply to the next run.");

            var buyTimed = settings.BuyTimedNodeShortages;
            if (ImGui.Checkbox("Buy timed-node shortages", ref buyTimed))
            {
                settings.BuyTimedNodeShortages = buyTimed;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("After regular gather targets are fulfilled, consider buying Auto mining and botany shortages if the next timed window is far enough away.");
            ImGui.BeginDisabled(!buyTimed);
            var wait = settings.TimedNodeWaitMinutes;
            ImGui.SetNextItemWidth(VulcanUiScaling.Scaled(180f));
            if (ImGui.InputInt("Minimum wait (real minutes)", ref wait))
            {
                settings.TimedNodeWaitMinutes = Math.Clamp(wait, 1, 1440);
                changed = true;
            }
            ImGui.EndDisabled();

            var scope = (int)settings.Scope;
            ImGui.SetNextItemWidth(VulcanUiScaling.Scaled(180f));
            if (ImGui.Combo("Search scope", ref scope, ScopeNames, ScopeNames.Length))
            {
                settings.Scope = (MarketboardPurchaseScope)scope;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Cross-DC searches all supported data centers; Cross-World searches your data center; Home World stays on your home world.");

            var fewerStops = settings.FewerStopsPremiumPercent;
            ImGui.SetNextItemWidth(VulcanUiScaling.Scaled(240f));
            if (ImGui.SliderInt("Fewer stops premium", ref fewerStops, 0, 100, "%d%%"))
            {
                settings.FewerStopsPremiumPercent = fewerStops;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("How much more Vulcan may pay for a covering plan with fewer stops, including estimated board travel. Purchase limits still apply.");

            var overage = settings.AllowedPriceOveragePercent;
            ImGui.SetNextItemWidth(VulcanUiScaling.Scaled(240f));
            if (ImGui.SliderInt("Stay-on-world premium", ref overage, 0, 100, "%d%%"))
            {
                settings.AllowedPriceOveragePercent = overage;
                changed = true;
            }
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("If a crafting offer is gone, how much more the revised shortage plan may cost to buy a replacement stack on the current world. Manual Travel and purchase uses this percentage as its unit-price allowance.");

            var limited = settings.GilCapPerShortage.HasValue;
            if (ImGui.Checkbox("Limit cumulative gil per shortage", ref limited))
            {
                settings.GilCapPerShortage = limited ? 1000ul : null;
                changed = true;
            }
            ImGui.SameLine();
            if (limited)
            {
                var cap = checked((int)Math.Min(settings.GilCapPerShortage ?? 1000ul, int.MaxValue));
                ImGui.SetNextItemWidth(VulcanUiScaling.Scaled(180f));
                if (ImGui.InputInt("gil##MarketboardGilCap", ref cap, 100, 1000))
                {
                    cap = Math.Max(1, cap);
                    settings.GilCapPerShortage = (ulong)cap;
                    changed = true;
                }
            }
            else
            {
                ImGui.TextDisabled("Unlimited");
                if (ImGui.IsItemHovered()) ImGui.SetTooltip("No cumulative Market Board purchase cap per shortage. Current available gil still limits each purchase.");
            }
            ImGui.EndDisabled();
        }
        ImGui.PopID();
        return changed;
    }
}
