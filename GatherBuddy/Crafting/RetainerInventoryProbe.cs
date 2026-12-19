using Dalamud.Game.Inventory.InventoryEventArgTypes;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Automation;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;

namespace GatherBuddy.Crafting;

/// <summary>
/// Read-only diagnostic for the in-house retainer inventory work (plan M1). It records what the game exposes for the
/// retainer containers and when it changes, so the capture-completeness rule can be decided from evidence.
/// It never writes inventory state, never sends commands and is off until the user turns the watcher on.
/// </summary>
internal static unsafe class RetainerInventoryProbe
{
    private static readonly InventoryType[] Containers =
    [
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
        InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
        InventoryType.RetainerPage7, InventoryType.RetainerCrystals, InventoryType.RetainerMarket,
    ];

    private static bool _watching;
    private static string _lastKey = string.Empty;
    private static long _frame;
    private static int _rawEvents;

    public static bool Watching
    {
        get => _watching;
        set
        {
            if (value == _watching)
                return;

            _watching = value;
            if (value)
            {
                _lastKey = string.Empty;
                _frame = 0;
                Dalamud.Framework.Update += OnUpdate;
                Dalamud.GameInventory.InventoryChangedRaw += OnRaw;
                GatherBuddy.Log.Information("[RetainerProbe] Watching retainer containers");
            }
            else
            {
                Stop();
            }
        }
    }

    public static IReadOnlyList<string> LastLines { get; private set; } = [];

    public static void Stop()
    {
        if (!_watching && _lastKey.Length == 0)
            return;

        Dalamud.Framework.Update -= OnUpdate;
        Dalamud.GameInventory.InventoryChangedRaw -= OnRaw;
        _watching = false;
        GatherBuddy.Log.Information("[RetainerProbe] Stopped watching");
    }

    public static void DumpNow()
    {
        var lines = BuildLines(out _);
        LastLines = lines;
        foreach (var line in lines)
            GatherBuddy.Log.Information($"[RetainerProbe] {line}");
    }

    public static void DumpItems()
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
        {
            GatherBuddy.Log.Information("[RetainerProbe] InventoryManager unavailable");
            return;
        }

