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
using GatherBuddy.Vulcan;
using KamiToolKit.Core.Interfaces;
using KamiToolKit.Core.Primitives;
using KamiToolKit.Services.Timelines;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Components;
using KamiToolKit.UI.Nodes.Layout;
using KamiToolKit.UI.Nodes.Simplified;
using Lumina.Text.ReadOnly;
using ClassJob = Lumina.Excel.Sheets.ClassJob;
using Recipe = Lumina.Excel.Sheets.Recipe;

namespace GatherBuddy.Gui;

internal sealed partial class CraftingLogAddon : StockWindowHost
{
    private const uint CrystalUiCategory = 59;
    private const float FooterY = 488;
    private static readonly Vector4 JournalText = new(238 / 255f, 225 / 255f, 197 / 255f, 1);
    private static readonly Vector4 LevelText = new(157 / 255f, 131 / 255f, 91 / 255f, 1);
    private static readonly Vector4 HeadingText = new(160 / 255f, 160 / 255f, 160 / 255f, 1);

    private readonly RecipeCraftability _recipeCraftability = new();
    private RetainerItemSnapshot? _retainerStock;
    private long _retainerStockExpiresAt;
    private List<RecipeEntry> _recipes = [];
    private readonly List<TabBarRadioButtonNode> _jobButtons = [];
    private TextInputNode? _recipeSearch;
    private ListNode<LevelBand, LevelRow>? _levelList;
    private ListNode<RecipeEntry, RecipeRow>? _recipeList;
    private ListNode<IngredientEntry, IngredientRow>? _ingredientList;
    private readonly List<CrystalSlot> _crystalSlots = [];
    private readonly List<SimpleImageNode> _emptyMaterialSlots = [];
    private IconImageNode? _resultIcon;
    private ResNode? _resultCard;
    private ResNode? _materialsSection;
    private TextNode? _resultName;
    private TextNode? _collectableHeading;
    private TextNode? _expertHeading;
    private TextNode? _difficulty;
    private TextNode? _durability;
    private TextNode? _quality;
    private TextNode? _qualityMaximum;
    private TextNode? _materialQualityCap;
    private TextNode? _resultYield;
    private TextNode? _resultOwned;
    private TextNode? _recipeRequirements;
    private TextNode? _inventorySummary;
    private TextButtonNode? _trialSynthesis;
    private TextButtonNode? _quickSynthesis;
    private TextButtonNode? _synthesize;
    private CheckboxNode? _retainerRestock;
    private NumericInputNode? _craftQuantity;
    private StockSynthesisRequest? _stockSynthesis;
    private TextButtonNode? _fillNq;
    private TextButtonNode? _fillHq;
    private TextButtonNode? _retainerColumn;
    private TextButtonNode? _materialsToggle;
    private MaterialsAddon? _materialsAddon;
    private HiddenCraftingView? _hiddenView;
    private Vector2? _pendingRestorePosition;
    private float? _lastVisibleMaterialsScroll;
    private float? _pendingMaterialsScroll;
    private TextNode _headerJobName = null!;
    private TextNode _headerLevel = null!;
    private IconImageNode _headerJobIcon = null!;
    private SimpleNineGridNode _efficiencyPanel = null!;
    private TextNode _progressGain = null!;
    private TextNode _qualityGain = null!;
    private RecipeEntry? _selected;
    private Ingredient[] _ingredients = [];
    private CraftingQualityPolicy? _defaultQualityPolicy;
    private Dictionary<uint, MaterialChoice>? _materialChoices;
    private RecipeCraftSettings? _exactCraftSettings;
    private int? _craftableQuantity;
    private string _search = string.Empty;
    private uint _job;
    private int _levelBand;
    private bool _sortLevelDescending;
    private bool _restockFromRetainers;
    private int _quantity = 1;
    private long _nextInventoryRefresh;

    public CraftingLogAddon()
        : base("RecipeNote", new Vector2(900, 650), "Crafting Log Evolved")
    {
        var currentJob = Dalamud.Objects.LocalPlayer?.ClassJob.RowId;
        _job = currentJob is >= 8 and <= 15 ? currentJob.Value : 0;
    }

    internal override void CloseForUnload()
    {
        _materialsAddon?.Close();
        base.CloseForUnload();
    }

    public override void Dispose()
    {
        base.Dispose();
        _materialsAddon?.Dispose();
        _materialsAddon = null;
    }

