using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Numerics;
using Dalamud.Game.ClientState.Conditions;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Client.Game.UI;
using FFXIVClientStructs.FFXIV.Client.UI;
using FFXIVClientStructs.FFXIV.Client.UI.Agent;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Automation;
using GatherBuddy.Crafting;
using GatherBuddy.Plugin;
using KamiToolKit.Core.Enums;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.Services.Controllers;
using KamiToolKit.Services.Timelines;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;
using Lumina.Text.ReadOnly;
using Recipe = Lumina.Excel.Sheets.Recipe;

namespace GatherBuddy.Gui;

/// <summary>
/// Replaces the right pane of the stock Crafting Log (RecipeNote) with the Evolved materials pane: result card, crystals,
/// NQ/HQ/retainer material columns, quantity, and the Trial, Quick and Vulcan synthesis actions. The recipe browser on the
/// left stays the game's own, and the pane follows its selected recipe. The stock pane is only hidden, never changed, so the
/// game's own logic keeps working and everything is put back when the pane is disposed.
/// </summary>
internal sealed unsafe class CraftingLogMaterialsPane : IDisposable
{
    private const string AddonName = "RecipeNote";
    private const uint StockPaneNodeId = 57;
    private const uint CrystalUiCategory = 59;
    private const float FooterY = 488;
    private const float ExpectedWidth = 900f;
    private const float ExpectedHeight = 650f;
    private static readonly Vector2 PanePosition = new(516, 78);
    private static readonly Vector2 PaneSize = new(376, 558);
    private static readonly Vector4 JournalText = new(238 / 255f, 225 / 255f, 197 / 255f, 1);
    private static readonly Vector4 HeadingText = new(160 / 255f, 160 / 255f, 160 / 255f, 1);
    private static readonly Vector4 LevelText = new(157 / 255f, 131 / 255f, 91 / 255f, 1);

    private readonly AddonController _controller;
    private readonly RecipeCraftability _recipeCraftability = new();
    private readonly List<CrystalSlot> _crystalSlots = [];
    private readonly List<SimpleImageNode> _emptyMaterialSlots = [];
    private AtkUnitBase* _addon;
    private ResNode? _content;
    private ResNode? _resultCard;
    private ResNode? _materialsSection;
    private ListNode<IngredientEntry, IngredientRow>? _ingredientList;
    private IconImageNode? _resultIcon;
    private SimpleImageNode? _resultFrame;
    private TextNode? _resultName, _collectableHeading, _expertHeading, _difficulty, _durability, _quality, _qualityMaximum;
    private TextNode? _materialQualityCap, _resultYield, _resultOwned, _recipeRequirements, _inventorySummary;
    private TextButtonNode? _trialSynthesis, _quickSynthesis, _synthesize, _fillNq, _fillHq, _retainerColumn;
    private CheckboxNode? _retainerRestock;
    private NumericInputNode? _craftQuantity;
    private AtkResNode* _stockPane;
    private byte _stockPaneAlpha;
    private bool _paneHidden;
    private bool _disposed;
    private RecipeEntry? _selected;
    private Ingredient[] _ingredients = [];
    private CraftingQualityPolicy? _defaultQualityPolicy;
    private Dictionary<uint, MaterialChoice>? _materialChoices;
    private RecipeCraftSettings? _exactCraftSettings;
    private RetainerItemSnapshot? _retainerStock;
    private long _retainerStockExpiresAt;
    private int? _craftableQuantity;
    private uint _followedRecipeId = uint.MaxValue;
    private bool _restockFromRetainers;
    private int _quantity = 1;
    private long _nextInventoryRefresh;
    private ulong _reopenForCharacter;
    private readonly List<StockSlot> _stockIngredients = [];
    private readonly List<StockSlot> _stockCrystals = [];
    private StockSlot? _stockResult;
    private readonly HashSet<nint> _stockSlotNodes = [];
    private readonly Dictionary<nint, (float X, float Y)> _movedStockSlots = [];
    private bool _stockSlotsDirty = true;
    private long _nextStockSlotScan;
    private bool _stockSlotMismatchLogged;
    private long _stockMismatchSince;

    // The game's own icon slots (tooltip and right-click menu) are kept as hit targets and moved under our icons.
    private readonly record struct StockSlot(nint Node);

    public CraftingLogMaterialsPane()
    {
        _controller = new AddonController
        {
            AddonName = AddonName,
            OnPostSetup = Setup,
            OnPostRefresh = Refresh,
            OnPostUpdate = Update,
            OnFinalize = Finalize,
        };
        _controller.Enable();
    }

    // ---- Lifecycle ----

    private static bool ArtisanIsLoaded()
        => Dalamud.PluginInterface.InstalledPlugins.Any(plugin => plugin.IsLoaded
            && string.Equals(plugin.Name, "Artisan", StringComparison.OrdinalIgnoreCase));

    private void Setup(AtkUnitBase* addon)
    {
        if (_disposed)
        {
            return;
        }

        Detach(addon);
        // Artisan adds its own controls to the same window; leave the stock layout to it.
        if (ArtisanIsLoaded())
        {
            return;
        }

        var stockPane = addon->GetNodeById(StockPaneNodeId);
        if (addon->RootNode == null || stockPane == null
            || addon->RootNode->Width != ExpectedWidth || addon->RootNode->Height != ExpectedHeight)
        {
            var actual = addon->RootNode == null ? "no root" : $"root {addon->RootNode->Width}x{addon->RootNode->Height}";
            GatherBuddy.Log.Warning($"[CraftingLogMaterialsPane] RecipeNote has an unsupported layout ({actual}, expected {ExpectedWidth}x{ExpectedHeight}); using the stock pane.");
            return;
        }

        try
        {
            _addon = addon;
            _stockPane = stockPane;
            _stockPaneAlpha = stockPane->Color.A;
            _content = new ResNode { Position = PanePosition, Size = PaneSize };
            BuildPane();
            _content.AttachNode(addon);
            HideStockPane();
            _followedRecipeId = uint.MaxValue;
            FollowStockRecipe(addon);
            addon->UpdateCollisionNodeList(false);
            SuppressStockInput(addon);
        }
        catch (Exception exception)
        {
            GatherBuddy.Log.Error($"[CraftingLogMaterialsPane] Could not build the materials pane: {exception}");
            Detach(addon);
        }
    }

    private void Refresh(AtkUnitBase* addon)
    {
        if (_disposed || _content == null)
        {
            return;
        }

        if (ArtisanIsLoaded())
        {
            Detach(addon);
            return;
        }

        HideStockPane();
        FollowStockRecipe(addon);
        SuppressStockInput(addon);
    }

    private void Update(AtkUnitBase* addon)
    {
        if (_disposed)
        {
            return;
        }

        if (_content == null)
        {
            if (addon->IsVisible && addon->IsReady && !ArtisanIsLoaded())
            {
                Setup(addon);
            }

            return;
        }

        if (ArtisanIsLoaded())
        {
            Detach(addon);
            return;
        }

        HideStockPane();
        FollowStockRecipe(addon);
        UpdateStockSlots(addon);
        if (Environment.TickCount64 >= _nextInventoryRefresh)
        {
            RefreshInventory();
        }
    }

