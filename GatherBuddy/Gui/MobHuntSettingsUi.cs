using Dalamud.Bindings.ImGui;
using GatherBuddy.Crafting;
using RebornMaterial;

namespace GatherBuddy.Gui;

internal static class MobHuntSettingsUi
{
    public static bool Draw(MobHuntSettings settings)
    {
        if (!ImGui.CollapsingHeader("Mob hunting")) return false;

        var enabled = settings.Enabled;
        var changed = M3Widgets.RowSwitch("Enable mob hunting", ref enabled,
            "Use WahTools Hunter for automatic mob-drop shortages. One hunt, capped at 999 kills, per material.");
        if (changed) settings.Enabled = enabled;
        if (!settings.Enabled) return changed;

        M3Text.Draw("Mob-drop source priority", M3TextStyle.Body);
        var order = settings.Snapshot().Priority;
        if (PriorityListUi.Draw("##mobDropPriority", order, static source => source switch
        {
            MobDropSource.BicolorGemstones => "Bicolor Gemstones",
            MobDropSource.Hunter => "WahTools Hunter",
            _ => "Market Board",
        }))
        {
            settings.Priority = order;
            changed = true;
        }
        if (!MobHuntService.Available)
            M3Text.Draw("Enable the Hunter module in WahTools to use this source.", M3TextStyle.Warning);
        return changed;
    }
}