    protected override void BuildLayout()
    {
        _stockRecipeId = ReadStockRecipeId();
        var view = _hiddenView;
        _hiddenView = null;
        _lastVisibleMaterialsScroll = null;
        _pendingRestorePosition = GatherBuddy.Config.NativeCraftingLogPosition;
        _pendingMaterialsScroll = view?.MaterialsScroll;

        var sheet = Dalamud.GameData.GetExcelSheet<Recipe>();
        _recipes = sheet
            .Where(recipe => recipe.ItemResult.RowId != 0 && recipe.ItemResult.IsValid && recipe.RecipeLevelTable.IsValid
                && recipe.CraftType.RowId < 8)
            .Select(recipe => new RecipeEntry(recipe))
            .Where(entry => entry.Name.Length != 0)
            .OrderBy(entry => entry.Level)
            .ThenBy(entry => entry.Name, StringComparer.CurrentCultureIgnoreCase)
            .ToList();

        AddCraftingHeader();
        AddJobBar();
        AddFilters();
        AddRecipeList();
        AddRecipeDetails();
        AddNode(new HorizontalLineNode { Position = new Vector2(10, 76), Size = new Vector2(882, 4) });
        AddNode(new VerticalLineNode { Position = new Vector2(180, 78), Width = 4, Height = 558 });
        AddNode(new VerticalLineNode { Position = new Vector2(512, 78), Width = 4, Height = 558 });
        if (view == null && _stockRecipeId is { } stockRecipeId && CanFollowStockRecipe())
        {
            FollowStockRecipe(stockRecipeId);
        }
        else
        {
            FilterRecipes(view?.RecipeId);
        }
        if (view != null)
        {
            if (_selected?.Recipe.RowId == view.RecipeId && view.Choices != null)
            {
                _materialChoices = view.Choices;
                _exactCraftSettings = view.ExactSettings;
                RefreshInventory();
            }

            RestoreListScroll(_levelList!.ScrollBarNode, view.LevelScroll);
            RestoreListScroll(_recipeList!.ScrollBarNode, view.RecipeScroll);
            RestoreListScroll(_ingredientList!.ScrollBarNode, view.IngredientScroll);
        }
    }

    private void UpdateLayoutCore()
    {
        if (ClosingForUnload || !IsOpen || _ingredientList == null)
        {
            return;
        }

        if (_pendingMaterialsScroll is { } materialsScroll && _materialsAddon is { HasNativeInstance: false } materials)
        {
            _pendingMaterialsScroll = null;
            materials.ReopenAfterHide(materialsScroll);
        }

        UpdateStockSynthesis();
        if (IsOpen && Environment.TickCount64 >= _nextInventoryRefresh)
        {
            RefreshInventory();
            if (_recipeList is { } recipes)
            {
                foreach (var row in recipes.OptionNodes)
                {
                    if (row.IsVisible)
                    {
                        row.Update();
                    }
                }
            }
        }
    }

    protected override unsafe void DrawLayout(AtkUnitBase* addon)
    {
        if (ClosingForUnload || !IsOpen || !addon->IsReady)
        {
            return;
        }

        if (_pendingRestorePosition is { } position)
        {
            if (float.IsFinite(position.X) && float.IsFinite(position.Y))
            {
                var screen = AtkStage.Instance()->ScreenSize;
                var maxX = Math.Max(0, screen.Width - addon->GetScaledWidth(true));
                var maxY = Math.Max(0, screen.Height - addon->GetScaledHeight(true));
                addon->SetPosition((short)Math.Clamp(position.X, 0, maxX), (short)Math.Clamp(position.Y, 0, maxY));
            }

            _pendingRestorePosition = null;
        }

        var visiblePosition = new Vector2(addon->X, addon->Y);
        if (GatherBuddy.Config.NativeCraftingLogPosition != visiblePosition)
        {
            GatherBuddy.Config.NativeCraftingLogPosition = visiblePosition;
            GatherBuddy.Config.Save();
        }

        _lastVisibleMaterialsScroll = _materialsAddon is { IsOpen: true } materials ? materials.ScrollPosition : null;

        const short minimumThumbHeight = 20;
        if (_recipeList?.ScrollBarNode is not { IsVisible: true, ScrollMaxPosition: > 0 } scrollBar)
        {
            return;
        }

        var component = scrollBar.Component;
        component->MinThumbLength = minimumThumbHeight;
        var thumbHeight = Math.Min(component->ScrollbarLength, minimumThumbHeight);
        if (scrollBar.ForegroundButtonNode.Height < thumbHeight)
        {
            // Keep the native travel distance in sync with the larger drag target.
            component->EmptyLength = component->ScrollbarLength - thumbHeight;
            scrollBar.ForegroundButtonNode.Height = thumbHeight;
            component->SetScrollPosition(component->ScrollPosition, setPendingScrollPosition: false);
            RefreshCollisionNodes();
        }
    }

