using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using GatherBuddy.AutoGather;
using GatherBuddy.AutoGather.Helpers;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;
using GatherBuddy.Crafting;
using GatherBuddy.Interfaces;
using GatherBuddy.Plugin;
using GatherBuddy.Time;
using GatherBuddy.Vulcan.Vendors;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.ContextMenu;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;

namespace GatherBuddy.Gui;

// What the menus and buttons do: lists and folders, items, the region and uptime views, imports and the quick settings.
internal sealed partial class AutoGatherAddon
{
    private ResNode? _promptPopup;
    private TextNode? _promptTitle;
    private TextNode? _promptMessage;
    private TextInputNode? _promptInput;
    private TextButtonNode? _promptOk;
    private Action<string>? _promptAction;
    private string _promptText = string.Empty;
    private ResNode? _quickPopup;
    private ResNode? _baitPanel;
    private TextNode? _baitTitle;
    private TextNode? _baitSummary;
    private TextNode? _baitHeading;
    private ListNode<string, ChoiceRow>? _baitList;
    private ResNode? _undoPanel;
    private TextNode? _undoText;
    private AutoGatherList? _undoList;
    private FileSystem<AutoGatherList>.Folder? _undoFolder;
    private long _undoExpiresAt;
    private readonly List<Action> _quickRefresh = [];

    // ---- Prompt: a name to type, or a question to confirm ----

    private void BuildPromptPopup()
    {
        _promptPopup = MakePanel(new Vector2(380, 150));
        _promptTitle = MakeText(string.Empty, new Vector2(12, 10), new Vector2(356, 24), 16, TextColor);
        _promptTitle.AttachNode(_promptPopup);
        _promptMessage = MakeText(string.Empty, new Vector2(12, 38), new Vector2(356, 40), 14, FaintColor);
        _promptMessage.TextFlags = TextFlags.Emboss | TextFlags.WordWrap | TextFlags.MultiLine;
        _promptMessage.AttachNode(_promptPopup);
        _promptInput = new TextInputNode { Position = new Vector2(12, 62), Size = new Vector2(356, 28) };
        _promptInput.CurrentTextNode.TextColor = Vector4.One;
        _promptInput.CurrentTextNode.AddTextFlags(TextFlags.Emboss);
        _promptInput.OnInputReceived = value => _promptText = value.ExtractText().Trim();
        _promptInput.OnInputComplete = value =>
        {
            _promptText = value.ExtractText().Trim();
            ConfirmPrompt();
        };
        _promptInput.AttachNode(_promptPopup);
        _promptOk = MakeButton("OK", new Vector2(176, 108), new Vector2(92, 28), ConfirmPrompt);
        _promptOk.AttachNode(_promptPopup);
        MakeButton("Cancel", new Vector2(276, 108), new Vector2(92, 28), ClosePopup).AttachNode(_promptPopup);
        AddNode(_promptPopup);
    }

    // An initial text of null asks a question; any other text asks for a name, starting from it.
    private void ShowPrompt(string title, string? message, string? initialText, string confirmLabel, Action<string> onConfirm)
    {
        if (_promptPopup == null || _promptInput == null)
        {
            return;
        }

        _promptAction = onConfirm;
        _promptTitle!.String = title;
        _promptMessage!.String = message ?? string.Empty;
        _promptMessage.IsVisible = message != null;
        _promptMessage.Y = initialText == null ? 44 : 38;
        _promptInput.IsVisible = initialText != null;
        _promptText = initialText ?? string.Empty;
        _promptInput.SetValueSilent(_promptText);
        _promptOk!.String = confirmLabel;
        ShowPopup(_promptPopup, _windowOrigin + (_windowContent - _promptPopup.Size) / 2);
        if (initialText != null)
        {
            _promptInput.SetFocus();
        }
    }

    private void ConfirmPrompt()
    {
        var action = _promptAction;
        var text = _promptText;
        var asksName = _promptInput?.IsVisible == true;
        if (action == null || asksName && text.Length == 0)
        {
            return;
        }

        _promptAction = null;
        ClosePopup();
        action(text);
    }

    // ---- Lists and folders ----

    private static FileSystem<AutoGatherList>.Folder Attached(FileSystem<AutoGatherList>.Folder? folder)
        => folder != null && Manager!.FileSystem.Root.Contains(folder) ? folder : Manager!.FileSystem.Root;

    private void NewListIn(FileSystem<AutoGatherList>.Folder? folder)
        => ShowPrompt("New auto-gather list", null, "New List", "Create", name =>
        {
            if (Manager == null)
            {
                return;
            }

            var list = new AutoGatherList { Name = name };
            Manager.AddList(list, Attached(folder));
            SelectNewList(list);
        });

