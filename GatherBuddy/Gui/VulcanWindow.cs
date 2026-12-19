using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using GatherBuddy.Crafting;
using GatherBuddy.Marketboard;
using GatherBuddy.Plugin;
using GatherBuddy.RebornUI;
using GatherBuddy.Utility;
using Lumina.Excel.Sheets;
using RebornMaterial;
using System;
using System.Numerics;
using System.Threading.Tasks;
using Functions = GatherBuddy.Plugin.Functions;

namespace GatherBuddy.Gui;

public partial class VulcanWindow : M3ShellWindow, IDisposable
{
    public const string WindowId = "Vulcan - Crafting###VulcanWindow";

    private const string SectionCraft = "Craft";
    private const string SectionBuySell = "Buy and sell";
    private const string SectionSolvers = "Solvers";
    private const string SectionSettings = "Settings";
    private const string SectionTools = "Tools";

    private const string CraftingListsPageId = "crafting_lists";
    private const string RecipesPageId = "recipes";
    private const string VendorsPageId = "vendors";
    private const string MarketboardPageId = "marketboard";

    private static readonly Vector2 DefaultSize = new(1100f, 760f);
    private new static readonly WindowSizeConstraints DefaultConstraints = new()
    {
        MinimumSize = new Vector2(500f, 300f),
        MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
    };

    private static readonly M3WindowAction[] VulcanWindowActions =
    [
        new("##vulcan_open_gbr", MaterialUI.ProductIcon, $"Open {GatherBuddy.DisplayName}"),
        new("##vulcan_open_collectables", FontAwesomeIcon.BoxOpen, "Open the collectables turn-in and purchase window"),
        new("##vulcan_open_craft_status", FontAwesomeIcon.Tasks, "Reopen the Craft Status window for the active crafting queue"),
    ];

    private readonly Interface _mainWindow;
    private readonly SidebarCustomizer _sidebar = new("vulcan");

    // Shared state
    private CraftingListDefinition? _editingList = null;
    private CraftingListDefinition? _previewList = null;
    private string? _previewFolderPath = null;
    private CraftingListEditor? _listEditor = null;
    private bool _deferEditorDraw = false;
    private bool _craftingListsRequestFocus = false;
    private bool _recipesTabRequestFocus = false;
    private bool _vendorsTabRequestFocus = false;
    private uint? _pendingRecipeId = null;
    private uint? _pendingRecipeScrollId = null;
    private bool _openCreateListPopup = false;
    private bool _openCreateFolderPopup = false;


    // TeamCraft import state
    private string _teamCraftListName = string.Empty;
    private string _teamCraftFinalItems = string.Empty;
    private bool _teamCraftEphemeral = false;
    private string? _teamCraftImportError;
    private const string ArtisanPluginName = "Artisan";
    private const double ArtisanToggleTimeoutSeconds = 10.0;
    private bool? _pendingArtisanEnabledState = null;
    private DateTime _artisanToggleRequestedAt = DateTime.MinValue;
    private Task? _artisanToggleTask = null;

    private ArtisanChip _artisanChip;
    private readonly MarketboardPurchaseCapture _marketboardPurchaseCapture = new();

    // Debug tab state
    private uint _debugSelectedJobId = 8;
    private string? _debugLastTestResult;

    public CraftingListDefinition? CurrentCraftingList
        => _editingList;

    private readonly record struct ArtisanChip(string Label, FontAwesomeIcon Icon, bool Selected, bool Enabled, string Tooltip, bool Loaded);

    public VulcanWindow(Interface mainWindow)
        : base(WindowId, "vulcan", "Vulcan", "Vulcan", DefaultSize, DefaultConstraints)
    {
        _mainWindow = mainWindow;
        BuildPages();
        CraftingGameInterop.CraftFinished += OnCraftFinished;
    }