    private void Finalize(AtkUnitBase* addon)
        => Detach(addon);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _controller.Dispose();
        Detach(_addon);
    }

    private void Detach(AtkUnitBase* addon)
    {
        if (_stockPane != null)
        {
            RestoreStockSlots();
        }

        _content?.Dispose();
        _content = null;
        _ingredientList = null;
        _resultCard = _materialsSection = null;
        _resultIcon = null;
        _resultFrame = null;
        _resultName = _collectableHeading = _expertHeading = _difficulty = _durability = _quality = _qualityMaximum = null;
        _materialQualityCap = _resultYield = _resultOwned = _recipeRequirements = _inventorySummary = null;
        _trialSynthesis = _quickSynthesis = _synthesize = _fillNq = _fillHq = _retainerColumn = null;
        _retainerRestock = null;
        _craftQuantity = null;
        _crystalSlots.Clear();
        _emptyMaterialSlots.Clear();
        _selected = null;
        _ingredients = [];
        _materialChoices = null;
        _exactCraftSettings = null;
        _retainerStock = null;
        if (_paneHidden && _stockPane != null && addon != null)
        {
            _stockPane->SetAlpha(_stockPaneAlpha);
        }

        _paneHidden = false;
        _stockPane = null;
        if (addon != null)
        {
            addon->UpdateCollisionNodeList(false);
        }

        _addon = null;
    }

    // ---- Stock layout ----

    // The stock right pane stays in the tree with its flags intact, only drawn fully transparent.
    private void HideStockPane()
    {
        if (_stockPane == null)
        {
            return;
        }

        if (_stockPane->Color.A != 0)
        {
            _stockPaneAlpha = _stockPane->Color.A;
            _stockPane->SetAlpha(0);
        }

        _paneHidden = true;
    }

    // Filters hit targets only: direct game callbacks and the stock state keep working.
    private void SuppressStockInput(AtkUnitBase* addon)
    {
        if (_stockPane == null || addon->CollisionNodeList == null)
        {
            return;
        }

        var slotHits = new List<nint>();
        var others = new List<nint>();
        for (uint index = 0; index < addon->CollisionNodeListCount; index++)
        {
            var node = addon->CollisionNodeList[index];
            if (IsStockSlotHit(node))
            {
                slotHits.Add((nint)node);
            }
            else if (!IsInStockPane(node))
            {
                others.Add((nint)node);
            }
        }

        // The game takes the first target under the cursor, so the moved icon slots go before our own nodes.
        uint kept = 0;
        foreach (var hit in slotHits)
        {
            addon->CollisionNodeList[kept++] = (AtkResNode*)hit;
        }

        foreach (var other in others)
        {
            addon->CollisionNodeList[kept++] = (AtkResNode*)other;
        }

        addon->CollisionNodeListCount = kept;
    }

    // A hit target belongs to a moved slot if the slot is one of its ancestors.
    private bool IsStockSlotHit(AtkResNode* node)
    {
        if (node == null || _stockSlotNodes.Count == 0)
        {
            return false;
        }

        for (var depth = 0; node != null && depth < 12; node = node->ParentNode, depth++)
        {
            if (_stockSlotNodes.Contains((nint)node))
            {
                return true;
            }
        }

        return false;
    }

    // ---- The game's icon slots ----

    private AtkResNode* FindChild(AtkResNode* first, uint id)
    {
        for (var node = first; node != null; node = node->PrevSiblingNode)
        {
            if (node->NodeId == id)
            {
                return node;
            }
        }

        return null;
    }

    // Material rows are components 89-94 of group 88; each holds its icon button as node 5.
    // The crystal slots are buttons 82 and 83 straight under the pane.
    private nint FindStockResultIcon()
    {
        var group = FindChild(_stockPane->ChildNode, 59);
        var button = group == null ? null : FindChild(group->ChildNode, 62);
        return button != null && button->IsVisible() ? (nint)button : 0;
    }

    private void FindStockSlots(List<nint> materials, List<nint> crystals)
    {
        var group = FindChild(_stockPane->ChildNode, 88);
        if (group != null)
        {
            var rows = new List<nint>();
            for (var row = group->ChildNode; row != null; row = row->PrevSiblingNode)
            {
                if ((int)row->Type >= 1000 && row->NodeId is >= 89 and <= 94 && row->IsVisible())
                {
                    rows.Add((nint)row);
                }
            }

            foreach (var pointer in rows.OrderBy(pointer => OriginalY((AtkResNode*)pointer)))
            {
                var component = ((AtkComponentNode*)pointer)->Component;
                var button = component == null || component->UldManager.RootNode == null
                    ? null : FindChild(component->UldManager.RootNode, 5);
                if (button != null)
                {
                    materials.Add((nint)button);
                }
            }
        }

        foreach (var id in new uint[] { 82, 83 })
        {
            var crystal = FindChild(_stockPane->ChildNode, id);
            if (crystal != null && crystal->IsVisible())
            {
                crystals.Add((nint)crystal);
            }
        }
    }

    private float OriginalY(AtkResNode* node)
        => _movedStockSlots.TryGetValue((nint)node, out var original) ? original.Y : node->Y;

    private float OriginalX(AtkResNode* node)
        => _movedStockSlots.TryGetValue((nint)node, out var original) ? original.X : node->X;

    private void ScanStockSlots()
    {
        _nextStockSlotScan = Environment.TickCount64 + 500;
        _stockSlotsDirty = false;
        if (_stockPane == null || _ingredientList == null)
        {
            return;
        }

        var materials = new List<nint>();
        var crystals = new List<nint>();
        FindStockSlots(materials, crystals);
        _stockIngredients.Clear();
        _stockCrystals.Clear();
        _stockResult = null;
        _stockSlotNodes.Clear();
        var ourCrystals = _crystalSlots.Count(slot => slot.Shown);
        // The game keeps both crystal buttons visible; only the first ones in use are mapped. Materials must match exactly.
        if (materials.Count != _ingredientList.Options.Count || crystals.Count < ourCrystals)
        {
            // The game's rows may not have caught up with the new recipe yet: try again shortly.
            _stockSlotsDirty = true;
            // The game's rows often lag a recipe change by a moment; only a mismatch that lasts is worth a warning.
            var now = Environment.TickCount64;
            if (_stockMismatchSince == 0)
            {
                _stockMismatchSince = now;
            }

            if (!_stockSlotMismatchLogged && _selected != null && now - _stockMismatchSince >= 2_000)
            {
                _stockSlotMismatchLogged = true;
                GatherBuddy.Log.Warning($"[CraftingLogMaterialsPane] Found {materials.Count} material and {crystals.Count} crystal game slots, expected {_ingredientList.Options.Count} and at least {ourCrystals}; retrying.");
            }

            return;
        }

        _stockSlotMismatchLogged = false;
        _stockMismatchSince = 0;

        var result = FindStockResultIcon();
        if (result != 0)
        {
            _stockResult = new StockSlot(result);
            _stockSlotNodes.Add(result);
        }

        foreach (var pointer in materials)
        {
            _stockIngredients.Add(new StockSlot(pointer));
            _stockSlotNodes.Add(pointer);
        }

        foreach (var pointer in crystals.OrderBy(pointer => OriginalX((AtkResNode*)pointer)))
        {
            _stockCrystals.Add(new StockSlot(pointer));
            _stockSlotNodes.Add(pointer);
        }

        if (_addon != null)
        {
            _addon->UpdateCollisionNodeList(false);
            SuppressStockInput(_addon);
        }
    }

    private void PlaceStockSlot(StockSlot slot, NodeBase? icon, Vector2 offset, float scale)
    {
        var node = (AtkResNode*)slot.Node;
        if (!_movedStockSlots.ContainsKey(slot.Node))
        {
            _movedStockSlots[slot.Node] = (node->X, node->Y);
        }

        if (icon == null)
        {
            node->SetPositionFloat(-4000, -4000);
            return;
        }

        var x = node->X + (icon.ScreenX + offset.X - node->ScreenX) / scale;
        var y = node->Y + (icon.ScreenY + offset.Y - node->ScreenY) / scale;
        if (Math.Abs(x - node->X) > 0.25f || Math.Abs(y - node->Y) > 0.25f)
        {
            node->SetPositionFloat(x, y);
        }
    }

    private void UpdateStockSlots(AtkUnitBase* addon)
    {
        if (_ingredientList == null || _stockPane == null)
        {
            return;
        }

        if (_stockSlotsDirty && Environment.TickCount64 >= _nextStockSlotScan)
        {
            ScanStockSlots();
        }

        var scale = addon->Scale <= 0 ? 1f : addon->Scale;
        var options = _ingredientList.Options;
        for (var i = 0; i < _stockIngredients.Count; i++)
        {
            NodeBase? icon = null;
            if (i < options.Count)
            {
                foreach (var row in _ingredientList.OptionNodes)
                {
                    if (row.IsVisible && ReferenceEquals(row.ItemData, options[i]))
                    {
                        icon = row.Icon;
                        break;
                    }
                }
            }

            PlaceStockSlot(_stockIngredients[i], icon, new Vector2(-2, -4), scale);
        }

        if (_stockResult is { } resultSlot)
        {
            PlaceStockSlot(resultSlot, _selected == null ? null : _resultIcon, new Vector2(-2, -4), scale);
        }

        var visibleCrystals = _crystalSlots.Where(slot => slot.Shown).ToList();
        for (var i = 0; i < _stockCrystals.Count; i++)
        {
            PlaceStockSlot(_stockCrystals[i], i < visibleCrystals.Count ? visibleCrystals[i] : null, new Vector2(0, -1), scale);
        }
    }

    private void RestoreStockSlots()
    {
        foreach (var (pointer, original) in _movedStockSlots)
        {
            ((AtkResNode*)pointer)->SetPositionFloat(original.X, original.Y);
        }

        _movedStockSlots.Clear();
        _stockIngredients.Clear();
        _stockCrystals.Clear();
        _stockResult = null;
        _stockSlotNodes.Clear();
        _stockSlotsDirty = true;
        _stockSlotMismatchLogged = false;
    }

    private bool IsInStockPane(AtkResNode* node)
    {
        if (node != null && node->GetNodeType() == NodeType.Collision)
        {
            var component = ((AtkCollisionNode*)node)->LinkedComponent;
            if (component != null && component->OwnerNode != null)
            {
                node = (AtkResNode*)component->OwnerNode;
            }
        }

        for (; node != null; node = node->ParentNode)
        {
            if (node == _stockPane)
            {
                return true;
            }
        }

        return false;
    }

    // ---- Following the stock selection ----

    private static uint ReadStockRecipeId()
    {
        var note = RecipeNote.Instance();
        return note == null || note->RecipeList == null || note->RecipeList->SelectedRecipe == null
            ? 0u : note->RecipeList->SelectedRecipe->RecipeId;
    }

    private void FollowStockRecipe(AtkUnitBase* addon)
    {
        var recipeId = ReadStockRecipeId();
        if (recipeId == _followedRecipeId)
        {
            return;
        }

        _followedRecipeId = recipeId;
        var sheet = Dalamud.GameData.GetExcelSheet<Recipe>();
        SelectRecipe(recipeId != 0 && sheet.TryGetRow(recipeId, out var recipe) && recipe.ItemResult.IsValid
            ? new RecipeEntry(recipe) : null);
        addon->UpdateCollisionNodeList(false);
        SuppressStockInput(addon);
    }

    // ---- Building the pane ----

    private void BuildPane()
    {
        var pane = _content!;
        _collectableHeading = MakeText("Collectable Synthesis", new Vector2(2, 2), new Vector2(372, 20), 12);
        _collectableHeading.FontType = FontType.MiedingerMed;
        _collectableHeading.AttachNode(pane);

        var result = new ResNode { Position = new Vector2(2, 22), Size = new Vector2(372, 144) };
        _resultCard = result;
        result.AttachNode(pane);
        var resultBackground = MakePanel(Vector2.Zero, new Vector2(372, 100));
        resultBackground.Alpha = 153 / 255f;
        resultBackground.AttachNode(result);
        _expertHeading = MakeText("Expert Recipe", new Vector2(24, 2), new Vector2(340, 14), 12);
        _expertHeading.TextColor = LevelText;
        _expertHeading.AttachNode(result);
        _resultFrame = MakeRaisedIconFrame(new Vector2(4, 6));
        _resultFrame.AttachNode(result);
        _resultIcon = new IconImageNode { Position = new Vector2(8, 9), Size = new Vector2(40, 40) };
        _resultIcon.AttachNode(result);
        _resultName = MakeText(string.Empty, new Vector2(54, 8), new Vector2(310, 42), 14);
        _resultName.TextFlags = TextFlags.Emboss | TextFlags.MultiLine | TextFlags.WordWrap;
        _resultName.AttachNode(result);
        _resultYield = MakeText(string.Empty, new Vector2(6, 33), new Vector2(44, 18), 12, AlignmentType.Right);
        _resultYield.AttachNode(result);
        _difficulty = AddStat(result, "Difficulty", new Vector2(10, 58), 84, 64, 16);
        _durability = AddStat(result, "Durability", new Vector2(10, 74), 84, 64, 16);
        var qualityLabel = MakeText("Quality", new Vector2(184, 57), new Vector2(81, 16), 12, AlignmentType.Right);
        qualityLabel.TextColor = HeadingText;
        qualityLabel.AttachNode(result);
        _quality = MakeText(string.Empty, new Vector2(274, 54), new Vector2(90, 20), 20, AlignmentType.Right);
        _quality.FontType = FontType.Miedinger;
        _quality.TextColor = new Vector4(121 / 255f, 199 / 255f, 236 / 255f, 1);
        _quality.AttachNode(result);
        _materialQualityCap = MakeText(string.Empty, new Vector2(189, 74), new Vector2(76, 16), 12, AlignmentType.Right);
        _materialQualityCap.TextColor = HeadingText;
        _materialQualityCap.AttachNode(result);
        _qualityMaximum = MakeText(string.Empty, new Vector2(286, 74), new Vector2(76, 16), 12, AlignmentType.Right);
        _qualityMaximum.TextColor = HeadingText;
        _qualityMaximum.AttachNode(result);
        new HorizontalLineNode { Position = new Vector2(273, 71), Size = new Vector2(93, 4) }.AttachNode(result);
        _inventorySummary = AddStat(result, "Craftable", new Vector2(10, 100), 80, 72, 20);
        var bagLabel = MakeText("Bag", new Vector2(182, 100), new Vector2(94, 20), 12, AlignmentType.Right);
        bagLabel.TextColor = HeadingText;
        bagLabel.AttachNode(result);
        _resultOwned = MakeText(string.Empty, new Vector2(286, 102), new Vector2(76, 42), 12, AlignmentType.TopRight);
        _resultOwned.TextColor = new Vector4(0.8f, 0.8f, 0.8f, 1);
        _resultOwned.TextFlags = TextFlags.MultiLine | TextFlags.Emboss;
        _resultOwned.AttachNode(result);
        _recipeRequirements = MakeText(string.Empty, new Vector2(0, 0), new Vector2(1, 1), 12);
        _recipeRequirements.IsVisible = false;
        _recipeRequirements.AttachNode(result);

        for (var slot = 0; slot < 2; slot++)
        {
            var crystal = new CrystalSlot { Position = new Vector2(slot * 102, 152) };
            crystal.AttachNode(pane);
            _crystalSlots.Add(crystal);
        }

        var materialsSection = new ResNode { Position = new Vector2(0, 202), Size = new Vector2(368, 312) };
        _materialsSection = materialsSection;
        materialsSection.AttachNode(pane);
        var materialsLabel = MakeText("Materials", new Vector2(0, 10), new Vector2(86, 13), 12, AlignmentType.Right);
        materialsLabel.TextColor = HeadingText;
        materialsLabel.AttachNode(materialsSection);
        _fillNq = MakeButton(materialsSection, "NQ", new Vector2(100, 0), new Vector2(44, 28), () => ChangeMaterials(false));
        _fillHq = MakeButton(materialsSection, "HQ", new Vector2(148, 0), new Vector2(44, 28), () => ChangeMaterials(true));
        _retainerColumn = MakeButton(materialsSection, "Ret", new Vector2(196, 0), new Vector2(44, 28),
            () => SetRetainerRestock(!_restockFromRetainers));
        for (var slot = 0; slot < 6; slot++)
        {
            var empty = new SimpleImageNode
            {
                Position = new Vector2(46, 26 + slot * IngredientRow.ItemHeight),
                TexturePath = "ui/uld/DragTargetA.tex", TextureSize = new Vector2(44), Size = new Vector2(44),
                IsVisible = false,
            };
            empty.AttachNode(materialsSection);
            _emptyMaterialSlots.Add(empty);
        }

        _ingredientList = new ListNode<IngredientEntry, IngredientRow>
        {
            EnableSelection = false,
            Position = new Vector2(0, 20),
            Size = new Vector2(368, 292),
            AutoResetScroll = false,
            NodeReferenceData = this,
            PlaceholderString = "Select a recipe to see its materials.",
        };
        _ingredientList.ScrollBarNode.HideWhenDisabled = true;
        _ingredientList.AttachNode(materialsSection);

        AddCraftingActions(pane);
    }

    private void AddCraftingActions(ResNode pane)
    {
        const float controlsY = FooterY + 4;
        const float controlsHeight = 20;
        _retainerRestock = new CheckboxNode
        {
            FontType = FontType.Axis, FontSize = 12,
            TextColor = HeadingText, TextOutlineColor = new Vector4(0, 0, 0, 1),
            TextFlags = TextFlags.AutoAdjustNodeSize | TextFlags.Emboss,
            String = "Restock from retainers",
            Position = new Vector2(10, controlsY), Size = new Vector2(190, controlsHeight),
            IsChecked = _restockFromRetainers,
            OnChecked = SetRetainerRestock,
        };
        _retainerRestock.AttachNode(pane);
        // The square's position belongs to the component's own animation, so line the text up with it instead.
        _retainerRestock.Label.Y = 1;
        var quantityLabel = MakeText("Qty", new Vector2(205, controlsY), new Vector2(57, controlsHeight), 12, AlignmentType.Right);
        quantityLabel.TextColor = HeadingText;
        quantityLabel.AttachNode(pane);
        _craftQuantity = new NumericInputNode
        {
            Position = new Vector2(268, controlsY), Size = new Vector2(100, controlsHeight), Min = 1, Max = RecipeCraftability.MaxQuantity,
            Step = 1, Value = _quantity, OnValueUpdate = value => _quantity = value,
        };
        if (_craftQuantity.BackgroundNode is SimpleNineGridNode field)
        {
            field.Position = new Vector2(0, -1);
            field.Height = 18;
            field.TextureCoordinates = new Vector2(56, 2);
            field.TextureSize = new Vector2(24, 20);
            field.Offsets = new Vector4(8);
            // Keep the hover color animation without the stock 3 px vertical offset.
            field.AddTimeline(new TimelineBuilder()
                .BeginFrameSet(1, 9).AddFrame(1, addColor: Vector3.Zero).EndFrameSet()
                .BeginFrameSet(10, 19).AddFrame(10, addColor: Vector3.Zero).AddFrame(12, addColor: new Vector3(20)).EndFrameSet()
                .BeginFrameSet(20, 29).AddFrame(20, addColor: Vector3.Zero).EndFrameSet()
                .Build());
        }

        _craftQuantity.ValueTextNode.Position = new Vector2(6, 2);
        _craftQuantity.ValueTextNode.Height = 14;
        _craftQuantity.ValueTextNode.AlignmentType = AlignmentType.Center;
        _craftQuantity.FocusBorderNode.Y = -3;
        _craftQuantity.FocusBorderNode.Height = 22;
        _craftQuantity.CursorNode.Height = 18;
        // Replace the built-in steppers so they can wrap at the craftable bounds.
        _craftQuantity.AddButton.IsVisible = false;
        _craftQuantity.AddButton.IsEnabled = false;
        _craftQuantity.SubtractButton.IsVisible = false;
        _craftQuantity.SubtractButton.IsEnabled = false;
        _craftQuantity.AttachNode(pane);
        AddQuantityStepper(pane, controlsY + 1, increase: true);
        AddQuantityStepper(pane, controlsY + 1, increase: false);

        _trialSynthesis = MakeButton(pane, string.Empty, new Vector2(10, 526), new Vector2(50, 28), () => StartStockSynthesis(quick: false));
        new SimpleImageNode
        {
            Position = new Vector2(14, 4), Size = new Vector2(22, 20),
            TexturePath = "ui/uld/RecipeNoteBook.tex", TextureCoordinates = new Vector2(60, 103), TextureSize = new Vector2(22, 20),
        }.AttachNode(_trialSynthesis);
        _quickSynthesis = MakeButton(pane, "Quick Synthesis", new Vector2(86, 526), new Vector2(140, 28), () => StartStockSynthesis(quick: true));
        _synthesize = MakeButton(pane, "Synthesize", new Vector2(228, 522), new Vector2(140, 32), StartVulcanCraft);
        _synthesize.FontSize = 14;
        if (_synthesize.BackgroundNode is SimpleNineGridNode gold)
        {
            gold.TexturePath = "ui/uld/ButtonB.tex";
            gold.TextureSize = new Vector2(80, 36);
            gold.LeftOffset = gold.RightOffset = 20;
        }
    }

    private TextureButtonNode AddQuantityStepper(ResNode pane, float y, bool increase)
    {
        var stepper = new TextureButtonNode
        {
            Position = new Vector2(increase ? 327 : 349, y), Size = new Vector2(18),
            TexturePath = "ui/uld/NumericStepperB.tex",
            TextureCoordinates = new Vector2(increase ? 32 : 4, 3), TextureSize = new Vector2(20, 22),
            OnClick = () => StepQuantity(increase),
        };
        stepper.AttachNode(pane);
        return stepper;
    }

    private static TextNode AddStat(ResNode parent, string label, Vector2 position, float labelWidth, float valueWidth, float height)
    {
        var labelNode = MakeText(label, position, new Vector2(labelWidth, height), 12);
        labelNode.TextColor = HeadingText;
        labelNode.AttachNode(parent);
        var value = MakeText(string.Empty, position + new Vector2(labelWidth, 0), new Vector2(valueWidth, height), 12, AlignmentType.Right);
        value.AttachNode(parent);
        return value;
    }

    private static TextButtonNode MakeButton(ResNode parent, string label, Vector2 position, Vector2 size, Action click)
    {
        var button = new TextButtonNode { Position = position, Size = size, String = label, OnClick = click };
        button.AttachNode(parent);
        return button;
    }

    // ---- Selected recipe ----

    private void SelectRecipe(RecipeEntry? entry)
    {
        if (_content == null)
        {
            return;
        }

        if (_selected?.Recipe.RowId != entry?.Recipe.RowId)
        {
            _materialChoices = null;
            _exactCraftSettings = null;
            _retainerStock = null;
            _retainerStockExpiresAt = 0;
            _ingredientList!.ResetScroll();
        }

        _selected = entry;
        _stockSlotsDirty = true;
        _stockSlotMismatchLogged = false;
        _stockMismatchSince = 0;
        _resultIcon!.IconId = entry?.Icon ?? 0;
        _resultIcon.IsVisible = entry != null;
        _resultFrame!.IsVisible = entry != null;
        _resultIcon.ItemTooltip = entry?.ItemId ?? 0;
        _resultName!.String = entry == null ? default : new ReadOnlySeString(new SeStringBuilder()
            .AddUiForeground(549).AddUiGlow(550).AddText(entry.DisplayName)
            .AddUiGlowOff().AddUiForegroundOff().Build().Encode());
        var isCollectable = entry?.Recipe.ItemResult.Value.AlwaysCollectable == true;
        _collectableHeading!.IsVisible = isCollectable;
        _resultCard!.Y = isCollectable ? 22 : 0;
        _materialsSection!.Y = 180 + _resultCard.Y;
        _ingredientList!.Height = FooterY - _materialsSection.Y - _ingredientList.Y - 4;
        foreach (var crystal in _crystalSlots)
        {
            crystal.Y = 130 + _resultCard.Y;
        }

        _expertHeading!.IsVisible = entry?.Recipe.IsExpert == true;
        _resultYield!.String = entry == null ? string.Empty : entry.Recipe.AmountResult.ToString();
        _difficulty!.String = string.Empty;
        _durability!.String = string.Empty;
        _quality!.String = string.Empty;
        _materialQualityCap!.String = string.Empty;
        _qualityMaximum!.String = string.Empty;
        _ingredientList.PlaceholderString = entry == null ? "Select a recipe to see its materials." : "No additional materials.";
        _ingredients = [];
        _defaultQualityPolicy = null;
        if (entry != null)
        {
            var recipe = entry.Recipe;
            var level = recipe.RecipeLevelTable.Value;
            _difficulty.String = (level.Difficulty * recipe.DifficultyFactor / 100).ToString();
            _durability.String = (level.Durability * recipe.DurabilityFactor / 100).ToString();
            _defaultQualityPolicy = CraftingQualityPolicyResolver.Resolve(recipe, GatherBuddy.RecipeBrowserSettings.Get(recipe.RowId));
            _materialQualityCap.String = $"(Max {recipe.MaterialQualityFactor}%)";
            _qualityMaximum.String = (level.Quality * recipe.QualityFactor / 100).ToString();
            _ingredients = recipe.Ingredients()
                .Where(ingredient => ingredient.Amount > 0)
                .GroupBy(ingredient => ingredient.Item.RowId)
                .Select(group =>
                {
                    var item = group.First().Item;
                    return new Ingredient(item.RowId, item.Name.ExtractText(), item.Icon, group.Sum(ingredient => ingredient.Amount),
                        item.ItemUICategory.RowId == CrystalUiCategory);
                })
                .ToArray();
        }

        RefreshInventory();
    }

    private void RefreshInventory()
    {
        _nextInventoryRefresh = Environment.TickCount64 + 500;
        if (_content == null || _ingredientList == null)
        {
            return;
        }

        var inventory = InventoryManager.Instance();
        var ingredients = ReadInventory(inventory);
        var crystals = ingredients.Where(entry => entry.Material.IsCrystal).Take(_crystalSlots.Count).ToList();
        var materials = ingredients.Except(crystals).ToList();
        UpdateRetainerColumn(materials);
        for (var slot = 0; slot < _emptyMaterialSlots.Count; slot++)
        {
            _emptyMaterialSlots[slot].IsVisible = _selected != null && slot >= materials.Count
                && (slot + 1) * IngredientRow.ItemHeight <= _ingredientList.Height;
        }

        var collisionChanged = false;
        for (var slot = 0; slot < _crystalSlots.Count; slot++)
        {
            collisionChanged |= _crystalSlots[slot].SetMaterial(slot < crystals.Count ? crystals[slot] : null, _selected != null);
        }

        if (!_ingredientList.Options.SequenceEqual(materials))
        {
            _ingredientList.Options = materials;
            collisionChanged = true;
            _stockSlotsDirty = true;
        }

        if (collisionChanged && _addon != null)
        {
            _addon->UpdateCollisionNodeList(false);
            SuppressStockInput(_addon);
        }

        RefreshCraftable();
        if (_selected is { } recipe)
        {
            var (nq, hq) = GetInventoryCounts(inventory, recipe.ItemId);
            _resultOwned!.String = $"{nq}\n{(char)SeIconChar.HighQuality}{hq}";
            _quality!.String = QualityCalculator.CalculateInitialQuality(recipe.Recipe, GetHqChoices(materials)).ToString();
        }
        else
        {
            _resultOwned!.String = string.Empty;
        }

        _fillNq!.IsEnabled = materials.Any(entry => !entry.Material.IsCrystal && entry.AvailableNq > 0);
        _fillHq!.IsEnabled = materials.Any(entry => !entry.Material.IsCrystal && entry.AvailableHq > 0);
        RefreshCraftingActions();
    }

    private void SetRetainerRestock(bool enabled)
    {
        _restockFromRetainers = enabled && AllaganTools.Enabled;
        if (_retainerRestock != null && _retainerRestock.IsChecked != _restockFromRetainers)
        {
            _retainerRestock.SetValueSilent(_restockFromRetainers);
        }

        RefreshInventory();
    }

    private void UpdateRetainerColumn(List<IngredientEntry> materials)
    {
        var toolsEnabled = AllaganTools.Enabled;
        var restock = toolsEnabled && _restockFromRetainers;
        var counts = GetRetainerStock();
        var hasStock = false;
        for (var i = 0; i < materials.Count; i++)
        {
            var entry = materials[i];
            if (counts == null)
            {
                continue;
            }

            var nq = counts.GetCountNQ(entry.Material.Id);
            var hq = counts.GetCountHQ(entry.Material.Id);
            var available = nq + hq > 0;
            entry = entry with { Retainer = (nq, hq), RetainerActive = restock && available };
            if (entry.RetainerActive && !entry.Material.IsCrystal && _materialChoices == null)
            {
                entry = entry with { Selected = SelectAvailableMaterials(entry.Material, entry.AvailableNq, entry.AvailableHq) };
            }

            materials[i] = entry;
            hasStock |= available;
        }

        _retainerColumn!.IsEnabled = toolsEnabled;
        _retainerColumn.TextColor = restock && hasStock ? Vector4.One : HeadingText;
    }

    private RetainerItemSnapshot? GetRetainerStock()
    {
        if (_selected == null || !RetainerItemQuery.IsReady)
        {
            _retainerStock = null;
            _retainerStockExpiresAt = 0;
            return null;
        }

        var now = Environment.TickCount64;
        if (now >= _retainerStockExpiresAt)
        {
            _retainerStock = RetainerItemQuery.CreateSnapshot(_ingredients.Where(ingredient => !ingredient.IsCrystal).Select(ingredient => ingredient.Id));
            _retainerStockExpiresAt = now + 1_000;
        }

        return _retainerStock is { IsComplete: true } ? _retainerStock : null;
    }

    private static (int Nq, int Hq) GetInventoryCounts(InventoryManager* inventory, uint itemId)
        => inventory == null ? (0, 0)
            : (inventory->GetInventoryItemCount(itemId, false, false, false),
                inventory->GetInventoryItemCount(itemId, true, false, false));

    private List<IngredientEntry> ReadInventory(InventoryManager* inventory)
    {
        var materials = new List<IngredientEntry>(_ingredients.Length);
        foreach (var ingredient in _ingredients)
        {
            var (nq, hq) = GetInventoryCounts(inventory, ingredient.Id);
            if (ingredient.IsCrystal || _materialChoices?.TryGetValue(ingredient.Id, out var selected) != true)
            {
                selected = SelectAvailableMaterials(ingredient, nq, hq);
            }

            materials.Add(new IngredientEntry(ingredient, nq, hq, selected));
        }

        return materials;
    }

    private MaterialChoice SelectAvailableMaterials(Ingredient ingredient, int nq, int hq)
    {
        var demand = _defaultQualityPolicy?.GetDemand(ingredient.Id) ?? IngredientQualityDemand.FromPreferNQ(ingredient.Required);
        demand.ConsumeSplit(nq, hq, out var selectedNq, out var selectedHq);
        return new MaterialChoice(selectedNq, selectedHq);
    }

    private void RefreshCraftable()
    {
        if (_inventorySummary == null)
        {
            return;
        }

        _craftableQuantity = _selected is { } entry
            ? _recipeCraftability.GetQuantity(entry.Recipe,
                _exactCraftSettings ?? GatherBuddy.RecipeBrowserSettings.Get(entry.Recipe.RowId),
                _restockFromRetainers && AllaganTools.Enabled)
            : null;
        _inventorySummary.String = _selected == null ? string.Empty : _craftableQuantity?.ToString() ?? "—";
    }

    private void StepQuantity(bool increase)
    {
        if (_craftQuantity == null)
        {
            return;
        }

        RefreshCraftable();
        var maximum = Math.Max(1, _craftableQuantity.GetValueOrDefault());
        var current = _craftQuantity.Value;
        _quantity = increase
            ? current < maximum ? current + 1 : 1
            : current <= 1 ? maximum : Math.Min(current - 1, maximum);
        _craftQuantity.SetValueSilent(_quantity);
    }

    private static Dictionary<uint, int> GetHqChoices(IEnumerable<IngredientEntry> materials)
        => materials.Where(entry => entry.Selected.Hq > 0)
            .ToDictionary(entry => entry.Material.Id, entry => entry.Selected.Hq);

    private void ChangeMaterials(bool highQuality, uint? itemId = null)
    {
        if (_selected is not { } recipe)
        {
            return;
        }

        var materials = ReadInventory(InventoryManager.Instance()).Where(entry => !entry.Material.IsCrystal).ToList();
        UpdateRetainerColumn(materials);
        if (itemId is { } id && !materials.Any(entry => entry.Material.Id == id
            && (highQuality ? entry.Selected.Hq < Math.Min(entry.AvailableHq, entry.Material.Required)
                : entry.Selected.Nq < Math.Min(entry.AvailableNq, entry.Material.Required))))
        {
            return;
        }

        _materialChoices ??= materials.ToDictionary(entry => entry.Material.Id, entry => entry.Selected);
        foreach (var entry in materials)
        {
            if (itemId.HasValue && entry.Material.Id != itemId.Value)
            {
                continue;
            }

            var selected = entry.Selected;
            var current = highQuality ? selected.Hq : selected.Nq;
            var available = highQuality ? entry.AvailableHq : entry.AvailableNq;
            var count = Math.Min(entry.Material.Required, Math.Min(available, itemId.HasValue ? current + 1 : available));
            var other = Math.Min(entry.Material.Required - count,
                highQuality ? Math.Min(selected.Nq, entry.AvailableNq) : Math.Min(selected.Hq, entry.AvailableHq));
            _materialChoices[entry.Material.Id] = highQuality
                ? new MaterialChoice(other, count)
                : new MaterialChoice(count, other);
        }

        _exactCraftSettings = CraftingQualityPolicyResolver.WithExactIngredientQualities(
            GatherBuddy.RecipeBrowserSettings.Get(recipe.Recipe.RowId),
            _materialChoices.Where(pair => pair.Value.Hq > 0).ToDictionary(pair => pair.Key, pair => pair.Value.Hq));
        RefreshInventory();
    }

    // ---- Crafting actions ----

    private static bool IsCraftActionReady()
        => !CraftingGatherBridge.HasActiveCraftingLogQueue && !Dalamud.Conditions[ConditionFlag.Crafting] && !Functions.BetweenAreas();

    private void RefreshCraftingActions()
    {
        if (_retainerRestock == null)
        {
            return;
        }

        var allowRestock = AllaganTools.Enabled;
        if (!allowRestock && _restockFromRetainers)
        {
            _restockFromRetainers = false;
            _retainerRestock.SetValueSilent(false);
        }

        _retainerRestock.IsEnabled = allowRestock;
        var ready = _selected != null && IsCraftActionReady();
        _synthesize!.IsEnabled = ready;
        var onRecipeJob = ready && _selected?.Job == Dalamud.Objects.LocalPlayer?.ClassJob.RowId;
        _trialSynthesis!.IsEnabled = onRecipeJob;
        _quickSynthesis!.IsEnabled = onRecipeJob && _selected?.Recipe.CanQuickSynth == true;
    }

    private void StartVulcanCraft()
    {
        if (_selected is not { } entry || _craftQuantity == null || !IsCraftActionReady())
        {
            return;
        }

        CraftingGatherBridge.StartRecipeBrowserQueue(entry.Recipe,
            Math.Clamp(_craftQuantity.Value, 1, RecipeCraftability.MaxQuantity),
            quickSynthesis: false, retainerRestock: _restockFromRetainers,
            selectedHq: _exactCraftSettings?.IngredientPreferences, onCompleted: RequestOpenAfterCrafting);
        RefreshCraftingActions();
    }

    // The window is already on this recipe, so the game's own Trial or Quick button is pressed directly.
    private void StartStockSynthesis(bool quick)
    {
        if (_selected is not { } entry || !IsCraftActionReady()
            || entry.Job != Dalamud.Objects.LocalPlayer?.ClassJob.RowId || (quick && !entry.Recipe.CanQuickSynth)
            || ReadStockRecipeId() != entry.Recipe.RowId
            || !GenericHelpers.TryGetAddonByName<AddonRecipeNote>(AddonName, out var stock)
            || !stock->AtkUnitBase.IsReady || !stock->AtkUnitBase.IsVisible)
        {
            return;
        }

        if (!new AddonMaster.RecipeNote(stock).TryStartSynthesis(quick))
        {
            Communicator.PrintError(quick ? "Quick Synthesis is unavailable for this recipe." : "Trial Synthesis is unavailable for this recipe.");
        }
    }

    // ---- Reopening after a Vulcan run ----

    private void RequestOpenAfterCrafting()
    {
        // An AutoRetainer completion handoff needs the player free to travel and interact.
        if (GatherBuddy.AutoRetainerIntegration?.Completion.Pending != true)
        {
            _reopenForCharacter = Dalamud.PlayerState.ContentId;
        }
    }

    /// <summary>Reopens the Crafting Log once a run started from it has finished cleaning up.</summary>
    public void RestoreAfterCrafting()
    {
        if (_reopenForCharacter == 0)
        {
            return;
        }

        var agent = AgentRecipeNote.Instance();
        if (_reopenForCharacter != Dalamud.PlayerState.ContentId || _addon != null && _addon->IsVisible)
        {
            _reopenForCharacter = 0;
        }
        else if (CraftingGameInterop.CurrentState == CraftingGameInterop.CraftState.IdleNormal
            && !Dalamud.Conditions[ConditionFlag.PreparingToCraft]
            && !Dalamud.Conditions[ConditionFlag.ExecutingCraftingAction]
            && !Functions.BetweenAreas() && GenericHelpers.IsScreenReady() && agent != null && agent->IsActivatable())
        {
            agent->Show();
            _reopenForCharacter = 0;
        }
    }

    // ---- Node helpers ----

    private static SimpleNineGridNode MakePanel(Vector2 position, Vector2 size)
        => new()
        {
            Position = position, Size = size, Offsets = new Vector4(7),
            TexturePath = "ui/uld/BgParts.tex", TextureCoordinates = new Vector2(61, 37), TextureSize = new Vector2(16),
        };

    // The raised frame the game puts on recipe results; materials and crystals use the recessed one below.
    private static SimpleImageNode MakeRaisedIconFrame(Vector2 position)
        => new()
        {
            Position = position, Size = new Vector2(48, 48),
            TexturePath = "ui/uld/IconA_Frame.tex", TextureCoordinates = new Vector2(0, 0), TextureSize = new Vector2(48),
        };

    private static SimpleImageNode MakeIngredientFrame(Vector2 position)
        => new()
        {
            Position = position, Size = new Vector2(48, 48),
            TexturePath = "ui/uld/IconA_Frame.tex", TextureCoordinates = new Vector2(0, 96), TextureSize = new Vector2(48),
        };

    private static TextNode MakeText(string text, Vector2 position, Vector2 size, uint fontSize,
        AlignmentType alignment = AlignmentType.Left)
        => new()
        {
            Position = position, Size = size, String = text,
            FontType = FontType.Axis, FontSize = fontSize, AlignmentType = alignment,
            TextColor = JournalText, TextOutlineColor = new Vector4(0, 0, 0, 1),
            TextFlags = TextFlags.Emboss | TextFlags.Ellipsis,
        };

    private sealed class RecipeEntry(Recipe recipe)
    {
        public Recipe Recipe { get; } = recipe;
        public string Name { get; } = recipe.ItemResult.Value.Name.ExtractText();
        public string DisplayName => Recipe.ItemResult.Value.IsCollectable ? $"{Name} {(char)SeIconChar.Collectible}" : Name;
        public uint ItemId => Recipe.ItemResult.RowId;
        public uint Icon => Recipe.ItemResult.Value.Icon;
        public uint Job => Recipe.CraftType.RowId + 8;
    }

    private sealed record Ingredient(uint Id, string Name, uint Icon, int Required, bool IsCrystal);
    private readonly record struct MaterialChoice(int Nq, int Hq);
    private sealed record IngredientEntry(Ingredient Material, int Nq, int Hq, MaterialChoice Selected)
    {
        public int Owned => Nq + Hq;
        public (int Nq, int Hq)? Retainer { get; init; }
        public bool RetainerActive { get; init; }
        public int AvailableNq => Nq + (RetainerActive ? Retainer?.Nq ?? 0 : 0);
        public int AvailableHq => Hq + (RetainerActive ? Retainer?.Hq ?? 0 : 0);
    }

    private sealed class CrystalSlot : ResNode
    {
        private readonly IconImageNode _icon = new() { Position = new Vector2(49, 1), Size = new Vector2(40, 40) };
        public IconImageNode Icon => _icon;
        private readonly TextNode _required = MakeText(string.Empty, new Vector2(0, 2), new Vector2(46, 31), 20, AlignmentType.Right);
        private readonly TextNode _owned = MakeText(string.Empty, new Vector2(49, 30), new Vector2(40, 20), 14, AlignmentType.Right);
        private IngredientEntry? _material;
        public bool Shown => IsVisible && _material != null;

        public CrystalSlot()
        {
            Size = new Vector2(91, 50);
            IsVisible = false;
            MakeIngredientFrame(new Vector2(45, -2)).AttachNode(this);
            _icon.AttachNode(this);
            _required.AttachNode(this);
            _owned.TextFlags = TextFlags.Edge | TextFlags.Emboss;
            _owned.AttachNode(this);
        }

        public bool SetMaterial(IngredientEntry? material, bool showSlot)
        {
            if (_material == material && IsVisible == showSlot)
            {
                return false;
            }

            _material = material;
            IsVisible = showSlot;
            _icon.IsVisible = material != null;
            _required.IsVisible = material != null;
            _owned.IsVisible = material != null;
            _icon.ItemTooltip = material?.Material.Id ?? 0;
            if (material != null)
            {
                _icon.IconId = material.Material.Icon;
                _required.String = material.Material.Required.ToString();
                _owned.String = material.Owned.ToString();
                _icon.Alpha = _required.Alpha = _owned.Alpha = material.Owned < material.Material.Required ? 0.4f : 1;
            }

            return true;
        }
    }

    private sealed class IngredientRow : ListItemNode<IngredientEntry>, IListItemNode
    {
        private static readonly Vector4 OnHandText = new(0.5f, 0.5f, 0.5f, 1);
        public static float ItemHeight => 46;
        private readonly IconImageNode _icon = new() { Position = new Vector2(48, 4), Size = new Vector2(40, 40) };
        public IconImageNode Icon => _icon;
        private readonly TextNode _name = MakeText(string.Empty, new Vector2(253, 5), new Vector2(98, 36), 12);
        private readonly TextNode _required = MakeText(string.Empty, new Vector2(0, 9), new Vector2(44, 29), 20, AlignmentType.Right);
        private readonly TextNode _nq = MakeText(string.Empty, new Vector2(101, 35), new Vector2(42, 13), 12, AlignmentType.Center);
        private readonly TextNode _hq = MakeText(string.Empty, new Vector2(149, 35), new Vector2(42, 13), 12, AlignmentType.Center);
        private readonly TextNode _retainerOwned = MakeText(string.Empty, new Vector2(197, 35), new Vector2(42, 13), 12, AlignmentType.Center);
        private readonly HorizontalLineNode _qualityDivider = new() { Position = new Vector2(100, 32), Size = new Vector2(94, 4) };
        private readonly QuantityButton _selectNq;
        private readonly QuantityButton _selectHq;

        public IngredientRow()
        {
            MakeIngredientFrame(new Vector2(44, 0)).AttachNode(this);
            _icon.AttachNode(this);
            _name.TextFlags = TextFlags.MultiLine | TextFlags.WordWrap | TextFlags.Emboss;
            _name.AttachNode(this);
            _required.AttachNode(this);
            _selectNq = MakeQuantityButton(97, false);
            _selectHq = MakeQuantityButton(145, true);
            _qualityDivider.AttachNode(this);
            _nq.AttachNode(this);
            _hq.AttachNode(this);
            _retainerOwned.AttachNode(this);
            _nq.TextColor = _hq.TextColor = OnHandText;
            EnableHighlight = false;
        }

        private QuantityButton MakeQuantityButton(float x, bool highQuality)
        {
            var node = new QuantityButton
            {
                Position = new Vector2(x, 0),
                OnClick = () =>
                {
                    if (ItemData is { } entry && ReferenceData is CraftingLogMaterialsPane pane)
                    {
                        pane.ChangeMaterials(highQuality, entry.Material.Id);
                    }
                },
            };
            node.AttachNode(this);
            return node;
        }

        protected override void SetNodeData(IngredientEntry entry)
        {
            var canEdit = ReferenceData is CraftingLogMaterialsPane;
            _selectNq.IsVisible = _selectHq.IsVisible = _qualityDivider.IsVisible = canEdit;
            _nq.Y = _hq.Y = _retainerOwned.Y = canEdit ? 35 : 0;
            _nq.Height = _hq.Height = _retainerOwned.Height = canEdit ? 13 : ItemHeight;
            _icon.IconId = entry.Material.Icon;
            _name.String = entry.Material.Name;
            _required.String = entry.Material.Required.ToString();
            _nq.String = entry.Nq.ToString();
            _hq.String = entry.Hq.ToString();
            _retainerOwned.String = entry.Retainer is { } stock ? (stock.Nq + stock.Hq).ToString() : "—";
            _retainerOwned.TextColor = entry.RetainerActive ? JournalText : OnHandText;
            var alpha = entry.AvailableNq + entry.AvailableHq < entry.Material.Required ? 0.4f : 1;
            _name.Alpha = _icon.Alpha = _required.Alpha = alpha;
            _selectNq.SetQuantity(entry.Selected.Nq, canEdit && !entry.Material.IsCrystal && entry.AvailableNq > 0);
            _selectHq.SetQuantity(entry.Selected.Hq, canEdit && !entry.Material.IsCrystal && entry.AvailableHq > 0);
            ItemTooltip = entry.Material.Id;
        }
    }

    private sealed class QuantityButton : TextureButtonNode
    {
        private readonly TextNode _quantity;

        public QuantityButton()
        {
            Size = new Vector2(52, 36);
            TexturePath = "ui/uld/RecipeNoteBook.tex";
            TextureSize = new Vector2(52, 36);
            ImageNode.IsVisible = false;
            _quantity = MakeText(string.Empty, new Vector2(4, 9), new Vector2(42, 26), 20, AlignmentType.Center);
            _quantity.FontType = FontType.Miedinger;
            _quantity.TextColor = new Vector4(216 / 255f, 187 / 255f, 125 / 255f, 1);
            _quantity.AttachNode(this);
            CollisionNode.Position = new Vector2(5, 8);
            CollisionNode.Size = new Vector2(42, 23);
            CollisionNode.AddEvent(AtkEventType.MouseOver, () => ImageNode.IsVisible = IsEnabled);
            CollisionNode.AddEvent(AtkEventType.MouseOut, () => ImageNode.IsVisible = false);
        }

        public void SetQuantity(int quantity, bool enabled)
        {
            _quantity.String = quantity.ToString();
            IsEnabled = enabled;
            if (!enabled)
            {
                ImageNode.IsVisible = false;
            }
        }
    }
}