    private void AddCraftingHeader()
    {
        _headerJobName = MakeText(string.Empty, new Vector2(650, 4), new Vector2(198, 32), 23, AlignmentType.Right);
        _headerJobName.FontType = FontType.Jupiter;
        _headerJobName.TextColor = new Vector4(0.82f, 0.74f, 0.54f, 1);
        AddNode(_headerJobName);

        _headerJobIcon = new IconImageNode { Size = new Vector2(26, 26) };
        AddNode(_headerJobIcon);
        _headerLevel = MakeText(string.Empty, new Vector2(0, 6), new Vector2(110, 28), 12, AlignmentType.Right);
        _headerLevel.FontType = FontType.MiedingerMed;
        AddNode(_headerLevel);

        _efficiencyPanel = MakePanel(new Vector2(508, 34), new Vector2(380, 40));
        AddNode(_efficiencyPanel);
        _progressGain = MakeText(string.Empty, new Vector2(514, 40), new Vector2(370, 14), 12);
        _qualityGain = MakeText(string.Empty, new Vector2(514, 54), new Vector2(370, 14), 12);
        _progressGain.TextColor = _qualityGain.TextColor = Vector4.One;
        AddNode(_progressGain);
        AddNode(_qualityGain);
    }

    private void RefreshCraftingHeader()
    {
        var player = Dalamud.Objects.LocalPlayer;
        var job = player?.ClassJob.RowId ?? 0;
        var isCrafter = job is >= 8 and <= 15;
        _headerJobName.IsVisible = _headerJobIcon.IsVisible = _headerLevel.IsVisible = isCrafter;

        if (isCrafter && player != null)
        {
            var name = player.ClassJob.Value.Name.ExtractText();
            _headerJobName.String = name;
            var nameWidth = Math.Min(_headerJobName.Width, _headerJobName.GetTextDrawSize(considerScale: false).X);
            _headerJobIcon.IconId = 62000 + job;
            _headerJobIcon.Position = new Vector2(_headerJobName.X + _headerJobName.Width - nameWidth - 29, 8);
            _headerLevel.X = _headerJobIcon.X - _headerLevel.Width - 3;
            _headerLevel.String = $"LEVEL {player.Level}";
        }

        var showGains = false;
        if (isCrafter && player != null && _selected is { } entry && entry.Job == job
            && CraftingStateBuilder.GetCraftsmanshipStat() is { } craftsmanship
            && CraftingStateBuilder.GetControlStat() is { } control)
        {
            var level = entry.Recipe.RecipeLevelTable.Value;
            if (level.ProgressDivider > 0 && level.QualityDivider > 0)
            {
                var craft = new CraftState
                {
                    StatLevel = player.Level, StatCraftsmanship = craftsmanship, StatControl = control,
                    CraftLevel = level.ClassJobLevel,
                    CraftProgressDivider = level.ProgressDivider, CraftProgressModifier = level.ProgressModifier,
                    CraftQualityDivider = level.QualityDivider, CraftQualityModifier = level.QualityModifier,
                };
                _progressGain.String = $"At 100% efficiency, progress increases by {Simulator.BaseProgress(craft)}.";
                _qualityGain.String = $"At 100% efficiency, quality increases by {Simulator.BaseQuality(craft)}.";
                showGains = true;
            }
        }

        _efficiencyPanel.IsVisible = _progressGain.IsVisible = _qualityGain.IsVisible = showGains;
    }

    protected override void HideLayout()
    {
        if (!ClosingForUnload)
        {
            if (_levelList is { } levels && _recipeList is { } recipes && _ingredientList is { } ingredients)
            {
                var materialsScroll = _materialsAddon is { IsOpen: true } materials ? materials.ScrollPosition : _lastVisibleMaterialsScroll;
                _hiddenView = new HiddenCraftingView(_selected?.Recipe.RowId, _materialChoices, _exactCraftSettings,
                    levels.ScrollBarNode.ScrollPosition, recipes.ScrollBarNode.ScrollPosition, ingredients.ScrollBarNode.ScrollPosition,
                    materialsScroll);
                _pendingMaterialsScroll = materialsScroll;
                _lastVisibleMaterialsScroll = null;
            }

            _materialsAddon?.Close();
        }
    }

