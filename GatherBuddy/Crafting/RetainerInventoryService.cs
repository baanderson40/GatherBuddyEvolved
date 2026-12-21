using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Dalamud.Game.Inventory.InventoryEventArgTypes;
using FFXIVClientStructs.FFXIV.Client.Game;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;

namespace GatherBuddy.Crafting;

// The only place that reads retainer containers for the in-house inventory. A game patch that moves a layout
// touches this file. Reads are unsafe and framework-thread only.
internal sealed unsafe class GameRetainerInventoryPort : IRetainerInventoryPort
{
    private static readonly InventoryType[] Containers =
    [
        InventoryType.RetainerPage1, InventoryType.RetainerPage2, InventoryType.RetainerPage3,
        InventoryType.RetainerPage4, InventoryType.RetainerPage5, InventoryType.RetainerPage6,
        InventoryType.RetainerPage7, InventoryType.RetainerCrystals,
    ];

    public RetainerFrameState ReadState()
    {
        var character = Dalamud.ClientState.IsLoggedIn ? Dalamud.PlayerState.ContentId : 0;
        var module = FFXIVClientStructs.FFXIV.Client.UI.Misc.ItemOrderModule.Instance();
        var active = module == null ? 0 : module->ActiveRetainerId;
        var bell = Dalamud.Conditions[global::Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedSummoningBell];
        var menu = GenericHelpers.TryGetAddonByName<FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase>("SelectString", out var addon)
         && addon->IsReady && addon->IsVisible;
        return new RetainerFrameState(character, active, bell, menu, active == 0 ? [] : ReadOwnedRetainerIds());
    }

    public IReadOnlyList<RetainerSlot>? ReadSlots()
    {
        var manager = InventoryManager.Instance();
        if (manager == null)
            return null;

        var slots = new List<RetainerSlot>();
        foreach (var type in Containers)
        {
            var container = manager->GetInventoryContainer(type);
            if (container == null || !container->IsLoaded)
                return null;

            for (var i = 0; i < container->Size; i++)
            {
                var slot = container->GetInventorySlot(i);
                if (slot == null || slot->ItemId == 0)
                    continue;

                slots.Add(new RetainerSlot(slot->ItemId, slot->Quantity, slot->Flags.HasFlag(InventoryItem.ItemFlags.HighQuality)));
            }
        }

        return slots;
    }

    internal static Dictionary<ulong, string> ReadRetainerNames()
    {
        var names = new Dictionary<ulong, string>();
        var retainers = RetainerManager.Instance();
        if (retainers == null)
            return names;

        for (uint i = 0; i < retainers->GetRetainerCount(); i++)
        {
            var retainer = retainers->GetRetainerBySortedIndex(i);
            if (retainer != null && retainer->RetainerId != 0)
                names[retainer->RetainerId] = retainer->NameString;
        }

        return names;
    }

    internal static List<ulong> ReadOwnedRetainerIds()
    {
        var owned = new List<ulong>();
        var retainers = RetainerManager.Instance();
        if (retainers == null)
            return owned;

        for (uint i = 0; i < retainers->GetRetainerCount(); i++)
        {
            var retainer = retainers->GetRetainerBySortedIndex(i);
            if (retainer != null && retainer->RetainerId != 0)
                owned.Add(retainer->RetainerId);
        }

        return owned;
    }
}

// Hosts the passive scanner: framework updates, raw inventory events and per-character persistence.
// Read-only with respect to the game. Started with the plugin so a retainer opened for any reason is captured.
internal static class RetainerInventoryService
{
    private static RetainerInventoryScanner? _scanner;
    private static ulong _loadedCharacter;

    public static bool Running => _scanner != null;

    private static NativeRetainerStockSource? _nativeSource;

    // Bumps whenever the native cache changes (capture, character switch, start/stop) so view caches can invalidate.
    public static int Revision { get; private set; }

    // The native source over the live cache; null while the scanner is off.
    public static NativeRetainerStockSource? NativeSource => _nativeSource;