    private void BuildPages()
    {
        AddPage(_sidebar.Page(CraftingListsPageId, "Crafting Lists", FontAwesomeIcon.ClipboardList, SectionCraft,
            "Lists of things to craft, with their materials and precrafts", DrawCraftingListsPage, false));
        AddPage(_sidebar.Page(RecipesPageId, "Recipes", FontAwesomeIcon.BookOpen, SectionCraft,
            "Browse every recipe, craft it now or add it to a list", Panels(DrawRecipesPage), false));
        AddPage(_sidebar.Page("workshops", "Workshops", FontAwesomeIcon.Industry, SectionCraft,
            "Company workshop projects and what they still need", Panels(DrawWorkshopsPage), false));

        AddPage(_sidebar.Page("retainers", "Retainers", FontAwesomeIcon.Boxes, SectionCraft,
            "What your retainers hold, from Vulcan's own scans", Panels(DrawRetainersPage), false));

        AddPage(_sidebar.Page(VendorsPageId, "Vendors", FontAwesomeIcon.Store, SectionBuySell,
            "Find vendors for items and keep buy lists", Panels(DrawVendorsPage), false));
        AddPage(_sidebar.Page(MarketboardPageId, "Marketboard", FontAwesomeIcon.ChartLine, SectionBuySell,
            "Marketboard prices and sale history", Panels(DrawMarketboardPage), false));

        AddPage(_sidebar.Page("adaptive_solver", "Adaptive Solver", FontAwesomeIcon.ExclamationTriangle, SectionSolvers,
            "Experimental adaptive crafting settings and diagnostics", DrawAdaptiveSolverPage));
        AddPage(_sidebar.Page("macros", "Macros", FontAwesomeIcon.Scroll, SectionSolvers,
            "Your own crafting macros", Panels(DrawMacrosPage), false));
        AddPage(_sidebar.Page("raphael_solver", "Raphael Solver", FontAwesomeIcon.Brain, SectionSolvers,
            "Configuration, status and saved solutions for Raphael-generated crafting rotations", DrawRaphaelSolverPage));
        AddPage(_sidebar.Page("standard_solver", "Standard Solver", FontAwesomeIcon.Cogs, SectionSolvers,
            "How the dynamic Standard Solver behaves", DrawStandardSolverPage));

        AddPage(_sidebar.Page("settings", "Crafting", FontAwesomeIcon.Cog, SectionSettings,
            "Solver, action delay, repair, materia, retainer bell and macros", DrawCraftingSettingsPage));
        AddPage(_sidebar.Page("settings_acquisition", "Acquisition", FontAwesomeIcon.ShoppingCart, SectionSettings,
            "Buying and hunting materials, AutoRetainer, travel and in-game menus", DrawAcquisitionSettingsPage));
        AddPage(_sidebar.Page("settings_appearance", "Appearance", FontAwesomeIcon.Palette, SectionSettings,
            "Theme and layout shared with the main window, and chat messages", DrawAppearanceSettingsPage));

        AddPage(_sidebar.Page("debug", "Debug", FontAwesomeIcon.Bug, SectionTools,
            "Internal crafting data, for troubleshooting", Panels(DrawDebugPage), false, tool: true));
    }

    private static System.Action Panels(System.Action draw)
        => VulcanUiStyle.Panels(draw);

    private void OnCraftFinished(Recipe? recipe, bool cancelled)
    {
        if (!cancelled && recipe != null)
        {
            _craftedStatusDirty = true;
        }
    }

    private void MinimizeWindow()
        => Minimize();

    internal void OpenAutoGatherSettings()
        => _mainWindow.Open(RebornUI.GatherBuddySettings.AutoGatherPageId);

    public void RestoreWindow()
        => OpenAndRestore();

    public void OpenToMarketboard()
    {
        Restore();
        IsOpen = true;
        _mbRequestFocus = true;
    }

    public void OpenToMarketboardItem(uint itemId)
    {
        OpenToMarketboard();
        _mbSelectedItemId = itemId;
        _mbLookupKey = null;
    }