    private void PromptNewFolder(FileSystem<AutoGatherList>.Folder? parent)
        => ShowPrompt("New folder", null, string.Empty, "Create", name =>
        {
            if (Manager != null)
            {
                Manager.CreateFolder(name, Attached(parent));
                RebuildLists();
            }
        });

    private void SelectNewList(AutoGatherList list)
    {
        _selected = list;
        _listSearch = string.Empty;
        _listSearchInput?.SetValueSilent(string.Empty);
        _itemSearch = string.Empty;
        _itemSearchInput?.SetValueSilent(string.Empty);
        if (Manager != null && Manager.FileSystem.TryGetValue(list, out var leaf))
        {
            for (var folder = leaf.Parent; !folder.IsRoot; folder = folder.Parent)
            {
                _collapsedFolders.Remove(folder);
            }
        }

        _items?.ResetScroll();
        RebuildLists();
        RefreshDetails();
    }

    private void OpenListMenu(ListEntry entry, CircleButtonNode button)
    {
        if (entry.Folder is { } folder)
        {
            OpenFolderMenu(folder, button);
            return;
        }

        if (entry.List is not { } list || Manager is not { } manager || !manager.FileSystem.TryGetValue(list, out var leaf))
        {
            return;
        }

        var siblings = leaf.Parent.GetChildren(AutoGatherListsManager.SortMode).OfType<FileSystem<AutoGatherList>.Leaf>().ToList();
        var index = siblings.IndexOf(leaf);
        var anchor = AnchorOf(button) + new Vector2(-PopupWidth + button.Width, button.Height);
        var canMoveToFolder = !leaf.Parent.IsRoot || FolderTargets(leaf.Parent).Count > 0;
        var items = new List<ContextMenuItem>
        {
            MenuItem("Move up", () => MoveListOrder(list, up: true), index > 0),
            MenuItem("Move down", () => MoveListOrder(list, up: false), index >= 0 && index < siblings.Count - 1),
            MenuItem("Duplicate", () => DuplicateList(list)),
            MenuItem("Move to folder...", () => OpenFolderChoices(list, anchor), canMoveToFolder),
            MenuItem("Copy to clipboard", () => ExportList(list)),
            MenuItem("Add TeamCraft items from clipboard", () => ImportTeamCraft(list)),
        };
        var baits = Interface.AutoGatherListSelector.BuildVendorBuyListGenerationResult(list, GatherBuddy.VendorBuyListManager);
        if (baits.AllBaitNames.Count > 0)
        {
            items.Add(BaitMenu(list, baits, anchor));
        }

        items.Add(MenuItem("Delete", () => ShowPrompt($"Delete {DisplayName(list)}?", "The list and the items in it are removed.",
            null, "Delete", _ => DeleteList(list))));
        OpenContextMenu(button, [.. items]);
    }

    private void OpenFolderMenu(FileSystem<AutoGatherList>.Folder folder, CircleButtonNode button)
        => OpenContextMenu(button,
            MenuItem("New list here", () => NewListIn(folder)),
            MenuItem("New subfolder", () => PromptNewFolder(folder)),
            MenuItem("Import list here...", () => StartClipboardImport(folder, _windowOrigin + new Vector2(30, 120))),
            MenuItem("Rename", () => ShowPrompt("Rename folder", null, folder.Name, "Rename", name =>
            {
                if (Manager != null && Manager.FileSystem.Root.Contains(folder))
                {
                    Manager.RenameFolder(folder, name);
                    RebuildLists();
                }
            })),
            MenuItem("Delete folder", () =>
            {
                var lists = folder.CountLeaves();
                ShowPrompt($"Delete {folder.Name}?",
                    lists == 0 ? "The folder is empty." : lists == 1 ? "The list in it is deleted too." : $"The {lists} lists in it are deleted too.",
                    null, "Delete", _ =>
                    {
                        if (Manager != null && Manager.FileSystem.Root.Contains(folder))
                        {
                            Manager.DeleteFolder(folder);
                            RebuildLists();
                        }
                    });
            }));

    private static string DisplayName(AutoGatherList list)
        => string.IsNullOrWhiteSpace(list.Name) ? "this list" : list.Name;

    // Every folder a list can go to, with the folder it is in left out. Full paths tell same-named folders apart.
    private List<FileSystem<AutoGatherList>.Folder> FolderTargets(FileSystem<AutoGatherList>.Folder? except)
        => Manager == null ? []
            : [.. Manager.FileSystem.Root.GetAllDescendants(AutoGatherListsManager.SortMode)
                .OfType<FileSystem<AutoGatherList>.Folder>().Where(folder => !ReferenceEquals(folder, except))];

