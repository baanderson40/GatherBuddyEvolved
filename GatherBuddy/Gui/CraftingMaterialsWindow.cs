using Dalamud.Bindings.ImGui;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using GatherBuddy.Crafting;
using GatherBuddy.Automation;
using GatherBuddy.Plugin;
using GatherBuddy.Vulcan.Vendors;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using GatherBuddy.RebornUI;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using ImRaii = Dalamud.Interface.Utility.Raii.ImRaii;

namespace GatherBuddy.Gui;

public class CraftingMaterialsWindow : M3PanelWindow
{
    private CraftingQueueProcessor? _displayResultQueue;
    private long _displayResultRevision;
    public const string WindowId = "Materials###CraftingMaterials";
    private const uint MobDropIconId = 60041u;

    private static readonly Vector2 DefaultSize = new(640f, 560f);

    private new static readonly WindowSizeConstraints DefaultConstraints = new()
    {
        MinimumSize = new Vector2(420f, 320f),
        MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
    };

    private const string OptionsMenuId = "##materials_options_menu";

    private static readonly M3WindowAction[] MaterialsWindowActions =
    [
        new("##materials_tree", FontAwesomeIcon.Sitemap, "Show the crafting tree for this list"),
        new("##materials_vulcan", FontAwesomeIcon.Hammer, "Open Vulcan's crafting lists"),
    ];
    private static readonly M3WindowAction[] FolderMaterialsWindowActions = [MaterialsWindowActions[1]];

    private static readonly Vector4 HueGather = new(0.45f, 1.00f, 0.45f, 1f);
    private static readonly Vector4 HueDrop = new(1.00f, 0.45f, 0.45f, 1f);
    private static readonly Vector4 HueShop = new(0.80f, 0.55f, 1.00f, 1f);
    private static readonly Vector4 HueVendor = new(1.00f, 0.85f, 0.20f, 1f);
    private static readonly Vector4 HueOther = new(0.65f, 0.75f, 0.85f, 1f);
    private static readonly Vector4 HueCraft = new(0.35f, 0.90f, 0.90f, 1f);
    private static readonly Vector4 HueMapMarker = new(0.45f, 0.80f, 1.00f, 1f);
    private static readonly Vector4 HueTeleport = new(0.60f, 0.95f, 0.60f, 1f);


    private static float MaterialRowIconSpacing
        => VulcanUiScaling.Scaled(4f);

    private static float MinPanelWidth
        => VulcanUiScaling.Scaled(300f);

    private static float MinPanelHeight
        => VulcanUiScaling.Scaled(150f);

    private static readonly Dictionary<string, bool> MobDropZoneOpenStates = [with(StringComparer.Ordinal)];

    private enum RetainerColumnMode
    {
        None,
        Total,
        Split,
    }

    private readonly record struct MaterialEntry(
        uint ItemId,
        int Have,
        int RetNQ,
        int RetHQ,
        int Needed,
        int EffectiveAvailable,
        string Name,
        ushort IconId,
        bool IsPrecraft,
        IReadOnlyList<CurrencyOption> CurrencyOptions,

        MobDropItemInfo DropInfo,
        MaterialPurchaseCandidate? PurchaseCandidate = null,
        uint AutoPurchaseCurrencyItemId = 0,
        MaterialAcquisitionMethod? AcquisitionMethod = null,
        bool PurchaseDataPending = false,
        IngredientQualityDemand HuntDemand = default,
        bool CountRetainersForHunt = false,
        IngredientQualityDemand MissingHuntDemand = default,
        bool IsAcquisitionMaterial = false);

    private sealed record MaterialPanel(
        string Id,
        string Label,
        FontAwesomeIcon Icon,
        Vector4 Hue,
        List<MaterialEntry> Entries,
        int Missing,
        RetainerColumnMode RetainerColumns,
        IReadOnlyList<VendorBuyListManager.VendorTargetRequest>? VendorTargets,
        bool ShowCurrencyTotals = false,
        bool PreferBicolorDefault = false);

    private readonly record struct CurrencyOption(uint CurrencyItemId, uint CostPerItem, string Name, ushort IconId, VendorCurrencyGroup Group);
    private readonly record struct CurrencyTotal(uint CurrencyItemId, long Amount, string Name, ushort IconId);
    private readonly record struct CurrencyPill(CurrencyTotal Total, string Label, Vector2 Offset, Vector2 Size);

    private CraftingListEditor? _editor;
    private CraftingListEditor? _selectedEditor;
    private CraftingListEditor? _folderPreviewEditor;
    private CraftingExecutionPlan? _folderPlan;
    private bool _matsOvercapPercent;
    private bool _matsShowPrecrafts;
    private bool _matsKeepFulfilled;
    private string? _windowNameListName;

    private bool _cachedMaterialViewValid;
    private bool _cachedHasMaterials;
    private bool _cachedHasVisibleEntries;
    private int _cachedTotalMissing;
    private int _cachedTotalReady;
    private CraftingListEditor? _cachedMaterialViewEditor;
    private long _cachedMaterialViewVersion = -1;
    private int _cachedFolderPlanVersion = -1;
    private bool _cachedMaterialViewShowPrecrafts;
    private string _cachedPurchaseContextKey = string.Empty;
    private int _cachedVendorLocationRevision = -1;
    private bool _cachedVendorLocationsReady;
    private uint _cachedCurrentSealCurrency;
    private ulong _cachedPurchaseCharacter;
    private DateTime _nextPurchaseViewRefresh;
    private bool _cachedPurchaseDataPending;
    private bool _cachedPurchasePlayerReady;
    private bool _cachedMaterialViewKeepFulfilled;
    private bool _cachedMaterialViewShowRetainer;
    private bool _cachedMobDropInfoInitialized;
    private VendorShopResolver.CacheStamp _cachedVendorShopStamp = new(-1, false);
    private List<MaterialPanel> _cachedPanels = [];

    public CraftingMaterialsWindow()
        : base(WindowId, "Materials", DefaultSize, DefaultConstraints)
    {
        BlocksGameInput = false;
    }

    public void SetEditor(CraftingListEditor? editor)
    {
        ClearFolderPreview();
        _selectedEditor = editor;
        if (!CraftingGatherBridge.HasFolderRun)
            SetDisplayEditor(editor);
    }

    internal void OpenFolderMaterials(CraftingListDefinition? firstList)
    {
        if (!CraftingGatherBridge.HasFolderRun)
        {
            if (firstList == null) return;
            ClearFolderPreview();
            _folderPreviewEditor = new CraftingListEditor(firstList);
            SetDisplayEditor(_folderPreviewEditor);
        }
        OpenAndRestore();
    }

    private void ClearFolderPreview()
    {
        if (_folderPreviewEditor == null) return;
        if (ReferenceEquals(_editor, _folderPreviewEditor))
            SetDisplayEditor(null);
        _folderPreviewEditor.Dispose();
        _folderPreviewEditor = null;
    }

    private void SetDisplayEditor(CraftingListEditor? editor)
    {
        if (!ReferenceEquals(_editor, editor))
        {
            _displayResultQueue = null;
            _displayResultRevision = 0;
            InvalidateMaterialView();
        }

        _editor = editor;
    }

    private void FollowFolderList()
    {
        if (!CraftingGatherBridge.HasFolderRun)
        {
            ReleaseFolderList();
            return;
        }

        ClearFolderPreview();
        var plan = CraftingGatherBridge.GetActiveExecutionPlan();
        if (ReferenceEquals(_folderPlan, plan))
        {
            if (plan == null) SetDisplayEditor(null);
            return;
        }

        ReleaseFolderList();
        if (plan == null)
        {
            SetDisplayEditor(null);
            return;
        }

        SetDisplayEditor(new CraftingListEditor(plan.PlanningSnapshot, plan.FolderInventory));
        _folderPlan = plan;
    }

    internal void ReleaseFolderList()
    {
        if (_folderPlan != null)
            _editor?.Dispose();
        _folderPlan = null;
        SetDisplayEditor(_folderPreviewEditor ?? _selectedEditor);
    }

    public override void OnClose()
    {
        ClearFolderPreview();
        ReleaseFolderList();
        base.OnClose();
    }

    internal void OnRetainerWithdrawalComplete()
    {
        _editor?.InvalidateRetainerSnapshot();
        InvalidateMaterialView();
    }

    protected override M3WindowAction[] WindowActions
        => CraftingGatherBridge.HasFolderRun || _folderPreviewEditor != null ? FolderMaterialsWindowActions : MaterialsWindowActions;

    protected override void OnWindowAction(int index)
    {
        if (CraftingGatherBridge.HasFolderRun || _folderPreviewEditor != null)
        {
            GatherBuddy.VulcanWindow?.OpenToCraftingLists();
            return;
        }
        switch (index)
        {
            case 0:
                {
                    var tree = GatherBuddy.CraftingTreeWindow;
                    if (tree != null)
                    {
                        tree.SetEditor(_editor);
                        tree.OpenAndRestore();
                    }

                    break;
                }
            case 1:
                GatherBuddy.VulcanWindow?.OpenToCraftingLists();
                break;
        }
    }

    protected override (string Text, Vector4? Color) Status
    {
        get
        {
            if (_editor == null)
            {
                if (CraftingGatherBridge.FolderHeader is { } folder)
                    return (folder, null);
                return ("No list open", null);
            }

            var label = CraftingGatherBridge.IsRepeatingList
                ? CraftingGatherBridge.FolderHeader ?? _editor.ListName : _editor.ListName;
            if (_editor.IsGeneratingMaterials && (!_cachedMaterialViewValid
                || _editor.GetMaterialDisplayQueue()?.HasUnsettledMaterialConsumption != true))
            {
                return ($"{label} · calculating materials...", M3.Scheme.Primary);
            }

            if (!_cachedMaterialViewValid || !_cachedHasMaterials)
            {
                return (label, null);
            }

            return _cachedTotalMissing == 0
                ? ($"{label} · all {_cachedTotalReady} ready", M3.Scheme.Success)
                : ($"{label} · {_cachedTotalMissing} missing · {_cachedTotalReady} ready", null);
        }
    }

    protected override void PreDrawFold()
    {
        FollowFolderList();
        var listName = _editor?.ListName ?? CraftingGatherBridge.FolderHeader;
        if (listName == _windowNameListName)
        {
            return;
        }

        _windowNameListName = listName;
        WindowName = listName == null ? WindowId : $"Materials — {listName}###CraftingMaterials";
    }

    protected override void DrawContents()
    {
        if (_editor == null)
        {
            if (CraftingGatherBridge.HasFolderRun)
            {
                M3Text.Draw(CraftingGatherBridge.FolderBlockedReason ?? "Waiting for the next list's materials.",
                    M3TextStyle.Muted, true);
                return;
            }
            if (M3Widgets.EmptyState("##materials_no_list", "No list open", "Open a crafting list in Vulcan to see the materials it needs.",
                    FontAwesomeIcon.ClipboardList, "Open Vulcan"))
            {
                GatherBuddy.VulcanWindow?.OpenToCraftingLists();
            }

            return;
        }

        var queue = _editor.GetMaterialDisplayQueue();
        if (queue?.HasUnsettledMaterialConsumption == true)
        {
            // Keep the last coherent view, but never allow actions from stale shortages.
            if (_cachedMaterialViewValid)
            {
                using var disabled = ImRaii.Disabled();
                DrawMaterialView(_cachedMaterialViewShowRetainer);
            }
            else
                DrawCalculating();
            return;
        }

        var revision = queue?.MaterialResultRevision ?? 0;
        if (!ReferenceEquals(_displayResultQueue, queue) || _displayResultRevision != revision)
        {
            if (_displayResultRevision != 0 || revision != 0)
            {
                _editor.RefreshSettledMaterialDisplay();
                InvalidateMaterialView();
            }
            _displayResultQueue = queue;
            _displayResultRevision = revision;
        }

        _editor.ProcessPendingInventoryChanges();
        if (_folderPlan == null && !_editor.HasCachedDisplayMaterials && !_editor.IsGeneratingMaterials)
        {
            _editor.TriggerMaterialsRegeneration();
        }

        MobDropInfoCache.EnsureInitializeStarted();

        if (_editor.IsGeneratingMaterials)
        {
            DrawCalculating();
            return;
        }

        var showRetainer = RetainerItemQuery.IsReady;

        var purchaseContext = _editor.GetMaterialPurchaseDisplayContext();
        if (ShouldRebuildMaterialView(showRetainer, purchaseContext))
            RebuildMaterialView(showRetainer, purchaseContext);

        DrawMaterialView(showRetainer);
    }