    public void OpenToRecipes()
    {
        Restore();
        IsOpen = true;
        _recipesTabRequestFocus = true;
        _pendingRecipeId = null;
    }

    public void OpenToRecipe(uint recipeId)
    {
        OpenToRecipes();
        _pendingRecipeId = recipeId;
        GatherBuddy.Log.Debug($"[VulcanWindow] OpenToRecipe requested for recipe {recipeId}");
    }

    public void OpenToVendors()
    {
        Restore();
        IsOpen = true;
        _vendorsTabRequestFocus = true;
    }

    public void OpenToCraftingLists()
    {
        OpenAndRestore();
        _craftingListsRequestFocus = true;
    }

    public void OpenToList(string argument)
    {
        CraftingListDefinition? list;
        if (int.TryParse(argument, out var listId))
        {
            list = GatherBuddy.CraftingListManager.GetListByID(listId);
        }
        else
        {
            list = GatherBuddy.CraftingListManager.GetListByName(argument);
        }

        Restore();
        IsOpen = true;
        if (list == null)
        {
            GatherBuddy.Log.Warning($"[VulcanWindow] OpenToList: No list found matching '{argument}'");
            return;
        }

        _craftingListsRequestFocus = true;
        OpenCraftingList(list);
    }

    public void OpenCreateListPopup(uint recipeId)
    {
        var recipe = RecipeManager.GetRecipe(recipeId);
        if (!recipe.HasValue)
        {
            GatherBuddy.Log.Warning($"[VulcanWindow] OpenCreateListPopup: No recipe found for id {recipeId}");
            return;
        }

        PrepareCreateListPopup();
        Restore();
        IsOpen = true;
        _craftingListsRequestFocus = true;
        _openCreateListPopup = true;
        _newListRecipeId = recipe.Value.RowId;
        _newListRecipeName = recipe.Value.ItemResult.Value.Name.ExtractText();
        GatherBuddy.Log.Debug($"[VulcanWindow] Queued Create List popup for recipe {_newListRecipeName} ({_newListRecipeId.Value})");
    }

    private void DisposeListEditor()
    {
        _listEditor?.Dispose();
        _listEditor = null;
        GatherBuddy.CraftingMaterialsWindow?.SetEditor(null);
        GatherBuddy.CraftingTreeWindow?.SetEditor(null);
    }

    private void OpenCraftingList(CraftingListDefinition list)
    {
        DisposeListEditor();
        _editingList = list;
        _listEditor = new CraftingListEditor(list)
        {
            OnStartCrafting = (l) => { StartCraftingList(l); MinimizeWindow(); }
        };
        GatherBuddy.CraftingMaterialsWindow?.SetEditor(_listEditor);
        GatherBuddy.CraftingTreeWindow?.SetEditor(_listEditor);
        _deferEditorDraw = true;
    }

    public void OpenCraftingListFromExternal(CraftingListDefinition list)
    {
        IsOpen = true;
        OpenCraftingList(list);
    }

    internal void RefreshOpenCraftingList(int listId)
    {
        if (_editingList?.ID != listId || _listEditor == null)
        {
            return;
        }

        _listEditor.RefreshFromExternalListChange();
    }

    private static bool DrawSearchInputWithInlineClear(string id, string hint, ref string value, int maxLength)
        => M3Widgets.SearchField(id, hint.TrimEnd('.'), ref value, ImGui.GetContentRegionAvail().X, maxLength);

    private void PrepareCreateListPopup(string? folderPath = null)
    {
        ResetCreateListPopupState();
        _newListFolderPath = CraftingListManager.NormalizeFolderPath(folderPath);
    }