    private static void AddUnique(Dictionary<string, Action> choices, string label, Action action)
    {
        var unique = label;
        for (var n = 2; choices.ContainsKey(unique); n++)
        {
            unique = $"{label} ({n})";
        }

        choices[unique] = action;
    }

    private void OpenFolderChoices(AutoGatherList list, Vector2 position)
    {
        if (Manager == null || !Manager.FileSystem.TryGetValue(list, out var leaf))
        {
            return;
        }

        var choices = new Dictionary<string, Action>();
        if (!leaf.Parent.IsRoot)
        {
            AddUnique(choices, "Top level", () => MoveListToFolderAndClose(list, Manager.FileSystem.Root));
        }

        foreach (var folder in FolderTargets(leaf.Parent))
        {
            var captured = folder;
            AddUnique(choices, captured.FullName(), () => MoveListToFolderAndClose(list, captured));
        }

        OpenChoices(choices, position);
    }

    private void MoveListToFolderAndClose(AutoGatherList list, FileSystem<AutoGatherList>.Folder folder)
    {
        ClosePopup();
        if (Manager == null || !Manager.Lists.Contains(list) || !Manager.FileSystem.Root.Contains(folder))
        {
            Communicator.Print("That list or folder is gone; nothing was moved.");
            return;
        }

        MoveListToFolder(list, folder);
    }

    private void MoveListOrder(AutoGatherList list, bool up)
    {
        if (Manager is not { } manager || !manager.FileSystem.TryGetValue(list, out var leaf))
        {
            return;
        }

        if (up)
        {
            manager.MoveListUp(leaf);
        }
        else
        {
            manager.MoveListDown(leaf);
        }

        RebuildLists();
    }

    private void MoveListToFolder(AutoGatherList list, FileSystem<AutoGatherList>.Folder folder)
    {
        if (Manager is { } manager && manager.FileSystem.TryGetValue(list, out var leaf) && manager.FileSystem.Root.Contains(folder))
        {
            manager.MoveToFolder(leaf, folder);
            _collapsedFolders.Remove(folder);
            RebuildLists();
        }
    }

    private void DuplicateList(AutoGatherList list)
    {
        if (Manager is not { } manager || !manager.FileSystem.TryGetValue(list, out var leaf))
        {
            return;
        }

        var clone = list.Clone();
        clone.Name = $"{list.Name} (Copy)";
        manager.AddList(clone, leaf.Parent);
        SelectNewList(clone);
    }

    private void DeleteList(AutoGatherList list)
    {
        if (Manager == null || !Manager.Lists.Contains(list))
        {
            return;
        }

        var folder = Manager.FileSystem.TryGetValue(list, out var leaf) ? leaf.Parent : null;
        Manager.DeleteList(list);
        GatherBuddy.VulcanGatherPanel?.InvalidateCache();
        if (ReferenceEquals(_selected, list))
        {
            _selected = null;
            RefreshDetails();
        }

        RebuildLists();
        ShowUndo(list, folder);
    }

    // The last deleted list, for a few seconds. Restoring puts it back with its items, options and enabled state.
    private void ShowUndo(AutoGatherList list, FileSystem<AutoGatherList>.Folder? folder)
    {
        if (_undoPanel == null)
        {
            return;
        }

        _undoList = list;
        _undoFolder = folder;
        _undoText!.String = $"Deleted {DisplayName(list)}.";
        _undoPanel.Position = new Vector2(_windowOrigin.X - 4, _windowOrigin.Y + _windowContent.Y - _undoPanel.Height);
        _undoPanel.IsVisible = true;
        _undoExpiresAt = Environment.TickCount64 + 10_000;
    }

    private void HideUndo()
    {
        _undoList = null;
        _undoFolder = null;
        if (_undoPanel != null)
        {
            _undoPanel.IsVisible = false;
            _undoPanel.Position = PopupParked;
        }
    }

    private void UndoDelete()
    {
        var list = _undoList;
        var folder = _undoFolder;
        HideUndo();
        if (list == null || Manager == null || Manager.Lists.Contains(list))
        {
            return;
        }

        var exists = folder != null && Manager.FileSystem.Root.Contains(folder);
        Manager.AddList(list, exists ? folder : Manager.FileSystem.Root);
        GatherBuddy.VulcanGatherPanel?.InvalidateCache();
        if (!exists && folder != null)
        {
            Communicator.Print($"The folder {folder.Name} is gone, so {DisplayName(list)} was restored at the top level.");
        }

        SelectNewList(list);
    }

