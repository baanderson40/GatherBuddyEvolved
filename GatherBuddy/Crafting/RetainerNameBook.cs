using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;

namespace GatherBuddy.Crafting;

// Remembers retainer names per character so the Retainers page can show them when the game has no live roster
// (for example before a summoning bell was opened this session). A blank name never replaces a saved one.
internal sealed class RetainerNameBook
{
    private readonly Dictionary<ulong, string> _names = new();

    public IReadOnlyDictionary<ulong, string> Names => _names;

    // Returns true when something changed and the book should be saved.
    public bool Merge(IReadOnlyDictionary<ulong, string> live)
    {
        var changed = false;
        foreach (var (id, name) in live)
        {
            if (id == 0 || string.IsNullOrWhiteSpace(name))
                continue;

            if (_names.TryGetValue(id, out var existing) && existing == name)
                continue;

            _names[id] = name;
            changed = true;
        }

        return changed;
    }

    // Saved names with live names layered on top.
    public IReadOnlyDictionary<ulong, string> Resolve(IReadOnlyDictionary<ulong, string> live)
    {
        var result = new Dictionary<ulong, string>(_names);
        foreach (var (id, name) in live)
            if (id != 0 && !string.IsNullOrWhiteSpace(name))
                result[id] = name;

        return result;
    }

    // Drops names of retainers the character no longer owns. An empty owned list removes nothing.
    public bool Prune(IReadOnlyCollection<ulong> owned)
    {
        if (owned.Count == 0)
            return false;

        var stale = _names.Keys.Where(id => !owned.Contains(id)).ToList();
        foreach (var id in stale)
            _names.Remove(id);

        return stale.Count > 0;
    }

    public string Serialize()
        => JsonSerializer.Serialize(_names.ToDictionary(p => p.Key.ToString(), p => p.Value));

    public static RetainerNameBook Parse(string? json)
    {
        var book = new RetainerNameBook();
        if (string.IsNullOrWhiteSpace(json))
            return book;

        try
        {
            var raw = JsonSerializer.Deserialize<Dictionary<string, string>>(json);
            if (raw == null)
                return book;

            foreach (var (key, name) in raw)
                if (ulong.TryParse(key, out var id) && id != 0 && !string.IsNullOrWhiteSpace(name))
                    book._names[id] = name;
        }
        catch (Exception)
        {
            // A damaged file is treated as no saved names.
        }

        return book;
    }
}
