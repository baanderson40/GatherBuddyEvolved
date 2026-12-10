using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.ClientState.Objects.Types;
using Dalamud.Memory;
using FFXIVClientStructs.FFXIV.Client.Game.Control;
using FFXIVClientStructs.FFXIV.Client.Game.Event;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using System;
using System.Linq;
using System.Collections.Generic;
using System.Numerics;
using System.Text.RegularExpressions;
using DalamudObjectKind = global::Dalamud.Game.ClientState.Objects.Enums.ObjectKind;
using ValueType = FFXIVClientStructs.FFXIV.Component.GUI.AtkValueType;
using DiagnosticThrottleString = GatherBuddy.Utility.DiagnosticThrottle<string>;
using DiagnosticThrottle = GatherBuddy.Utility.DiagnosticThrottle;

namespace GatherBuddy.Vulcan.Vendors;

public static class VendorInteractionHelper
{
    private static readonly Dictionary<uint, uint[]> CurrencyIdsByIcon = new();
    private static readonly Type[] CustomTalkScriptTypes =
    [
        typeof(FateShop),
        typeof(GilShop),
        typeof(SpecialShop),
        typeof(GCShop),
        typeof(FccShop),
        typeof(InclusionShop),
        typeof(CollectablesShop),
        typeof(TopicSelect),
        typeof(PreHandler),
        typeof(CustomTalk),
    ];
    private static readonly int CustomTalkScriptTypeHash = RowRef.CreateTypeHash(CustomTalkScriptTypes);
    private readonly record struct ShopMenuSelectionKey(uint NpcId, VendorMenuShopType ShopType, uint ShopId);
    private sealed class ShopMenuSelectionState(IReadOnlyList<VendorMenuStep> steps)
    {
        public IReadOnlyList<VendorMenuStep> Steps { get; } = steps;
        public int NextStepIndex { get; set; }
        public nint LastSelectedMenu { get; set; }
        public string[] LastSelectedLabels { get; set; } = [];
    }
    private static readonly Dictionary<ShopMenuSelectionKey, ShopMenuSelectionState> ShopMenuSelectionStates = [];
    private static readonly DiagnosticThrottleString ConfirmationPromptDiagnostics = new(TimeSpan.FromSeconds(5), 32,
        comparer: StringComparer.OrdinalIgnoreCase);

    public static bool IsReadyToLeaveVendor()
        => GetVendorExitBlocker() == null;

    public static unsafe string? GetVendorExitBlocker()
    {
        if (IsAddonVisible("Shop"))
        {
            return "Shop addon still open";
        }

        if (IsAddonVisible("InclusionShop"))
        {
            return "InclusionShop addon still open";
        }

        if (IsAddonVisible("GrandCompanyExchange"))
        {
            return "GrandCompanyExchange addon still open";
        }

        if (IsAddonVisible("ShopExchangeItemDialog"))
        {
            return "ShopExchangeItemDialog still open";
        }

        if (IsAddonVisible("ShopExchangeCurrencyDialog"))
        {
            return "ShopExchangeCurrencyDialog still open";
        }

        if (IsAddonVisible("ShopExchangeCurrency"))
        {
            return "ShopExchangeCurrency still open";
        }

        if (IsAddonVisible("ShopExchangeItem"))
        {
            return "ShopExchangeItem still open";
        }

        if (IsAddonVisible("SelectString"))
        {
            return "SelectString still open";
        }

        if (IsAddonVisible("SelectIconString"))
        {
            return "SelectIconString still open";
        }

        if (IsAddonVisible("Talk"))
        {
            return "Talk dialog still open";
        }

        if (IsAddonVisible("SelectYesno"))
        {
            return "SelectYesno still open";
        }

        if (!GenericHelpers.IsScreenReady())
        {
            return "screen not ready";
        }

        if (global::GatherBuddy.Helpers.Player.IsAnimationLocked)
        {
            return "player animation locked";
        }

        if (Dalamud.Conditions[ConditionFlag.Occupied])
        {
            return "Occupied";
        }

        if (Dalamud.Conditions[ConditionFlag.Occupied39])
        {
            return "Occupied39";
        }

        if (Dalamud.Conditions[ConditionFlag.OccupiedInEvent])
        {
            return "OccupiedInEvent";
        }

        if (Dalamud.Conditions[ConditionFlag.OccupiedInQuestEvent])
        {
            return "OccupiedInQuestEvent";
        }

        if (Dalamud.Conditions[ConditionFlag.OccupiedSummoningBell])
        {
            return "OccupiedSummoningBell";
        }

        if (Dalamud.Conditions[ConditionFlag.BeingMoved])
        {
            return "BeingMoved";
        }

        if (Dalamud.Conditions[ConditionFlag.Casting])
        {
            return "Casting";
        }

        if (Dalamud.Conditions[ConditionFlag.Casting87])
        {
            return "Casting87";
        }

        if (Dalamud.Conditions[ConditionFlag.Jumping])
        {
            return "Jumping";
        }

        if (Dalamud.Conditions[ConditionFlag.Jumping61])
        {
            return "Jumping61";
        }

        if (Dalamud.Conditions[ConditionFlag.LoggingOut])
        {
            return "LoggingOut";
        }

        if (Dalamud.Conditions[ConditionFlag.Unconscious])
        {
            return "Unconscious";
        }

        if (Dalamud.Conditions[ConditionFlag.MountOrOrnamentTransition])
        {
            return "MountOrOrnamentTransition";
        }

        return null;
    }

    public static unsafe bool TryCloseGilShop()
    {
        if (!GenericHelpers.TryGetAddonByName<AtkUnitBase>("Shop", out var shop) || !shop->IsVisible)
        {
            return false;
        }

        shop->FireCallbackInt(-1);
        return true;
    }