    // Starts the passive scanner if it is not running. Cheap to call repeatedly.
    public static void EnsureStarted()
    {
        if (_scanner == null)
            Start();
    }

    public static IReadOnlyList<string> RecentLog => _recentLog;
    private static readonly List<string> _recentLog = [];

    public static void Start()
    {
        if (_scanner != null)
            return;

        var scanner = new RetainerInventoryScanner(new GameRetainerInventoryPort(), new RetainerInventoryCache(), () => DateTime.UtcNow, Log);
        scanner.CharacterChanged += OnCharacterChanged;
        scanner.CaptureAccepted += Save;
        _scanner = scanner;
        _nativeSource = new NativeRetainerStockSource(
            scanner.Cache,
            () => Dalamud.ClientState.IsLoggedIn ? Dalamud.PlayerState.ContentId : 0,
            () => GameRetainerInventoryPort.ReadOwnedRetainerIds());
        Dalamud.Framework.Update += OnUpdate;
        Dalamud.GameInventory.InventoryChangedRaw += OnRaw;
        Log("started");
    }

    public static void Stop()
    {
        if (_scanner == null)
            return;

        Dalamud.Framework.Update -= OnUpdate;
        Dalamud.GameInventory.InventoryChangedRaw -= OnRaw;
        _scanner = null;
        _nativeSource = null;
        _loadedCharacter = 0;
        GatherBuddy.Log.Information("[RetainerInventory] stopped");
    }

    public static IReadOnlyList<RetainerPageRow> GetPageRows()
    {
        var scanner = _scanner;
        if (scanner == null)
            return [];

        var character = Dalamud.ClientState.IsLoggedIn ? Dalamud.PlayerState.ContentId : 0;
        var hours = Math.Max(0, GatherBuddy.Config.RetainerStaleAfterHours);
        return RetainerInventoryRows.Build(scanner.Cache, character, GameRetainerInventoryPort.ReadOwnedRetainerIds(),
            DateTime.UtcNow, TimeSpan.FromHours(hours));
    }

    // Live names from the game, with remembered names filling in whatever the game has not loaded yet.
    public static IReadOnlyDictionary<ulong, string> GetRetainerNames()
    {
        var live = GameRetainerInventoryPort.ReadRetainerNames();
        RememberNames(live);
        return _names.Resolve(live);
    }

    private static RetainerNameBook _names = new();
    private static ulong _namesCharacter;
    private static long _lastNameCheckTick;

    private static string NamesPathFor(ulong character)
        => Path.Combine(Dalamud.PluginInterface.ConfigDirectory.FullName, $"RetainerNames.{character}.json");

    private static void RememberNames(IReadOnlyDictionary<ulong, string> live)
    {
        var character = Dalamud.ClientState.IsLoggedIn ? Dalamud.PlayerState.ContentId : 0;
        if (character == 0 || character != _namesCharacter)
            return;

        var changed = _names.Merge(live);
        var owned = live.Count > 0 ? live.Keys.ToList() : [];
        changed |= _names.Prune(owned);
        if (!changed)
            return;

        try
        {
            File.WriteAllText(NamesPathFor(character), _names.Serialize());
            Log($"remembered {_names.Names.Count} retainer name(s) for {character} (game roster: {live.Count})");
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Warning($"[RetainerInventory] could not save retainer names: {ex.Message}");
        }
    }

    private static void LoadNames(ulong character)
    {
        _namesCharacter = character;
        try
        {
            var path = NamesPathFor(character);
            _names = RetainerNameBook.Parse(File.Exists(path) ? File.ReadAllText(path) : null);
        }
        catch (Exception)
        {
            _names = new RetainerNameBook();
        }
    }

    // Scan state for UI hints. Null when the scanner is off.
    public static RetainerScanStatus? GetScanStatus()
    {
        var scanner = _scanner;
        if (scanner == null)
            return null;

        var character = Dalamud.ClientState.IsLoggedIn ? Dalamud.PlayerState.ContentId : 0;
        var hours = Math.Max(0, GatherBuddy.Config.RetainerStaleAfterHours);
        return RetainerScanStatusCalculator.Compute(
            scanner.Cache, character, GameRetainerInventoryPort.ReadOwnedRetainerIds(), DateTime.UtcNow, TimeSpan.FromHours(hours));
    }

