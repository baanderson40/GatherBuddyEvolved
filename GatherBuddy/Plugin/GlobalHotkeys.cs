using Dalamud.Bindings.ImGui;
using FFXIVClientStructs.FFXIV.Client.UI;
using GatherBuddy.Config;
using System;
using System.Collections.Generic;

namespace GatherBuddy.Plugin;

/// <summary>
/// Window hotkeys that fire once per press and swallow their key, so a shortcut like Shift+N can open a window without
/// also triggering the game's own N binding. It runs on the framework update, which Dalamud raises before the game's
/// tick reads input, so clearing the key there is early enough.
/// </summary>
internal sealed class GlobalHotkeys : IDisposable
{
    private sealed class Entry(Func<ModifiableHotkey> binding, Action fire)
    {
        public readonly Func<ModifiableHotkey> Binding = binding;
        public readonly Action Fire = fire;
        public bool WasDown;
    }

    private readonly List<Entry> _entries = [];

    public GlobalHotkeys()
        => Dalamud.Framework.Update += OnUpdate;

    public void Add(Func<ModifiableHotkey> binding, Action fire)
        => _entries.Add(new Entry(binding, fire));

    public void Dispose()
        => Dalamud.Framework.Update -= OnUpdate;

    private static unsafe bool Typing()
    {
        if (ImGui.GetIO().WantTextInput)
            return true;

        var module = UIModule.Instance();
        var atk = module == null ? null : module->GetRaptureAtkModule();
        return atk != null && atk->AtkModule.IsTextInputActive();
    }

    private void OnUpdate(global::Dalamud.Plugin.Services.IFramework framework)
    {
        try
        {
            if (Typing())
            {
                foreach (var entry in _entries)
                    entry.WasDown = false;
                return;
            }

            var pressed = new List<Entry>(2);
            foreach (var entry in _entries)
            {
                var key = entry.Binding();
                var down = key.Hotkey != global::Dalamud.Game.ClientState.Keys.VirtualKey.NO_KEY && Functions.CheckKeyState(key, false);
                if (down)
                    pressed.Add(entry);
                else
                    entry.WasDown = false;
            }

            foreach (var entry in pressed)
            {
                Dalamud.Keys[entry.Binding().Hotkey] = false;
                if (entry.WasDown)
                    continue;

                entry.WasDown = true;
                entry.Fire();
            }
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[Hotkeys] {ex}");
        }
    }
}