    public static unsafe bool TryCloseInclusionShop()
    {
        if (!GenericHelpers.TryGetAddonByName("InclusionShop", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        addon->Close(true);
        return true;
    }

    public static unsafe bool TryCloseGrandCompanyExchange()
    {
        if (!GenericHelpers.TryGetAddonByName("GrandCompanyExchange", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        Callback.Fire(addon, true, -1);
        return true;
    }

    public static unsafe bool TryCloseShopExchangeItem()
    {
        if (!GenericHelpers.TryGetAddonByName("ShopExchangeItem", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        addon->Close(true);
        return true;
    }

    public static unsafe bool TryCloseShopExchangeCurrency()
    {
        if (!GenericHelpers.TryGetAddonByName("ShopExchangeCurrency", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        addon->Close(true);
        return true;
    }

    public static unsafe bool TryCloseShopExchangeItemDialog()
    {
        if (!GenericHelpers.TryGetAddonByName("ShopExchangeItemDialog", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        addon->Close(true);
        return true;
    }

    public static unsafe bool TryCloseShopExchangeCurrencyDialog()
    {
        if (!GenericHelpers.TryGetAddonByName("ShopExchangeCurrencyDialog", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        addon->Close(true);
        return true;
    }
    public static unsafe bool TryInteractWithTarget(VendorNpcLocation target)
    {
        var npc = FindLiveNpcObject(target);
        if (npc == null)
        {
            return false;
        }

        var targetSystem = TargetSystem.Instance();
        if (targetSystem == null)
        {
            GatherBuddy.Log.Warning("[VendorInteractionHelper] TargetSystem unavailable");
            return false;
        }

        targetSystem->Target = (GameObject*)npc.Address;
        targetSystem->OpenObjectInteraction((GameObject*)npc.Address);
        return true;
    }

    public static unsafe bool TryClickTalk()
    {
        if (!GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) || !talk->AtkUnitBase.IsVisible)
        {
            return false;
        }

        new AddonMaster.Talk((nint)talk).Click();
        return true;
    }


    public static unsafe bool TrySelectShopOption(VendorNpc vendor, out string? error)
        => TrySelectShopOption(vendor.NpcId, vendor.MenuShopType, vendor.ShopId, out error);

    public static unsafe bool TrySelectShopOption(uint npcId, VendorMenuShopType shopType, uint shopId, out string? error)
    {
        error = null;
        var key = new ShopMenuSelectionKey(npcId, shopType, shopId);
        var iconMenuVisible = GenericHelpers.TryGetAddonByName<AddonSelectIconString>("SelectIconString", out var iconMenu) && iconMenu->AtkUnitBase.IsVisible;
        var stringMenuVisible = GenericHelpers.TryGetAddonByName<AddonSelectString>("SelectString", out var stringMenu) && stringMenu->AtkUnitBase.IsVisible;
        if (iconMenuVisible == stringMenuVisible)
        {
            if (!iconMenuVisible && ShopMenuSelectionStates.TryGetValue(key, out var previous))
                previous.LastSelectedMenu = 0;
            return false;
        }

        var addon = iconMenuVisible ? &iconMenu->AtkUnitBase : &stringMenu->AtkUnitBase;
        var menu = iconMenuVisible ? &iconMenu->PopupMenu.PopupMenu : &stringMenu->PopupMenu.PopupMenu;
        if (!GenericHelpers.IsAddonReady(addon) || !TryReadVendorMenu(menu, out var entries))
            return false;
        if (!TryGetOrCreateShopMenuSelectionState(npcId, shopType, shopId, out var selectionState, out error))
        {
            return false;
        }

        var labels = entries.Select(entry => entry.Label).ToArray();
        if (selectionState.LastSelectedMenu == (nint)addon && labels.SequenceEqual(selectionState.LastSelectedLabels))
            return false; // Wait for the selected page to close or change.

        if (selectionState.NextStepIndex >= selectionState.Steps.Count)
        {
            ResetShopSelectionState(npcId, shopType, shopId);
            error = $"{DescribeMenuShopType(shopType)} menu path for vendor {npcId} and shop {shopId} was exhausted before the shop opened.";
            return false;
        }

        var step = selectionState.Steps[selectionState.NextStepIndex];
        var result = VendorMenuSelection.Resolve(step, entries, out var menuIndex);
        if (result != VendorMenuSelectionResult.Ready)
        {
            var option = step.ExpectedLabel ?? $"row {step.FallbackIndex}";
            var addonName = iconMenuVisible ? "SelectIconString" : "SelectString";
            error = $"{DescribeMenuShopType(shopType)} menu option '{option}' is {result.ToString().ToLowerInvariant()} in {addonName} for vendor {npcId} and shop {shopId}.";
            ResetShopSelectionState(npcId, shopType, shopId);
            return false;
        }

        if (!Callback.TryFire(addon, true, menuIndex)) return false;
        selectionState.NextStepIndex++;
        selectionState.LastSelectedMenu = (nint)addon;
        selectionState.LastSelectedLabels = labels;
        if (menuIndex != step.FallbackIndex)
            GatherBuddy.Log.Debug($"[VendorInteractionHelper] Matched '{step.ExpectedLabel}' at row {menuIndex} for vendor {npcId}, shop {shopId}.");
        return true;
    }

    internal static bool IsWaitingForShopMenu(VendorNpc vendor)
        => IsAddonVisible("SelectIconString") || IsAddonVisible("SelectString")
            || ShopMenuSelectionStates.TryGetValue(new(vendor.NpcId, vendor.MenuShopType, vendor.ShopId), out var state)
            && state.NextStepIndex > 0;

    private static unsafe bool TryReadVendorMenu(PopupMenu* menu, out VendorMenuEntry[] entries)
    {
        entries = [];
        if (menu->EntryCount <= 0 || menu->EntryNames == null || menu->List == null
            || menu->List->ListLength < menu->EntryCount || menu->List->IsUpdatePending)
            return false;

        entries = new VendorMenuEntry[menu->EntryCount];
        for (var i = 0; i < entries.Length; i++)
        {
            var text = (nint)menu->EntryNames[i].Value;
            if (text == 0) return false;
            var label = MemoryHelper.ReadSeStringNullTerminated(text).TextValue;
            if (string.IsNullOrWhiteSpace(label)) return false;
            entries[i] = new(label, menu->List->GetItemDisabledState(i));
        }
        return true;
    }

    private static unsafe bool TryConfirmShopExchangeDialog(string addonName)
    {
        if (!GenericHelpers.TryGetAddonByName(addonName, out var addon) || !addon->IsVisible)
        {
            return false;
        }

        if (addonName == "ShopExchangeCurrencyDialog")
        {
            var exchangeButton = addon->GetComponentButtonById(17);
            if (exchangeButton != null)
            {
                if (!exchangeButton->IsEnabled) return false;
                if (TryClickComponentButton(addon, exchangeButton)) return true;
            }
        }

        if (!Callback.TryFire(addon, true, 0)) return false;
        addon->Close(true);
        return true;
    }


    public static void ResetShopSelectionState(VendorNpc vendor)
        => ResetShopSelectionState(vendor.NpcId, vendor.MenuShopType, vendor.ShopId);

    public static void ResetShopSelectionState(uint npcId, VendorMenuShopType shopType, uint shopId)
        => ShopMenuSelectionStates.Remove(new ShopMenuSelectionKey(npcId, shopType, shopId));

    public static unsafe bool TrySelectInclusionPage(int pageIndex, out string? error)
    {
        error = null;
        if (pageIndex < 0)
        {
            error = $"Invalid InclusionShop page index {pageIndex}.";
            return false;
        }

        if (!GenericHelpers.TryGetAddonByName("InclusionShop", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        var selectPage = stackalloc AtkValue[]
        {
            new() { Type = ValueType.Int, Int = 12 },
            new() { Type = ValueType.UInt, UInt = (uint)pageIndex },
        };

        for (var index = 0; index < addon->UldManager.NodeListCount; index++)
        {
            var node = addon->UldManager.NodeList[index];
            if (node == null || node->Type != (NodeType)1015 || node->NodeId != 7)
            {
                continue;
            }

            var componentNode = node->GetAsAtkComponentNode();
            if (componentNode == null || componentNode->Component == null)
            {
                continue;
            }

            var dropdown = componentNode->GetAsAtkComponentDropdownList();
            dropdown->SelectItem(pageIndex);
            break;
        }

        addon->FireCallback(2, selectPage);
        return true;
    }

    public static unsafe bool TrySelectInclusionSubPage(int subPageIndex, out string? error)
    {
        error = null;
        if (subPageIndex <= 0)
        {
            error = $"Invalid InclusionShop subpage index {subPageIndex}.";
            return false;
        }

        if (!GenericHelpers.TryGetAddonByName("InclusionShop", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        var selectSubPage = stackalloc AtkValue[]
        {
            new() { Type = ValueType.Int, Int = 13 },
            new() { Type = ValueType.UInt, UInt = (uint)subPageIndex },
        };
        addon->FireCallback(2, selectSubPage);
        return true;
    }
    public static unsafe bool TryGetVisibleInclusionShopItemIndex(uint requestedItemId, out int liveItemIndex, out string? error)
    {
        liveItemIndex = -1;
        error = null;
        if (!GenericHelpers.TryGetAddonByName("InclusionShop", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        return TryGetVisibleInclusionShopItemIndex(addon, requestedItemId, out liveItemIndex, out error);
    }

    public static unsafe string DescribeVisibleInclusionShopItems(int maxItems = 12)
    {
        if (!GenericHelpers.TryGetAddonByName("InclusionShop", out var addon) || !addon->IsVisible)
        {
            return "unavailable";
        }

        return DescribeVisibleInclusionShopItems(addon, maxItems);
    }

    public static unsafe bool TrySelectInclusionShopItem(int itemIndex, uint requestedItemId, uint quantity, out string? error)
    {
        error = null;
        if (itemIndex < 0)
        {
            error = $"Invalid InclusionShop item index {itemIndex}.";
            return false;
        }

        if (!GenericHelpers.TryGetAddonByName("InclusionShop", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        if (!TryGetVisibleInclusionShopItemIndex(addon, requestedItemId, out var liveItemIndex, out error))
        {
            return false;
        }

        if (liveItemIndex != itemIndex)
        {
            GatherBuddy.Log.Debug($"[VendorInteractionHelper] Remapped InclusionShop item index from stored index {itemIndex} to live index {liveItemIndex} for requested item {requestedItemId}");
        }

        return Callback.TryFire(addon, true, InclusionShopSelectionArguments((uint)liveItemIndex, quantity));
    }

    public static unsafe bool TrySelectSpecialShopItem(int itemIndex, uint requestedItemId, uint quantity, out string? error, bool exactIndex = false)
    {
        error = null;
        if (itemIndex < 0)
        {
            error = $"Invalid SpecialShop item index {itemIndex}.";
            return false;
        }

        var batchQuantity = Math.Max(1u, quantity);
        if (GenericHelpers.TryGetAddonByName("ShopExchangeItem", out var itemShop) && itemShop->IsVisible)
        {
            return Callback.TryFire(itemShop, true, ShopSelectionArguments(itemIndex, batchQuantity));
        }

        if (GenericHelpers.TryGetAddonByName("ShopExchangeCurrency", out var currencyShop) && currencyShop->IsVisible)
        {
            var liveItemIndex = exactIndex ? itemIndex : FindShopExchangeCurrencyItemIndex(currencyShop, requestedItemId);
            if (liveItemIndex < 0)
            {
                error = $"Could not find requested item {requestedItemId} in live ShopExchangeCurrency rows.";
                return false;
            }

            if (liveItemIndex != itemIndex)
            {
                GatherBuddy.Log.Debug($"[VendorInteractionHelper] Remapped ShopExchangeCurrency row from stored index {itemIndex} to live index {liveItemIndex} for requested item {requestedItemId}");
            }

            return Callback.TryFire(currencyShop, true, ShopSelectionArguments(liveItemIndex, batchQuantity));
        }

        return false;
    }

    /// <summary>Match complete live transaction, never the first row with the requested item.</summary>
    public static unsafe bool TryFindAuthorizedExchange(Crafting.VendorPurchaseAllocation allocation, out int index, out string? error,
        out bool incomplete, out bool unsupported, bool requireSelected = false)
    {
        index = -1;
        incomplete = false;
        unsupported = false;
        var itemVisible = GenericHelpers.TryGetAddonByName("ShopExchangeItem", out AtkUnitBase* itemAddon) && itemAddon->IsVisible;
        var currencyVisible = GenericHelpers.TryGetAddonByName("ShopExchangeCurrency", out AtkUnitBase* currencyAddon) && currencyAddon->IsVisible;
        var addon = itemVisible && currencyVisible ? "ShopExchangeItem+ShopExchangeCurrency"
            : itemVisible ? "ShopExchangeItem" : currencyVisible ? "ShopExchangeCurrency" : "none";
        var target = Dalamud.Targets.Target?.BaseId ?? 0;
        var available = TryGetAgentShop(out var agent);
        var receiveCount = agent == null ? -1 : agent->ItemReceiveCount;
        var costCount = agent == null ? -1 : agent->ItemCostCount;
        var selected = agent == null ? -1 : agent->SelectedItemIndex;
        var context = $"addon={addon}; target={target}; expectedNpc={allocation.Vendor.NpcId}; agent={available}; receiveRows={receiveCount}; costRows={costCount}; selected={selected}; expectedItem={allocation.ItemId}; expectedOutput={allocation.OutputQuantityPerTransaction}; expectedCosts={string.Join(",", allocation.Costs.Select(c => $"{c.CurrencyItemId}:{c.Amount}"))}";
        error = $"reason=TargetMismatch; {context}";
        if (target != allocation.Vendor.NpcId) { incomplete = target == 0; return false; }
        if (!itemVisible && !currencyVisible) { incomplete = true; error = $"reason=AddonNotReady; {context}"; return false; }
        if (!available || receiveCount <= 0)
        { incomplete = true; error = $"reason=AgentOrReceiveRowsNotReady; {context}"; return false; }
        if (receiveCount > 2048)
        { unsupported = true; error = $"reason=ReceiveCountOutOfBounds; {context}"; return false; }
        var outputs = new List<(uint ItemId, uint Quantity)>();
        for (var i = 0; i < receiveCount; i++)
        {
            var receive = agent->ItemReceive[i];
            outputs.Add((receive.ItemId, receive.ItemCount));
        }
        context += $"; receiveSample=[{string.Join(",", outputs.Take(4).Select((r, i) => $"{i}:{r.ItemId}x{r.Quantity}"))}]; requestedAgentRows=[{string.Join(",", outputs.Select((r, i) => (Row: r, Index: i)).Where(r => r.Row.ItemId == allocation.ItemId).Take(4).Select(r => $"{r.Index}:{r.Row.ItemId}x{r.Row.Quantity}"))}]";
        // AgentShop documents three cost slots, but not their row mapping. Do not assume i*3+j.
        // Use the source-backed basic currency addon contract; unknown exchange forms fail closed.
        if (!currencyVisible || itemVisible || allocation.Costs.Count != 1)
        {
            unsupported = true;
            error = $"reason=UnsupportedLiveExchangeLayout; {context}; {DescribeRawExchangeCosts(agent)}";
            return false;
        }
        if (currencyAddon->AtkValues == null || currencyAddon->AtkValuesCount > 16384)
        { unsupported = true; error = $"reason=InvalidAtkValueBounds; {context}"; return false; }
        var values = new uint?[Math.Min((int)currencyAddon->AtkValuesCount, BasicCurrencyExchangeReader.CallbackBase + BasicCurrencyExchangeReader.MaximumRows)];
        if (values.Length <= BasicCurrencyExchangeReader.CurrencyIconSlot)
        { incomplete = true; error = $"reason=BasicHeaderNotReady; {context}"; return false; }
        values[BasicCurrencyExchangeReader.CountSlot] = ReadAtkNumber(currencyAddon, BasicCurrencyExchangeReader.CountSlot);
        values[BasicCurrencyExchangeReader.CurrencyIconSlot] = ReadAtkNumber(currencyAddon, BasicCurrencyExchangeReader.CurrencyIconSlot);
        if (values[BasicCurrencyExchangeReader.CurrencyIconSlot] is not { } icon || icon == 0)
        { incomplete = true; error = $"reason=CurrencyIconNotReady; {context}"; return false; }
        var itemSheet = Dalamud.GameData.GetExcelSheet<Item>();
        if (itemSheet == null)
        { incomplete = true; error = $"reason=CurrencyIdentityDataNotReady; {context}"; return false; }
        if (!CurrencyIdsByIcon.TryGetValue(icon, out var currencyIds))
        {
            currencyIds = itemSheet.Where(item => item.Icon == icon).Select(item => item.RowId).Take(2).ToArray();
            if (CurrencyIdsByIcon.Count >= 32) CurrencyIdsByIcon.Clear();
            CurrencyIdsByIcon[icon] = currencyIds;
        }
        if (LiveVendorExchange.UniqueCurrencyId(currencyIds) is not { } currencyId)
        {
            unsupported = true;
            error = $"reason=CurrencyIconNotUnique; icon={icon}; candidates=[{string.Join(",", currencyIds)}]; {context}";
            return false;
        }
        var count = values[BasicCurrencyExchangeReader.CountSlot] ?? 0;
        if (count <= BasicCurrencyExchangeReader.MaximumRows)
            for (var i = 0; i < count; i++)
                if (BasicCurrencyExchangeReader.CallbackBase + i < values.Length)
                {
                    values[BasicCurrencyExchangeReader.ItemBase + i] = ReadAtkNumber(currencyAddon, BasicCurrencyExchangeReader.ItemBase + i);
                    values[BasicCurrencyExchangeReader.PriceBase + i] = ReadAtkNumber(currencyAddon, BasicCurrencyExchangeReader.PriceBase + i);
                    values[BasicCurrencyExchangeReader.CallbackBase + i] = ReadAtkNumber(currencyAddon, BasicCurrencyExchangeReader.CallbackBase + i);
                }
        var status = BasicCurrencyExchangeReader.Read(values, outputs, currencyId, allocation.CurrencyGroup, out var rows, out var readerDetail);
        var match = status == LiveExchangeStatus.Ready
            ? LiveVendorExchange.Match(allocation, rows, requireSelected ? selected : null)
            : new LiveExchangeMatch(status, -1, readerDetail);
        if (match.Status != LiveExchangeStatus.Match)
        {
            incomplete = match.Status == LiveExchangeStatus.Incomplete;
            unsupported = match.Status == LiveExchangeStatus.Unsupported;
            var observed = rows.Where(r => r.ItemId == allocation.ItemId).Take(4)
                .Select(r => $"callback={r.CallbackIndex},item={r.ItemId},output={r.OutputQuantity},costs=[{string.Join(",", r.Costs.Select(c => $"{c.CurrencyItemId}:{c.Amount}"))}]");
            error = $"reason={match.Detail}; {readerDetail}; icon={icon}; {context}; observed=[{string.Join(";", observed)}]; {DescribeRawExchangeCosts(agent)}";
            return false;
        }
        index = match.CallbackIndex;
        error = null;
        return true;
    }

    /// <summary>Validates InclusionShop's own agent transaction against the exact authorized source listing.</summary>
    public static unsafe bool TryFindAuthorizedInclusionExchange(Crafting.VendorPurchaseAllocation allocation,
        out int visibleIndex, out string? error, out LiveExchangeStatus status, bool requireSelected = false)
    {
        visibleIndex = -1;
        error = null;
        status = LiveExchangeStatus.Incomplete;
        if (allocation.Vendor.MenuShopType != VendorMenuShopType.InclusionShop
            || allocation.Vendor.SourceShopId == 0 || allocation.Vendor.SourceItemIndex < 0)
        {
            status = LiveExchangeStatus.Unsupported;
            error = "InclusionRouteMetadataMissing";
            return false;
        }

        if (!GenericHelpers.TryGetAddonByName("InclusionShop", out AtkUnitBase* addon) || !addon->IsVisible)
        { error = "InclusionShopAddonNotReady"; return false; }
        var target = Dalamud.Targets.Target?.BaseId ?? 0;
        if (target != allocation.Vendor.NpcId)
        {
            status = target == 0 ? LiveExchangeStatus.Incomplete : LiveExchangeStatus.Mismatch;
            error = $"InclusionTargetMismatch:target={target},expected={allocation.Vendor.NpcId}";
            return false;
        }

        var module = AgentModule.Instance();
        var agent = module == null ? null : (AgentInclusionShop*)module->GetAgentByInternalId(AgentId.InclusionShop);
        var data = agent == null ? null : agent->Data;
        if (data == null)
        { error = "InclusionAgentDataNotReady"; return false; }
        if (!data->IsShopReady || data->NeedsAddonRefresh)
        { error = $"InclusionAgentNotReady:ready={data->IsShopReady},refresh={data->NeedsAddonRefresh}"; return false; }
        if (data->InclusionShopId != allocation.Vendor.ShopId)
        {
            status = LiveExchangeStatus.Mismatch;
            error = $"InclusionShopMismatch:live={data->InclusionShopId},expected={allocation.Vendor.ShopId}";
            return false;
        }

        var visibleCount = ReadAtkUInt(addon, 298);
        if (visibleCount == 0 || visibleCount > 60 || addon->AtkValues == null || addon->AtkValuesCount < 299 + visibleCount * 18)
        { error = $"InclusionVisibleRowsNotReady:count={visibleCount},values={addon->AtkValuesCount}"; return false; }
        if (!TryGetVisibleInclusionShopItemIndex(addon, allocation.ItemId, out visibleIndex, out error))
        { status = LiveExchangeStatus.Mismatch; return false; }

        if (data->CategoryCount == 0 || data->CategoryCount > 30 || data->SelectedCategoryIndex >= data->CategoryCount)
        { error = $"InclusionCategoryNotReady:count={data->CategoryCount},selected={data->SelectedCategoryIndex}"; return false; }
        var categoryIndex = data->CategoryIndexMap[data->SelectedCategoryIndex];
        if (categoryIndex >= 30)
        { status = LiveExchangeStatus.Unsupported; error = $"InclusionCategoryMapOutOfBounds:index={categoryIndex}"; return false; }
        var category = data->Categories[categoryIndex];
        if (category.SubCategories == null || category.SubCategoryCount == 0 || category.SubCategoryCount > 60
            || data->SelectedSubCategoryIndex >= category.SubCategoryCount)
        { error = $"InclusionSubCategoryNotReady:count={category.SubCategoryCount},selected={data->SelectedSubCategoryIndex}"; return false; }
        var subCategory = &category.SubCategories[data->SelectedSubCategoryIndex];
        if (subCategory->ItemCount == 0 || subCategory->ItemCount > 60 || visibleIndex >= 60)
        { status = LiveExchangeStatus.Unsupported; error = $"InclusionItemBoundsUnsupported:count={subCategory->ItemCount},visible={visibleIndex}"; return false; }
        var nativeItemIndex = data->ItemIndexMap[visibleIndex];
        if (nativeItemIndex >= subCategory->ItemCount)
        { status = LiveExchangeStatus.Unsupported; error = $"InclusionItemMapOutOfBounds:visible={visibleIndex},native={nativeItemIndex},count={subCategory->ItemCount}"; return false; }

        var liveItem = subCategory->Items[nativeItemIndex];
        if (!TryReadInclusionSource(allocation, out var source, out var sourceCosts, out var sourceOutput, out error))
        { status = LiveExchangeStatus.Unsupported; return false; }
        if (!TryMatchInclusionNativeItem(liveItem, source, out var liveOutput, out var liveHq, out error))
        { status = LiveExchangeStatus.Mismatch; return false; }
        if (liveHq || liveOutput != sourceOutput)
        { status = LiveExchangeStatus.Mismatch; error = $"InclusionOutputMismatch:live={liveOutput}x{allocation.ItemId},hq={liveHq};source={sourceOutput}x{allocation.ItemId}"; return false; }

        int? selectedVisibleRow = null;
        if (requireSelected)
        {
            var selectedItem = data->SelectedItemIndex;
            if (selectedItem == visibleIndex || selectedItem == nativeItemIndex)
                selectedVisibleRow = visibleIndex;
            else
            {
                status = LiveExchangeStatus.Mismatch;
                error = $"InclusionSelectedItemMismatch:selected={selectedItem},visible={visibleIndex},native={nativeItemIndex}";
                return false;
            }
        }
        var row = new LiveExchangeRow(visibleIndex, allocation.ItemId, liveOutput, liveHq, sourceCosts);
        var match = LiveVendorExchange.Match(allocation, [row], selectedVisibleRow);
        if (match.Status != LiveExchangeStatus.Match)
        { status = match.Status; error = $"{match.Detail}; inclusionShop={data->InclusionShopId};category={data->SelectedCategoryIndex}/{categoryIndex};subCategory={data->SelectedSubCategoryIndex};visible={visibleIndex};native={nativeItemIndex};selected={data->SelectedItemIndex}"; return false; }

        if (requireSelected)
        {
            var currencyCount = data->SelectedCurrencyCount;
            if (currencyCount == 0 || currencyCount > 3)
            { error = $"InclusionSelectedCurrenciesNotReady:count={currencyCount}"; return false; }
            var selectedCurrencies = new uint[currencyCount];
            for (var i = 0; i < currencyCount; i++) selectedCurrencies[i] = data->SelectedCurrencies[i].ItemId;
            var expectedCurrencies = allocation.Costs.Select(c => c.CurrencyItemId).Distinct().Order().ToArray();
            if (!selectedCurrencies.Order().SequenceEqual(expectedCurrencies))
            {
                status = LiveExchangeStatus.Mismatch;
                error = $"InclusionSelectedCurrencyMismatch:live=[{string.Join(",", selectedCurrencies)}],expected=[{string.Join(",", expectedCurrencies)}]";
                return false;
            }
        }

        status = LiveExchangeStatus.Match;
        error = $"InclusionTransactionMatched:shop={data->InclusionShopId};category={data->SelectedCategoryIndex}/{categoryIndex};subCategory={data->SelectedSubCategoryIndex};visible={visibleIndex};native={nativeItemIndex};selected={data->SelectedItemIndex};costs={string.Join(",", sourceCosts.Select(c => $"{c.CurrencyItemId}:{c.Amount}"))}";
        return true;
    }

    private static unsafe bool TryReadInclusionSource(Crafting.VendorPurchaseAllocation allocation,
        out SpecialShop.ItemStruct source, out IReadOnlyList<Crafting.AcquisitionExchangeCost> resolvedCosts,
        out uint output, out string? error)
    {
        source = default;
        resolvedCosts = Array.Empty<Crafting.AcquisitionExchangeCost>();
        output = 0;
        error = null;
        var sheet = Dalamud.GameData.GetExcelSheet<SpecialShop>();
        if (sheet == null || !sheet.TryGetRow(allocation.Vendor.SourceShopId, out var shop)
            || allocation.Vendor.SourceItemIndex >= shop.Item.Count)
        { error = "InclusionSourceListingUnavailable"; return false; }
        source = shop.Item[allocation.Vendor.SourceItemIndex];
        error = VendorAcquisitionOfferAdapter.ReadExchange(allocation.ItemId, allocation.Vendor, out resolvedCosts, out output);
        return error == null;
    }

    private static unsafe bool TryMatchInclusionNativeItem(AgentInclusionShop.Item liveItem, SpecialShop.ItemStruct source,
        out uint output, out bool hq, out string? error)
    {
        output = 0;
        hq = false;
        error = null;
        var sourceOutputs = source.ReceiveItems.Where(item => item.Item.RowId != 0 && item.ReceiveCount > 0).ToArray();
        var liveOutputs = Enumerable.Range(0, 2).Where(i => liveItem.GiveItemId[i] != 0 && liveItem.GiveAmount[i] > 0)
            .Select(i => (ItemId: liveItem.GiveItemId[i], Amount: liveItem.GiveAmount[i], Hq: liveItem.GiveItemHq[i] != 0)).ToArray();
        if (sourceOutputs.Length != 1 || liveOutputs.Length != sourceOutputs.Length)
        { error = $"InclusionOutputCountMismatch:live={liveOutputs.Length},source={sourceOutputs.Length}"; return false; }
        var observedOutput = liveOutputs[0];
        var expectedOutput = sourceOutputs[0];
        if (observedOutput.ItemId != expectedOutput.Item.RowId || observedOutput.Amount != expectedOutput.ReceiveCount
            || observedOutput.Hq != expectedOutput.ReceiveHq)
        { error = $"InclusionSourceOutputMismatch:live={observedOutput.ItemId}x{observedOutput.Amount}/hq={observedOutput.Hq};source={expectedOutput.Item.RowId}x{expectedOutput.ReceiveCount}/hq={expectedOutput.ReceiveHq}"; return false; }

        var sourceCosts = source.ItemCosts.Where(cost => cost.ItemCost.RowId != 0 && cost.CurrencyCost != 0).ToArray();
        var liveCosts = Enumerable.Range(0, 3).Where(i => liveItem.CostAmount[i] != 0 || liveItem.CostItemId[i] != 0)
            .Select(i => (ItemId: liveItem.CostItemId[i], Amount: liveItem.CostAmount[i], Type: liveItem.CostType[i])).ToArray();
        if (sourceCosts.Length == 0 || liveCosts.Length != sourceCosts.Length)
        { error = $"InclusionCostCountMismatch:live={liveCosts.Length},source={sourceCosts.Length}"; return false; }
        for (var i = 0; i < sourceCosts.Length; i++)
        {
            var actual = liveCosts[i];
            var expected = sourceCosts[i];
            if (actual.ItemId != expected.ItemCost.RowId || actual.Amount != expected.CurrencyCost || actual.Type != expected.CostType)
            { error = $"InclusionCostMismatch:slot={i};live={actual.ItemId}x{actual.Amount}/type={actual.Type};source={expected.ItemCost.RowId}x{expected.CurrencyCost}/type={expected.CostType}"; return false; }
        }
        output = observedOutput.Amount;
        hq = observedOutput.Hq;
        return true;
    }

    private static unsafe uint? ReadAtkNumber(AtkUnitBase* addon, int slot)
    {
        if (addon->AtkValues == null || slot < 0 || slot >= addon->AtkValuesCount) return null;
        var value = addon->AtkValues[slot];
        return value.Type switch { ValueType.UInt => value.UInt, ValueType.Int when value.Int >= 0 => (uint)value.Int, _ => null };
    }

    private static unsafe string DescribeRawExchangeCosts(AgentShop* agent)
    {
        if (agent == null || agent->ItemCost == null || agent->ItemCostCount < 0 || agent->ItemCostCount > 6144)
            return "rawAgentCosts=unavailable";
        var count = Math.Min(agent->ItemCostCount, 96);
        var sample = new List<string>();
        for (var i = 0; i < count; i++)
        {
            var cost = agent->ItemCost[i];
            sample.Add($"{i}:{cost.ItemId}x{cost.ItemCount}(owned={cost.OwnedItemCount})");
        }
        return $"rawAgentCosts=[{string.Join(",", sample)}]; omittedSlots={agent->ItemCostCount - count}";
    }

    public static unsafe bool IsOwnedShopVisible(VendorShopType type)
        => type switch
        {
            VendorShopType.GilShop => GenericHelpers.TryGetAddonByName("Shop", out AtkUnitBase* gil) && gil->IsVisible,
            VendorShopType.GrandCompanySeals => GenericHelpers.TryGetAddonByName("GrandCompanyExchange", out AtkUnitBase* gc) && gc->IsVisible,
            VendorShopType.SpecialCurrency => GenericHelpers.TryGetAddonByName("ShopExchangeItem", out AtkUnitBase* item) && item->IsVisible
                || GenericHelpers.TryGetAddonByName("ShopExchangeCurrency", out AtkUnitBase* currency) && currency->IsVisible
                || GenericHelpers.TryGetAddonByName("InclusionShop", out AtkUnitBase* inclusion) && inclusion->IsVisible,
            _ => false,
        };

    public static unsafe bool IsGrandCompanyRankTabSelected(int rankIndex, out string? error)
        => IsGrandCompanyTabSelected(37u, rankIndex, "rank", out error);

    public static unsafe bool IsGrandCompanyCategoryTabSelected(int categoryIndex, out string? error)
        => IsGrandCompanyTabSelected(44u, categoryIndex, "category", out error);

    public static unsafe bool TrySelectGrandCompanyRankTab(int rankIndex, out string? error)
        => TrySelectGrandCompanyTab(37u, rankIndex, "rank", out error);

    public static unsafe bool TrySelectGrandCompanyCategoryTab(int categoryIndex, out string? error)
        => TrySelectGrandCompanyTab(44u, categoryIndex, "category", out error);

    public static unsafe bool TrySelectGrandCompanyItem(uint requestedItemId, uint quantity, uint currentGrandCompanyRank,
        out uint selectedQuantity, out bool opensCurrencyExchange, out string? error)
    {
        selectedQuantity = 0;
        opensCurrencyExchange = false;
        error = null;
        if (!GenericHelpers.TryGetAddonByName("GrandCompanyExchange", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        var reader = new VendorGrandCompanyExchangeReader(addon);
        var targetItem = reader.Items.Find(item => item.ItemId == requestedItemId);
        if (targetItem == null)
        {
            error = $"Could not find requested item {requestedItemId} in live GrandCompanyExchange rows.";
            return false;
        }

        if (currentGrandCompanyRank < targetItem.RequiredRank)
        {
            error = $"The current Grand Company rank is too low to buy {targetItem.Name}.";
            return false;
        }

        opensCurrencyExchange = targetItem.OpensCurrencyExchange;
        selectedQuantity = opensCurrencyExchange
            ? Math.Max(1u, quantity)
            : targetItem.Stackable
                ? Math.Max(1u, quantity)
                : 1u;

        return Callback.TryFire(addon, true, GrandCompanySelectionArguments(targetItem.Index, selectedQuantity,
            opensCurrencyExchange, targetItem.ItemId, targetItem.IconId, targetItem.SealCost));
    }

    internal static object[] ShopSelectionArguments(int row, uint quantity)
        => [0, row, checked((int)quantity), default(AtkValue)];

    internal static object[] InclusionShopSelectionArguments(uint row, uint quantity)
        => [14, row, Math.Max(1u, quantity)];

    internal static object[] GrandCompanySelectionArguments(int row, uint quantity, bool opensCurrencyExchange,
        uint itemId, uint iconId, uint sealCost)
        => opensCurrencyExchange
            ? [0, row, 1, default(AtkValue), true, true, itemId, iconId, sealCost]
            : [0, row, checked((int)quantity), default(AtkValue), true, false, default(AtkValue), default(AtkValue), default(AtkValue)];

    public static unsafe bool TrySetGrandCompanyExchangeQuantity(uint quantity, out string? error)
    {
        error = null;
        if (quantity == 0)
        {
            error = "Grand Company exchange quantity must be greater than zero.";
            return false;
        }

        if (!GenericHelpers.TryGetAddonByName("ShopExchangeCurrencyDialog", out var addon) || !addon->IsVisible)
        {
            return false;
        }

        if (addon->UldManager.NodeListCount <= 8 || addon->UldManager.NodeList[8] == null)
        {
            error = "Could not find the quantity input in ShopExchangeCurrencyDialog.";
            return false;
        }

        var numericInput = addon->UldManager.NodeList[8]->GetAsAtkComponentNumericInput();
        if (numericInput == null)
        {
            error = "ShopExchangeCurrencyDialog quantity input is unavailable.";
            return false;
        }

        numericInput->SetValue((int)quantity);
        return true;
    }

    private static unsafe bool TryConfirmYesNo(out bool submitted, out string status, string? expectedItemName, uint expectedQuantity)
    {
        submitted = false;
        if (!GenericHelpers.TryGetAddonByName<AddonSelectYesno>("SelectYesno", out var addon)
         || !addon->AtkUnitBase.IsVisible)
        {
            status = "Waiting for the vendor confirmation dialog.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedItemName))
        {
            var prompt = addon->PromptText == null ? string.Empty : addon->PromptText->NodeText.ToString();
            if (!prompt.Contains(expectedItemName, StringComparison.OrdinalIgnoreCase))
            {
                if (ConfirmationPromptDiagnostics.TryLog(expectedItemName, prompt, out var suppressed))
                    GatherBuddy.Log.Debug($"[VendorInteractionHelper] Holding SelectYesno for unrelated/ambiguous InclusionShop confirmation; expected item='{expectedItemName}', prompt='{prompt}'{DiagnosticThrottle.Suffix(suppressed)}");
                status = "The vendor confirmation does not match the authorized item.";
                return false;
            }
            if (expectedQuantity > 0 && !Regex.IsMatch(prompt,
                    $"(?<!\\d){Regex.Escape(expectedQuantity.ToString(System.Globalization.CultureInfo.InvariantCulture))}(?!\\d)",
                    RegexOptions.CultureInvariant))
            {
                if (ConfirmationPromptDiagnostics.TryLog(expectedItemName, $"quantity={expectedQuantity};prompt={prompt}", out var suppressed))
                    GatherBuddy.Log.Debug($"[VendorInteractionHelper] Holding InclusionShop confirmation without visible transaction quantity; expected={expectedQuantity}; item='{expectedItemName}'; prompt='{prompt}'{DiagnosticThrottle.Suffix(suppressed)}");
                status = "The vendor confirmation does not show the authorized quantity.";
                return false;
            }
        }

        var dialog = new AddonMaster.SelectYesno(addon);
        if (dialog.CheckConfirmBox())
        {
            status = "Vendor confirmation checkbox selected; waiting for OK.";
            return true;
        }

        if (!dialog.CanAccept)
        {
            status = "Vendor confirmation is open, but OK is unavailable or disabled.";
            return false;
        }

        submitted = dialog.TryYes();
        status = submitted ? "Vendor confirmation submitted." : "Could not send the vendor confirmation callback.";
        return submitted;
    }

    // An intermediate dialog may lead to a final Yes/No or settle directly. Do not submit it twice.
    internal static bool TryConfirmPurchase(bool exchangeAlreadyConfirmed, out bool exchangeConfirmed, out bool submitted,
        out string status, string? expectedItemName, uint expectedQuantity)
    {
        exchangeConfirmed = exchangeAlreadyConfirmed;
        submitted = false;
        if (!exchangeAlreadyConfirmed && (TryConfirmShopExchangeDialog("ShopExchangeItemDialog")
            || TryConfirmShopExchangeDialog("ShopExchangeCurrencyDialog")))
        {
            exchangeConfirmed = true;
            status = "Vendor exchange dialog submitted; waiting for confirmation or inventory.";
            return true;
        }
        return TryConfirmYesNo(out submitted, out status, expectedItemName, expectedQuantity);
    }

    public static unsafe bool TryExitVendorInteraction()
    {
        if (TryCloseShopExchangeItemDialog())
        {
            return true;
        }

        if (TryCloseShopExchangeCurrencyDialog())
        {
            return true;
        }

        if (TryCloseShopExchangeItem())
        {
            return true;
        }

        if (TryCloseShopExchangeCurrency())
        {
            return true;
        }

        if (TryCloseGrandCompanyExchange())
        {
            return true;
        }

        if (TryCloseInclusionShop())
        {
            return true;
        }

        if (TryCloseGilShop())
        {
            return true;
        }

        if (GenericHelpers.TryGetAddonByName<AddonSelectString>("SelectString", out var stringMenu) && stringMenu->AtkUnitBase.IsVisible)
        {
            Callback.Fire(&stringMenu->AtkUnitBase, true, -1);
            return true;
        }

        if (GenericHelpers.TryGetAddonByName<AddonSelectIconString>("SelectIconString", out var iconMenu) && iconMenu->AtkUnitBase.IsVisible)
        {
            Callback.Fire(&iconMenu->AtkUnitBase, true, -1);
            return true;
        }

        if (GenericHelpers.TryGetAddonByName<AddonTalk>("Talk", out var talk) && talk->AtkUnitBase.IsVisible)
        {
            new AddonMaster.Talk((nint)talk).Click();
            return true;
        }

        return false;
    }


    private static bool TryGetOrCreateShopMenuSelectionState(uint npcId, VendorMenuShopType shopType, uint shopId, out ShopMenuSelectionState selectionState, out string? error)
    {
        var selectionKey = new ShopMenuSelectionKey(npcId, shopType, shopId);
        if (ShopMenuSelectionStates.TryGetValue(selectionKey, out selectionState!))
        {
            error = null;
            return true;
        }

        if (!TryBuildShopMenuSelectionPath(npcId, shopType, shopId, out var steps))
        {
            var label = GetShopMenuLabel(shopType, shopId);
            if (label == null)
            {
                error = $"Could not determine the {DescribeMenuShopType(shopType)} menu path for vendor {npcId} and shop {shopId}.";
                selectionState = null!;
                return false;
            }
            steps = [new(-1, label)];
        }

        selectionState = new ShopMenuSelectionState(steps);
        ShopMenuSelectionStates[selectionKey] = selectionState;
        error = null;
        return true;
    }

    private static string? GetShopMenuLabel(VendorMenuShopType shopType, uint shopId)
        => NormalizeMenuLabel(shopType switch
        {
            VendorMenuShopType.GilShop => Dalamud.GameData.GetExcelSheet<GilShop>()?.GetRowOrDefault(shopId)?.Name.ExtractText(),
            VendorMenuShopType.SpecialShop => Dalamud.GameData.GetExcelSheet<SpecialShop>()?.GetRowOrDefault(shopId)?.Name.ExtractText(),
            VendorMenuShopType.CollectablesShop => Dalamud.GameData.GetExcelSheet<CollectablesShop>()?.GetRowOrDefault(shopId)?.Name.ExtractText(),
            _ => null,
        });

    private static string? GetMenuEntryLabel(RowRef entry)
    {
        if (entry.Is<GilShop>()) return GetShopMenuLabel(VendorMenuShopType.GilShop, entry.RowId);
        if (entry.Is<SpecialShop>()) return GetShopMenuLabel(VendorMenuShopType.SpecialShop, entry.RowId);
        if (entry.Is<CollectablesShop>()) return GetShopMenuLabel(VendorMenuShopType.CollectablesShop, entry.RowId);
        if (entry.Is<TopicSelect>())
            return NormalizeMenuLabel(Dalamud.GameData.GetExcelSheet<TopicSelect>()?.GetRowOrDefault(entry.RowId)?.Name.ExtractText());

        // CustomTalk.Name is a script identifier, and wrappers such as FateShop
        // and PreHandler do not establish the text of their visible menu row.
        return null;
    }

    private static string? NormalizeMenuLabel(string? label) => string.IsNullOrWhiteSpace(label) ? null : label.Trim();

    private static bool TryBuildShopMenuSelectionPath(uint npcId, VendorMenuShopType shopType, uint shopId, out List<VendorMenuStep> steps)
    {
        steps = [];
        var npcSheet = Dalamud.GameData.GetExcelSheet<ENpcBase>();
        if (npcSheet == null || !npcSheet.TryGetRow(npcId, out var npc))
        {
            return false;
        }

        return TryBuildShopMenuSelectionPath(npcId, [.. npc.ENpcData], shopType, shopId, out steps);
    }

    private static bool TryBuildShopMenuSelectionPath(uint npcId, IReadOnlyList<RowRef> menuEntries, VendorMenuShopType shopType, uint shopId, out List<VendorMenuStep> steps)
    {
        TryGetVisibleMenuRowIds(npcId, menuEntries, out var visibleMenuRowIds);
        for (var index = 0; index < menuEntries.Count; index++)
        {
            if (!TryBuildShopMenuSelectionPath(npcId, menuEntries[index], shopType, shopId, out var childSteps))
            {
                continue;
            }

            var visibleIndex = GetVisibleMenuSelectionIndex(npcId, menuEntries, index, visibleMenuRowIds);
            steps = [new(visibleIndex, GetMenuEntryLabel(menuEntries[index])), .. childSteps];
            return true;
        }

        steps = [];
        return false;
    }

    private static bool TryBuildShopMenuSelectionPath(uint npcId, RowRef menuEntry, VendorMenuShopType shopType, uint shopId, out List<VendorMenuStep> steps)
    {
        steps = [];
        if (menuEntry.RowId == 0)
        {
            return false;
        }

        if (MatchesMenuTarget(npcId, menuEntry, shopType, shopId))
        {
            return true;
        }

        var preHandlerSheet = Dalamud.GameData.GetExcelSheet<PreHandler>();
        if (menuEntry.Is<PreHandler>() && preHandlerSheet != null && preHandlerSheet.TryGetRow(menuEntry.RowId, out var preHandler))
        {
            return TryBuildShopMenuSelectionPath(npcId, preHandler.Target, shopType, shopId, out steps);
        }

        var topicSelectSheet = Dalamud.GameData.GetExcelSheet<TopicSelect>();
        if (menuEntry.Is<TopicSelect>() && topicSelectSheet != null && topicSelectSheet.TryGetRow(menuEntry.RowId, out var topicSelect))
        {
            return TryBuildShopMenuSelectionPath(npcId, [.. topicSelect.Shop], shopType, shopId, out steps);
        }

        var customTalkSheet = Dalamud.GameData.GetExcelSheet<CustomTalk>();
        if (menuEntry.Is<CustomTalk>() && customTalkSheet != null && customTalkSheet.TryGetRow(menuEntry.RowId, out var customTalk))
        {
            if (shopType == VendorMenuShopType.SpecialShop && menuEntry.RowId is 721479 or 721480
             && Array.IndexOf(VendorShopResolver.ShadowbringersGemstoneShops, (npcId, shopId)) >= 0)
            {
                return true;
            }

            if (shopType == VendorMenuShopType.SpecialShop && menuEntry.RowId is 721619 or 721620)
            {
                var fateShopSheet = Dalamud.GameData.GetExcelSheet<FateShop>();
                if (fateShopSheet != null && fateShopSheet.TryGetRow(npcId, out var fateShop) && ContainsSpecialShop(fateShop, shopId))
                {
                    return true;
                }
            }

            if (TryBuildShopMenuSelectionPath(npcId, customTalk.SpecialLinks, shopType, shopId, out steps))
            {
                return true;
            }

            foreach (var scriptEntry in customTalk.Script)
            {
                if (!TryResolveCustomTalkScriptArg(scriptEntry.ScriptArg, out var scriptTarget))
                {
                    continue;
                }

                if (!TryBuildShopMenuSelectionPath(npcId, scriptTarget, shopType, shopId, out steps))
                {
                    continue;
                }

                return true;
            }
        }

        return false;
    }

    private static bool MatchesMenuTarget(uint npcId, RowRef menuEntry, VendorMenuShopType shopType, uint shopId)
        => shopType switch
        {
            VendorMenuShopType.GilShop => menuEntry.RowId == shopId && menuEntry.Is<GilShop>(),
            VendorMenuShopType.SpecialShop => MatchesSpecialShopMenuTarget(npcId, menuEntry, shopId),
            VendorMenuShopType.InclusionShop => menuEntry.RowId == shopId && menuEntry.Is<InclusionShop>(),
            VendorMenuShopType.CollectablesShop => menuEntry.RowId == shopId && menuEntry.Is<CollectablesShop>(),
            VendorMenuShopType.GrandCompanyShop => menuEntry.RowId == shopId && menuEntry.Is<GCShop>(),
            VendorMenuShopType.FreeCompanyCreditShop => menuEntry.RowId == shopId && menuEntry.Is<FccShop>(),
            _ => false,
        };

    private static bool MatchesSpecialShopMenuTarget(uint npcId, RowRef menuEntry, uint shopId)
    {
        if (menuEntry.RowId == shopId && menuEntry.Is<SpecialShop>())
        {
            return true;
        }

        var fateShopSheet = Dalamud.GameData.GetExcelSheet<FateShop>();
        if (menuEntry.Is<FateShop>())
        {
            return fateShopSheet != null
                && fateShopSheet.TryGetRow(menuEntry.RowId, out var fateShop)
                && ContainsSpecialShop(fateShop, shopId);
        }

        if (menuEntry.RowId != npcId || fateShopSheet == null || !fateShopSheet.TryGetRow(menuEntry.RowId, out var npcFateShop))
        {
            return false;
        }

        var matched = ContainsSpecialShop(npcFateShop, shopId);
        if (matched)
        {
            GatherBuddy.Log.Debug($"[VendorInteractionHelper] Matched special shop {shopId} via untyped FateShop row {menuEntry.RowId} for vendor {npcId}");
        }

        return matched;
    }

    private static bool ContainsSpecialShop(FateShop fateShop, uint shopId)
    {
        foreach (var specialShop in fateShop.SpecialShop)
        {
            if (specialShop.RowId == shopId)
            {
                return true;
            }
        }

        return false;
    }

    private static string DescribeMenuShopType(VendorMenuShopType shopType)
        => shopType switch
        {
            VendorMenuShopType.GilShop => "gil-shop",
            VendorMenuShopType.SpecialShop => "special-shop",
            VendorMenuShopType.InclusionShop => "inclusion-shop",
            VendorMenuShopType.CollectablesShop => "collectables-shop",
            VendorMenuShopType.GrandCompanyShop => "grand-company shop",
            VendorMenuShopType.FreeCompanyCreditShop => "free-company shop",
            _ => "vendor",
        };

    private static unsafe bool TryGetVisibleMenuRowIds(uint npcId, IReadOnlyList<RowRef> menuEntries, out List<uint> visibleMenuRowIds)
    {
        visibleMenuRowIds = [];
        var candidateRowIds = new HashSet<uint>();
        foreach (var entry in menuEntries)
        {
            if (IsSelectableMenuEntry(npcId, entry))
            {
                candidateRowIds.Add(entry.RowId);
            }
        }

        if (candidateRowIds.Count == 0)
        {
            return false;
        }

        var eventFramework = EventFramework.Instance();
        if (eventFramework == null)
        {
            return false;
        }

        var relatedRowIds = new HashSet<uint>();
        foreach (var eventHandler in eventFramework->EventHandlerModule.EventHandlerMap)
        {
            if (eventHandler.Item2.Value == null || !candidateRowIds.Contains(eventHandler.Item1))
            {
                continue;
            }

            if (!IsEventHandlerRelatedToNpc(eventHandler.Item2.Value, npcId))
            {
                continue;
            }

            relatedRowIds.Add(eventHandler.Item1);
        }

        if (relatedRowIds.Count == 0)
        {
            return false;
        }

        foreach (var menuEntry in menuEntries)
        {
            if (IsSelectableMenuEntry(npcId, menuEntry) && relatedRowIds.Contains(menuEntry.RowId))
            {
                visibleMenuRowIds.Add(menuEntry.RowId);
            }
        }

        return visibleMenuRowIds.Count > 0;
    }

    private static unsafe bool IsEventHandlerRelatedToNpc(FFXIVClientStructs.FFXIV.Client.Game.Event.EventHandler* eventHandler, uint npcId)
    {
        foreach (var eventObject in eventHandler->EventObjects)
        {
            if (eventObject.Value != null && eventObject.Value->BaseId == npcId)
            {
                return true;
            }
        }

        return false;
    }

    private static int GetVisibleMenuSelectionIndex(uint npcId, IReadOnlyList<RowRef> menuEntries, int rawIndex, List<uint>? visibleMenuRowIds)
    {
        var visibleFallbackIndex = CountSelectableMenuEntriesBefore(npcId, menuEntries, rawIndex);
        if (visibleMenuRowIds == null || visibleMenuRowIds.Count == 0 || rawIndex < 0 || rawIndex >= menuEntries.Count)
        {
            return visibleFallbackIndex;
        }

        var rowId = menuEntries[rawIndex].RowId;
        for (var index = 0; index < visibleMenuRowIds.Count; index++)
        {
            if (visibleMenuRowIds[index] != rowId)
            {
                continue;
            }

            if (index != visibleFallbackIndex)
            {
                GatherBuddy.Log.Debug($"[VendorInteractionHelper] Remapped menu row {rowId} from slot-based index {visibleFallbackIndex} to visible index {index}");
            }

            return index;
        }

        return visibleFallbackIndex;
    }

    private static int CountSelectableMenuEntriesBefore(uint npcId, IReadOnlyList<RowRef> menuEntries, int exclusiveUpperBound)
    {
        var count = 0;
        for (var index = 0; index < exclusiveUpperBound; index++)
        {
            if (IsSelectableMenuEntry(npcId, menuEntries[index]))
            {
                count++;
            }
        }

        return count;
    }

    private static bool IsSelectableMenuEntry(uint npcId, RowRef menuEntry)
        => menuEntry.RowId != 0
        && (IsNpcScopedFateShopMenuEntry(npcId, menuEntry)
         || menuEntry.Is<GilShop>()
         || menuEntry.Is<SpecialShop>()
         || menuEntry.Is<GCShop>()
         || menuEntry.Is<FccShop>()
         || menuEntry.Is<InclusionShop>()
         || menuEntry.Is<CollectablesShop>()
         || menuEntry.Is<CustomTalk>()
         || menuEntry.Is<PreHandler>()
         || menuEntry.Is<TopicSelect>()
         || menuEntry.Is<DisposalShop>()
         || menuEntry.Is<LotteryExchangeShop>());

    private static bool IsNpcScopedFateShopMenuEntry(uint npcId, RowRef menuEntry)
    {
        if (menuEntry.RowId == 0)
        {
            return false;
        }

        if (menuEntry.Is<FateShop>())
        {
            return true;
        }

        if (menuEntry.RowId != npcId)
        {
            return false;
        }

        var fateShopSheet = Dalamud.GameData.GetExcelSheet<FateShop>();
        return fateShopSheet != null && fateShopSheet.TryGetRow(menuEntry.RowId, out _);
    }

    private static bool TryResolveCustomTalkScriptArg(uint scriptArg, out RowRef scriptTarget)
    {
        scriptTarget = default;
        if (scriptArg == 0)
        {
            return false;
        }

#pragma warning disable CA1857
        scriptTarget = RowRef.GetFirstValidRowOrUntyped(
            Dalamud.GameData.Excel,
            scriptArg,
            CustomTalkScriptTypes,
            CustomTalkScriptTypeHash,
            Dalamud.GameData.GameData.Options.DefaultExcelLanguage);
#pragma warning restore CA1857
        return scriptTarget.RowId != 0;
    }

    private static IGameObject? FindLiveNpcObject(VendorNpcLocation target)
    {
        IGameObject? bestObject = null;
        var bestDistance = float.MaxValue;
        foreach (var obj in Dalamud.Objects)
        {
            if (obj.ObjectKind != DalamudObjectKind.EventNpc || obj.BaseId != target.NpcId || !obj.IsTargetable)
            {
                continue;
            }

            var distance = Vector3.DistanceSquared(obj.Position, target.Position);
            if (distance >= bestDistance)
            {
                continue;
            }

            bestDistance = distance;
            bestObject = obj;
        }

        return bestObject;
    }

    private static unsafe bool IsAddonVisible(string addonName)
    {
        var addon = (AtkUnitBase*)(nint)Dalamud.GameGui.GetAddonByName(addonName);
        return addon != null && addon->IsVisible;
    }


    private static unsafe uint ReadAtkUInt(AtkUnitBase* addon, int index)
    {
        if (addon == null || index < 0 || index >= addon->AtkValuesCount)
        {
            return 0;
        }

        var value = addon->AtkValues[index];
        return value.Type switch
        {
            ValueType.UInt => value.UInt,
            ValueType.Int => (uint)Math.Max(0, value.Int),
            _ => 0,
        };
    }

    private static unsafe bool IsGrandCompanyTabSelected(uint baseNodeId, int tabIndex, string tabType, out string? error)
    {
        error = null;
        if (!TryGetGrandCompanyTabButton(baseNodeId, tabIndex, tabType, out _, out var button, out error))
        {
            return false;
        }

        return button->IsSelected;
    }

    private static unsafe bool TrySelectGrandCompanyTab(uint baseNodeId, int tabIndex, string tabType, out string? error)
    {
        error = null;
        if (!TryGetGrandCompanyTabButton(baseNodeId, tabIndex, tabType, out var addon, out var button, out error))
        {
            return false;
        }

        if (button->IsSelected)
        {
            return true;
        }

        if (!TryClickGrandCompanyTab(addon, button))
        {
            error = $"GrandCompanyExchange {tabType} tab {tabIndex + 1} is not currently clickable.";
            return false;
        }
        return true;
    }

    private static unsafe bool TryGetGrandCompanyTabButton(uint baseNodeId, int tabIndex, string tabType,
        out AtkUnitBase* addon, out AtkComponentRadioButton* button, out string? error)
    {
        addon = null;
        button = null;
        error = null;
        if (tabIndex < 0)
        {
            error = $"Invalid GrandCompanyExchange {tabType} tab index {tabIndex}.";
            return false;
        }

        if (!GenericHelpers.TryGetAddonByName("GrandCompanyExchange", out addon) || !addon->IsVisible)
        {
            return false;
        }

        var tabNode = addon->GetNodeById(baseNodeId + (uint)tabIndex);
        if (tabNode == null || !tabNode->IsVisible())
        {
            error = $"Could not find GrandCompanyExchange {tabType} tab {tabIndex + 1}.";
            return false;
        }

        button = tabNode->GetAsAtkComponentRadioButton();
        if (button != null)
        {
            return true;
        }

        error = $"Could not find GrandCompanyExchange {tabType} tab {tabIndex + 1}.";
        return false;
    }

    private static unsafe bool TryClickGrandCompanyTab(AtkUnitBase* addon, AtkComponentRadioButton* button)
    {
        if (addon == null || button == null || !button->AtkComponentButton.IsEnabled)
        {
            return false;
        }

        var ownerNode = button->AtkComponentButton.AtkComponentBase.OwnerNode;
        if (ownerNode == null || !ownerNode->AtkResNode.IsVisible())
        {
            return false;
        }

        var eventPointer = ownerNode->AtkResNode.AtkEventManager.Event;
        if (eventPointer == null)
        {
            return false;
        }

        var atkEvent = (AtkEvent*)eventPointer;
        addon->ReceiveEvent(atkEvent->State.EventType, (int)atkEvent->Param, eventPointer);
        return true;
    }

    private static unsafe bool TryClickComponentButton(AtkUnitBase* addon, AtkComponentButton* button)
    {
        if (addon == null || button == null || !button->IsEnabled)
        {
            return false;
        }

        var ownerNode = button->AtkComponentBase.OwnerNode;
        if (ownerNode == null || !ownerNode->AtkResNode.IsVisible())
        {
            return false;
        }

        var eventPointer = ownerNode->AtkResNode.AtkEventManager.Event;
        if (eventPointer == null)
        {
            return false;
        }

        var atkEvent = (AtkEvent*)eventPointer;
        addon->ReceiveEvent(atkEvent->State.EventType, (int)atkEvent->Param, eventPointer);
        return true;
    }

    private static unsafe int FindShopExchangeCurrencyItemIndex(AtkUnitBase* addon, uint requestedItemId)
    {
        var agentShopItemIndex = FindAgentShopItemIndex(requestedItemId);
        if (agentShopItemIndex >= 0)
        {
            var atkValueItemIndex = FindShopExchangeCurrencyItemIndexFromAtkValues(addon, requestedItemId);
            if (atkValueItemIndex >= 0 && atkValueItemIndex != agentShopItemIndex)
            {
                GatherBuddy.Log.Debug($@"[VendorInteractionHelper] AgentShop remapped ShopExchangeCurrency row for requested item {requestedItemId} from AtkValues index {atkValueItemIndex} to live agent index {agentShopItemIndex}");
            }

            return agentShopItemIndex;
        }

        var fallbackItemIndex = FindShopExchangeCurrencyItemIndexFromAtkValues(addon, requestedItemId);
        if (fallbackItemIndex >= 0)
        {
            return fallbackItemIndex;
        }

        GatherBuddy.Log.Debug($@"[VendorInteractionHelper] Could not find requested item {requestedItemId} in ShopExchangeCurrency. AgentShop rows: {DescribeAgentShopReceiveItems()}");
        return -1;
    }

    private static unsafe int FindShopExchangeCurrencyItemIndexFromAtkValues(AtkUnitBase* addon, uint requestedItemId)
    {
        var numEntries = (int)ReadAtkUInt(addon, 4);
        for (var index = 0; index < numEntries; index++)
        {
            if (ReadAtkUInt(addon, 1064 + index) == requestedItemId)
            {
                return (int)ReadAtkUInt(addon, 1308 + index);
            }
        }

        return -1;
    }

    private static unsafe int FindAgentShopItemIndex(uint requestedItemId)
    {
        if (!TryGetAgentShop(out var agentShop))
        {
            return -1;
        }

        var receiveItems = agentShop->ItemReceiveSpan;
        for (var index = 0; index < receiveItems.Length; index++)
        {
            if (receiveItems[index].ItemId == requestedItemId)
            {
                return index;
            }
        }

        return -1;
    }

    private static unsafe bool TryGetAgentShop(out AgentShop* agentShop)
    {
        agentShop = null;
        var agentModule = AgentModule.Instance();
        if (agentModule == null)
        {
            return false;
        }

        agentShop = (AgentShop*)agentModule->GetAgentByInternalId(AgentId.Shop);
        return agentShop != null && agentShop->ItemReceive != null && agentShop->ItemReceiveCount > 0;
    }

    private static unsafe string DescribeAgentShopReceiveItems(int maxItems = 12)
    {
        if (!TryGetAgentShop(out var agentShop))
        {
            return "unavailable";
        }

        var receiveItems = agentShop->ItemReceiveSpan;
        if (receiveItems.Length == 0)
        {
            return "empty";
        }

        var count = Math.Min(maxItems, receiveItems.Length);
        var descriptions = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            var item = receiveItems[index];
            descriptions.Add($@"{index}:{item.ItemId}:{item.ItemName}");
        }

        if (receiveItems.Length > count)
        {
            descriptions.Add($@"+{receiveItems.Length - count} more");
        }

        return string.Join(", ", descriptions);
    }

    private static unsafe int FindInclusionShopItemIndex(AtkUnitBase* addon, uint requestedItemId)
    {
        var numEntries = (int)ReadAtkUInt(addon, 298);
        for (var index = 0; index < numEntries; index++)
        {
            if (ReadAtkUInt(addon, 300 + index * 18) == requestedItemId)
            {
                return index;
            }
        }

        return -1;
    }

    private static unsafe bool TryGetVisibleInclusionShopItemIndex(AtkUnitBase* addon, uint requestedItemId, out int liveItemIndex, out string? error)
    {
        liveItemIndex = FindInclusionShopItemIndex(addon, requestedItemId);
        error = null;
        if (liveItemIndex >= 0)
        {
            return true;
        }

        error = $"Could not find requested item {requestedItemId} in the currently visible InclusionShop rows.";
        GatherBuddy.Log.Debug($"[VendorInteractionHelper] {error} Visible rows: {DescribeVisibleInclusionShopItems(addon)}");
        return false;
    }

    private static unsafe string DescribeVisibleInclusionShopItems(AtkUnitBase* addon, int maxItems = 12)
    {
        var numEntries = (int)ReadAtkUInt(addon, 298);
        if (numEntries <= 0)
        {
            return "empty";
        }

        var count = Math.Min(maxItems, numEntries);
        var descriptions = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            descriptions.Add($"{index}:{ReadAtkUInt(addon, 300 + index * 18)}");
        }

        if (numEntries > count)
        {
            descriptions.Add($"+{numEntries - count} more");
        }

        return string.Join(", ", descriptions);
    }

}