    private void QueueCreateFolderPopup(string? parentFolderPath = null)
    {
        ResetCreateFolderPopupState();
        _newFolderParentPath = CraftingListManager.NormalizeFolderPath(parentFolderPath);
        _openCreateFolderPopup = true;
        GatherBuddy.Log.Debug($"[VulcanWindow] Queued Create Folder popup for parent '{_newFolderParentPath}'");
    }

    protected override M3WindowAction[] WindowActions
        => VulcanWindowActions;

    protected override void OnWindowAction(int index)
    {
        switch (index)
        {
            case 0:
                _mainWindow.OpenAndRestore();
                break;
            case 1:
                if (GatherBuddy.CollectablesWindow == null)
                {
                    GatherBuddy.Log.Debug("[VulcanWindow] Collectables action clicked, but the collectables window was unavailable.");
                    M3Snackbar.Show("The collectables window isn't available.", severity: M3Severity.Error);
                }
                else
                {
                    GatherBuddy.Log.Debug("[VulcanWindow] Opening collectables from the Vulcan title bar.");
                    GatherBuddy.CollectablesWindow.Open();
                }

                break;
            case 2:
                if (GatherBuddy.CraftingStatusWindow?.HasActiveQueue == true)
                {
                    GatherBuddy.CraftingStatusWindow.OpenOrRestore();
                }
                else
                {
                    M3Snackbar.Show("No crafting queue is running.");
                }

                break;
        }
    }

    protected override float NavigationFooterHeight(bool expanded)
        => SidebarCustomizer.FooterHeight;

    protected override void DrawNavigationFooter(float width, bool expanded)
        => _sidebar.DrawContextMenu(this, VisiblePages);

    protected override void OnPageChanged(M3Page page)
        => _sidebar.PageChanged(page.Id);

    protected override void PreDrawFold()
    {
        if (_recipesTabRequestFocus)
        {
            _recipesTabRequestFocus = false;
            _sidebar.Reveal(RecipesPageId);
            ShowPage(RecipesPageId);
            ImGui.SetNextWindowFocus();
        }

        if (_craftingListsRequestFocus)
        {
            _craftingListsRequestFocus = false;
            _sidebar.Reveal(CraftingListsPageId);
            ShowPage(CraftingListsPageId);
        }

        if (_vendorsTabRequestFocus)
        {
            _vendorsTabRequestFocus = false;
            _sidebar.Reveal(VendorsPageId);
            ShowPage(VendorsPageId);
        }

        if (_mbRequestFocus)
        {
            _mbRequestFocus = false;
            _sidebar.Reveal(MarketboardPageId);
            ShowPage(MarketboardPageId);
        }
    }

    /// <summary>Opens Vulcan on the page it was last showing, restores it when minimized, and closes it when it is open.</summary>
    public new void Toggle()
    {
        if (IsOpen && IsMinimized)
        {
            Restore();
            BringToFront();
            return;
        }

        IsOpen = !IsOpen;
    }

    private long _nextArtisanChipRefreshTick;

    protected override void BeforeDrawShell()
    {
        if (_sidebar.TakePending() is { } pendingPage)
        {
            ShowPage(pendingPage);
        }

        ArmPendingMarketboardPurchaseReview();
        var nowTick = Environment.TickCount64;
        if (nowTick >= _nextArtisanChipRefreshTick)
        {
            _artisanChip = BuildArtisanChip();
            _nextArtisanChipRefreshTick = nowTick + (_pendingArtisanEnabledState.HasValue ? 100 : 500);
        }

        if (GatherBuddy.Config.ShowRecipeBrowserTooltips)
        {
            CaptureRecipesTooltipWindowBounds();
        }
    }

    internal void ArmPendingMarketboardPurchaseReview()
        => _marketboardPurchaseCapture.ArmPendingGuidedReview();

    internal bool StartCraftingMarketboardPurchase(MarketTravelDestination destination, Guid session,
        out Guid operationId, out string reason)
        => StartOwnedMarketboardPurchase(destination, session, standalone: false, out operationId, out reason);