    protected override void ClearLayout()
    {
        _selected = null;
        _ingredients = [];
        _defaultQualityPolicy = null;
        _materialChoices = null;
        _exactCraftSettings = null;
        _craftableQuantity = null;
        _retainerStock = null;
        _retainerStockExpiresAt = 0;
        _recipes.Clear();
        _jobButtons.Clear();
        _recipeSearch = null;
        _levelList = null;
        _recipeList = null;
        _ingredientList = null;
        _resultIcon = null;
        _resultCard = null;
        _materialsSection = null;
        _resultName = null;
        _crystalSlots.Clear();
        _emptyMaterialSlots.Clear();
        _collectableHeading = null;
        _expertHeading = null;
        _difficulty = null;
        _durability = null;
        _quality = null;
        _qualityMaximum = null;
        _materialQualityCap = null;
        _resultYield = null;
        _resultOwned = null;
        _recipeRequirements = null;
        _inventorySummary = null;
        _trialSynthesis = null;
        _quickSynthesis = null;
        _synthesize = null;
        _retainerRestock = null;
        _craftQuantity = null;
        _stockSynthesis = null;
        _fillNq = null;
        _fillHq = null;
        _retainerColumn = null;
        _materialsToggle = null;
    }

    private static void RestoreListScroll(ScrollBarNode scrollBar, float savedPosition)
    {
        var position = Math.Clamp((int)savedPosition, 0, scrollBar.ScrollMaxPosition);
        scrollBar.ScrollPosition = position;
        scrollBar.OnScrollChanged?.Invoke(position);
    }

    private sealed record HiddenCraftingView(uint? RecipeId, Dictionary<uint, MaterialChoice>? Choices,
        RecipeCraftSettings? ExactSettings, float LevelScroll, float RecipeScroll, float IngredientScroll,
        float? MaterialsScroll);

    private void AddJobBar()
    {
        for (var index = 0; index < 9; index++)
        {
            var job = index == 8 ? 0u : (uint)index + 8;
            var button = new TabBarRadioButtonNode
            {
                Position = new Vector2(14 + index * 34, 40),
                Size = new Vector2(32, 32),
                IsSelected = job == _job,
                IsChecked = job == _job,
                OnClick = () => SelectJob(job),
            };
            if (job == 0)
            {
                MakeText("All", new Vector2(2, 0), new Vector2(28, 32), 12, AlignmentType.Center).AttachNode(button);
            }
            else
            {
                new IconImageNode { IconId = 62000 + job, Position = new Vector2(3, 3), Size = new Vector2(26, 26) }.AttachNode(button);
            }

            _jobButtons.Add(button);
            AddNode(button);
        }
    }

    private void SelectJob(uint job)
    {
        _job = job;
        RefreshJobButtons();
        FilterRecipes();
    }

    private void RefreshJobButtons()
    {
        for (var index = 0; index < _jobButtons.Count; index++)
        {
            var selected = (index == 8 ? 0u : (uint)index + 8) == _job;
            _jobButtons[index].IsSelected = selected;
            _jobButtons[index].IsChecked = selected;
        }
    }

    private void AddFilters()
    {
        AddNode(MakePanel(new Vector2(10, 86), new Vector2(166, 56)));
        AddNode(MakeHeading("Recipe Search", new Vector2(18, 84)));
        var search = new TextInputNode { Position = new Vector2(18, 110), Size = new Vector2(152, 28) };
        search.SetValueSilent(_search);
        search.OnInputReceived = value =>
        {
            _search = value.ExtractText().Trim();
            FilterRecipes();
        };
        _recipeSearch = search;
        AddNode(search);

        AddNode(MakeHeading("Recipe Level", new Vector2(14, 154)));
        var levels = new ListNode<LevelBand, LevelRow>
        {
            Position = new Vector2(14, 182),
            Size = new Vector2(162, 454),
            OnOptionSelected = band =>
            {
                _levelBand = band.Maximum;
                FilterRecipes();
            },
        };
        levels.ScrollBarNode.HideWhenDisabled = true;
        levels.Options =
        [
            new LevelBand(0),
            .. _recipes.Select(entry => (entry.Level + 4) / 5 * 5).Distinct().OrderByDescending(level => level)
                .Select(level => new LevelBand(level)),
        ];
        var activeBand = levels.Options.FirstOrDefault(band => band.Maximum == _levelBand) ?? levels.Options[0];
        _levelBand = activeBand.Maximum;
        levels.SelectedOptions.Add(activeBand);
        levels.Update();
        _levelList = levels;
        AddNode(levels);
    }