    private static DateTime _scanHintAt;
    private static RetainerScanStatus? _scanHint;

    // Native source only: tells the user when retainer counts are missing or old. Recomputed once a second.
    private static void DrawRetainerScanHint(bool showRetainer)
    {
        if (!showRetainer)
            return;

        var now = DateTime.UtcNow;
        if ((now - _scanHintAt).TotalSeconds >= 1)
        {
            _scanHint = RetainerInventoryService.GetScanStatus();
            _scanHintAt = now;
        }

        if (_scanHint is not { } status || status.State is RetainerScanState.Fresh or RetainerScanState.NoRetainers)
            return;

        M3Widgets.Banner("##materials_retainer_scan", status.Message(now),
            status.State == RetainerScanState.Stale ? M3Severity.Info : M3Severity.Warning, FontAwesomeIcon.Boxes);
    }

    private void DrawMaterialView(bool showRetainer)
    {
        if (_cachedPurchaseDataPending)
            M3Widgets.Banner("##materials_purchase_pending", "Supported purchase methods are pending or unavailable; acquisition choices may be incomplete until vendor data is ready.",
                M3Severity.Warning, FontAwesomeIcon.ExclamationTriangle);
        if (!VendorShopResolver.IsInitialized)
            M3Text.Draw(VendorShopResolver.IsInitializing
                ? "Vendor data loading; currency options may be incomplete."
                : "Vendor data unavailable; currency options may be incomplete while initialization retries.", M3TextStyle.Muted, true);

        DrawRetainerScanHint(showRetainer);

        if (!_cachedHasMaterials)
        {
            M3Widgets.EmptyState("##materials_none", "No materials needed",
                "Nothing on this list needs gathering, buying or crafting first.", FontAwesomeIcon.CheckCircle);
            return;
        }

        DrawOptions();
        if (!_cachedHasVisibleEntries)
        {
            M3Widgets.EmptyState("##materials_all_ready", "All materials ready",
                "You have everything this list needs. Turn on Keep fulfilled in the options menu to list them anyway.", FontAwesomeIcon.CheckDouble);
            return;
        }

        DrawPanels();
    }