    internal bool MarketboardCaptureAvailable => _marketboardPurchaseCapture.Available;

    internal bool StartOwnedMarketboardPurchase(MarketTravelDestination destination, Guid session, bool standalone,
        out Guid operationId, out string reason)
    {
        operationId = Guid.Empty;
        if (GatherBuddy.MarketboardTravel is not { } travel)
        {
            reason = "Market Board travel integration is unavailable.";
            return false;
        }
        if (!_marketboardPurchaseCapture.ArmGuidedTravelTrace(destination))
        {
            reason = _marketboardPurchaseCapture.Status;
            return false;
        }
        operationId = _marketboardPurchaseCapture.GuidedPurchaseOperationId;
        if (standalone
                ? travel.StartPurchaseReviewForStandalone(destination, session, out reason)
                : travel.StartPurchaseReviewForCrafting(destination, session, out reason))
            return true;
        _marketboardPurchaseCapture.StopGuidedTravelTrace("Purchase travel rejected: " + reason);
        return false;
    }

    internal bool TryTakeOwnedMarketboardPurchase(Guid operationId, out MarketboardPurchaseAttempt attempt)
        => _marketboardPurchaseCapture.TryTakeGuidedPurchaseAttempt(operationId, out attempt);

    internal string? OwnedMarketboardPurchaseStatus(Guid operationId)
        => _marketboardPurchaseCapture.ActivePurchaseStatus(operationId);

    internal ulong LastSettledCraftingMarketboardListingId => _marketboardPurchaseCapture.LastSettledCraftingListingId;

    internal bool ReportOwnedMarketboardReviewFailure(string reason, uint congestedWorldId = 0)
        => _marketboardPurchaseCapture.ReportGuidedReviewFailure(reason, congestedWorldId);

    protected override float TopAppBarTrailingWidth
        => _artisanChip.Label is { } label ? M3Widgets.ChipWidth(label, _artisanChip.Icon) + M3.Space2 : 0f;

    protected override void DrawTopAppBarTrailing(in M3TopAppBar.Scope bar)
    {
        var chip = _artisanChip;
        if (chip.Label == null)
        {
            return;
        }

        ImGui.SetCursorScreenPos(bar.TrailingPosition(M3Widgets.ChipHeight));
        if (M3Widgets.Chip("##vulcan_artisan", chip.Label, chip.Selected, chip.Icon, chip.Tooltip, enabled: chip.Enabled))
        {
            TryToggleArtisan(!chip.Loaded);
        }
    }

    private ArtisanChip BuildArtisanChip()
    {
        var state = DalamudPluginToggleHelper.GetPluginToggleState(ArtisanPluginName);
        var installed = state.IsInstalled;
        var loaded = state.IsLoaded;
        var inProgress = UpdatePendingArtisanToggle(installed, loaded);
        var blocked = installed && !state.CanToggle && !inProgress;

        if (!installed)
        {
            return new ArtisanChip("Artisan missing", FontAwesomeIcon.Ban, false, false,
                "Artisan isn't installed. Once it is installed, Vulcan can turn it on and off for you while crafting.", false);
        }

        if (inProgress)
        {
            return new ArtisanChip(_pendingArtisanEnabledState == true ? "Enabling Artisan…" : "Disabling Artisan…", FontAwesomeIcon.Sync, loaded, false,
                "Waiting for Dalamud to finish.", loaded);
        }

        if (blocked)
        {
            return new ArtisanChip(loaded ? "Artisan on" : "Artisan off", loaded ? FontAwesomeIcon.ToggleOn : FontAwesomeIcon.ToggleOff, loaded, false,
                "Artisan can't be turned on or off from here right now.", loaded);
        }

        return new ArtisanChip(loaded ? "Artisan on" : "Artisan off", loaded ? FontAwesomeIcon.ToggleOn : FontAwesomeIcon.ToggleOff, loaded, true,
            loaded ? "Artisan is enabled. Click to disable it." : "Artisan is disabled. Click to enable it.", loaded);
    }