    private void AddRecipeList()
    {
        _materialsToggle = new TextButtonNode
        {
            Position = new Vector2(186, 84), Size = new Vector2(136, 26), String = "Materials",
            OnClick = ToggleMaterials,
        };
        AddNode(_materialsToggle);
        const string ascending = "Sort: Level ↑";
        const string descending = "Sort: Level ↓";
        var sort = new TextButtonNode
        {
            Position = new Vector2(340, 84),
            Size = new Vector2(168, 26),
            String = _sortLevelDescending ? descending : ascending,
        };
        sort.OnClick = () =>
        {
            _sortLevelDescending = !_sortLevelDescending;
            sort.String = _sortLevelDescending ? descending : ascending;
            FilterRecipes();
        };
        AddNode(sort);
        _recipeList = new ListNode<RecipeEntry, RecipeRow>
        {
            Position = new Vector2(186, 117),
            Size = new Vector2(322, 397),
            PlaceholderString = "No matching recipes.",
            OnOptionSelected = SelectRecipe,
        };
        _recipeList.ScrollBarNode.HideWhenDisabled = true;
        AddNode(_recipeList);
        AddNode(new HorizontalLineNode { Position = new Vector2(180, 514), Size = new Vector2(332, 4) });
        var requirementsHeading = MakeText("Recipe Requirements", new Vector2(189, 524), new Vector2(300, 18), 12);
        requirementsHeading.TextColor = HeadingText;
        AddNode(requirementsHeading);
        _recipeRequirements = MakeText(string.Empty, new Vector2(199, 542), new Vector2(306, 70), 12, AlignmentType.TopLeft);
        _recipeRequirements.TextFlags = TextFlags.Emboss | TextFlags.MultiLine | TextFlags.WordWrap;
        AddNode(_recipeRequirements);
    }

    private void ToggleMaterials()
    {
        if (ClosingForUnload)
        {
            return;
        }

        var materials = _materialsAddon ??= new MaterialsAddon(this);
        materials.Toggle();
    }

    private void AddRecipeDetails()
    {
        // RecipeNoteBook.uld: right pane #57, result group #59, materials group #88.
        var pane = new ResNode { Position = new Vector2(516, 78), Size = new Vector2(376, 558) };
        AddNode(pane);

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
        var quantityLabel = MakeText("Quantity", new Vector2(205, controlsY), new Vector2(63, controlsHeight), 12);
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

        _trialSynthesis = MakeButton(pane, string.Empty, new Vector2(10, 526), new Vector2(50, 28),
            () => RequestStockSynthesis(quick: false));
        new SimpleImageNode
        {
            Position = new Vector2(14, 4), Size = new Vector2(22, 20),
            TexturePath = "ui/uld/RecipeNoteBook.tex", TextureCoordinates = new Vector2(60, 103), TextureSize = new Vector2(22, 20),
        }.AttachNode(_trialSynthesis);
        _quickSynthesis = MakeButton(pane, "Quick Synthesis", new Vector2(86, 526), new Vector2(140, 28),
            () => RequestStockSynthesis(quick: true));
        _synthesize = MakeButton(pane, "Synthesize", new Vector2(228, 522), new Vector2(140, 32), StartVulcanCraft);
        _synthesize.FontSize = 14;
        if (_synthesize.BackgroundNode is SimpleNineGridNode gold)
        {
            gold.TexturePath = "ui/uld/ButtonB.tex";
            gold.TextureSize = new Vector2(80, 36);
            gold.LeftOffset = gold.RightOffset = 20;
        }
    }

    private void AddQuantityStepper(ResNode pane, float y, bool increase)
    {
        new TextureButtonNode
        {
            Position = new Vector2(increase ? 327 : 349, y), Size = new Vector2(18),
            TexturePath = "ui/uld/NumericStepperB.tex",
            TextureCoordinates = new Vector2(increase ? 32 : 4, 3), TextureSize = new Vector2(20, 22),
            OnClick = () => StepQuantity(increase),
        }.AttachNode(pane);
    }

    private static TextNode AddStat(ResNode parent, string label, Vector2 position, float labelWidth, float valueWidth,
        float height, uint valueFontSize = 12, AlignmentType labelAlignment = AlignmentType.Left)
    {
        var labelNode = MakeText(label, position, new Vector2(labelWidth, height), 12, labelAlignment);
        labelNode.TextColor = HeadingText;
        labelNode.AttachNode(parent);
        var value = MakeText(string.Empty, position + new Vector2(labelWidth, 0), new Vector2(valueWidth, height),
            valueFontSize, AlignmentType.Right);
        value.AttachNode(parent);
        return value;
    }

    private static TextButtonNode MakeButton(ResNode parent, string label, Vector2 position, Vector2 size, Action click)
    {
        var button = new TextButtonNode { Position = position, Size = size, String = label, OnClick = click };
        button.AttachNode(parent);
        return button;
    }

