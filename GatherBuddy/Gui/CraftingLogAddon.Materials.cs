using System;
using System.Collections.Generic;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Numerics;
using FFXIVClientStructs.FFXIV.Client.Game;
using FFXIVClientStructs.FFXIV.Component.GUI;
using GatherBuddy.Crafting;
using GatherBuddy.Plugin;
using KamiToolKit.Core.Primitives;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Layout;
using Item = Lumina.Excel.Sheets.Item;

namespace GatherBuddy.Gui;

internal sealed partial class CraftingLogAddon
{
    private sealed class MaterialsAddon : NativeAddon
    {
        private readonly CraftingLogAddon _owner;
        private List<Ingredient> _materials = [];
        private ListNode<IngredientEntry, IngredientRow>? _list;
        private TextNode? _recipeName;
        private uint? _recipeId;
        private long _nextRefresh;
        private bool _dockOnRight;
        private float? _pendingScroll;

        [SetsRequiredMembers]
        public MaterialsAddon(CraftingLogAddon owner)
        {
            _owner = owner;
            InternalName = "GBECraftMaterials";
            Title = "Crafting Materials";
            Subtitle = "With precrafts · Per craft";
            Size = new Vector2(396, 650);
            DisableClamping = false;
            RememberClosePosition = false;
        }

        public unsafe bool HasNativeInstance => InternalAddon != null;
        public float ScrollPosition => _list?.ScrollBarNode.ScrollPosition ?? 0;

        public void ReopenAfterHide(float scrollPosition)
        {
            _pendingScroll = scrollPosition;
            Open();
        }

        protected override unsafe void OnSetup(AtkUnitBase* addon, Span<AtkValue> values)
        {
            addon->DisableCloseOnLoadScreen = true;
            _recipeName = MakeText("Select a recipe", new Vector2(16, 41), new Vector2(364, 24), 14);
            AddNode(_recipeName);
            AddColumnHeading("NQ", 115);
            AddColumnHeading("HQ", 163);
            AddColumnHeading("Ret", 211);
            AddNode(new HorizontalLineNode { Position = new Vector2(12, 85), Size = new Vector2(372, 4) });

            _list = new ListNode<IngredientEntry, IngredientRow>
            {
                EnableSelection = false,
                AutoResetScroll = false,
                Position = new Vector2(14, 90),
                Size = new Vector2(368, 552),
                PlaceholderString = "Select a recipe to see all its materials.",
            };
            _list.ScrollBarNode.HideWhenDisabled = true;
            AddNode(_list);
            _dockOnRight = GatherBuddy.Config.NativeCraftingMaterialsDockRight;
            if (_owner._materialsToggle is { } toggle)
            {
                toggle.String = "Hide Materials";
            }

            Refresh(addon);
            if (_pendingScroll is { } scroll)
            {
                RestoreListScroll(_list.ScrollBarNode, scroll);
                _pendingScroll = null;
            }
        }

        private void AddColumnHeading(string label, float x)
        {
            var heading = MakeText(label, new Vector2(x, 65), new Vector2(42, 20), 12, AlignmentType.Center);
            heading.TextColor = HeadingText;
            AddNode(heading);
        }

        protected override unsafe void OnUpdate(AtkUnitBase* addon)
        {
            if (!_owner.IsOpen)
            {
                if (IsOpen)
                {
                    Close();
                }

                return;
            }

            if (IsOpen && _list != null
                && (_recipeId != _owner._selected?.Recipe.RowId || Environment.TickCount64 >= _nextRefresh))
            {
                Refresh(addon);
            }
        }

        private unsafe void Refresh(AtkUnitBase* addon)
        {
            _nextRefresh = Environment.TickCount64 + 1_000;
            var recipe = _owner._selected;
            var recipeChanged = _recipeId != recipe?.Recipe.RowId;
            if (recipeChanged)
            {
                _recipeId = recipe?.Recipe.RowId;
                _recipeName!.String = recipe?.DisplayName ?? "Select a recipe";
                _list!.PlaceholderString = recipe == null ? "Select a recipe to see all its materials." : "No materials required.";
                _materials = [];
                if (recipe != null)
                {
                    var items = Dalamud.GameData.GetExcelSheet<Item>();
                    foreach (var (id, required) in RecipeManager.GetResolvedIngredients(recipe.Recipe).OrderBy(pair => pair.Key))
                    {
                        if (required > 0 && items.TryGetRow(id, out var item))
                        {
                            _materials.Add(new Ingredient(id, item.Name.ExtractText(), item.Icon, required,
                                item.ItemUICategory.RowId == CrystalUiCategory));
                        }
                    }
                }
            }

            var records = new List<IngredientEntry>(_materials.Count);
            if (_materials.Count > 0)
            {
                var retainers = RetainerItemQuery.IsReady
                    ? RetainerItemQuery.CreateSnapshot(_materials.Select(material => material.Id)) : null;
                var inventory = InventoryManager.Instance();
                foreach (var material in _materials)
                {
                    var (nq, hq) = GetInventoryCounts(inventory, material.Id);
                    (int Nq, int Hq)? stock = retainers is { IsComplete: true }
                        ? (retainers.GetCountNQ(material.Id), retainers.GetCountHQ(material.Id)) : null;
                    records.Add(new IngredientEntry(material, nq, hq, default)
                    {
                        Retainer = stock,
                        RetainerActive = _owner._restockFromRetainers && stock is { } available && available.Nq + available.Hq > 0,
                    });
                }
            }

            if (recipeChanged || !_list!.Options.SequenceEqual(records))
            {
                _list!.Options = records;
                if (recipeChanged)
                {
                    _list.ResetScroll();
                }

                addon->UpdateCollisionNodeList(false);
            }
        }

        protected override unsafe void OnDraw(AtkUnitBase* addon)
        {
            if (!addon->IsReady || !_owner.IsOpen)
            {
                return;
            }

            const float gap = 1;
            var main = _owner._host;
            var screen = AtkStage.Instance()->ScreenSize;
            var width = addon->GetScaledWidth(true);
            var height = addon->GetScaledHeight(true);
            var right = main->X + main->GetScaledWidth(true) + gap;
            var left = main->X - width - gap;
            var rightFits = right + width <= screen.Width;
            var leftFits = left >= 0;
            if (rightFits != leftFits && _dockOnRight != rightFits)
            {
                _dockOnRight = rightFits;
                GatherBuddy.Config.NativeCraftingMaterialsDockRight = _dockOnRight;
                GatherBuddy.Config.Save();
            }

            var x = (short)Math.Clamp(_dockOnRight ? right : left, 0, Math.Max(0, screen.Width - width));
            var y = (short)Math.Clamp(main->Y, 0, Math.Max(0, screen.Height - height));
            if (addon->X != x || addon->Y != y)
            {
                SetWindowPosition(new Vector2(x, y));
            }
        }

        protected override unsafe void OnHide(AtkUnitBase* addon)
        {
            if (_owner._materialsToggle is { } toggle)
            {
                toggle.String = "Materials";
            }
        }

        protected override unsafe void OnFinalize(AtkUnitBase* addon)
        {
            _recipeId = null;
            _materials.Clear();
            _list = null;
            _recipeName = null;
        }
    }
}