    private bool UpdatePendingArtisanToggle(bool artisanInstalled, bool artisanLoaded)
    {
        if (_pendingArtisanEnabledState == null)
        {
            return false;
        }

        if (!artisanInstalled)
        {
            GatherBuddy.Log.Warning("[VulcanWindow] Artisan toggle was pending, but Artisan is no longer installed.");
            ClearPendingArtisanToggle();
            return false;
        }

        if (_artisanToggleTask is { IsFaulted: true })
        {
            var exception = _artisanToggleTask.Exception?.GetBaseException();
            GatherBuddy.Log.Error($"[VulcanWindow] Failed to {(_pendingArtisanEnabledState.Value ? "enable" : "disable")} Artisan: {exception?.Message ?? "unknown error"}");
            if (exception != null)
            {
                GatherBuddy.Log.Debug($"[VulcanWindow] Artisan toggle exception: {exception}");
            }

            Communicator.PrintError($"Failed to {(_pendingArtisanEnabledState.Value ? "enable" : "disable")} Artisan.");
            ClearPendingArtisanToggle();
            return false;
        }

        if (_artisanToggleTask is { IsCanceled: true })
        {
            GatherBuddy.Log.Warning($"[VulcanWindow] Artisan toggle was cancelled while trying to {(_pendingArtisanEnabledState.Value ? "enable" : "disable")} Artisan.");
            Communicator.PrintError($"Failed to {(_pendingArtisanEnabledState.Value ? "enable" : "disable")} Artisan.");
            ClearPendingArtisanToggle();
            return false;
        }

        if (artisanLoaded == _pendingArtisanEnabledState.Value)
        {
            GatherBuddy.Log.Debug($"[VulcanWindow] Artisan {(artisanLoaded ? "enabled" : "disabled")} successfully.");
            ClearPendingArtisanToggle();
            return false;
        }

        if ((DateTime.UtcNow - _artisanToggleRequestedAt).TotalSeconds <= ArtisanToggleTimeoutSeconds)
        {
            return true;
        }

        GatherBuddy.Log.Warning($"[VulcanWindow] Timed out waiting for Artisan to {(_pendingArtisanEnabledState.Value ? "enable" : "disable")}.");
        Communicator.PrintError($"Timed out trying to {(_pendingArtisanEnabledState.Value ? "enable" : "disable")} Artisan.");
        ClearPendingArtisanToggle();
        return false;
    }

    private void TryToggleArtisan(bool enable)
    {
        if (!DalamudPluginToggleHelper.TrySetPluginEnabled(ArtisanPluginName, enable, out var toggleTask, out var failureReason))
        {
            GatherBuddy.Log.Warning($"[VulcanWindow] Failed to invoke reflected Artisan toggle for state {(enable ? "enabled" : "disabled")}: {failureReason ?? "unknown reason"}.");
            Communicator.PrintError(failureReason ?? $"Failed to {(enable ? "enable" : "disable")} Artisan.");
            return;
        }

        _pendingArtisanEnabledState = enable;
        _artisanToggleRequestedAt = DateTime.UtcNow;
        _artisanToggleTask = toggleTask;
        _nextArtisanChipRefreshTick = 0;
        GatherBuddy.Log.Debug($"[VulcanWindow] Requested to {(enable ? "enable" : "disable")} Artisan via reflected Dalamud plugin manager access.");
    }

    private void ClearPendingArtisanToggle()
    {
        _pendingArtisanEnabledState = null;
        _artisanToggleRequestedAt = DateTime.MinValue;
        _artisanToggleTask = null;
    }

    public void Dispose()
    {
        CraftingGameInterop.CraftFinished -= OnCraftFinished;
        _marketboardPurchaseCapture.Dispose();
        DisposeListEditor();
        GC.SuppressFinalize(this);
    }
}