    private unsafe void FilterRecipes(uint? preferredRecipeId = null)
    {
        var filtered = _recipes.Where(MatchesFilters);
        var matches = (_sortLevelDescending ? filtered.OrderByDescending(entry => entry.Level) : filtered).ToList();
        _recipeList!.ClearSelection();
        _recipeList.Options = matches;
        var selected = matches.Find(entry => entry.Recipe.RowId == preferredRecipeId)
            ?? (_selected is { } previous && matches.Contains(previous) ? previous : matches.FirstOrDefault());
        if (selected != null)
        {
            _recipeList.SelectedOptions.Add(selected);
            _recipeList.Update();
        }

        SelectRecipe(selected);
        RefreshCollisionNodes();
    }

    private bool MatchesFilters(RecipeEntry entry)
        => (_job == 0 || entry.Job == _job)
            && (_levelBand == 0 || entry.Level > _levelBand - 5 && entry.Level <= _levelBand)
            && entry.Name.Contains(_search, StringComparison.CurrentCultureIgnoreCase);

    private void FollowStockRecipe(uint recipeId)
    {
        var entry = _recipes.Find(recipe => recipe.Recipe.RowId == recipeId);
        if (entry != null && !MatchesFilters(entry))
        {
            _job = entry.Job;
            _levelBand = 0;
            _search = string.Empty;
            RefreshJobButtons();
            _recipeSearch!.SetValueSilent(string.Empty);
            _levelList!.ClearSelection();
            _levelList.SelectedOptions.Add(_levelList.Options[0]);
            _levelList.ResetScroll();
        }

        FilterRecipes(recipeId);
        if (entry != null)
        {
            var index = _recipeList!.Options.IndexOf(entry);
            RestoreListScroll(_recipeList.ScrollBarNode, index * RecipeRow.ItemHeight);
        }
    }