    private void BuildUndoPanel()
    {
        _undoPanel = MakePanel(new Vector2(LeftWidth - 6, 70));
        _undoText = MakeText(string.Empty, new Vector2(12, 10), new Vector2(LeftWidth - 30, 22), 14, TextColor);
        _undoText.AttachNode(_undoPanel);
        MakeButton("Undo", new Vector2(12, 36), new Vector2(90, 26), UndoDelete).AttachNode(_undoPanel);
        MakeButton("Dismiss", new Vector2(110, 36), new Vector2(90, 26), HideUndo).AttachNode(_undoPanel);
        AddNode(_undoPanel);
    }

    // ---- Imports and exports ----

    private static string ReadClipboard()
    {
        try
        {
            return ImGui.GetClipboardText() ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    private static void ExportList(AutoGatherList list)
    {
        try
        {
            ImGui.SetClipboardText(new AutoGatherList.Config(list).ToBase64());
            Communicator.PrintClipboardMessage("Auto-gather list ", list.Name);
        }
        catch (Exception e)
        {
            Communicator.PrintClipboardMessage("Auto-gather list ", list.Name, e);
        }
    }

    private void OpenImportMenu(NodeBase source)
    {
        var anchor = AnchorOf(source) + new Vector2(0, source.Height);
        var items = new List<ContextMenuItem>
        {
            MenuItem("List from clipboard...", () => StartClipboardImport(null, anchor)),
        };
        if (Reflection.ArtisanExporter.ArtisanAssemblyEnabled)
        {
            items.Add(MenuItem("From Artisan...", () => OpenArtisanChoices(anchor)));
        }

        OpenContextMenu(source, [.. items]);
    }

    // The clipboard is read once, before anything is asked, so an invalid one creates nothing. A folder asks for a name only;
    // without one the destination is chosen after the name.
    private void StartClipboardImport(FileSystem<AutoGatherList>.Folder? folder, Vector2 anchor)
    {
        if (Manager == null)
        {
            return;
        }

        if (!AutoGatherList.Config.FromBase64(ReadClipboard(), out var config))
        {
            Communicator.Print("The clipboard does not hold an auto-gather list.");
            return;
        }

        AutoGatherList.FromConfig(config, out var list);
        var name = string.IsNullOrWhiteSpace(list.Name) ? "Imported List" : list.Name;
        ShowPrompt("Import from clipboard", folder == null ? "You choose the folder next." : $"It goes in {folder.FullName()}.",
            name, folder == null ? "Next" : "Import", chosen =>
            {
                list.Name = chosen;
                if (folder != null)
                {
                    FinishImport(list, folder);
                    return;
                }

                var choices = new Dictionary<string, Action>();
                AddUnique(choices, "Top level", () => FinishImport(list, Manager!.FileSystem.Root));
                foreach (var target in FolderTargets(null))
                {
                    var captured = target;
                    AddUnique(choices, captured.FullName(), () => FinishImport(list, captured));
                }

                OpenChoices(choices, anchor);
            });
    }

    private void FinishImport(AutoGatherList list, FileSystem<AutoGatherList>.Folder folder)
    {
        ClosePopup();
        if (Manager == null)
        {
            return;
        }

        if (!Manager.FileSystem.Root.Contains(folder))
        {
            Communicator.Print("That folder is gone. Import again and choose another.");
            return;
        }

        Manager.AddList(list, folder);
        SelectNewList(list);
    }

    private int _artisanRequest;

    private void OpenArtisanChoices(Vector2 position)
    {
        var choices = new Dictionary<string, Action>();
        foreach (var kvp in GatherBuddy.AutoGather.ArtisanExporter.GetArtisanListNames())
        {
            var entry = kvp;
            AddUnique(choices, entry.Value, () =>
            {
                ClosePopup();
                var request = ++_artisanRequest;
                Communicator.Print($"Importing '{entry.Value}' from Artisan...");
                GatherBuddy.AutoGather.ArtisanExporter.StartArtisanImport(entry, created =>
                    _ = Dalamud.Framework.RunOnFrameworkThread(() => ArtisanImported(request, entry.Value, created)));
            });
        }

        OpenChoices(choices, position);
    }

    // Only the latest import selects its list, and only while this window is still open: an import never pulls the user back.
    private void ArtisanImported(int request, string name, AutoGatherList? created)
    {
        if (created == null)
        {
            Communicator.Print($"Could not import '{name}' from Artisan.");
        }
        else if (created.Items.Count == 0)
        {
            Communicator.Print($"'{name}' from Artisan has no gatherable items.");
        }

        if (created != null && request == _artisanRequest && IsOpen && Manager?.Lists.Contains(created) == true)
        {
            SelectNewList(created);
        }
    }

    private void ImportTeamCraft(AutoGatherList list)
    {
        var clipboard = ReadClipboard();
        if (string.IsNullOrEmpty(clipboard))
        {
            Communicator.Print("Your clipboard is empty.");
            return;
        }

        try
        {
            var added = TeamCraftImport.Import(list, clipboard);
            Communicator.Print(added == 0 ? "No gatherable items were found in your clipboard." : $"Added {added} items from TeamCraft.");
            if (ReferenceEquals(_selected, list))
            {
                RebuildItems();
            }

            RebuildLists();
        }
        catch (Exception e)
        {
            Communicator.PrintClipboardMessage("Error importing auto-gather list", e.ToString());
        }
    }

    private ContextMenuItem BaitMenu(AutoGatherList list, Interface.AutoGatherListSelector.BaitBuyListGenerationResult result, Vector2 anchor)
    {
        var manager = GatherBuddy.VendorBuyListManager;
        var window = GatherBuddy.VendorBuyListWindow;
        var ready = manager != null && window != null && result.VendorDataReady && result.Targets.Count > 0;
        var listName = string.IsNullOrWhiteSpace(list.Name) ? "Auto-Gather Baits" : $"{list.Name} Baits";
        void Create()
        {
            if (window!.OpenCreateListPopup(listName, result.Targets))
            {
                ShowBaitResults("New bait buy list",
                    $"The buy list '{listName}' is open in the vendor window with {result.Targets.Count} bait targets. Save it there to keep it.",
                    result.SkippedBaitNames);
            }
        }

        var menu = new List<(string, Action)>
        {
            ("Create a new buy list", ready ? Create : () => ShowBaitResults("Bait requirements", BaitState(result), result.SkippedBaitNames)),
            ("Add to a buy list...", () =>
            {
                if (ready && VendorBuyListManager.Lists.Count > 0)
                {
                    OpenBuyListChoices(list, result, anchor);
                }
                else
                {
                    ShowBaitResults("Bait requirements", ready ? "There are no vendor buy lists yet. Create a new one." : BaitState(result), result.SkippedBaitNames);
                }
            }),
            ("Bait requirements", () => ShowBaitResults("Bait requirements", BaitState(result), result.SkippedBaitNames)),
        };
        return SubMenu("Bait buy list", menu);
    }

    private static string BaitState(Interface.AutoGatherListSelector.BaitBuyListGenerationResult result)
    {
        if (!result.VendorDataReady)
        {
            return "Vendor data is still loading. Try again in a moment.";
        }

        if (result.Targets.Count == 0)
        {
            return $"None of the {result.AllBaitNames.Count} baits this list needs can be bought from vendors.";
        }

        return result.SkippedBaitNames.Count == 0
            ? $"All {result.Targets.Count} baits this list needs can be bought from vendors."
            : $"{result.Targets.Count} of {result.AllBaitNames.Count} baits can be bought from vendors. The rest you get yourself.";
    }

    // Every vendor buy list, newest first, by name; same-named ones are numbered.
    private void OpenBuyListChoices(AutoGatherList list, Interface.AutoGatherListSelector.BaitBuyListGenerationResult result, Vector2 position)
    {
        var choices = new Dictionary<string, Action>();
        foreach (var buyList in VendorBuyListManager.GetListsByCreation(true))
        {
            var captured = buyList;
            AddUnique(choices, captured.Name, () =>
            {
                ClosePopup();
                var manager = GatherBuddy.VendorBuyListManager;
                var current = VendorBuyListManager.Lists.Any(other => other.Id == captured.Id);
                if (manager == null || !current)
                {
                    Communicator.Print("That buy list is gone; nothing was added.");
                }
                else if (manager.TrySetTargets(captured.Id, result.Targets, selectList: true, openWindow: true, announce: true) != 0)
                {
                    ShowBaitResults("Buy list updated", $"Added {result.Targets.Count} bait targets to '{captured.Name}'.", result.SkippedBaitNames);
                }
                else
                {
                    ShowBaitResults("Buy list not updated", $"Nothing was added to '{captured.Name}'.", result.SkippedBaitNames);
                }
            });
        }

        OpenChoices(choices, position);
    }

    private void BuildBaitPanel()
    {
        _baitPanel = MakePanel(new Vector2(480, 300));
        _baitTitle = MakeText(string.Empty, new Vector2(12, 10), new Vector2(456, 24), 16, TextColor);
        _baitTitle.AttachNode(_baitPanel);
        _baitSummary = MakeText(string.Empty, new Vector2(12, 38), new Vector2(456, 54), 14, FaintColor);
        _baitSummary.TextFlags = TextFlags.Emboss | TextFlags.WordWrap | TextFlags.MultiLine;
        _baitSummary.AttachNode(_baitPanel);
        _baitHeading = MakeText("Get these yourself", new Vector2(12, 98), new Vector2(456, 20), 14, HeadingColor);
        _baitHeading.AttachNode(_baitPanel);
        _baitList = new ListNode<string, ChoiceRow>
        {
            Position = new Vector2(10, 120), Size = new Vector2(460, 132), EnableSelection = false, AutoResetScroll = false,
            PlaceholderString = "Every bait can be bought.",
        };
        _baitList.ScrollBarNode.HideWhenDisabled = true;
        _baitList.AttachNode(_baitPanel);
        MakeButton("Close", new Vector2(378, 262), new Vector2(92, 28), ClosePopup).AttachNode(_baitPanel);
        AddNode(_baitPanel);
    }

    private void ShowBaitResults(string title, string summary, IReadOnlyList<string> skipped)
    {
        if (_baitPanel == null || _baitList == null)
        {
            return;
        }

        _baitTitle!.String = title;
        _baitSummary!.String = summary;
        _baitList.Options = [.. skipped];
        _baitHeading!.IsVisible = skipped.Count > 0;
        _baitList.IsVisible = skipped.Count > 0;
        ShowPopup(_baitPanel, _windowOrigin + (_windowContent - _baitPanel.Size) / 2);
    }

    // ---- Items ----

    private void OpenItemMenu(AutoGatherList list, IGatherable item, CircleButtonNode button)
    {
        if (Manager is not { } manager || !manager.Lists.Contains(list))
        {
            return;
        }

        var allowOrder = ViewMode == AutoGatherConfig.AutoGatherListSortMode.Default && _itemSearch.Length == 0;
        var index = list.Items.ToList().IndexOf(item);
        var count = list.Items.Count;
        var anchor = AnchorOf(button) + new Vector2(-PopupWidth + button.Width, button.Height);
        var locations = GatherableSources.Locations(item);
        var otherLists = manager.Lists.Any(other => !ReferenceEquals(other, list));
        OpenContextMenu(button,
            MenuItem("Move up", () => MoveItemOrder(list, item, -1), allowOrder && index > 0),
            MenuItem("Move down", () => MoveItemOrder(list, item, 1), allowOrder && index >= 0 && index < count - 1),
            MenuItem("Preferred location...", () => OpenLocationChoices(list, item, anchor), locations.Count > 0),
            MenuItem("Move to list...", () => OpenMoveToListChoices(list, item, anchor), otherLists),
            MenuItem("Gather this item", () => GatherItemNow(item), !CraftingGatherBridge.LocksGatherWindowActions));
    }

    private void MoveItemOrder(AutoGatherList list, IGatherable item, int offset)
    {
        if (Manager is not { } manager || !manager.Lists.Contains(list) || _itemSearch.Length != 0
            || ViewMode != AutoGatherConfig.AutoGatherListSortMode.Default)
        {
            return;
        }

        var index = list.Items.ToList().IndexOf(item);
        var destination = index + offset;
        if (index < 0 || destination < 0 || destination >= list.Items.Count)
        {
            return;
        }

        manager.MoveItem(list, index, destination);
        OnItemsChanged();
    }

    private void OpenLocationChoices(AutoGatherList list, IGatherable item, Vector2 position)
    {
        var preferred = list.PreferredLocations.GetValueOrDefault(item);
        var choices = new Dictionary<string, Action>
        {
            [preferred == null ? "Automatic location  (current)" : "Automatic location"] = () => SetPreferredLocation(list, item, null),
        };
        foreach (var location in GatherableSources.Locations(item))
        {
            var captured = location;
            var label = $"{captured.Name}  -  {captured.Territory.Name}";
            choices.TryAdd(GatherableSources.SameLocation(captured, preferred) ? $"{label}  (current)" : label,
                () => SetPreferredLocation(list, item, captured));
        }

        OpenChoices(choices, position);
    }

    private void SetPreferredLocation(AutoGatherList list, IGatherable item, ILocation? location)
    {
        if (Manager != null && Manager.Lists.Contains(list) && list.Items.Contains(item))
        {
            Manager.ChangePreferredLocation(list, item, location);
            GatherBuddy.VulcanGatherPanel?.InvalidateCache();
        }

        ClosePopup();
        RebuildItems();
    }

    private void OpenMoveToListChoices(AutoGatherList list, IGatherable item, Vector2 position)
    {
        if (Manager is not { } manager)
        {
            return;
        }

        var choices = new Dictionary<string, Action>();
        foreach (var path in manager.FileSystem.Root.GetAllDescendants(AutoGatherListsManager.SortMode))
        {
            if (path is not FileSystem<AutoGatherList>.Leaf leaf || ReferenceEquals(leaf.Value, list))
            {
                continue;
            }

            var destination = leaf.Value;
            var label = leaf.Parent.IsRoot ? DisplayName(destination) : $"{leaf.Parent.FullName()} / {DisplayName(destination)}";
            choices.TryAdd(label, () => MoveItemToList(list, item, destination));
        }

        OpenChoices(choices, position);
    }

    private void MoveItemToList(AutoGatherList source, IGatherable item, AutoGatherList destination)
    {
        if (Manager is { } manager && manager.Lists.Contains(source) && manager.Lists.Contains(destination))
        {
            var index = source.Items.ToList().IndexOf(item);
            if (index >= 0)
            {
                manager.MoveItem(source, destination, index);
                GatherBuddy.VulcanGatherPanel?.InvalidateCache();
            }
        }

        ClosePopup();
        RebuildItems();
        RebuildLists();
    }

    private static void GatherItemNow(IGatherable item)
    {
        var exec = GatherBuddy.PluginExecutor;
        if (exec == null || CraftingGatherBridge.LocksGatherWindowActions)
        {
            return;
        }

        if (exec.LastItem != item)
        {
            exec.GatherItem(item);
        }
        else if (item is Fish)
        {
            exec.GatherFishByName("next");
        }
        else
        {
            exec.GatherItemByName("next");
        }
    }

    // ---- The item list in its three views ----

    private List<ItemEntry> BuildItemEntries()
    {
        var list = _selected;
        if (list == null)
        {
            return [];
        }

        var visible = VisibleItems().ToList();
        var mode = ViewMode;
        if (mode == AutoGatherConfig.AutoGatherListSortMode.Default)
        {
            return [.. visible.Select(item => new ItemEntry(item, null,
                list.PreferredLocations.TryGetValue(item, out var location) ? $"Preferred: {location.Name}" : null))];
        }

        var cfg = GatherBuddy.Config.AutoGatherConfig;
        var showRetainer = AllaganTools.Enabled;
        var usesRetainer = AutoGather.Extensions.GatherableExtensions.CanReadRetainerInventory
            && list.UsesRetainerInventory && !list.IgnoreRetainerInventory;
        var now = GatherBuddy.Time.ServerTime;
        var data = new List<(IGatherable Item, ILocation Location, TimeInterval Uptime, uint Quantity, int ListIndex, bool Enabled, ILocation? PreferredLocation)>(visible.Count);
        foreach (var item in visible)
        {
            var listIndex = list.Items.ToList().IndexOf(item);
            if (listIndex < 0)
            {
                continue;
            }

            var preferred = list.PreferredLocations.GetValueOrDefault(item);
            var (bestLocation, bestTime) = GatherBuddy.UptimeManager.BestLocation(item);
            var location = preferred ?? bestLocation;
            var uptime = preferred switch
            {
                FishingSpot spot when GatherableSources.Source(item, spot) is Fish fish => UptimeManager.NextUptime(fish, spot.Territory, now),
                GatheringNode node => node.Times.NextUptime(now),
                _ => bestTime,
            };
            data.Add((item, location, uptime, list.Quantities.GetValueOrDefault(item, 1u), listIndex,
                list.EnabledItems.GetValueOrDefault(item, true), preferred));
        }

        var prepared = GatherRouteTable.BuildEditableAutoGatherGroups(data, showRetainer, usesRetainer,
            GatherBuddy.Config.SortGatherWindowByUptime, mode);
        var entries = new List<ItemEntry>();
        if (prepared.FlatRows != null)
        {
            AddRows(prepared.FlatRows);
        }
        else
        {
            AddGroups("Upcoming", prepared.UpcomingGroups);
            AddGroups(null, prepared.IncompleteGroups);
            AddGroups("Completed", prepared.CompleteGroups);
        }

        return entries;

        void AddGroups(string? title, List<GatherRouteTable.ZoneGroup> groups)
        {
            if (groups.Count == 0)
            {
                return;
            }

            if (title != null)
            {
                entries.Add(new ItemEntry(null, title));
            }

            foreach (var group in groups)
            {
                entries.Add(new ItemEntry(null, string.IsNullOrEmpty(group.ZoneLabel) ? "Unknown location" : group.ZoneLabel));
                AddRows(group.Rows);
            }
        }

        void AddRows(List<GatherRouteTable.RouteRow> rows)
        {
            foreach (var row in rows)
            {
                if (row.GatherableRef is { } item)
                {
                    entries.Add(new ItemEntry(item, null, RouteDetail(row, now)));
                }
            }
        }
    }

    private static string? RouteDetail(GatherRouteTable.RouteRow row, TimeStamp now)
    {
        var parts = new List<string>();
        if (row.Location != null)
        {
            parts.Add(row.Location.Name);
        }

        if (row.Uptime != TimeInterval.Invalid && row.Uptime != TimeInterval.Never && row.Uptime != TimeInterval.Always)
        {
            row.Uptime.ToTimeString(now, shortString: true, out var text);
            if (!string.IsNullOrEmpty(text))
            {
                parts.Add(text);
            }
        }

        return parts.Count == 0 ? null : string.Join("  -  ", parts);
    }

    // ---- Quick settings ----

    private void BuildQuickSettingsPopup()
    {
        _quickPopup = MakePanel(new Vector2(300, 236));
        var cfg = GatherBuddy.Config.AutoGatherConfig;
        var y = 12f;
        QuickBox("Check retainers", 12, ref y,
            () => CraftingGatherBridge.IsGatherOnlySessionActive
                ? cfg.CheckRetainers && CraftingGatherBridge.GatherOnlyCountsRetainers : cfg.CheckRetainers,
            value =>
            {
                if (CraftingGatherBridge.IsGatherOnlySessionActive)
                {
                    CraftingGatherBridge.SetGatherOnlyCountRetainers(value);
                }
                else
                {
                    cfg.CheckRetainers = value;
                    GatherBuddy.Config.Save();
                    GatherBuddy.GatherListsManager?.SetActiveItems();
                }

                GatherBuddy.VulcanGatherPanel?.InvalidateCache();
                RefreshDetails();
            },
            enabled: () => !(CraftingGatherBridge.IsGatherOnlySessionActive && !cfg.CheckRetainers),
            visible: () => AllaganTools.Enabled);
        QuickBox("Use vnavmesh", 12, ref y, () => cfg.UseNavigation, value =>
        {
            cfg.UseNavigation = value;
            GatherBuddy.Config.Save();
            GatherBuddy.VulcanGatherPanel?.InvalidateCache();
        });
        QuickBox("Highlight next node", 12, ref y, () => cfg.HighlightNextNode, value =>
        {
            cfg.HighlightNextNode = value;
            GatherBuddy.Config.Save();
            RefreshQuickSettings();
        });
        QuickBox("Line to node", 34, ref y, () => cfg.HighlightDrawLine, value =>
        {
            cfg.HighlightDrawLine = value;
            GatherBuddy.Config.Save();
        }, enabled: () => cfg.HighlightNextNode);
        QuickBox("Home when done", 12, ref y, () => cfg.GoHomeWhenDone, value =>
        {
            cfg.GoHomeWhenDone = value;
            GatherBuddy.Config.Save();
        });
        QuickBox("Home when idle", 12, ref y, () => cfg.GoHomeWhenIdle, value =>
        {
            cfg.GoHomeWhenIdle = value;
            GatherBuddy.Config.Save();
        });
        QuickBox("Teleport to next timed node", 12, ref y, () => cfg.TeleportToNextNode, value =>
        {
            cfg.TeleportToNextNode = value;
            GatherBuddy.Config.Save();
        });
        AddNode(_quickPopup);
    }

    private void QuickBox(string label, float x, ref float y, Func<bool> get, Action<bool> set, Func<bool>? enabled = null,
        Func<bool>? visible = null)
    {
        var box = new CheckboxNode { Position = new Vector2(x, y), Size = new Vector2(24, 24), String = label };
        box.TextColor = TextColor;
        box.TextFlags |= TextFlags.Emboss;
        box.OnChecked = set;
        box.AttachNode(_quickPopup!);
        _quickRefresh.Add(() =>
        {
            box.SetValueSilent(get());
            box.IsEnabled = enabled?.Invoke() ?? true;
            box.IsVisible = visible?.Invoke() ?? true;
        });
        y += 28;
    }

    private void RefreshQuickSettings()
    {
        foreach (var refresh in _quickRefresh)
        {
            refresh();
        }
    }
}