    public static IReadOnlyList<string> Describe()
    {
        var lines = new List<string>();
        var scanner = _scanner;
        if (scanner == null)
        {
            lines.Add("Native scanner is off.");
            return lines;
        }

        var character = Dalamud.ClientState.IsLoggedIn ? Dalamud.PlayerState.ContentId : 0;
        lines.Add($"character {character}: {scanner.Cache.GetSnapshots(character).Count} retainer snapshot(s)");
        foreach (var snapshot in scanner.Cache.GetSnapshots(character))
        {
            var freshness = scanner.Cache.GetFreshness(character, snapshot.RetainerId);
            var totalNq = snapshot.Items.Values.Sum(c => c.NQ);
            var totalHq = snapshot.Items.Values.Sum(c => c.HQ);
            lines.Add($"retainer {snapshot.RetainerId}: {freshness.Kind} at {snapshot.CapturedAtUtc:u}, {snapshot.Items.Count} item(s), NQ={totalNq} HQ={totalHq}");
        }

        return lines;
    }

    private static void OnUpdate(global::Dalamud.Plugin.Services.IFramework _)
    {
        try
        {
            _scanner?.OnFrame();
            // Pick names up as soon as the game loads the roster, so they are remembered even if the page is never opened.
            var now = Environment.TickCount64;
            if (now - _lastNameCheckTick > 5000)
            {
                _lastNameCheckTick = now;
                RememberNames(GameRetainerInventoryPort.ReadRetainerNames());
            }
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[RetainerInventory] scanner frame failed: {ex}");
        }
    }

    private static void OnRaw(IReadOnlyCollection<InventoryEventArgs> events)
    {
        if (events.Any(e => e.Item.ContainerType.ToString().StartsWith("Retainer", StringComparison.Ordinal)))
            _scanner?.OnRetainerInventoryEvent();
    }

    private static string PathFor(ulong character)
        => Path.Combine(Dalamud.PluginInterface.ConfigDirectory.FullName, RetainerInventoryStore.FileName(character));

    private static void OnCharacterChanged(ulong character)
    {
        Revision++;
        if (character == 0 || _scanner == null)
            return;

        LoadNames(character);
        Log($"loaded {_names.Names.Count} saved retainer name(s) for {character}");
        var result = RetainerInventoryStore.Load(PathFor(character));
        Log($"loaded cache for {character}: {result.Status}, {result.Snapshots.Count} snapshot(s)");
        if (result.Status == RetainerInventoryLoadStatus.Ok && result.OwnerContentId == character)
            _scanner.Cache.LoadSnapshots(character, result.Snapshots);

        // A file written by a newer build is never overwritten by this one.
        _saveBlocked = result.Status == RetainerInventoryLoadStatus.NewerVersion;
        if (_saveBlocked)
            GatherBuddy.Log.Warning($"[RetainerInventory] cache for {character} was written by a newer version; saving is disabled");

        _loadedCharacter = character;
    }

    private static bool _saveBlocked;

    private static void Save(ulong character)
    {
        Revision++;
        var scanner = _scanner;
        if (scanner == null || _saveBlocked || character == 0 || character != _loadedCharacter)
            return;

        var json = RetainerInventoryStore.Serialize(character, scanner.Cache.GetSnapshots(character));
        if (!RetainerInventoryStore.TrySave(PathFor(character), json))
            GatherBuddy.Log.Warning($"[RetainerInventory] could not save the cache for {character}; the previous file was kept");
    }

    private static void Log(string message)
    {
        GatherBuddy.Log.Information($"[RetainerInventory] {message}");
        _recentLog.Add(message);
        if (_recentLog.Count > 12)
            _recentLog.RemoveAt(0);
    }
}
