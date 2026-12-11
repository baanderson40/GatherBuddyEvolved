using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using GatherBuddy.Crafting;
using RebornMaterial;
using System.Numerics;
using ImRaii = Dalamud.Interface.Utility.Raii.ImRaii;

namespace GatherBuddy.Gui;

public sealed class VendorPurchasePolicyPopup
{
    private CraftingListDefinition? _list;
    private VendorPurchaseListSettings _workingSettings = new();
    private Marketboard.MarketboardPurchaseSettings? _workingMarketboard;
    private MobHuntSettings? _workingMobHunting;

    internal static RebornUI.HostedPanelWindow CreateWindow()
        => new("GatherBuddyListVendorPurchases", "Material acquisition", new Vector2(560f, 620f),
            new Vector2(460f, 320f), bodyScrolls: false);

    public void Open(CraftingListDefinition list)
    {
        _list = list;
        _workingSettings = list.VendorPurchases.Clone();
        _workingMarketboard = list.CustomMarketboardPurchases?.Clone();
        _workingMobHunting = list.CustomMobHunting?.Snapshot();
        GatherBuddy.ListVendorPurchaseWindow?.Show(this, DrawContents, () => list.Name);
    }

    private void Close()
        => GatherBuddy.ListVendorPurchaseWindow?.Hide(this);

    private void DrawContents()
    {
        var footer = M3Widgets.ButtonHeight + M3.Space1 + ImGui.GetStyle().ItemSpacing.Y * 2f;
        using (var body = ImRaii.Child("##listVendorPurchaseBody", new Vector2(-1, -footer), false))
        {
            if (body)
            {
                using var card = M3Card.Begin("##listVendorPurchaseSettings", "Acquisition policy",
                    FontAwesomeIcon.ShoppingCart, M3.AccentFor(0));
                VendorPurchasePolicyUi.DrawListSettings(_workingSettings, ref _workingMarketboard, ref _workingMobHunting);
            }
        }

        ImGui.Dummy(new Vector2(0, M3.Space1));
        if (M3Widgets.Button("##saveVendorPurchasePolicy", "Save", M3ButtonStyle.Filled, FontAwesomeIcon.Save))
        {
            if (_list != null)
            {
                _list.VendorPurchases = _workingSettings.Clone();
                _list.CustomMarketboardPurchases = _workingMarketboard?.Clone();
                _list.CustomMobHunting = _workingMobHunting?.Snapshot();
                GatherBuddy.CraftingListManager.SaveList(_list);
                M3Snackbar.Show($"Saved material acquisition settings for {_list.Name}.");
            }
            Close();
        }

        ImGui.SameLine(0, M3.Space2);
        if (M3Widgets.Button("##cancelVendorPurchasePolicy", "Cancel", M3ButtonStyle.Text))
            Close();
    }
}