    private static void DrawCalculating()
    {
        const string text = "Calculating materials...";
        var scale = M3.Scale;
        var width = ImGui.GetContentRegionAvail().X;
        var diameter = 32f * scale;

        ImGui.Dummy(new Vector2(width, 24f * scale));
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (width - diameter) * 0.5f));
        M3Widgets.CircularProgress(diameter);
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (width - ImGui.CalcTextSize(text).X) * 0.5f));
        M3Text.Draw(text, M3TextStyle.Muted);
    }

    private void DrawOptions()
    {
        if (M3Widgets.Chip("##materials_options", "Options", false, FontAwesomeIcon.SlidersH,
                "Over 100%, precrafts, fulfilled rows and retainer refresh."))
            M3Menu.Open(OptionsMenuId);
        DrawOptionsMenu();
        ImGui.Dummy(new Vector2(0f, M3.Space1));
    }

    private void DrawOptionsMenu()
    {
        using var menu = M3Menu.Begin(OptionsMenuId);
        if (!menu.IsOpen) return;

        if (M3Menu.Item("##materials_overcap", "Over 100%", FontAwesomeIcon.Percent, selected: _matsOvercapPercent,
                tooltip: "Show percentages above 100 when you have more than you need."))
            _matsOvercapPercent = !_matsOvercapPercent;
        if (M3Menu.Item("##materials_precrafts", "Precrafts", FontAwesomeIcon.LayerGroup, selected: _matsShowPrecrafts,
                tooltip: "Include intermediate craftable components and non-gear final craftables."))
            _matsShowPrecrafts = !_matsShowPrecrafts;
        if (M3Menu.Item("##materials_keep_fulfilled", "Keep fulfilled", FontAwesomeIcon.CheckDouble, selected: _matsKeepFulfilled,
                tooltip: "Show materials you already have enough of."))
            _matsKeepFulfilled = !_matsKeepFulfilled;

        if (RetainerItemQuery.IsReady && _editor != null)
        {
            M3Menu.Divider();
            if (M3Menu.Item("##materials_refresh_retainers", "Refresh retainers", FontAwesomeIcon.Sync,
                    tooltip: "Reloads counts from Vulcan's scans. To update a retainer's stock, open that retainer at a summoning bell."))
            {
                _editor.InvalidateRetainerSnapshot();
                InvalidateMaterialView();
                M3Snackbar.Show("Reloaded counts from scans. Open a retainer to update its stock.");
            }
        }
    }

    private void DrawPanels()
    {
        if (_cachedPanels.Count == 0)

        {
            return;
        }

        var avail = ImGui.GetContentRegionAvail();
        var spacing = ImGui.GetStyle().ItemSpacing;
        var columns = avail.X >= MinPanelWidth * 2f + spacing.X ? 2 : 1;
        var panelWidth = columns == 1 ? avail.X : MathF.Floor((avail.X - spacing.X) / 2f);
        var rows = (_cachedPanels.Count + columns - 1) / columns;
        var layouts = new (float Width, List<CurrencyPill> Pills, float CurrencyHeight)[_cachedPanels.Count];
        var currencySpace = 0f;
        var rowCurrencyHeight = 0f;
        for (var i = 0; i < _cachedPanels.Count; i++)
        {
            var isLast = i == _cachedPanels.Count - 1;
            var spanFull = columns == 1 || isLast && _cachedPanels.Count % 2 == 1;
            var width = spanFull ? avail.X : panelWidth;
            var panel = _cachedPanels[i];
            var totals = panel.ShowCurrencyTotals
                ? ComputeCurrencyTotals(panel.Entries, panel.PreferBicolorDefault, ignoreOwned: false)
                : [];
            var innerWidth = MathF.Max(1f, width - M3Card.ContentInset - M3Card.RightInset);
            var pills = LayoutCurrencyPills(totals, innerWidth, out var currencyHeight);
            layouts[i] = (width, pills, currencyHeight);
            rowCurrencyHeight = MathF.Max(rowCurrencyHeight, currencyHeight);
            if (isLast || (i + 1) % columns == 0)
            {
                currencySpace += rowCurrencyHeight;
                rowCurrencyHeight = 0f;
            }
        }

        // Reserve space for currency chips separately so every table receives the same responsive height.
        var baseHeight = MathF.Max(MinPanelHeight, MathF.Floor((avail.Y - currencySpace - spacing.Y * (rows - 1)) / rows));
        for (var i = 0; i < _cachedPanels.Count; i++)
        {
            var (width, pills, currencyHeight) = layouts[i];
            DrawMaterialPanel(_cachedPanels[i], width, baseHeight, pills, currencyHeight);
            if (columns == 2 && i % 2 == 0 && i + 1 < _cachedPanels.Count)
                ImGui.SameLine();
        }
    }

    private void InvalidateMaterialView()
    {
        _cachedMaterialViewValid = false;
        _cachedVendorShopStamp = new(-1, false);
        _cachedHasMaterials = false;
        _cachedHasVisibleEntries = false;
        _cachedTotalMissing = 0;
        _cachedTotalReady = 0;
        _cachedMaterialViewEditor = null;
        _cachedMaterialViewVersion = -1;
        _cachedPanels = [];
    }

    private bool ShouldRebuildMaterialView(bool showRetainer, MaterialPurchaseDisplayContext context)
    {
        if (_editor == null)
        {
            return false;
        }

        if (!_cachedMaterialViewValid || !ReferenceEquals(_cachedMaterialViewEditor, _editor))
        {
            return true;
        }

        if (_cachedMaterialViewVersion != _editor.MaterialCacheVersion
            || _cachedFolderPlanVersion != (_folderPlan?.Version ?? -1))
        {
            return true;
        }

        if (_cachedMaterialViewShowPrecrafts != _matsShowPrecrafts
         || _cachedMaterialViewKeepFulfilled != _matsKeepFulfilled
         || _cachedMaterialViewShowRetainer != showRetainer)
        {
            return true;
        }

        if (_cachedMobDropInfoInitialized != MobDropInfoCache.IsInitialized)
        {
            return true;
        }

        if (_cachedVendorShopStamp != VendorShopResolver.ViewStamp)
            return true;
        if (_cachedPurchaseContextKey != context.CacheKey
            || _cachedVendorLocationRevision != VendorNpcLocationCache.Revision
            || _cachedVendorLocationsReady != VendorNpcLocationCache.IsInitialized
            || _cachedCurrentSealCurrency != GetDisplaySealCurrency()
            || _cachedPurchasePlayerReady != CanReadPurchaseOffers()
            || _cachedPurchaseCharacter != Dalamud.PlayerState.ContentId)
            return true;
        // Quest/access data has no published revision. Recheck in bounded batches, not per row/frame.
        if (context.Policy.Enabled && DateTime.UtcNow >= _nextPurchaseViewRefresh) return true;


        return false;
    }

    private void RebuildMaterialView(bool showRetainer, MaterialPurchaseDisplayContext context)
    {
        if (_editor == null)
        {
            return;
        }

        // Capture before reading offers: publication during the build must cause another refresh.
        var vendorStamp = VendorShopResolver.ViewStamp;
        var locationRevision = VendorNpcLocationCache.Revision;
        var locationsReady = VendorNpcLocationCache.IsInitialized;


        try
        {
            var settledDemands = _displayResultRevision > 0
                ? _displayResultQueue?.CaptureRemainingMaterialDisplayDemands()
                : null;
            var materials = settledDemands?.ToDictionary(p => p.Key, p => p.Value.Total)
                ?? _folderPlan?.Materials
                ?? _editor.GetDisplayMaterials();
            var craftMaterials = _matsShowPrecrafts
                ? _folderPlan == null ? _editor.GetDisplayPrecraftMaterials()
                    : _displayResultQueue?.CaptureRemainingPrecraftDisplayCounts()
                : null;
            _cachedHasMaterials = materials.Count > 0 || craftMaterials is { Count: > 0 };
            _cachedPanels = [];
            _cachedTotalMissing = 0;
            _cachedTotalReady = 0;
            _cachedHasVisibleEntries = false;

            if (!_cachedHasMaterials)
            {
                UpdateMaterialViewCacheMetadata(showRetainer, vendorStamp, context, locationRevision, locationsReady);
                return;
            }

            var itemSheet = Dalamud.GameData.GetExcelSheet<Item>();
            if (itemSheet == null)
            {
                UpdateMaterialViewCacheMetadata(showRetainer, vendorStamp, context, locationRevision, locationsReady);
                return;
            }

            var countRetainersTowardNeed = _folderPlan == null && showRetainer && _editor.RetainerRestockEnabled;
            var hideSatisfiedRows = !_matsKeepFulfilled;
            var snapshotItemIds = materials.Keys.Concat(craftMaterials != null ? craftMaterials.Keys : Enumerable.Empty<uint>());
            VendorShopResolver.InitializeAsync();
            if (VendorShopResolver.IsInitialized) VendorNpcLocationCache.InitializeAsync(VendorShopResolver.AllVendorNpcIds);
            var offerSnapshot = CanReadPurchaseOffers()
                ? IntegratedMaterialOfferAdapter.Capture(materials.Keys)
                : new VendorAcquisitionOfferSnapshot(VendorOfferDataStatus.Unavailable,
                    Array.Empty<AcquisitionVendorOffer>());
            if (_folderPlan?.FolderInventory is { } folderInventory)
                offerSnapshot = offerSnapshot with { Offers = offerSnapshot.Offers.Where(offer =>
                    !offer.Costs.Any(cost => folderInventory.Protects(cost.CurrencyItemId))).ToArray() };
            _cachedPurchaseDataPending = offerSnapshot.Status != VendorOfferDataStatus.Ready;
            var offersByItem = offerSnapshot.Offers.ToLookup(o => o.ItemId);
            var acquisitionItems = _folderPlan != null ? materials : _editor.GetCachedMaterials();
            IReadOnlyDictionary<uint, IngredientQualityDemand> qualityDemands =
                settledDemands ?? _folderPlan?.IngredientDemands ?? _editor.GetDisplayIngredientDemands();
            var currentSeals = GetDisplaySealCurrency();
            var retainerSnapshot = showRetainer
                ? _editor.GetRetainerSnapshot(snapshotItemIds)
                : RetainerItemSnapshot.Empty;


            var gatherList = new List<MaterialEntry>();
            var dropList = new List<MaterialEntry>();
            var shopList = new List<MaterialEntry>();
            var vendorList = new List<MaterialEntry>();
            var otherList = new List<MaterialEntry>();
            List<MaterialEntry>? craftList = _matsShowPrecrafts ? [] : null;

            void AddEntry(MaterialEntry entry)
            {
                var demand = qualityDemands.GetValueOrDefault(entry.ItemId);
                var method = !entry.IsPrecraft
                    ? _editor.GetMaterialAcquisitionMethod(entry.ItemId)
                    : MaterialAcquisitionMethod.Auto;
                var itemOffers = offersByItem[entry.ItemId].ToArray();
                var supportedCurrencyIds = itemOffers.Where(offer => MaterialAcquisitionPlanner.IsValid(offer)
                        && offer.Costs.All(cost => cost.CurrencyItemId == offer.CurrencyItemId))
                    .Select(offer => offer.CurrencyItemId).ToHashSet();
                entry = entry with
                {
                    CurrencyOptions = offerSnapshot.Status == VendorOfferDataStatus.Ready
                        ? entry.CurrencyOptions.Where(option => supportedCurrencyIds.Contains(option.CurrencyItemId)).ToArray()
                        : Array.Empty<CurrencyOption>(),
                };
                var relevantOffers = method.Kind == MaterialAcquisitionMethodKind.Currency
                    ? itemOffers.Where(offer => offer.Costs.All(cost => cost.CurrencyItemId == method.CurrencyItemId))
                    : itemOffers;
                var acquisitionMaterial = !entry.IsPrecraft && acquisitionItems.ContainsKey(entry.ItemId);
                var candidate = !method.UsesVendor
                    ? MaterialPurchaseCandidate.None("A non-vendor source is selected for this material.")
                    : MaterialPurchasePresentation.Classify(entry.ItemId, demand,
                    acquisitionMaterial, context.Policy, offerSnapshot.Status,
                    relevantOffers, currentSeals);
                var autoPurchaseCurrency = candidate.IsCandidate
                    ? ResolveAutoPurchaseCurrency(entry.CurrencyOptions, relevantOffers, context.Policy, currentSeals)
                    : 0;
                entry = entry with
                {
                    PurchaseCandidate = candidate,
                    AutoPurchaseCurrencyItemId = autoPurchaseCurrency,
                    AcquisitionMethod = method,
                    PurchaseDataPending = offerSnapshot.Status != VendorOfferDataStatus.Ready,
                    IsAcquisitionMaterial = acquisitionMaterial,
                };
                if (entry.EffectiveAvailable < entry.Needed)
                {
                    _cachedTotalMissing++;
                }
                else
                {
                    _cachedTotalReady++;
                }

                if (hideSatisfiedRows && entry.EffectiveAvailable >= entry.Needed)
                {
                    return;
                }

                _cachedHasVisibleEntries = true;
                // Reduce is gathered (collectable sources, then reduced): show it with Gather, not its vendor section.
                var reduces = method.Kind == MaterialAcquisitionMethodKind.Reduce && ReductionSources.HasSources(entry.ItemId)
                    && ReductionSources.Unlocked;
                switch (reduces ? MaterialSource.Gatherable
                        : candidate.IsCandidate ? MaterialSource.GilVendor : MaterialSourceClassifier.Classify(entry.ItemId))
                {
                    case MaterialSource.Gatherable:
                    case MaterialSource.Fish:
                        gatherList.Add(entry);
                        break;
                    case MaterialSource.Drop:
                        dropList.Add(entry);
                        break;
                    case MaterialSource.Scrip:
                    case MaterialSource.SpecialCurrency:
                        shopList.Add(entry);
                        break;
                    case MaterialSource.Craftable when craftList != null:
                        craftList.Add(entry);
                        break;
                    case MaterialSource.GilVendor:
                        vendorList.Add(entry);
                        break;
                    case MaterialSource.Craftable when _folderPlan != null:
                    case MaterialSource.Other:
                        otherList.Add(entry);
                        break;
                }
            }

            foreach (var (itemId, needed) in materials)
            {
                if (TryCreateMaterialEntry(itemSheet, itemId, needed, false, retainerSnapshot, countRetainersTowardNeed,
                         out var entry, _folderPlan != null || settledDemands != null ? qualityDemands.GetValueOrDefault(itemId) : null))
                {
                    AddEntry(entry);
                }
            }

            if (craftMaterials != null)
            {
                foreach (var (itemId, needed) in craftMaterials)
                {
                    if ((_folderPlan == null || !materials.ContainsKey(itemId))
                        && TryCreateMaterialEntry(itemSheet, itemId, needed, true, retainerSnapshot, countRetainersTowardNeed,
                            out var entry, _folderPlan != null ? IngredientQualityDemand.FromPreferNQ(needed) : null))
                    {
                        AddEntry(entry);
                    }
                }
            }

            SortEntries(gatherList);
            SortEntries(dropList);
            SortEntries(shopList);
            SortEntries(vendorList);
            SortEntries(otherList);
            if (craftList != null)
            {
                SortEntries(craftList);
            }

            var nonCraftRetainerMode = showRetainer ? RetainerColumnMode.Total : RetainerColumnMode.None;
            var craftRetainerMode = showRetainer ? RetainerColumnMode.Split : RetainerColumnMode.None;
            if (gatherList.Count > 0)
            {
                _cachedPanels.Add(new MaterialPanel("##gather", "Gather", FontAwesomeIcon.Leaf, HueGather, gatherList, CountMissing(gatherList),
                    nonCraftRetainerMode, null));
            }

            if (dropList.Count > 0)
            {
                _cachedPanels.Add(new MaterialPanel("##drop", "Drops / Bicolor", FontAwesomeIcon.Skull, HueDrop, dropList, CountMissing(dropList),
                    nonCraftRetainerMode, null, ShowCurrencyTotals: true, PreferBicolorDefault: true));
            }

            if (shopList.Count > 0)
            {
                _cachedPanels.Add(new MaterialPanel("##shop", "Special Currency", FontAwesomeIcon.Coins, HueShop, shopList, CountMissing(shopList),
                    nonCraftRetainerMode, BuildVendorBuyListTargets(shopList), ShowCurrencyTotals: true));
            }

            if (vendorList.Count > 0)
            {
                _cachedPanels.Add(new MaterialPanel("##vendor", "Vendor", FontAwesomeIcon.Store, HueVendor, vendorList, CountMissing(vendorList),
                    nonCraftRetainerMode, BuildVendorBuyListTargets(vendorList), ShowCurrencyTotals: true));
            }

            if (otherList.Count > 0)
            {
                _cachedPanels.Add(new MaterialPanel("##other", "Other Sources", FontAwesomeIcon.QuestionCircle, HueOther, otherList, CountMissing(otherList),
                    nonCraftRetainerMode, null));
            }

            if (craftList is { Count: > 0 })
            {
                _cachedPanels.Add(new MaterialPanel("##craft", "Craft", FontAwesomeIcon.Hammer, HueCraft, craftList, CountMissing(craftList),
                    craftRetainerMode, null));
            }

            UpdateMaterialViewCacheMetadata(showRetainer, vendorStamp, context, locationRevision, locationsReady);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Error($"[CraftingMaterialsWindow] Failed to rebuild materials view for list '{_editor.ListName}': {ex.Message}");
            InvalidateMaterialView();
        }
    }


    private static int CountMissing(List<MaterialEntry> entries)
    {
        var missing = 0;
        foreach (var entry in entries)
        {
            if (entry.EffectiveAvailable < entry.Needed)
            {
                missing++;
            }
        }

        return missing;
    }

    private void UpdateMaterialViewCacheMetadata(bool showRetainer, VendorShopResolver.CacheStamp vendorStamp,
        MaterialPurchaseDisplayContext context, int locationRevision, bool locationsReady)

    {
        _cachedMaterialViewValid = true;
        _cachedMaterialViewEditor = _editor;
        _cachedMaterialViewVersion = _editor?.MaterialCacheVersion ?? -1;
        _cachedFolderPlanVersion = _folderPlan?.Version ?? -1;
        _cachedMaterialViewShowPrecrafts = _matsShowPrecrafts;
        _cachedPurchaseContextKey = context.CacheKey;
        _cachedVendorLocationRevision = locationRevision;
        _cachedVendorLocationsReady = locationsReady;
        _cachedCurrentSealCurrency = GetDisplaySealCurrency();
        _cachedPurchaseCharacter = Dalamud.PlayerState.ContentId;
        _cachedPurchasePlayerReady = CanReadPurchaseOffers();
        _nextPurchaseViewRefresh = DateTime.UtcNow.AddSeconds(5);
        _cachedMaterialViewKeepFulfilled = _matsKeepFulfilled;
        _cachedMaterialViewShowRetainer = showRetainer;
        _cachedMobDropInfoInitialized = MobDropInfoCache.IsInitialized;
        _cachedVendorShopStamp = vendorStamp;
    }

    private static uint GetDisplaySealCurrency()
        => Dalamud.ClientState.IsLoggedIn && Dalamud.Objects.LocalPlayer != null
            ? VendorShopResolver.GetCurrentGrandCompanySealCurrencyItemId() : 0;

    private static bool CanReadPurchaseOffers()
        => Dalamud.ClientState.IsLoggedIn && Dalamud.Objects.LocalPlayer != null && GenericHelpers.IsScreenReady();

    private static string GetMaterialDisplayName(MaterialEntry entry)
        => entry.Name;

    private static string Ellipsize(string text, float width)
    {
        if (width <= 0f || ImGui.CalcTextSize(text).X <= width) return text;
        const string ellipsis = "…";
        var low = 0;
        var high = text.Length;
        while (low < high)
        {
            var middle = (low + high + 1) / 2;
            if (ImGui.CalcTextSize(text[..middle] + ellipsis).X <= width)
                low = middle;
            else
                high = middle - 1;
        }
        return low == 0 ? ellipsis : text[..low] + ellipsis;
    }

    private bool TryCreateMaterialEntry(ExcelSheet<Item> itemSheet, uint itemId, int needed, bool isPrecraft,
        RetainerItemSnapshot retainerSnapshot, bool countRetainersTowardNeed, out MaterialEntry entry,
        IngredientQualityDemand? settledDemand = null)
    {
        entry = default;
        if (!itemSheet.TryGetRow(itemId, out var item))
        {
            return false;
        }

        var have = _editor?.GetInventoryCount(itemId) ?? 0;
        var retNQ = retainerSnapshot.GetCountNQ(itemId);
        var retHQ = retainerSnapshot.GetCountHQ(itemId);
        var effectiveAvailable = settledDemand is { } remaining
            ? _editor?.GetQualityAwareAvailableCount(itemId, remaining, retNQ, retHQ, countRetainersTowardNeed) ?? 0
            : isPrecraft
            ? _editor?.GetDisplayCraftMaterialAvailableCount(itemId, retNQ, retHQ, countRetainersTowardNeed) ?? 0
            : _editor?.GetDisplayMaterialAvailableCount(itemId, retNQ, retHQ, countRetainersTowardNeed) ?? 0;
        var skipExtras = CraftingRowIcons.IsElementalCrystal(itemId);
        var currencyOptions = skipExtras ? [] : ResolveCurrencyOptions(itemId);
        var dropInfo = skipExtras ? MobDropItemInfo.Empty : MobDropInfoCache.GetDropInfoForItem(itemId);
        var huntDemand = !isPrecraft && dropInfo.HasData
            ? settledDemand ?? _editor?.GetDisplayIngredientDemands().GetValueOrDefault(itemId) ?? default
            : default;
        var missingHuntDemand = huntDemand;
        if (huntDemand.Total > 0 && _editor != null)
        {
            var (nq, hq) = _editor.GetInventorySplitCounts(itemId);
            missingHuntDemand = huntDemand.ConsumeSplit(
                nq + (countRetainersTowardNeed ? retNQ : 0), hq + (countRetainersTowardNeed ? retHQ : 0), out _, out _);
        }
        entry = new MaterialEntry(itemId, have, retNQ, retHQ, needed, effectiveAvailable, item.Name.ExtractText(), item.Icon, isPrecraft, currencyOptions, dropInfo,
            HuntDemand: huntDemand, CountRetainersForHunt: countRetainersTowardNeed, MissingHuntDemand: missingHuntDemand);
        return true;
    }

    private static List<CurrencyOption> ResolveCurrencyOptions(uint itemId)
    {
        Dictionary<uint, CurrencyOption>? options = null;
        AddCurrencyOptions(ref options, VendorShopResolver.GilShopEntries, itemId, false);
        AddCurrencyOptions(ref options, VendorShopResolver.SpecialShopEntries, itemId, false);
        AddCurrencyOptions(ref options, VendorShopResolver.GcShopEntries, itemId, true);
        if (options == null)
        {
            return [];
        }

        var sorted = new List<CurrencyOption>(options.Values);
        sorted.Sort(static (a, b) =>
        {
            var order = a.CostPerItem.CompareTo(b.CostPerItem);
            if (order != 0)
            {
                return order;
            }

            order = StringComparer.OrdinalIgnoreCase.Compare(a.Name, b.Name);
            return order != 0 ? order : a.CurrencyItemId.CompareTo(b.CurrencyItemId);
        });
        return sorted;
    }

    private static void AddCurrencyOptions(ref Dictionary<uint, CurrencyOption>? options, IReadOnlyList<VendorShopEntry> entries, uint itemId,
        bool currentGrandCompanyOnly)
    {
        foreach (var entry in entries)
        {
            if (entry.ItemId != itemId
             || entry.Cost == 0
             || entry.CurrencyItemId == 0
             || currentGrandCompanyOnly && !VendorShopResolver.MatchesCurrentGrandCompany(entry))
            {
                continue;
            }

            options ??= [];
            if (!options.TryGetValue(entry.CurrencyItemId, out var existing) || entry.Cost < existing.CostPerItem)
            {
                options[entry.CurrencyItemId] = new CurrencyOption(
                    entry.CurrencyItemId,
                    entry.Cost,
                    entry.CurrencyName,
                    ResolveCurrencyIconId(entry.CurrencyItemId),
                    entry.Group);
            }
        }
    }

    private static int IndexOfCurrencyOption(IReadOnlyList<CurrencyOption> options, uint currencyItemId)
    {
        for (var i = 0; i < options.Count; i++)
        {
            if (options[i].CurrencyItemId == currencyItemId)
            {
                return i;
            }
        }

        return -1;
    }

    private uint GetSelectedCurrencyItemId(MaterialEntry entry, bool preferBicolor)
    {
        if (entry.CurrencyOptions.Count == 0) return 0;
        var method = entry.AcquisitionMethod;
        if (method?.Kind == MaterialAcquisitionMethodKind.Currency
            && IndexOfCurrencyOption(entry.CurrencyOptions, method.CurrencyItemId) >= 0)
            return method.CurrencyItemId;
        if (entry.AutoPurchaseCurrencyItemId != 0
            && IndexOfCurrencyOption(entry.CurrencyOptions, entry.AutoPurchaseCurrencyItemId) >= 0)
            return entry.AutoPurchaseCurrencyItemId;
        if (preferBicolor)
        {
            var bicolor = entry.CurrencyOptions.FirstOrDefault(option => option.Group == VendorCurrencyGroup.BicolorGemstones);
            if (bicolor.CurrencyItemId != 0) return bicolor.CurrencyItemId;
        }
        return entry.CurrencyOptions[0].CurrencyItemId;
    }

    private static uint ResolveAutoPurchaseCurrency(IReadOnlyList<CurrencyOption> options,
        IEnumerable<AcquisitionVendorOffer> offers, ResolvedVendorPurchasePolicy policy, uint currentSeals)
    {
        var eligibleCurrencyIds = new HashSet<uint>();
        foreach (var offer in offers)
        {
            if (!MaterialAcquisitionPlanner.IsValid(offer) || offer.Access == VendorOfferAccess.Inaccessible
             || offer.Costs.Count != 1)
            {
                // Currency totals can represent a single-currency offer only.
                continue;
            }

            var cost = offer.Costs[0];
            if (!policy.Allows(cost.CurrencyGroup, cost.CurrencyItemId)
             || cost.CurrencyGroup == VendorCurrencyGroup.GrandCompanySeals
                 && !GrandCompanySealPolicy.IsCurrentCurrency(cost.CurrencyItemId, currentSeals)
             || policy.GetMaximumSpendPerRun(cost.CurrencyItemId) == 0)
            {
                continue;
            }

            eligibleCurrencyIds.Add(cost.CurrencyItemId);
        }

        foreach (var group in policy.CurrencyPriority)
        {
            foreach (var option in options)
            {
                if (option.Group == group && eligibleCurrencyIds.Contains(option.CurrencyItemId))
                {
                    return option.CurrencyItemId;
                }
            }
        }

        return 0;
    }

    private static void SortEntries(List<MaterialEntry> entries)
    {
        entries.Sort((left, right) =>
        {
            var leftReady = left.EffectiveAvailable >= left.Needed;
            var rightReady = right.EffectiveAvailable >= right.Needed;
            var readyComparison = leftReady.CompareTo(rightReady);
            if (readyComparison != 0)
            {
                return readyComparison;
            }

            return string.Compare(left.Name, right.Name, StringComparison.Ordinal);
        });
    }

    private static Vector4 SourceColor(Vector4 hue)
        => M3.CustomColor(hue).Color;

    private void DrawMaterialPanel(MaterialPanel panel, float width, float baseHeight,
        IReadOnlyList<CurrencyPill> pills, float currencyHeight)
    {
        var s = M3.Scheme;
        var scale = M3.Scale;
        var accent = SourceColor(panel.Hue);

        ImGui.BeginGroup();
        var min = ImGui.GetCursorScreenPos();
        var drawList = ImGui.GetWindowDrawList();

        var innerWidth = MathF.Max(1f, width - M3Card.ContentInset - M3Card.RightInset);
        var x = min.X + M3Card.ContentInset;
        var y = min.Y + M3Card.TopPadding;

        float titleHeight;
        using (ImRaii.PushFont(M3.TitleMedium))
        {
            titleHeight = ImGui.CalcTextSize(panel.Label).Y;
        }

        var tableHeight = MathF.Max(1f, baseHeight - M3Card.TopPadding - titleHeight - 2f * M3.Space2);
        var height = baseHeight + currencyHeight;
        var max = min + new Vector2(width, height);
        M3Card.Paint(drawList, min, max, accent, M3CardStyle.Filled, M3Draw.MouseOver(min, max, true));

        var iconSize = M3Draw.MeasureIcon(panel.Icon);
        M3Draw.Icon(drawList, panel.Icon, new Vector2(x, y + (titleHeight - iconSize.Y) * 0.5f), accent);
        var titleX = x + iconSize.X + 8f * scale;

        var (count, countColor) = panel.Missing > 0
            ? ($"{panel.Missing} of {panel.Entries.Count} missing", s.Error)
            : ($"{panel.Entries.Count} ready", s.Success);
        var countSize = ImGui.CalcTextSize(count);
        var countX = MathF.Max(titleX, x + innerWidth - countSize.X);
        drawList.AddText(new Vector2(countX, y + (titleHeight - countSize.Y) * 0.5f), M3.TextU32(countColor, 0.95f), count);
        using (ImRaii.PushFont(M3.TitleMedium))
        {
            drawList.AddText(new Vector2(titleX, y), M3.TextU32(s.OnSurface),
                M3Navigation.Truncate(panel.Label, MathF.Max(8f * scale, countX - 8f * scale - titleX)));

        }

        y += titleHeight + M3.Space2;

        foreach (var pill in pills)
        {
            ImGui.SetCursorScreenPos(new Vector2(x, y) + pill.Offset);
            DrawCurrencyPill(pill.Total, pill.Label, pill.Size);
        }

        ImGui.SetCursorScreenPos(new Vector2(x, y + currencyHeight));
        DrawMaterialTable(panel, new Vector2(innerWidth, tableHeight));

        ImGui.SetCursorScreenPos(min);
        ImGui.Dummy(new Vector2(width, height));
        ImGui.EndGroup();
    }

    private void DrawMaterialTable(MaterialPanel panel, Vector2 size)
    {
        var mode = panel.RetainerColumns;
        var columnCount = mode switch
        {
            RetainerColumnMode.Total => 6,
            RetainerColumnMode.Split => 7,
            _ => 5,
        };

        float headerWidth;
        using (ImRaii.PushFont(M3.LabelSmall))
        {
            headerWidth = ImGui.CalcTextSize("Need").X;
        }

        var numberWidth = MathF.Max(headerWidth, ImGui.CalcTextSize("9999").X) + 4f * M3.Scale;
        var barWidth = ImGui.CalcTextSize("100%").X + 14f * M3.Scale;
        const ImGuiTableFlags tableFlags = ImGuiTableFlags.ScrollY | ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingFixedFit
                                         | ImGuiTableFlags.PadOuterX | ImGuiTableFlags.Hideable;

        using var colors = M3Table.PushStyle();
        if (!ImGui.BeginTable($"{panel.Id}_tbl_{mode}", columnCount, tableFlags, size))
        {
            return;
        }

        ImGui.TableSetupScrollFreeze(0, 1);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch | ImGuiTableColumnFlags.NoHide);
        ImGui.TableSetupColumn("Acquire", ImGuiTableColumnFlags.WidthFixed, VulcanUiScaling.Scaled(90f));
        ImGui.TableSetupColumn("Have", ImGuiTableColumnFlags.WidthFixed, numberWidth);
        switch (mode)
        {
            case RetainerColumnMode.Total:
                ImGui.TableSetupColumn("Ret", ImGuiTableColumnFlags.WidthFixed, numberWidth);
                break;
            case RetainerColumnMode.Split:
                ImGui.TableSetupColumn("RNQ", ImGuiTableColumnFlags.WidthFixed, numberWidth);
                ImGui.TableSetupColumn("RHQ", ImGuiTableColumnFlags.WidthFixed, numberWidth);
                break;
        }

        ImGui.TableSetupColumn("Need", ImGuiTableColumnFlags.WidthFixed, numberWidth);
        ImGui.TableSetupColumn("%", ImGuiTableColumnFlags.WidthFixed, barWidth);

        ImGui.TableNextRow(ImGuiTableRowFlags.Headers);
        ImGui.TableNextColumn();
        M3Table.Header("Item", center: false);
        ImGui.TableNextColumn();
        M3Table.Header("Acquire", "How Gather + Craft acquires this item");
        ImGui.TableNextColumn();
        M3Table.Header("Have", "In your inventory");
        switch (mode)
        {
            case RetainerColumnMode.Total:
                ImGui.TableNextColumn();
                M3Table.Header("Ret", "Retainer total (from retainer scans)");
                break;
            case RetainerColumnMode.Split:
                ImGui.TableNextColumn();
                M3Table.Header("RNQ", "Retainer NQ (from retainer scans)");
                ImGui.TableNextColumn();
                M3Table.Header("RHQ", "Retainer HQ (from retainer scans)");
                break;
        }

        ImGui.TableNextColumn();
        M3Table.Header("Need");
        ImGui.TableNextColumn();
        M3Table.Header("%", "How much of the need you already have");

        var entries = panel.Entries;
        var clipper = ImGui.ImGuiListClipper();
        clipper.Begin(entries.Count);
        while (clipper.Step())
        {
            for (var i = clipper.DisplayStart; i < clipper.DisplayEnd; i++)
            {
                DrawPanelRow(entries[i], mode, panel.VendorTargets);
            }
        }

        clipper.End();
        clipper.Destroy();

        ImGui.EndTable();
    }

    private void DrawPanelRow(MaterialEntry entry, RetainerColumnMode mode,
        IReadOnlyList<VendorBuyListManager.VendorTargetRequest>? vendorTargets)
    {
        var s = M3.Scheme;
        var satisfied = entry.EffectiveAvailable >= entry.Needed;
        var lineHeight = ImGui.GetTextLineHeight();

        using var rowId = ImRaii.PushId((int)(entry.ItemId * 2 + (entry.IsPrecraft ? 1u : 0u)));
        ImGui.TableNextRow();
        var rowTone = (satisfied, entry.IsPrecraft) switch
        {
            (true, false) => s.Success,
            (true, true) => s.Info,
            (false, false) => s.Error,
            (false, true) => s.Warning,
        };
        ImGui.TableSetBgColor(ImGuiTableBgTarget.RowBg1, M3.U32(rowTone, 0.10f));

        ImGui.TableNextColumn();
        M3Widgets.GameIcon(entry.IconId, lineHeight);
        ImGui.SameLine(0, MaterialRowIconSpacing);

        var nameHitboxWidth = ImGui.GetContentRegionAvail().X;
        var displayName = Ellipsize(GetMaterialDisplayName(entry), nameHitboxWidth);
        if (ImGui.Selectable(displayName, false, ImGuiSelectableFlags.AllowItemOverlap,
                new Vector2(nameHitboxWidth, lineHeight)))
        {
            CopyName(entry.Name);
        }

        if (ImGui.IsItemHovered())
            ImGui.SetTooltip($"{entry.Name}\nClick to copy. Right-click for options.");
        var openMobDropPopup = DrawItemContextMenu(entry, vendorTargets);
        if (openMobDropPopup)
            ImGui.OpenPopup("##mob_drops");
        if (entry.DropInfo.HasData)
            DrawMobDropPopup(entry, "##mob_drops");

        if (ImGui.TableNextColumn())
            DrawAcquisitionMethod(entry);

        if (ImGui.TableNextColumn())
            CenterNumber(entry.Have, satisfied ? s.Success : s.Error);
        switch (mode)
        {
            case RetainerColumnMode.Total:
                if (ImGui.TableNextColumn())
                    CenterCount(entry.RetNQ + entry.RetHQ, s.OnSurface);
                break;
            case RetainerColumnMode.Split:
                if (ImGui.TableNextColumn())
                    CenterCount(entry.RetNQ, s.OnSurface);
                if (ImGui.TableNextColumn())
                    CenterCount(entry.RetHQ, s.Info);
                break;
        }

        if (ImGui.TableNextColumn())
            CenterNumber(entry.Needed, s.OnSurface);

        if (ImGui.TableNextColumn())
            DrawProgressCell(entry, satisfied, lineHeight);
    }

    private static void CopyName(string name)
    {
        try
        {
            ImGui.SetClipboardText(name);
            M3Snackbar.Show($"Copied {name}.");
        }
        catch
        {
        }
    }

    private static void CenterCount(int value, Vector4 color)
    {
        if (value > 0)
        {
            CenterNumber(value, color);
        }
        else
        {
            M3Table.CenteredText("—", M3Text.ColorOf(M3TextStyle.Faint));
        }
    }

    private static void CenterNumber(int value, Vector4 color)
    {
        M3Table.CenteredText(value > 9999 ? "9999" : value.ToString(), color);
        if (value > 9999)
        {
            M3Tooltip.Hovered(value.ToString("N0"));
        }
    }

    private void DrawProgressCell(MaterialEntry entry, bool satisfied, float height)
    {
        var ratio = entry.Needed > 0 ? (float)entry.EffectiveAvailable / entry.Needed : 1f;
        var progress = Math.Clamp(ratio, 0f, 1f);
        var text = $"{(_matsOvercapPercent ? ratio : progress) * 100f:F0}%";
        PillProgress.Draw(progress, text, satisfied ? M3.Scheme.Success : M3.Scheme.Error, height);
    }

    private static bool DrawItemContextMenu(MaterialEntry entry,
        IReadOnlyList<VendorBuyListManager.VendorTargetRequest>? vendorTargets)
    {
        using var menu = M3Menu.BeginContext("##material_menu");
        if (!menu.IsOpen)
        {
            return false;
        }

        if (M3Menu.Item("##material_link", "Create link", FontAwesomeIcon.Link, tooltip: "Print the item's link in chat"))
        {
            Communicator.Print(SeString.CreateItemLink(entry.ItemId));
        }

        if (M3Menu.Item("##material_marketboard", "Search marketboard", FontAwesomeIcon.ChartLine))
        {
            GatherBuddy.MarketboardService?.QueueLookup(entry.ItemId, entry.Name, entry.IconId);
            GatherBuddy.VulcanWindow?.OpenToMarketboardItem(entry.ItemId);
        }

        var openMobDropPopup = entry.DropInfo.HasData
            && M3Menu.Item("##material_mob_drops", "View mob drops", FontAwesomeIcon.Skull);

        DrawVendorBuyListMenu(entry, vendorTargets);
        return openMobDropPopup;
    }

    private static void DrawVendorBuyListMenu(MaterialEntry entry, IReadOnlyList<VendorBuyListManager.VendorTargetRequest>? vendorTargets)
    {
        if (GatherBuddy.VendorBuyListManager == null)
        {
            return;
        }

        var hasSingleTarget = TryCreateVendorBuyListTarget(entry, out var singleTarget);
        var hasBatchTargets = vendorTargets is { Count: > 1 };
        if (!hasSingleTarget && !hasBatchTargets)
        {
            return;
        }

        M3Menu.Divider();
        M3Menu.Heading("Vendor buy lists");
        if (hasSingleTarget)
        {
            DrawVendorBuyListExistingListMenu("##material_add_existing", "Add to existing list", [singleTarget]);
            if (M3Menu.Item("##material_new_list", "Create new list", FontAwesomeIcon.Plus))
            {
                OpenCreateVendorBuyListPopup([singleTarget]);
            }
        }

        if (hasBatchTargets)
        {
            DrawVendorBuyListExistingListMenu("##material_add_all_existing", "Add all missing to existing list", vendorTargets!);
            if (M3Menu.Item("##material_new_list_all", "Create new list with all missing", FontAwesomeIcon.Plus,
                    tooltip: "Every missing item in this panel that a vendor sells"))
            {
                OpenCreateVendorBuyListPopup(vendorTargets!);
            }
        }
    }

    private static void DrawVendorBuyListExistingListMenu(string id, string label, IReadOnlyList<VendorBuyListManager.VendorTargetRequest> targets)
    {
        var buyListManager = GatherBuddy.VendorBuyListManager;
        if (buyListManager == null)
        {
            return;
        }

        // M3Menu.BeginSub pops the parent's ID after switching to the submenu window.
        using var sub = ImRaii.Menu($"{label}{id}", VendorBuyListManager.Lists.Count > 0);
        if (!sub)
        {
            return;
        }

        foreach (var list in VendorBuyListManager.GetListsByCreation(true))
        {
            if (M3Menu.Item($"##vendor_list_{list.Id}", list.Name))
            {
                AddTargetsToVendorBuyList(list.Id, list.Name, targets);
            }
        }
    }

    private static void AddTargetsToVendorBuyList(Guid listId, string listName, IReadOnlyList<VendorBuyListManager.VendorTargetRequest> targets)
    {
        var buyListManager = GatherBuddy.VendorBuyListManager;
        if (buyListManager == null)
        {
            return;
        }

        var addedCount = buyListManager.TrySetTargets(listId, targets, selectList: true, openWindow: true, announce: true);
        if (addedCount == 0)
        {
            GatherBuddy.Log.Debug($"[CraftingMaterialsWindow] Unable to add {targets.Count:N0} vendor target(s) to vendor buy list '{listName}'.");
        }
    }

    private static void OpenCreateVendorBuyListPopup(IReadOnlyList<VendorBuyListManager.VendorTargetRequest> targets)
    {
        var vendorBuyListWindow = GatherBuddy.VendorBuyListWindow;
        if (vendorBuyListWindow == null)
        {
            GatherBuddy.Log.Warning("[CraftingMaterialsWindow] Unable to open Create Vendor List popup: vendor buy list window unavailable.");
            return;
        }

        if (!vendorBuyListWindow.OpenCreateListPopup(targets))
        {
            GatherBuddy.Log.Debug($"[CraftingMaterialsWindow] Unable to create a new vendor buy list for {targets.Count:N0} vendor target(s).");
        }
    }

    private static List<VendorBuyListManager.VendorTargetRequest> BuildVendorBuyListTargets(IEnumerable<MaterialEntry> entries)
    {
        var targets = new List<VendorBuyListManager.VendorTargetRequest>();
        var targetIndexes = new Dictionary<uint, int>();
        foreach (var entry in entries)
        {
            if (!TryCreateVendorBuyListTarget(entry, out var target) || target.ItemId == 0 || target.TargetQuantity == 0)
            {
                continue;
            }

            if (!targetIndexes.TryGetValue(target.ItemId, out var targetIndex))
            {
                targetIndexes.Add(target.ItemId, targets.Count);
                targets.Add(target);
            }
            else if (target.TargetQuantity > targets[targetIndex].TargetQuantity)
            {
                targets[targetIndex] = target;
            }
        }

        return targets;
    }

    private static bool TryCreateVendorBuyListTarget(MaterialEntry entry, out VendorBuyListManager.VendorTargetRequest target)
    {
        target = default;
        var buyListManager = GatherBuddy.VendorBuyListManager;
        if (entry.AcquisitionMethod?.Kind == MaterialAcquisitionMethodKind.Reduce
            || buyListManager == null || !VendorBuyListManager.CanAddSupportedItem(entry.ItemId))
        {
            return false;
        }

        var missingQuantity = entry.Needed - entry.EffectiveAvailable;
        if (missingQuantity <= 0)
        {
            return false;
        }

        var currentCount = (uint)Math.Max(0, VendorBuyListManager.GetCurrentInventoryAndArmoryCount(entry.ItemId));
        target = new VendorBuyListManager.VendorTargetRequest(entry.ItemId, currentCount + (uint)missingQuantity);
        return true;
    }

    private List<CurrencyTotal> ComputeCurrencyTotals(IReadOnlyList<MaterialEntry> entries, bool preferBicolorDefault, bool ignoreOwned)
    {
        var totals = new Dictionary<uint, (long Amount, string Name, ushort IconId)>();
        foreach (var entry in entries)
        {
            // Hunted and reduced materials are never bought, so they add no currency cost.
            if (entry.AcquisitionMethod?.Kind is MaterialAcquisitionMethodKind.Hunt or MaterialAcquisitionMethodKind.Reduce)
                continue;

            var quantity = ignoreOwned
                ? entry.Needed
                : entry.Needed - entry.EffectiveAvailable;
            if (quantity <= 0)
            {
                continue;
            }

            var selectedCurrencyId = GetSelectedCurrencyItemId(entry, preferBicolorDefault);
            if (selectedCurrencyId == 0)
            {
                continue;
            }

            var option = entry.CurrencyOptions[IndexOfCurrencyOption(entry.CurrencyOptions, selectedCurrencyId)];
            // The display fallback can find a gemstone exchange even when the list cannot use it.
            if (option.Group == VendorCurrencyGroup.BicolorGemstones
                && entry.PurchaseCandidate?.Currencies.Contains(VendorCurrencyGroup.BicolorGemstones) != true)
                continue;

            var totalCost = (long)option.CostPerItem * quantity;
            if (totals.TryGetValue(option.CurrencyItemId, out var existing))
            {
                totals[option.CurrencyItemId] = (existing.Amount + totalCost, existing.Name, existing.IconId);
            }
            else
            {
                totals[option.CurrencyItemId] = (totalCost, option.Name, option.IconId);
            }
        }
        var sortedTotals = new List<(CurrencyTotal Total, int Index)>(totals.Count);
        foreach (var (currencyItemId, total) in totals)
        {
            sortedTotals.Add((new CurrencyTotal(currencyItemId, total.Amount, total.Name, total.IconId), sortedTotals.Count));
        }

        sortedTotals.Sort(static (lhs, rhs) =>
        {
            var order = rhs.Total.Amount.CompareTo(lhs.Total.Amount);
            return order != 0 ? order : lhs.Index.CompareTo(rhs.Index);
        });
        return sortedTotals.ConvertAll(static entry => entry.Total);
    }

    private static ushort ResolveCurrencyIconId(uint currencyItemId)
    {
        var sheet = Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Item>();
        if (sheet != null && sheet.TryGetRow(currencyItemId, out var item))
        {
            return (ushort)item.Icon;
        }

        return 0;
    }

    private static List<CurrencyPill> LayoutCurrencyPills(
        IReadOnlyList<CurrencyTotal> totals, float width, out float height)
    {
        height = 0f;
        if (totals.Count == 0) return [];

        var pills = new List<CurrencyPill>(totals.Count);
        var x = 0f;
        var y = 0f;
        var rowHeight = 0f;
        var spacing = M3.Space1;
        foreach (var total in totals)
        {
            var label = total.Amount.ToString("N0");
            var size = CurrencyPillSize(label, total.IconId != 0);

            if (x > 0f && x + size.X > width)
            {
                x = 0f;
                y += rowHeight + spacing;
                rowHeight = 0f;
            }

            pills.Add(new CurrencyPill(total, label, new Vector2(x, y), size));
            x += size.X + spacing;
            rowHeight = MathF.Max(rowHeight, size.Y);
        }

        height = y + rowHeight + M3.Scale + M3.Space2;
        return pills;
    }

    private static Vector2 CurrencyPillSize(string label, bool hasIcon)
    {
        var scale = M3.Scale;
        var height = M3.FitText(24f, 3f);
        var width = ImGui.CalcTextSize(label).X + 18f * scale;
        if (hasIcon)
        {
            width += height - 6f * scale + 6f * scale;
        }

        return new Vector2(width, height);
    }

    private static void DrawCurrencyPill(CurrencyTotal total, string label, Vector2 size)
    {
        var s = M3.Scheme;
        var scale = M3.Scale;
        ImGui.Dummy(size);
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var rounding = size.Y * 0.5f;
        drawList.AddRectFilled(min, max, M3.U32(s.SurfaceContainerHighest, 0.7f), rounding);
        drawList.AddRect(min, max, M3.U32(s.OutlineVariant, 0.6f), rounding, ImDrawFlags.None, 1f * scale);

        var x = min.X + 8f * scale;
        if (total.IconId != 0)
        {
            var iconSize = size.Y - 6f * scale;
            x = min.X + 4f * scale;
            var wrap = M3ActionIcon.GameIcon(total.IconId);
            if (wrap != null)
            {
                M3Draw.Texture(drawList, wrap, new Vector2(x, min.Y + 3f * scale), iconSize);
            }

            x += iconSize + 6f * scale;
        }

        var textSize = ImGui.CalcTextSize(label);
        drawList.AddText(new Vector2(x, min.Y + (size.Y - textSize.Y) * 0.5f), M3.TextU32(s.OnSurface), label);

        if (!string.IsNullOrEmpty(total.Name) && ImGui.IsItemHovered())
        {
            M3Tooltip.Show(total.Name);
        }
    }

    private void DrawAcquisitionMethod(MaterialEntry entry)
    {
        if (entry.IsPrecraft)
        {
            ImGui.TextDisabled("—");
            return;
        }
        var rawItemId = AutoGather.Helpers.Diadem.ApprovedToRawItemIds.GetValueOrDefault(entry.ItemId, entry.ItemId);
        var canGather = !entry.IsPrecraft && (GatherBuddy.GameData.Gatherables.ContainsKey(rawItemId)
            || GatherBuddy.GameData.Fishes.ContainsKey(rawItemId));
        var selected = entry.AcquisitionMethod ?? MaterialAcquisitionMethod.Auto;
        var context = _editor?.GetMaterialPurchaseDisplayContext();
        var isActiveRun = context?.RunId.HasValue == true;
        var purchasePolicy = context?.Policy;
        var currencyOptions = entry.CurrencyOptions.Where(option => purchasePolicy?.Enabled == true
            && purchasePolicy.Allows(option.Group, option.CurrencyItemId)
            && purchasePolicy.GetMaximumSpendPerRun(option.CurrencyItemId) != 0).ToArray();
        var isMobDrop = entry.IsAcquisitionMaterial && CraftingAcquisitionPort.IsMobDrop(entry.ItemId, canGather);
        var run = _folderPlan ?? (isActiveRun ? _editor?.GetActiveExecutionPlan() : null);
        var canHunt = isMobDrop && _editor != null && run?.InventoryOnly != true
            && CanOfferHunter(entry, ResolveMobHuntSettings(run, _editor)) && MobHuntService.Available;
        var reductionSources = entry.IsAcquisitionMaterial && !canGather ? ReductionSources.For(entry.ItemId) : [];
        var reduceOffered = reductionSources.Count > 0 && run?.InventoryOnly != true;
        var reduceLocked = reduceOffered && !ReductionSources.Unlocked;
        var canReduce = reduceOffered && !reduceLocked;
        var reduceTooltip = reduceLocked
            ? $"Aetherial reduction isn't unlocked on this character yet (quest {ReductionSources.UnlockQuest})."
            : canReduce
            ? $"Reduce: gather collectable {string.Join(" or ", reductionSources.Select(ItemName))} with Miner or Botanist, then reduce only those. Scrips are skipped; with timed-node Market Board fallback on, it's bought when no source window opens within the wait time."
            : "The saved Reduce choice is unavailable: this item has no collectable mining or botany reduction source.";
        var selectedCurrency = entry.CurrencyOptions.FirstOrDefault(option => option.CurrencyItemId == selected.CurrencyItemId);
        var selectedCurrencyAvailable = selected.Kind != MaterialAcquisitionMethodKind.Currency
            || currencyOptions.Any(option => option.CurrencyItemId == selected.CurrencyItemId);
        var blockedCurrency = selected.Kind == MaterialAcquisitionMethodKind.Currency
            && selectedCurrency.CurrencyItemId != 0 && !selectedCurrencyAvailable;
        var staleChoice = selected.Kind == MaterialAcquisitionMethodKind.Gather && !canGather
            || selected.Kind == MaterialAcquisitionMethodKind.Currency && !selectedCurrencyAvailable && !entry.PurchaseDataPending
            || selected.Kind == MaterialAcquisitionMethodKind.Hunt && !canHunt
            || selected.Kind == MaterialAcquisitionMethodKind.Reduce && !canReduce;
        var methodCount = currencyOptions.Length + (canGather ? 1 : 0);
        var needsPicker = methodCount > 1 || selected.Kind != MaterialAcquisitionMethodKind.Auto
            || canHunt || reduceOffered || isMobDrop && currencyOptions.Length > 0;
        var huntTooltip = canHunt
            ? "Hunt only: use WahTools Hunter, up to 999 kills. No vendor or Market Board fallback."
            : "The saved Hunt choice is unavailable. Check the list's mob hunting settings, the item’s drop data, and WahTools Hunter.";
        var label = selected.Kind switch
        {
            MaterialAcquisitionMethodKind.Gather => "Gather",
            MaterialAcquisitionMethodKind.Hunt => canHunt ? "Hunt" : "Hunt !",
            MaterialAcquisitionMethodKind.Reduce => canReduce ? "Reduce" : "Reduce !",
            MaterialAcquisitionMethodKind.Currency when selectedCurrencyAvailable
                => CompactCurrencyName(selectedCurrency.Group),
            MaterialAcquisitionMethodKind.Currency when blockedCurrency => "Blocked",
            MaterialAcquisitionMethodKind.Currency => "Unsupported",
            _ => "Auto",
        };
        if (selected.Kind == MaterialAcquisitionMethodKind.Auto)
        {
            if (entry.PurchaseDataPending && methodCount <= 1)
                label = canGather ? "Gather*" : "Checking";
            else if (methodCount == 0)
                label = "Manual";
            else if (methodCount == 1)
                label = canGather ? "Gather" : CompactCurrencyName(currencyOptions[0].Group);
        }
        else if (selected.Kind == MaterialAcquisitionMethodKind.Currency && entry.PurchaseDataPending)
            label = "Checking";

        string? automaticSources = null;
        if (_editor != null && isMobDrop && selected.Kind == MaterialAcquisitionMethodKind.Auto)
        {
            if (run == null || run.MaterialAcquisitionMethods.GetValueOrDefault(entry.ItemId, MaterialAcquisitionMethod.Auto)
                    .Kind == MaterialAcquisitionMethodKind.Auto)
            {
                var display = GetMobDropAcquisitionDisplay(entry, run, _editor);
                label = display.Label;
                automaticSources = display.Tooltip;
            }
        }
        var selectionTooltip = blockedCurrency ? $"{selectedCurrency.Name} is blocked by the list's acquisition policy."
            : selected.Kind == MaterialAcquisitionMethodKind.Hunt ? huntTooltip
            : selected.Kind == MaterialAcquisitionMethodKind.Reduce ? reduceTooltip
            : isMobDrop && selected.Kind == MaterialAcquisitionMethodKind.Currency && selectedCurrencyAvailable
                ? $"Prefer {selectedCurrency.Name}: use only this currency. Hunter and Market Board are skipped." : null;

        if (!needsPicker || _folderPlan != null || _folderPreviewEditor != null)
        {
            var textWidth = ImGui.CalcTextSize(label).X;
            ImGui.SetCursorPosX(ImGui.GetCursorPosX()
                + MathF.Max(0f, (ImGui.GetContentRegionAvail().X - textWidth) * 0.5f));
            ImGui.TextUnformatted(label);
            if (ImGui.IsItemHovered())
            {
                if (automaticSources != null)
                    M3Tooltip.Show(automaticSources);
                else if (selectionTooltip != null)
                    M3Tooltip.Show(selectionTooltip);
                else if (entry.PurchaseDataPending && entry.CurrencyOptions.Count == 0)
                    M3Tooltip.Show("Checking supported vendor purchase methods.");
                else if (label == "Manual")
                    M3Tooltip.Show(entry.PurchaseCandidate?.Reason ?? "No supported automatic acquisition method.");
                else if (selected.Kind == MaterialAcquisitionMethodKind.Currency && selectedCurrencyAvailable)
                    M3Tooltip.Show($"Prefer {selectedCurrency.Name}: buy with this currency, then gather the remainder. No other currency will be used.");
                else if (canGather)
                    M3Tooltip.Show("Gather is the only supported automatic acquisition method.");
                else if (currencyOptions.Length == 1)
                    M3Tooltip.Show($"Only eligible purchase method: {currencyOptions[0].Name}.");
            }
            return;
        }

        var availableWidth = ImGui.GetContentRegionAvail().X;
        var comboWidth = MathF.Min(availableWidth, ImGui.CalcTextSize(label).X + VulcanUiScaling.Scaled(38f));
        ImGui.SetCursorPosX(ImGui.GetCursorPosX() + MathF.Max(0f, (availableWidth - comboWidth) * 0.5f));
        ImGui.SetNextItemWidth(comboWidth);
        ImGui.PushStyleVar(ImGuiStyleVar.FramePadding,
            new Vector2(VulcanUiScaling.Scaled(14f), ImGui.GetStyle().FramePadding.Y));
        var comboOpen = ImGui.BeginCombo($"##acquisition_method_{entry.ItemId}", label);
        ImGui.PopStyleVar();
        if (!comboOpen)
        {
            if (automaticSources != null && ImGui.IsItemHovered())
                ImGui.SetTooltip(automaticSources);
            else if (selectionTooltip != null && ImGui.IsItemHovered())
                ImGui.SetTooltip(selectionTooltip);
            else if (isActiveRun && ImGui.IsItemHovered())
                ImGui.SetTooltip("Saved for the next run. The active run uses its captured acquisition settings.");
            else if (ImGui.IsItemHovered())
                ImGui.SetTooltip(selected.Kind switch
                {
                    MaterialAcquisitionMethodKind.Gather => "Gather only; automatic purchasing is skipped.",
                    MaterialAcquisitionMethodKind.Currency when selectedCurrencyAvailable
                        => $"Prefer {selectedCurrency.Name}: buy what policy allows, then gather the remainder. No other currency will be used.",
                    _ => "Auto: use configured currency priority, then gather the remainder.",
                });
            return;
        }

        if (staleChoice)
        {
            ImGui.TextDisabled(selectionTooltip ?? "Saved choice is no longer supported.");
            if (ImGui.Selectable("Reset to Auto"))
                _editor?.SetMaterialAcquisitionMethod(entry.ItemId, MaterialAcquisitionMethod.Auto);
            ImGui.Separator();
        }
        if (ImGui.Selectable("Auto", selected.Kind == MaterialAcquisitionMethodKind.Auto))
            _editor?.SetMaterialAcquisitionMethod(entry.ItemId, MaterialAcquisitionMethod.Auto);
        if (canGather && ImGui.Selectable("Gather", selected.Kind == MaterialAcquisitionMethodKind.Gather))
            _editor?.SetMaterialAcquisitionMethod(entry.ItemId, MaterialAcquisitionMethod.Gather);
        foreach (var currency in currencyOptions)
        {
            var isSelected = selected.Kind == MaterialAcquisitionMethodKind.Currency
                && selected.CurrencyItemId == currency.CurrencyItemId;
            var optionLabel = canGather || isMobDrop ? $"Prefer {currency.Name}" : $"Buy with {currency.Name}";
            if (ImGui.Selectable(optionLabel, isSelected))
                _editor?.SetMaterialAcquisitionMethod(entry.ItemId, MaterialAcquisitionMethod.BuyWith(currency.CurrencyItemId));
            if (isMobDrop && ImGui.IsItemHovered())
                M3Tooltip.Show("Use only this currency. Hunter and Market Board are skipped.");
        }
        if (reduceOffered)
        {
            ImGui.BeginDisabled(reduceLocked);
            if (ImGui.Selectable("Reduce", selected.Kind == MaterialAcquisitionMethodKind.Reduce) && canReduce)
                _editor?.SetMaterialAcquisitionMethod(entry.ItemId, MaterialAcquisitionMethod.Reduce);
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
                M3Tooltip.Show(reduceTooltip);
        }
        if (canHunt)
        {
            if (ImGui.Selectable("Hunt", selected.Kind == MaterialAcquisitionMethodKind.Hunt))
                _editor?.SetMaterialAcquisitionMethod(entry.ItemId, MaterialAcquisitionMethod.Hunt);
            if (ImGui.IsItemHovered())
                M3Tooltip.Show(huntTooltip);
        }
        ImGui.EndCombo();
        if (isActiveRun && ImGui.IsItemHovered())
            ImGui.SetTooltip("Saved for the next run. The active run uses its captured acquisition settings.");
    }

    private static MobHuntSettings ResolveMobHuntSettings(CraftingExecutionPlan? run, CraftingListEditor editor)
    {
        var list = editor.PlanningList;
        return run?.MobHunting
            ?? MobHuntSettings.Resolve(list.VendorPurchases.Mode, GatherBuddy.Config.MobHunting, list.CustomMobHunting);
    }

    private static bool CanOfferHunter(MaterialEntry entry, MobHuntSettings settings)
    {
        var demand = entry.MissingHuntDemand.Total > 0 ? entry.MissingHuntDemand : entry.HuntDemand;
        return settings.Enabled && demand.Total > demand.RequiredHQ
            && entry.DropInfo.Mobs.Any(CraftingAcquisitionPort.HasHuntZone);
    }

    private static (string Label, string Tooltip) GetMobDropAcquisitionDisplay(
        MaterialEntry entry, CraftingExecutionPlan? run, CraftingListEditor editor)
    {
        if (run?.InventoryOnly == true)
            return ("Manual", "Craft Only uses available inventory; automatic acquisition is skipped.");

        var list = editor.PlanningList;
        var huntSettings = ResolveMobHuntSettings(run, editor);
        var marketSettings = run?.MarketboardPurchases ?? CraftingExecutionPlan.ResolveMarketboardSettings(list);
        var demand = entry.MissingHuntDemand.Total > 0 ? entry.MissingHuntDemand : entry.HuntDemand;
        var canUseNq = demand.Total > demand.RequiredHQ;
        var huntConfigured = CanOfferHunter(entry, huntSettings);
        var canHunt = huntConfigured && MobHuntService.Available;
        var hunterUnavailable = huntConfigured && !canHunt ? " WahTools Hunter IPC is unavailable." : "";
        var canBuyMarket = demand.Total > 0 && marketSettings.Enabled
            && (marketSettings.AllowNonGilVendorFallback
                || VendorShopResolver.IsInitialized && !VendorShopResolver.HasNonGilVendorRoute(entry.ItemId))
            && GatherBuddy.MarketboardService?.GetItem(entry.ItemId) is { } marketItem
            && (demand.RequiredHQ == 0 || marketItem.CanBeHq);
        IReadOnlyList<VendorCurrencyGroup> vendorGroups = canUseNq && entry.PurchaseCandidate is { IsCandidate: true } candidate
            ? candidate.Currencies
            : [];
        IReadOnlyList<MobDropSource> priority = huntSettings.Enabled ? huntSettings.Priority
            : [MobDropSource.BicolorGemstones, MobDropSource.MarketBoard];
        var deferGemstones = priority[0] != MobDropSource.BicolorGemstones;
        var sources = new List<(string Label, string Name)>();
        foreach (var group in vendorGroups)
        {
            if (group == VendorCurrencyGroup.BicolorGemstones && deferGemstones) continue;
            sources.Add((CompactCurrencyName(group), group == VendorCurrencyGroup.BicolorGemstones
                ? "Bicolor Gemstone exchange" : CompactCurrencyName(group) + " vendor"));
        }
        foreach (var source in priority)
        {
            switch (source)
            {
                case MobDropSource.BicolorGemstones when deferGemstones && vendorGroups.Contains(VendorCurrencyGroup.BicolorGemstones):
                    sources.Add((CompactCurrencyName(VendorCurrencyGroup.BicolorGemstones), "Bicolor Gemstone exchange"));
                    break;
                case MobDropSource.Hunter when canHunt:
                    sources.Add(("Hunt", "WahTools Hunter"));
                    break;
                case MobDropSource.MarketBoard when canBuyMarket:
                    sources.Add(("Market Board", "Market Board"));
                    break;
            }
        }

        if (sources.Count == 0)
        {
            var pending = entry.PurchaseCandidate?.Kind == MaterialPurchaseCandidateKind.PendingData;
            var reason = entry.PurchaseCandidate?.Reason ?? "No eligible automatic source.";
            return (pending ? "Checking" : "Manual", reason + hunterUnavailable);
        }
        var order = string.Join(" → ", sources.Select(source => source.Name));
        var tooltip = $"Automatic sources: {order}. Availability is checked when acquisition runs.";
        if (entry.PurchaseCandidate?.Kind == MaterialPurchaseCandidateKind.PendingData)
            tooltip += " Vendor data is still pending.";
        return (sources.Count == 1 ? sources[0].Label : "Auto", tooltip + hunterUnavailable);
    }

    private static string ItemName(uint itemId)
        => GatherBuddy.GameData.Gatherables.TryGetValue(itemId, out var gatherable)
            ? gatherable.Name[GatherBuddy.Language]
            : $"item {itemId}";

    private static string CompactCurrencyName(VendorCurrencyGroup group) => group switch
    {
        VendorCurrencyGroup.Gil => "Gil",
        VendorCurrencyGroup.GrandCompanySeals => "Seals",
        VendorCurrencyGroup.BicolorGemstones => "Bicolor",
        VendorCurrencyGroup.Scrips => "Scrips",
        VendorCurrencyGroup.Tomestones => "Tomes",
        _ => group.ToString(),
    };

    private static string BuildMobDropTooltip(MobDropItemInfo dropInfo)
    {
        const int MaxMobsShown = 6;
        var lines = new List<string>(MaxMobsShown + 3)
        {
            $"Drops from {BuildMobDropSummaryText(dropInfo)}.",
        };
        for (var i = 0; i < dropInfo.Mobs.Count && i < MaxMobsShown; i++)
        {
            var mob = dropInfo.Mobs[i];
            var mobDisplayName = NormalizeMobDisplayName(mob.MobName);
            var zoneSummary = mob.ZoneCount == 1
                ? mob.Zones[0].ZoneName
                : $"{mob.ZoneCount} {Pluralize("zone", mob.ZoneCount)}";
            lines.Add($"{mobDisplayName} — {zoneSummary} · {mob.ClusterCount} {Pluralize("area", mob.ClusterCount)}");
        }

        if (dropInfo.MobCount > MaxMobsShown)
        {
            var remainingMobCount = dropInfo.MobCount - MaxMobsShown;
            lines.Add($"...and {remainingMobCount} more {Pluralize("mob", remainingMobCount)}");
        }

        lines.Add("Click for map flags and teleports.");
        return string.Join('\n', lines);
    }

    private void DrawMobDropPopup(MaterialEntry entry, string popupId)
    {
        var width = VulcanUiScaling.Scaled(440f);
        ImGui.SetNextWindowSizeConstraints(new Vector2(width, 0f), new Vector2(width, VulcanUiScaling.Scaled(480f)));
        var padding = ImRaii.PushStyle(ImGuiStyleVar.WindowPadding, new Vector2(14f, 12f) * M3.PaddingScale);
        var background = ImRaii.PushColor(ImGuiCol.PopupBg, M3.Scheme.SurfaceContainer);
        var open = ImGui.BeginPopup(popupId);
        background.Dispose();
        padding.Dispose();
        if (!open)
        {
            return;
        }

        try
        {
            DrawMobDropPopupContents(entry);
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private void DrawMobDropPopupContents(MaterialEntry entry)
    {
        var scale = M3.Scale;
        using (ImRaii.PushFont(M3.TitleMedium))
        {
            ImGui.TextUnformatted($"Drops for {entry.Name}");
        }

        M3Text.Draw(BuildMobDropSummaryText(entry.DropInfo), M3TextStyle.Muted);
        if (GatherBuddy.MobHunt.Active || !string.IsNullOrEmpty(GatherBuddy.MobHunt.Status))
            M3Text.Draw(GatherBuddy.MobHunt.Status, M3TextStyle.Muted, true);
        if (GatherBuddy.MobHunt.Owner == Guid.Empty && M3Widgets.Button("Stop hunt", "Stop hunt after combat"))
            GatherBuddy.MobHunt.RequestStop(Guid.Empty);
        M3Widgets.Divider(4f);

        var zoneGroups = new List<(uint TerritoryTypeId, string ZoneName, List<(MobDropMobInfo Mob, MobDropZoneInfo Zone)> Entries, int Index)>();
        var zoneIndexes = new Dictionary<(uint, string), int>();
        foreach (var mob in entry.DropInfo.Mobs)
        {
            foreach (var zone in mob.Zones)
            {
                if (!zoneIndexes.TryGetValue((zone.TerritoryTypeId, zone.ZoneName), out var zoneIndex))
                {
                    zoneIndex = zoneGroups.Count;
                    zoneIndexes.Add((zone.TerritoryTypeId, zone.ZoneName), zoneIndex);
                    zoneGroups.Add((zone.TerritoryTypeId, zone.ZoneName, [], zoneIndex));
                }

                zoneGroups[zoneIndex].Entries.Add((mob, zone));
            }
        }

        zoneGroups.Sort(static (lhs, rhs) =>
        {
            var order = StringComparer.OrdinalIgnoreCase.Compare(lhs.ZoneName, rhs.ZoneName);
            return order != 0 ? order : lhs.Index.CompareTo(rhs.Index);
        });
        var isAppearing = ImGui.IsWindowAppearing();
        var defaultZoneOpen = entry.DropInfo.ZoneCount == 1;
        var buttonSize = MathF.Max(ImGui.GetFrameHeight(), 26f * scale);
        var flagTint = SourceColor(HueMapMarker);
        var teleportTint = SourceColor(HueTeleport);
        var zoneTint = SourceColor(HueDrop);
        var childIndent = 26f * scale;

        for (var i = 0; i < zoneGroups.Count; i++)
        {
            var zoneGroup = zoneGroups[i];
            var sortedZoneEntries = new List<(string MobName, (MobDropMobInfo Mob, MobDropZoneInfo Zone) Entry, int Index)>(zoneGroup.Entries.Count);
            for (var entryIndex = 0; entryIndex < zoneGroup.Entries.Count; entryIndex++)
            {
                var zoneEntry = zoneGroup.Entries[entryIndex];
                sortedZoneEntries.Add((NormalizeMobDisplayName(zoneEntry.Mob.MobName), zoneEntry, entryIndex));
            }

            sortedZoneEntries.Sort(static (lhs, rhs) =>
            {
                var order = StringComparer.OrdinalIgnoreCase.Compare(lhs.MobName, rhs.MobName);
                return order != 0 ? order : lhs.Index.CompareTo(rhs.Index);
            });
            var zoneEntries = sortedZoneEntries.ConvertAll(static sorted => sorted.Entry);
            var zoneStateId = $"{entry.ItemId}_{(entry.IsPrecraft ? 1 : 0)}_{zoneGroup.TerritoryTypeId}_{i}";
            if (isAppearing && defaultZoneOpen)
            {
                MobDropZoneOpenStates[zoneStateId] = true;
            }

            var zoneOpen = MobDropZoneOpenStates.TryGetValue(zoneStateId, out var known) ? known : defaultZoneOpen;

            using var zoneId = ImRaii.PushId(i);
            var buttonsWidth = buttonSize * 2f;
            var headerWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X - buttonsWidth - M3.Space1);
            var mobCount = $"{zoneEntries.Count} {Pluralize("mob", zoneEntries.Count)}";
            if (DrawZoneHeader("##zone", zoneGroup.ZoneName, mobCount, zoneOpen, zoneTint, new Vector2(headerWidth, buttonSize)))
            {
                zoneOpen = !zoneOpen;
            }

            MobDropZoneOpenStates[zoneStateId] = zoneOpen;

            ImGui.SameLine(0, M3.Space1);
            var zonePrimaryCluster = GetZonePrimaryCluster(zoneEntries);
            if (zonePrimaryCluster.HasValue)
            {
                DrawMobDropFlagButton(zonePrimaryCluster.Value.Cluster, zonePrimaryCluster.Value.MobName, "##flag_zone",
                    "Place a map marker near the center of this zone's mob locations.",
                    "No zone-level coordinates are available for this zone.", flagTint, buttonSize);
                ImGui.SameLine(0, 0);
                DrawMobDropTeleportButton(zonePrimaryCluster.Value.Cluster, zonePrimaryCluster.Value.MobName, "##teleport_zone",
                    "Teleport to the nearest aetheryte for this zone and place a map marker there.",
                    "No teleport target available for this zone.", teleportTint, buttonSize);
            }
            else
            {
                M3Widgets.IconButton("##flag_zone", FontAwesomeIcon.MapMarkerAlt, "No zone-level coordinates are available for this zone.",
                    diameter: buttonSize, enabled: false);
                ImGui.SameLine(0, 0);
                M3Widgets.IconButton("##teleport_zone", FontAwesomeIcon.Running, "No teleport target available for this zone.",
                    diameter: buttonSize, enabled: false);
            }

            if (zoneOpen)
            {
                ImGui.Indent(childIndent);
                for (var zoneEntryIndex = 0; zoneEntryIndex < zoneEntries.Count; zoneEntryIndex++)
                {
                    var (mob, zone) = zoneEntries[zoneEntryIndex];
                    var mobDisplayName = NormalizeMobDisplayName(mob.MobName);

                    using var mobId = ImRaii.PushId($"{mob.BNpcNameId}_{zone.TerritoryTypeId}");
                    ImGui.Dummy(new Vector2(0f, 2f * scale));
                    ImGui.TextUnformatted(mobDisplayName);
                    DrawManualMobHunt(entry, mob);

                    for (var clusterIndex = 0; clusterIndex < zone.Clusters.Count; clusterIndex++)
                    {
                        var cluster = zone.Clusters[clusterIndex];
                        using var clusterId = ImRaii.PushId(clusterIndex);

                        DrawMobDropFlagButton(cluster, mobDisplayName, "##flag",
                            "Place a map marker for this location.",
                            "No coordinates available for this location.", flagTint, buttonSize);
                        ImGui.SameLine(0, 0);
                        DrawMobDropTeleportButton(cluster, mobDisplayName, "##teleport",
                            "Teleport to the nearest aetheryte for this location and place a map marker there.",
                            "No teleport target available for this location.", teleportTint, buttonSize);
                        ImGui.SameLine(0, M3.Space2);
                        ImGui.SetCursorPosY(ImGui.GetCursorPosY() + (buttonSize - ImGui.GetTextLineHeight()) * 0.5f);
                        M3Text.Draw(BuildMobDropClusterText(cluster), cluster.HasCoordinates ? M3TextStyle.Muted : M3TextStyle.Faint);
                    }
                }

                ImGui.Unindent(childIndent);
            }

            if (i < zoneGroups.Count - 1)
            {
                M3Widgets.Divider(4f);
            }
        }
    }

    private void DrawManualMobHunt(MaterialEntry entry, MobDropMobInfo mob)
    {
        if (entry.HuntDemand.Total <= entry.HuntDemand.RequiredHQ) return;
        if (M3Widgets.Button("##hunt_material", "Hunt with WahTools",
                enabled: MobHuntService.Available && !GatherBuddy.MobHunt.Active,
                tooltip: "Use Hunter to gather the live shortage, capped at 999 kills. Hunter chooses the zone."))
            ImGui.OpenPopup("##confirm_hunt_material");
        if (!ImGui.BeginPopup("##confirm_hunt_material")) return;
        try
        {
            var missing = GetManualHuntShortage(entry);
            M3Text.Draw($"Hunt {mob.MobName} for {Math.Max(0, missing)} × {entry.Name} (up to {MobHuntRun.KillCap} kills).", M3TextStyle.Body, true);
            if (M3Widgets.Button("##confirm_hunt", "Start hunt", enabled: missing > 0)
                && GatherBuddy.MobHunt.TryStart(Guid.Empty, mob.BNpcNameId, entry.ItemId, entry.Name, missing, manual: true))
                ImGui.CloseCurrentPopup();
        }
        finally
        {
            ImGui.EndPopup();
        }
    }

    private int GetManualHuntShortage(MaterialEntry entry)
    {
        if (!CraftingQueueProcessor.TryCaptureCraftInventory([entry.ItemId], out var inventory)) return 0;
        var owned = inventory[entry.ItemId];
        owned = _folderPlan?.FolderInventory?.Available(entry.ItemId, owned) ?? owned;
        var retainer = entry.CountRetainersForHunt ? _editor?.GetRetainerSnapshot([entry.ItemId]) : null;
        var remaining = entry.HuntDemand.ConsumeSplit(
            owned.NQ + (retainer?.GetCountNQ(entry.ItemId) ?? 0),
            owned.HQ + (retainer?.GetCountHQ(entry.ItemId) ?? 0), out _, out _);
        return remaining.Total - remaining.RequiredHQ;
    }

    private static bool DrawZoneHeader(string id, string zoneName, string trailing, bool open, Vector4 tint, Vector2 size)
    {
        var s = M3.Scheme;
        var scale = M3.Scale;
        var pressed = ImGui.InvisibleButton(id, size);
        var hovered = ImGui.IsItemHovered();
        var held = ImGui.IsItemActive();
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();

        if (hovered || held)
        {
            drawList.AddRectFilled(min, max, M3.U32(s.OnSurface, held ? M3.StatePressed : M3.StateHover), M3.ShapeSmall);
            ImGui.SetMouseCursor(ImGuiMouseCursor.Hand);
        }

        var chevronSlot = 20f * scale;
        M3Draw.Chevron(drawList, new Vector2(min.X + chevronSlot * 0.5f + 2f * scale, (min.Y + max.Y) * 0.5f), open ? 1f : 0f,
            M3.Alpha(s.OnSurfaceVariant, hovered ? 1f : 0.8f), chevronSlot * 0.22f);

        var x = min.X + chevronSlot + 6f * scale;
        var iconSize = M3Draw.MeasureIcon(FontAwesomeIcon.Map);
        M3Draw.Icon(drawList, FontAwesomeIcon.Map, new Vector2(x, min.Y + (size.Y - iconSize.Y) * 0.5f), tint);
        x += iconSize.X + 8f * scale;

        var trailingSize = ImGui.CalcTextSize(trailing);
        var label = M3Navigation.Truncate(zoneName, MathF.Max(8f * scale, max.X - x - trailingSize.X - 16f * scale));
        var labelSize = ImGui.CalcTextSize(label);
        drawList.AddText(new Vector2(x, min.Y + (size.Y - labelSize.Y) * 0.5f), M3.TextU32(s.OnSurface), label);
        drawList.AddText(new Vector2(max.X - 8f * scale - trailingSize.X, min.Y + (size.Y - trailingSize.Y) * 0.5f),
            M3.TextU32(s.OnSurfaceVariant, 0.85f), trailing);

        if (hovered && label != zoneName)
        {
            M3Tooltip.Show(zoneName);
        }

        return pressed;
    }

    private static string BuildMobDropSummaryText(MobDropItemInfo dropInfo)
        => $"{dropInfo.MobCount} {Pluralize("mob", dropInfo.MobCount)} · {dropInfo.ZoneCount} {Pluralize("zone", dropInfo.ZoneCount)} · {dropInfo.ClusterCount} {Pluralize("area", dropInfo.ClusterCount)}";

    private static string BuildMobDropClusterText(MobDropClusterInfo cluster)
        => cluster.HasCoordinates
            ? $"{cluster.MapX:F1}, {cluster.MapY:F1}"
            : "No coordinates";

    private static (MobDropClusterInfo Cluster, string MobName)? GetZonePrimaryCluster(
        IReadOnlyList<(MobDropMobInfo Mob, MobDropZoneInfo Zone)> zoneEntries)
    {
        var candidates = new List<(MobDropClusterInfo Cluster, string MobName)>();
        foreach (var (mob, zone) in zoneEntries)
        {
            foreach (var cluster in zone.Clusters)
            {
                if (cluster.HasCoordinates)
                {
                    candidates.Add((cluster, NormalizeMobDisplayName(mob.MobName)));
                }
            }
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        if (candidates.Count == 1)
        {
            return candidates[0];
        }

        var bestCandidate = candidates[0];
        var bestScore = double.PositiveInfinity;
        for (var i = 0; i < candidates.Count; i++)
        {
            var score = 0d;
            for (var j = 0; j < candidates.Count; j++)
            {
                var weight = Math.Max(1, candidates[j].Cluster.SpawnPointCount);
                var deltaX = candidates[i].Cluster.MapX - candidates[j].Cluster.MapX;
                var deltaY = candidates[i].Cluster.MapY - candidates[j].Cluster.MapY;
                score += weight * (deltaX * deltaX + deltaY * deltaY);
            }

            if (score > bestScore)
            {
                continue;
            }

            if (Math.Abs(score - bestScore) < 0.0001d
             && candidates[i].Cluster.SpawnPointCount < bestCandidate.Cluster.SpawnPointCount)
            {
                continue;
            }

            bestScore = score;
            bestCandidate = candidates[i];
        }

        return bestCandidate;
    }

    private static string NormalizeMobDisplayName(string mobName)
    {
        if (string.IsNullOrWhiteSpace(mobName))
        {
            return mobName;
        }

        var chars = mobName.ToLowerInvariant().ToCharArray();
        var capitalizeNext = true;
        for (var i = 0; i < chars.Length; i++)
        {
            var c = chars[i];
            if (char.IsLetter(c))
            {
                if (capitalizeNext)
                {
                    chars[i] = char.ToUpperInvariant(c);
                }

                capitalizeNext = false;
                continue;
            }

            if (char.IsDigit(c))
            {
                capitalizeNext = false;
                continue;
            }

            capitalizeNext = c != '\'';
        }

        return new string(chars);
    }

    private static string Pluralize(string singular, int count)
        => count == 1 ? singular : $"{singular}s";

    private static void DrawMobDropFlagButton(MobDropClusterInfo cluster, string mobName, string id, string tooltip, string unavailableTooltip,
        Vector4 tint, float size)
    {
        if (!cluster.HasCoordinates)
        {
            M3Widgets.IconButton(id, FontAwesomeIcon.MapMarkerAlt, unavailableTooltip, diameter: size, enabled: false);
            return;
        }

        if (M3Widgets.IconButton(id, FontAwesomeIcon.MapMarkerAlt, tooltip, tint: tint, diameter: size))
        {
            PlaceMobDropFlag(cluster, mobName);
        }
    }

    private static void DrawMobDropTeleportButton(MobDropClusterInfo cluster, string mobName, string id, string tooltip, string unavailableTooltip,
        Vector4 tint, float size)
    {
        var aetheryte = ResolveMobDropAetheryte(cluster);
        if (aetheryte == null)
        {
            M3Widgets.IconButton(id, FontAwesomeIcon.Running, unavailableTooltip, diameter: size, enabled: false);
            return;
        }

        if (M3Widgets.IconButton(id, FontAwesomeIcon.Running, tooltip, tint: tint, diameter: size))
        {
            TeleportToMobDropAetheryte(cluster, mobName, aetheryte);
        }
    }

    private static global::GatherBuddy.Classes.Aetheryte? ResolveMobDropAetheryte(MobDropClusterInfo cluster)
    {
        if (!cluster.HasCoordinates || cluster.TerritoryTypeId == 0)
        {
            return null;
        }

        if (!GatherBuddy.GameData.Territories.TryGetValue(cluster.TerritoryTypeId, out var territory))
        {
            var territorySheet = Dalamud.GameData.GetExcelSheet<TerritoryType>();
            if (territorySheet == null || !territorySheet.TryGetRow(cluster.TerritoryTypeId, out var territoryRow))
            {
                return null;
            }

            territory = GatherBuddy.GameData.FindOrAddTerritory(territoryRow);
        }

        if (territory == null || territory.Aetherytes.Count == 0)
        {
            return null;
        }

        var mapX = (int)MathF.Round(cluster.MapX * 100f);
        var mapY = (int)MathF.Round(cluster.MapY * 100f);
        global::GatherBuddy.Classes.Aetheryte? closest = null;
        var closestDistance = 0;
        foreach (var aetheryte in territory.Aetherytes)
        {
            var distance = aetheryte.WorldDistance(territory.Id, mapX, mapY);
            if (closest == null || distance < closestDistance || distance == closestDistance && aetheryte.Id < closest.Id)
            {
                closest = aetheryte;
                closestDistance = distance;
            }
        }

        return closest;
    }

    private static void TeleportToMobDropAetheryte(MobDropClusterInfo cluster, string mobName, global::GatherBuddy.Classes.Aetheryte aetheryte)
    {
        try
        {
            PlaceMobDropFlag(cluster, mobName);
            Executor.TeleportToAetheryte(aetheryte);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Warning($"[CraftingMaterialsWindow] Failed to teleport for {mobName} area {cluster.AreaIndex}: {ex.Message}");
        }
    }

    private static void PlaceMobDropFlag(MobDropClusterInfo cluster, string mobName)
    {
        try
        {
            var payload = new MapLinkPayload(cluster.TerritoryTypeId, cluster.MapRowId, cluster.MapX, cluster.MapY);
            Dalamud.GameGui.OpenMapWithMapLink(payload);
        }
        catch (Exception ex)
        {
            GatherBuddy.Log.Warning($"[CraftingMaterialsWindow] Failed to place map flag for {mobName} area {cluster.AreaIndex}: {ex.Message}");
        }
    }

}