    private void SelectRecipe(RecipeEntry? entry)
    {
        if (_selected != entry)
        {
            _materialChoices = null;
            _exactCraftSettings = null;
            _retainerStock = null;
            _retainerStockExpiresAt = 0;
            _stockSynthesis = null;
            _ingredientList!.ResetScroll();
        }

        _selected = entry;
        _resultIcon!.IconId = entry?.Icon ?? 0;
        _resultIcon.IsVisible = entry != null;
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
        _recipeRequirements!.String = string.Empty;
        _ingredientList!.PlaceholderString = entry == null ? "Select a recipe to see its materials." : "No additional materials.";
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
            var jobName = Dalamud.GameData.GetExcelSheet<ClassJob>().GetRow(entry.Job).Name.ExtractText();
            var recipeBook = recipe.SecretRecipeBook.ValueNullable?.Name.ExtractText();
            _recipeRequirements.String = CultureInfo.CurrentCulture.TextInfo.ToTitleCase(jobName)
                + (string.IsNullOrWhiteSpace(recipeBook) ? string.Empty : $"\n{recipeBook}")
                + $"\nQuick Synthesis: {(recipe.CanQuickSynth ? "Supported" : "Unavailable")}";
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

    private unsafe void RefreshInventory()
    {
        _nextInventoryRefresh = Environment.TickCount64 + 500;
        RefreshCraftingHeader();
        var inventory = InventoryManager.Instance();
        var ingredients = ReadInventory(inventory);
        var crystals = ingredients.Where(entry => entry.Material.IsCrystal).Take(_crystalSlots.Count).ToList();
        var materials = ingredients.Except(crystals).ToList();
        UpdateRetainerColumn(materials);
        for (var slot = 0; slot < _emptyMaterialSlots.Count; slot++)
        {
            _emptyMaterialSlots[slot].IsVisible = _selected != null && slot >= materials.Count
                && (slot + 1) * IngredientRow.ItemHeight <= _ingredientList!.Height;
        }

        var collisionChanged = false;
        for (var slot = 0; slot < _crystalSlots.Count; slot++)
        {
            collisionChanged |= _crystalSlots[slot].SetMaterial(slot < crystals.Count ? crystals[slot] : null, _selected != null);
        }

        if (!_ingredientList!.Options.SequenceEqual(materials))
        {
            _ingredientList.Options = materials;
            collisionChanged = true;
        }

        if (collisionChanged)
        {
            RefreshCollisionNodes();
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
        if (_retainerRestock!.IsChecked != _restockFromRetainers)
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
            if (counts != null)
            {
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

    private static unsafe (int Nq, int Hq) GetInventoryCounts(InventoryManager* inventory, uint itemId)
        => inventory == null ? (0, 0)
            : (inventory->GetInventoryItemCount(itemId, false, false, false),
                inventory->GetInventoryItemCount(itemId, true, false, false));

    private unsafe List<IngredientEntry> ReadInventory(InventoryManager* inventory)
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
        RefreshCraftable();
        var maximum = Math.Max(1, _craftableQuantity.GetValueOrDefault());
        var current = _craftQuantity!.Value;
        if (increase)
        {
            _quantity = current < maximum ? current + 1 : 1;
        }
        else
        {
            _quantity = current <= 1 ? maximum : Math.Min(current - 1, maximum);
        }

        _craftQuantity.SetValueSilent(_quantity);
    }

    private static Dictionary<uint, int> GetHqChoices(IEnumerable<IngredientEntry> materials)
        => materials.Where(entry => entry.Selected.Hq > 0)
            .ToDictionary(entry => entry.Material.Id, entry => entry.Selected.Hq);

    private unsafe void ChangeMaterials(bool highQuality, uint? itemId = null)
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

    private bool IsCraftActionReady()
        => _stockSynthesis == null && !CraftingGatherBridge.HasActiveCraftingLogQueue
            && !Dalamud.Conditions[ConditionFlag.Crafting] && !Functions.BetweenAreas();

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
            _retainerRestock!.SetValueSilent(false);
        }

        _retainerRestock!.IsEnabled = allowRestock;

        var ready = _selected != null && IsCraftActionReady();
        var artisanLoaded = IPCSubscriber.IsReady("Artisan");
        _synthesize!.IsEnabled = ready && !artisanLoaded;

        var onRecipeJob = ready && _selected?.Job == Dalamud.Objects.LocalPlayer?.ClassJob.RowId;
        _trialSynthesis!.IsEnabled = onRecipeJob;
        _quickSynthesis!.IsEnabled = onRecipeJob && _selected?.Recipe.CanQuickSynth == true;
    }

    private void StartVulcanCraft()
    {
        if (_selected is not { } entry || !IsCraftActionReady() || IPCSubscriber.IsReady("Artisan"))
        {
            return;
        }

        CraftingGatherBridge.StartRecipeBrowserQueue(entry.Recipe,
            Math.Clamp(_craftQuantity!.Value, 1, RecipeCraftability.MaxQuantity),
            quickSynthesis: false, retainerRestock: _restockFromRetainers,
            selectedHq: _exactCraftSettings?.IngredientPreferences, onCompleted: RequestOpenAfterCrafting);
        RefreshCraftingActions();
    }

    private unsafe void RequestStockSynthesis(bool quick)
    {
        if (_selected is not { } entry || !IsCraftActionReady()
            || entry.Job != Dalamud.Objects.LocalPlayer?.ClassJob.RowId || (quick && !entry.Recipe.CanQuickSynth))
        {
            return;
        }

        var agent = AgentRecipeNote.Instance();
        if (agent == null)
        {
            return;
        }

        _stockSynthesis = new StockSynthesisRequest(entry.Recipe.RowId, quick, Environment.TickCount64 + 3000);
        agent->OpenRecipeByRecipeId(entry.Recipe.RowId);
        RefreshCraftingActions();
    }

    private unsafe void UpdateStockSynthesis()
    {
        if (_stockSynthesis is not { } request)
        {
            return;
        }

        if (Environment.TickCount64 >= request.ExpiresAt)
        {
            _stockSynthesis = null;
            Communicator.PrintError("The game's Crafting Log did not open the selected recipe.");
            RefreshCraftingActions();
            return;
        }

        if (_selected is not { } entry || entry.Recipe.RowId != request.RecipeId
            || entry.Job != Dalamud.Objects.LocalPlayer?.ClassJob.RowId
            || CraftingGatherBridge.HasActiveCraftingLogQueue || Dalamud.Conditions[ConditionFlag.Crafting] || Functions.BetweenAreas())
        {
            _stockSynthesis = null;
            RefreshCraftingActions();
            return;
        }

        var recipeNote = RecipeNote.Instance();
        if (recipeNote == null || recipeNote->RecipeList == null || recipeNote->RecipeList->SelectedRecipe == null
            || recipeNote->RecipeList->SelectedRecipe->RecipeId != request.RecipeId
            || !GenericHelpers.TryGetAddonByName<AddonRecipeNote>("RecipeNote", out var stock)
            || !stock->AtkUnitBase.IsReady || !stock->AtkUnitBase.IsVisible)
        {
            return;
        }

        if (!request.RecipeReady)
        {
            // Let the stock addon refresh its button states for the newly selected recipe.
            _stockSynthesis = request with { RecipeReady = true };
            return;
        }

        _stockSynthesis = null;
        if (!new AddonMaster.RecipeNote(stock).TryStartSynthesis(request.Quick))
        {
            Communicator.PrintError(request.Quick ? "Quick Synthesis is unavailable for this recipe."
                : "Trial Synthesis is unavailable for this recipe.");
        }

        RefreshCraftingActions();
    }

    private sealed record StockSynthesisRequest(uint RecipeId, bool Quick, long ExpiresAt, bool RecipeReady = false);

    private static SimpleNineGridNode MakePanel(Vector2 position, Vector2 size)
        => new()
        {
            Position = position, Size = size, Offsets = new Vector4(7),
            TexturePath = "ui/uld/BgParts.tex", TextureCoordinates = new Vector2(61, 37), TextureSize = new Vector2(16),
        };

    private static SimpleImageNode MakeIngredientFrame(Vector2 position)
        => new()
        {
            Position = position, Size = new Vector2(48, 48),
            TexturePath = "ui/uld/IconA_Frame.tex", TextureCoordinates = new Vector2(0, 96), TextureSize = new Vector2(48),
        };

    private static TextNode MakeHeading(string label, Vector2 position)
    {
        var heading = MakeText(label, position, new Vector2(162, 30), 20);
        heading.FontType = FontType.Jupiter;
        heading.TextColor = HeadingText;
        return heading;
    }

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
        public int Level => Recipe.RecipeLevelTable.Value.ClassJobLevel;
    }

