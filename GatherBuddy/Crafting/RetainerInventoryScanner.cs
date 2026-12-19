using System;
using System.Collections.Generic;
using System.Linq;

namespace GatherBuddy.Crafting;

// Per-frame game state the scanner needs. Gathered by the port so the scanner has no game types.
internal readonly record struct RetainerFrameState(
    ulong CharacterContentId,
    // ItemOrderModule.ActiveRetainerId: nonzero while a retainer interaction is active, 0 otherwise.
    ulong ActiveRetainerId,
    // ConditionFlag.OccupiedSummoningBell.
    bool BellOccupied,
    // SelectString addon is ready and visible (focus is not required).
    bool MenuReady,
    IReadOnlyCollection<ulong> OwnedRetainerIds);

internal interface IRetainerInventoryPort
{
    RetainerFrameState ReadState();

    // Reads pages 1-7 and crystals. Returns null when any of those containers is missing or not loaded.
    IReadOnlyList<RetainerSlot>? ReadSlots();
}

// Decides when a retainer capture is complete and attributable (plan M1 rule):
//  - a selection starts when the active retainer id becomes nonzero and ends when it changes or clears;
//  - the initial capture happens once per selection, when the bell condition is set and the menu has become
//    ready and visible AFTER the selection started (stale menus from a previous retainer never count);
//  - afterwards a raw retainer inventory event schedules one full re-read for the same selection;
//  - a capture is attributed only if character and retainer are unchanged across the whole read.
// All rejections are logged with a reason and leave the cache untouched.
internal sealed class RetainerInventoryScanner
{
    private readonly IRetainerInventoryPort _port;
    private readonly RetainerInventoryCache _cache;
    private readonly Func<DateTime> _utcNow;
    private readonly Action<string> _log;

    private ulong _character;
    private ulong _selectedRetainer;
    private bool _menuAbsentSinceSelection;
    private bool _captured;
    private bool _reReadPending;
    private IReadOnlyCollection<ulong> _lastRoster = [];

    public RetainerInventoryScanner(
        IRetainerInventoryPort port,
        RetainerInventoryCache cache,
        Func<DateTime> utcNow,
        Action<string>? log = null)
    {
        _port = port;
        _cache = cache;
        _utcNow = utcNow;
        _log = log ?? (_ => { });
    }

    public RetainerInventoryCache Cache => _cache;

    // Raised when the active character changes (including to 0 on logout). The host loads the right file.
    public event Action<ulong>? CharacterChanged;

    // Raised after a capture was stored, with the owning character, so the host can persist.
    public event Action<ulong>? CaptureAccepted;

    public int CaptureAttempts { get; private set; }

    public void OnFrame()
    {
        var state = _port.ReadState();
        if (state.CharacterContentId != _character)
        {
            HandleCharacterChange(state.CharacterContentId);
            if (state.CharacterContentId == 0)
                return;
        }

        if (_character == 0)
            return;

        if (state.ActiveRetainerId != _selectedRetainer)
        {
            if (_selectedRetainer != 0 && !_captured)
                _log($"capture cancelled: selection of retainer {_selectedRetainer} ended before the menu was captured");

            _selectedRetainer = state.ActiveRetainerId;
            _captured = false;
            _reReadPending = false;
            _menuAbsentSinceSelection = !state.MenuReady;
            if (_selectedRetainer != 0)
                SyncRoster(state);

            return;
        }

        if (_selectedRetainer == 0)
            return;

        if (!state.MenuReady)
            _menuAbsentSinceSelection = true;

        if (!_captured)
        {
            if (state.BellOccupied && state.MenuReady && _menuAbsentSinceSelection)
                TryCapture(state, "initial");

            return;
        }

        if (_reReadPending)
            TryCapture(state, "refresh");
    }

    // Call for every raw inventory event that touched a retainer container. Events storm in one frame,
    // so this only sets a flag; OnFrame performs at most one read per frame.
    public void OnRetainerInventoryEvent()
    {
        if (_selectedRetainer != 0 && _captured)
            _reReadPending = true;
    }

    private void HandleCharacterChange(ulong newCharacter)
    {
        if (_selectedRetainer != 0 && !_captured)
            _log($"capture cancelled: character changed from {_character} to {newCharacter}");

        _character = newCharacter;
        _selectedRetainer = 0;
        _captured = false;
        _reReadPending = false;
        _menuAbsentSinceSelection = false;
        _lastRoster = [];
        _cache.ResetSessionVerification();
        CharacterChanged?.Invoke(newCharacter);
    }

    private void SyncRoster(RetainerFrameState state)
    {
        if (state.OwnedRetainerIds.Count == 0 || state.OwnedRetainerIds.SequenceEqual(_lastRoster))
            return;

        _lastRoster = state.OwnedRetainerIds.ToList();
        var removed = _cache.SyncOwnedRetainers(_character, state.OwnedRetainerIds);
        if (removed.Count > 0)
        {
            _log($"dropped snapshots for retainers no longer owned: {string.Join(",", removed)}");
            CaptureAccepted?.Invoke(_character);
        }
    }

    private void TryCapture(RetainerFrameState before, string reason)
    {
        CaptureAttempts++;
        var retainer = _selectedRetainer;
        var slots = _port.ReadSlots();
        if (slots == null)
        {
            // Keep waiting (initial) or keep the refresh pending; nothing was stored.
            _log($"capture rejected ({reason}) for retainer {retainer}: a container is not readable");
            return;
        }

        var after = _port.ReadState();
        if (after.CharacterContentId != before.CharacterContentId || after.ActiveRetainerId != retainer)
        {
            _log($"capture discarded ({reason}): identity changed during the read (retainer {retainer} -> {after.ActiveRetainerId})");
            return;
        }

        var outcome = _cache.RecordCapture(_character, retainer, complete: true, slots, _utcNow());
        if (outcome != RetainerCaptureOutcome.Accepted)
        {
            _log($"capture rejected ({reason}) for retainer {retainer}: {outcome}");
            return;
        }

        _captured = true;
        _reReadPending = false;
        var snapshot = _cache.GetSnapshot(_character, retainer)!;
        _log($"capture accepted ({reason}) for retainer {retainer}: {snapshot.Items.Count} item(s)");
        SyncRoster(after);
        CaptureAccepted?.Invoke(_character);
    }
}
