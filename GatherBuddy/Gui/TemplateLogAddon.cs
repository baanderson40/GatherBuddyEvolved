using System.Numerics;
using FFXIVClientStructs.FFXIV.Component.GUI;
using KamiToolKit.UI.Nodes;
using KamiToolKit.UI.Nodes.Layout;

namespace GatherBuddy.Gui;

// ---------------------------------------------------------------------------------------------------------------------
// TEMPLATE for a GBE-side Evolved window: a three-pane log (filters | list | details) like the Gathering Log.
// It compiles but is never created. Copy this file, rename the class, and work through the checklist.
//
//   1. Find the stock window to host: its addon name (for example "GatheringNote") and the agent that opens it.
//   2. Measure it: dotnet run --project tools/UldDump -- "<sqpack directory>" ui/uld/<Name>Book.uld
//      In the WidgetData section, the root node (NodeId 1) gives the ExpectedRoot size. Its direct children are the
//      stock panes (positions and sizes), and the node that is the window frame (a Window component) is kept.
//   3. Fill in StockAddonName, ExpectedRoot, EvolvedTitle and Open() below. Put the panes at the stock positions.
//   4. Override NavigationPageId if a navigation page should open this window.
//   5. Register it in GatherBuddy.NativeWindows.cs by creating it with RegisterNativeWindow, and add an open path
//      (keybind, Tools -> Native, or the navigation page). Registering includes it in unload, bounds and docking.
//   6. Test in game: opens, the stock panes are invisible and not clickable, a zone change or dialog hides and
//      restores it, and unloading the plugin restores the stock window.
//
// A Vulcan-side window (like the Crafting Log) follows the same steps but keeps its own layout.
// ---------------------------------------------------------------------------------------------------------------------
internal sealed class TemplateLogAddon : StockWindowHost
{
    private const string StockAddonName = "GatheringNote";
    private const string EvolvedTitle = "Template Log Evolved";
    private static readonly Vector2 ExpectedRoot = new(868, 600);

    // Stock Gathering Log pane geometry, in the stock root's coordinates.
    private const float FilterColumnX = 14;
    private const float FilterDividerX = 176;
    private const float ListColumnX = 183;
    private const float DetailDividerX = 513;
    private const float DetailColumnX = 525;
    private const float PaneTop = 38;
    private const float PaneHeight = 544;

    private ViewState? _hiddenView;

    public TemplateLogAddon()
        : base(StockAddonName, ExpectedRoot, EvolvedTitle)
    {
    }

    /// <summary>What to restore when the stock window is hidden and shown again, such as the selection and scroll positions.</summary>
    private sealed record ViewState;

    internal override unsafe bool Open()
    {
        // Show the stock window through its agent, for example:
        //   var agent = AgentGatheringNote.Instance();
        //   if (agent == null || !agent->IsActivatable()) return false;
        //   agent->Show();
        //   return true;
        return false;
    }

    protected override void BuildLayout()
    {
        var view = _hiddenView;
        _hiddenView = null;

        AddNode(MakePlaceholder("Filters", new Vector2(FilterColumnX, PaneTop), new Vector2(162, PaneHeight)));
        AddNode(MakePlaceholder("List", new Vector2(ListColumnX, PaneTop), new Vector2(324, PaneHeight)));
        AddNode(MakePlaceholder("Details", new Vector2(DetailColumnX, PaneTop), new Vector2(326, PaneHeight)));
        AddNode(new VerticalLineNode { Position = new Vector2(FilterDividerX, PaneTop - 4), Width = 4, Height = PaneHeight + 6 });
        AddNode(new VerticalLineNode { Position = new Vector2(DetailDividerX, PaneTop - 4), Width = 4, Height = PaneHeight + 6 });
        _ = view;
    }

    protected override unsafe void UpdateLayout(AtkUnitBase* addon)
    {
        // Refresh timers, selection and anything else that changes while the window is open.
    }

    protected override void HideLayout()
    {
        // Capture the view state here. Skip it while ClosingForUnload is set.
        if (!ClosingForUnload)
        {
            _hiddenView = new ViewState();
        }
    }

    protected override void ClearLayout()
    {
        // Drop references to nodes created in BuildLayout; the content root is disposed for you.
    }

    protected override void OnShown()
        => _hiddenView = null;

    private static TextNode MakePlaceholder(string label, Vector2 position, Vector2 size)
        => new()
        {
            Position = position, Size = size, String = label, FontSize = 14,
            AlignmentType = AlignmentType.Center,
        };
}