    private sealed record LevelBand(int Maximum);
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

    private sealed class LevelRow : ListItemNode<LevelBand>, IListItemNode
    {
        public static float ItemHeight => 20;
        private readonly TextNode _label = MakeText(string.Empty, new Vector2(14, 0), new Vector2(122, 20), 12);

        public LevelRow() => _label.AttachNode(this);

        protected override void SetNodeData(LevelBand band)
            => _label.String = band.Maximum == 0 ? "All levels" : $"{band.Maximum - 4}-{band.Maximum}";
    }

    private sealed class RecipeRow : ListItemNode<RecipeEntry>, IListItemNode
    {
        public static float ItemHeight => 35;
        private readonly IconImageNode _icon = new() { Position = new Vector2(0, 2), Size = new Vector2(30, 30) };
        private readonly TextNode _name = MakeText(string.Empty, new Vector2(38, 3), new Vector2(256, 16), 14);
        private readonly TextNode _level = MakeText(string.Empty, new Vector2(38, 19), new Vector2(256, 14), 12);
        private readonly SimpleImageNode _crafted = new("ui/uld/RecipeNoteBook.uld", partId: 12, partSet: 24)
        {
            Position = new Vector2(11, 13), Size = new Vector2(24, 21), IsVisible = false,
        };

        public RecipeRow()
        {
            _icon.AttachNode(this);
            _crafted.AttachNode(this);
            _name.AttachNode(this);
            _level.TextColor = LevelText;
            _level.AttachNode(this);
        }

        protected override void SetNodeData(RecipeEntry entry)
        {
            _icon.IconId = entry.Icon;
            _name.String = entry.DisplayName;
            _level.String = $"Lv. {entry.Level}";
            ItemTooltip = entry.ItemId;
            RefreshCrafted(entry);
        }

        public override void Update()
        {
            if (ItemData is { } entry)
            {
                RefreshCrafted(entry);
            }
        }

        private void RefreshCrafted(RecipeEntry entry)
            => _crafted.IsVisible = Dalamud.ClientState.IsLoggedIn && QuestManager.IsRecipeComplete(entry.Recipe.RowId);
    }

    private sealed class CrystalSlot : ResNode
    {
        private readonly IconImageNode _icon = new() { Position = new Vector2(49, 1), Size = new Vector2(40, 40) };
        private readonly TextNode _required = MakeText(string.Empty, new Vector2(0, 2), new Vector2(46, 31), 20, AlignmentType.Right);
        private readonly TextNode _owned = MakeText(string.Empty, new Vector2(49, 30), new Vector2(40, 20), 14, AlignmentType.Right);
        private IngredientEntry? _material;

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
                    if (ItemData is { } entry && ReferenceData is CraftingLogAddon log)
                    {
                        log.ChangeMaterials(highQuality, entry.Material.Id);
                    }
                },
            };
            node.AttachNode(this);
            return node;
        }

        protected override void SetNodeData(IngredientEntry entry)
        {
            var canEdit = ReferenceData is CraftingLogAddon;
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