        var totals = new SortedDictionary<uint, (int NQ, int HQ)>();
        foreach (var type in Containers.Where(t => t != InventoryType.RetainerMarket))
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                continue;

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0)
                    continue;

                var current = totals.GetValueOrDefault(slot->ItemId);
                if (slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality))
                    current.HQ += slot->Quantity;
                else
                    current.NQ += slot->Quantity;
                totals[slot->ItemId] = current;
            }
        }

        GatherBuddy.Log.Information($"[RetainerProbe] Item totals for retainer {ActiveRetainerId()} across loaded containers: {totals.Count} item(s)");
        foreach (var (itemId, counts) in totals)
            GatherBuddy.Log.Information($"[RetainerProbe]   item {itemId} NQ={counts.NQ} HQ={counts.HQ}");
    }

    // Second identity candidate: the item-order module's active retainer, to compare timing with LastSelectedRetainerId.
    private static string ItemOrderId()
    {
        var module = FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemOrderModule.Instance();
        return module == null ? "unavailable" : module->ActiveRetainerId.ToString();
    }

    private static ulong ActiveRetainerId()
    {
        var manager = RetainerManager.Instance();
        return manager == null ? 0 : manager->LastSelectedRetainerId;
    }

    private static void OnRaw(IReadOnlyCollection<InventoryEventArgs> events)
    {
        var retainerEvents = events.Count(e => e.Item.ContainerType.ToString().StartsWith("Retainer", StringComparison.Ordinal));
        if (retainerEvents == 0)
            return;

        _rawEvents += retainerEvents;
        var types = string.Join(",", events
            .Select(e => e.Item.ContainerType.ToString())
            .Where(t => t.StartsWith("Retainer", StringComparison.Ordinal))
            .Distinct());
        GatherBuddy.Log.Information($"[RetainerProbe] frame {_frame}: {retainerEvents} raw retainer inventory event(s) in {types} (selected id={ActiveRetainerId()} itemOrder id={ItemOrderId()})");
    }

    private static void OnUpdate(global::Dalamud.Plugin.Services.IFramework _)
    {
        _frame++;
        EvaluateCaptureRule();
        var lines = BuildLines(out var key);
        if (key == _lastKey)
            return;

        _lastKey = key;
        LastLines = lines;
        GatherBuddy.Log.Information($"[RetainerProbe] frame {_frame}: state changed (raw retainer events so far: {_rawEvents})");
        foreach (var line in lines)
            GatherBuddy.Log.Information($"[RetainerProbe]   {line}");
    }

    // Dry run of the proposed capture rule (nothing is written): a selection starts when the item-order retainer id
    // becomes nonzero and is cancelled when it changes or clears. The capture fires once, on the first frame the
    // SelectString is ready and visible for that selection, then is verified on the next frame.
    private static ulong _pendingId;
    private static long _pendingSince;
    private static bool _captured;
    private static string _capturedSummary = string.Empty;
    private static long _verifyFrame;

    private static ulong ItemOrderRaw()
    {
        var module = FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemOrderModule.Instance();
        return module == null ? 0 : module->ActiveRetainerId;
    }

    private static string Summarize()
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
            return "no-inventory-manager";

        var slots = 0;
        long qty = 0, hq = 0;
        var hash = new HashCode();
        foreach (var type in Containers.Where(t => t != InventoryType.RetainerMarket))
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null)
                return $"missing-{type}";

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0)
                    continue;

                slots++;
                qty += slot->Quantity;
                if (slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality))
                    hq += slot->Quantity;
                hash.Add(type);
                hash.Add(i);
                hash.Add(slot->ItemId);
                hash.Add(slot->Quantity);
                hash.Add((byte)slot->Flags);
            }
        }

        return $"slots={slots} qty={qty} hq={hq} hash={hash.ToHashCode():x8}";
    }

    private static void EvaluateCaptureRule()
    {
        var id = ItemOrderRaw();
        if (id != _pendingId)
        {
            if (_pendingId != 0 && !_captured)
                GatherBuddy.Log.Information($"[RetainerProbe] frame {_frame}: CANCELLED pending selection {_pendingId} (no capture); item-order id now {id}");
            else if (_pendingId != 0)
                GatherBuddy.Log.Information($"[RetainerProbe] frame {_frame}: selection {_pendingId} ended; item-order id now {id}");

            _pendingId = id;
            _pendingSince = _frame;
            _captured = false;
            _verifyFrame = 0;
            if (id != 0)
                GatherBuddy.Log.Information($"[RetainerProbe] frame {_frame}: selection started for {id}");
            return;
        }

        if (id == 0)
            return;

        if (!_captured)
        {
            // Only the bell interaction's SelectString counts. Focus is deliberately not required.
            if (!Dalamud.Conditions[global::Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedSummoningBell])
                return;

            if (!GenericHelpers.TryGetAddonByName<FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase>("SelectString", out var menu)
             || !menu->IsReady || !menu->IsVisible)
                return;

            _captured = true;
            _capturedSummary = Summarize();
            _verifyFrame = _frame + 1;
            GatherBuddyCaptureLog($"WOULD CAPTURE retainer {id} {_frame - _pendingSince} frames after selection: {_capturedSummary}");
            return;
        }

        if (_verifyFrame != 0 && _frame >= _verifyFrame)
        {
            _verifyFrame = 0;
            var again = Summarize();
            var stillMenu = GenericHelpers.TryGetAddonByName<FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase>("SelectString", out var menu) && menu->IsVisible;
            GatherBuddyCaptureLog($"verify retainer {id}: {(again == _capturedSummary ? "STABLE" : "CHANGED -> " + again)} menuStillVisible={stillMenu}");
        }
    }

    private static void GatherBuddyCaptureLog(string message)
        => GatherBuddy.Log.Information($"[RetainerProbe] frame {_frame}: {message}");

    // Candidate "inventory is open and fresh" signals: the retainer agent, and the retainer inventory windows.
    private static string DescribeUi()
    {
        var module = FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentModule.Instance();
        var agent = module == null ? null : module->GetAgentByInternalId(FFXIVClientStructs.FFXIV.Client.UI.Agent.AgentId.Retainer);
        var agentActive = agent != null && agent->IsAgentActive();
        return $"ui: retainerAgentActive={agentActive} {AddonState("RetainerList")} {AddonState("InventoryRetainer")} {AddonState("InventoryRetainerLarge")} {AddonState("RetainerSell")} {AddonState("SelectString")} {AddonState("Talk")}";
    }

    private static string AddonState(string name)
        => GenericHelpers.TryGetAddonByName<FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase>(name, out var addon)
            ? $"{name}[ready={addon->IsReady} visible={addon->IsVisible}]"
            : $"{name}[absent]";

    private static List<string> BuildLines(out string key)
    {
        var lines = new List<string>();
        var retainers = RetainerManager.Instance();
        if (retainers == null)
        {
            key = "no-retainer-manager";
            lines.Add("RetainerManager unavailable");
            return lines;
        }

        var activeId = retainers->LastSelectedRetainerId;
        lines.Add($"manager ready={retainers->IsReady} active retainer id={activeId} itemOrder id={ItemOrderId()} owned={retainers->GetRetainerCount()}");

        lines.Add(DescribeUi());

        var manager = InventoryManager.Instance();
        if (manager == null)
        {
            key = string.Join("|", lines);
            lines.Add("InventoryManager unavailable");
            return lines;
        }

        foreach (var type in Containers)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null)
            {
                lines.Add($"{type}: no container");
                continue;
            }

            var nonEmpty = 0;
            long quantity = 0, hq = 0;
            var hash = new HashCode();
            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0)
                    continue;

                nonEmpty++;
                quantity += slot->Quantity;
                if (slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality))
                    hq += slot->Quantity;
                hash.Add(i);
                hash.Add(slot->ItemId);
                hash.Add(slot->Quantity);
                hash.Add((byte)slot->Flags);
            }

            lines.Add($"{type}: loaded={container->IsLoaded} size={container->Size} slots={nonEmpty} qty={quantity} hq={hq} hash={hash.ToHashCode():x8}");
        }

        var builder = new StringBuilder();
        foreach (var line in lines)
            builder.Append(line).Append('|');
        key = builder.ToString();
        return lines;
    }
}
