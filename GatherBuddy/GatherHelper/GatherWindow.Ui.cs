using Dalamud.Bindings.ImGui;
using Dalamud.Game.ClientState.Keys;
using Dalamud.Interface;
using Dalamud.Interface.Utility;
using Dalamud.Interface.Windowing;
using GatherBuddy.AutoGather.Extensions;
using GatherBuddy.AutoGather.Lists;
using GatherBuddy.Classes;
using GatherBuddy.Config;
using GatherBuddy.Crafting;
using GatherBuddy.Enums;
using GatherBuddy.Gui;
using GatherBuddy.Interfaces;
using GatherBuddy.RebornUI;
using GatherBuddy.Time;
using GatherBuddy.Utility;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Numerics;
using System.Text;
using Functions = GatherBuddy.Plugin.Functions;
using ImRaii = Dalamud.Interface.Utility.Raii.ImRaii;

namespace GatherBuddy.GatherHelper;

public class GatherWindow : Window
{
    private const string WindowOptionsPopup = "##gather_window_options";
    private static readonly Vector2 DefaultExpandedSize = new(340f, 280f);
    private static readonly M3WindowAction WindowOptionsAction = new("##window_options", FontAwesomeIcon.EllipsisV, "Window options");
    private static readonly M3WindowAction[] CollapseActions =
        [new("##collapse", FontAwesomeIcon.CaretDown, "Collapse"), WindowOptionsAction];
    private static readonly M3WindowAction[] ExpandActions =
        [new("##expand", FontAwesomeIcon.CaretRight, "Expand"), WindowOptionsAction];

    private readonly GatherBuddy _plugin;
    private bool _collapsed;
    private Vector2? _expandedSize;
    private bool _restoreExpandedSize;
    private Vector2? _resetWindowPosition;
    private float? _windowOpacity;
    private float? _backgroundBlur;

    public float? WindowOpacity
    {
        get => _windowOpacity;
        set => _windowOpacity = value;
    }

    public float? BackgroundBlur
    {
        get => _backgroundBlur;
        set => _backgroundBlur = value;
    }

    private int _deleteSet = -1;
    private int _deleteItemIdx = -1;
    private bool _deleteAutoGather;
    private AutoGatherList? _deleteListObj = null;
    private TimeStamp _earliestKeyboardToggle = TimeStamp.Epoch;
    private Vector2 _lastSize = Vector2.Zero;
    private Vector2? _newPosition;
    private bool _lastDrawCollapsed;

    public GatherWindow(GatherBuddy plugin)
        : base("##GatherHelperReborn",
             ImGuiWindowFlags.NoTitleBar
          | ImGuiWindowFlags.NoFocusOnAppearing
          | ImGuiWindowFlags.NoNavFocus
          | ImGuiWindowFlags.NoScrollbar)
    {
        _plugin = plugin;
        IsOpen = GatherBuddy.Config.ShowGatherWindow;
        RespectCloseHotkey = false;
        Namespace = "GatherHelperReborn";
        DisableWindowSounds = true;
    }

    private static string? GetCountdown(TimeInterval time, TimeStamp now)
    {
        if (!GatherBuddy.Config.ShowGatherWindowTimers || time == TimeInterval.Always)
            return null;

        var countdown = TimeInterval.DurationString(time.Start <= now ? time.End : time.Start, now, false);
        const string minuteSuffix = " Minutes";
        return countdown.EndsWith(minuteSuffix, StringComparison.Ordinal)
            ? countdown[..^minuteSuffix.Length] : countdown;
    }

    private static void DrawTime(ILocation? loc, TimeInterval time, string countdown, bool active, bool uptimeDependency)
    {
        using var color = ImRaii.PushColor(ImGuiCol.Text, Ui.TextColor(MaterialUI.UptimeColor(active, uptimeDependency)));
        ImGui.TextUnformatted(countdown);
        color.Pop();

        CreateTooltip(null, loc, time);
    }

    private static string TooltipText(ILocation? loc, TimeInterval time)
    {
        var sb = new StringBuilder();
        sb.Append(loc == null
            ? "Unknown Location\nUnknown Territory\nUnknown Aetheryte\n"
            : $"{loc.Name}\n{loc.Territory.Name}\n{loc.ClosestAetheryte?.Name ?? "No Aetheryte"}\n");

        sb.Append(time.Equals(TimeInterval.Always)
            ? "Always Up"
            : $"{time.Start}\n{time.End}\n{time.DurationString()}\n{TimeInterval.DurationString(time.Start > GatherBuddy.Time.ServerTime ? time.Start : time.End, GatherBuddy.Time.ServerTime, false)}");

        return sb.ToString();
    }

    private static void CreateTooltip(IGatherable? item, ILocation? loc, TimeInterval time, bool showItemName = false)
    {
        if (!ImGui.IsItemHovered())
        {
            return;
        }

        var tooltip = TooltipText(loc, time);
        if (showItemName && item != null)
            tooltip = $"{item.Name[GatherBuddy.Language]}\n{tooltip}";

        if (item is not Fish fish)
        {
            ImGui.SetTooltip(tooltip);
            return;
        }

        var extendedFish = Interface.FindExtendedFish(fish);
        if (extendedFish == null)
        {
            ImGui.SetTooltip(tooltip);
            return;
        }

        using var tt = ImRaii.Tooltip();

        ImGui.TextUnformatted(tooltip);
        ImGui.NewLine();
        extendedFish.SetTooltip(loc?.Territory ?? Territory.Invalid, ImGuiHelpers.ScaledVector2(40, 40), ImGuiHelpers.ScaledVector2(20, 20),
            ImGuiHelpers.ScaledVector2(30, 30),
            false);
    }

    private readonly List<(IGatherable Item, ILocation Location, TimeInterval Uptime, uint Quantity)> _data = [];

    internal static bool HasPredatorTimerIssue(IGatherable item)
    {
        if (item is not Fish fish || fish.Predators.Length == 0)
        {
            return false;
        }

        foreach (var (predatorFish, _) in fish.Predators)
        {
            if (CheckRestrictions(predatorFish, fish))
            {
                return true;
            }
        }

        return false;

        static bool CheckRestrictions(Fish predator, Fish target)
        {
            if (predator.FishRestrictions.HasFlag(FishRestrictions.Time))
            {
                if (!target.FishRestrictions.HasFlag(FishRestrictions.Time))
                {
                    return true;
                }

                if (!predator.Interval.Contains(target.Interval))
                {
                    return true;
                }
            }

            if (predator.FishRestrictions.HasFlag(FishRestrictions.Weather))
            {
                if (!target.FishRestrictions.HasFlag(FishRestrictions.Weather))
                {
                    return true;
                }

                if (predator.CurrentWeather.Length > 0 && HasWeatherOutside(target.CurrentWeather, predator.CurrentWeather))
                {
                    return true;
                }

                if (predator.PreviousWeather.Length > 0 && HasWeatherOutside(target.PreviousWeather, predator.PreviousWeather))
                {
                    return true;
                }
            }

            return false;
        }
    }

    private static bool HasWeatherOutside(Structs.Weather[] weathers, Structs.Weather[] allowed)
    {
        foreach (var weather in weathers)
        {
            if (Array.IndexOf(allowed, weather) < 0)
            {
                return true;
            }
        }

        return false;
    }

    private void DrawItem(IGatherable item, ILocation loc, TimeInterval time, uint quantity, bool actionsLocked)
    {
        if (GatherBuddy.Config.ShowGatherWindowOnlyAvailable && time.Start > GatherBuddy.Time.ServerTime)
        {
            return;
        }

        var demandProgress = _plugin.AutoGatherListsManager.GetInventoryDemandProgress(item);
        var inventoryCount = demandProgress?.PlayerInventory ?? item.GetTotalCount(true);
        var isQuantitySatisfied = demandProgress?.IsSatisfied
            ?? (quantity > 0 && inventoryCount >= quantity);

        if (isQuantitySatisfied && GatherBuddy.Config.HideGatherWindowCompletedItems)
        {
            return;
        }

        var now = GatherBuddy.Time.ServerTime;
        var countdown = GetCountdown(time, now);
        var timerWidth = countdown == null ? 0f : ImGui.CalcTextSize(countdown).X;
        var timerX = ImGui.GetCursorPosX() + ImGui.GetContentRegionAvail().X - timerWidth;
        var iconSize = ImGui.GetTextLineHeight();
        var indent = iconSize + M3.Space1;

        using (ImRaii.Group())
        {
            if (Icons.DefaultStorage.TryLoadIcon(item.ItemData.Icon, out var icon))
            {
                Ui.HoverIcon(icon, new Vector2(iconSize));
            }
            else
            {
                ImGui.Dummy(new Vector2(iconSize));
            }

            ImGui.SameLine(0f, M3.Space1);
            var scheme = M3.Scheme;
            var (colorId, themeColor) = isQuantitySatisfied
                ? (ColorId.DisabledText, scheme.OnSurfaceVariant)
                : time == TimeInterval.Always
                    ? (ColorId.GatherWindowText, scheme.OnSurface)
                    : time.Start > now
                        ? (ColorId.GatherWindowUpcoming, scheme.Info)
                        : (ColorId.GatherWindowAvailable, scheme.Success);

            using var color = ImRaii.PushColor(ImGuiCol.Text, Ui.TextColor(MaterialUI.TextColor(colorId, themeColor)));
            var name = item.Name[GatherBuddy.Language];
            var nameWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X - (countdown == null ? 0f : timerWidth + M3.Space2));
            var label = M3Navigation.Truncate(name, nameWidth);
            if (actionsLocked)
            {
                ImGui.TextUnformatted(label);
            }
            else if (ImGui.Selectable($"{label}###gather_item_{item.ItemId}", false, ImGuiSelectableFlags.None,
                         new Vector2(nameWidth, 0f)))
            {
                if (_plugin.Executor.LastItem != item)
                {
                    _plugin.Executor.GatherItem(item);
                }
                else if (item is Gatherable)
                {
                    _plugin.Executor.GatherItemByName("next");
                }
                else
                {
                    _plugin.Executor.GatherFishByName("next");
                }
            }

            var clicked = !actionsLocked && ImGui.IsItemClicked(ImGuiMouseButton.Right);
            color.Pop();
            CreateTooltip(item, loc, time, label != name);

            if (clicked && Dalamud.Keys[VirtualKey.MENU])
            {
                if (quantity > 0)
                {
                    foreach (var list in _plugin.AutoGatherListsManager.Lists)
                    {
                        if (!list.Enabled)
                        {
                            continue;
                        }

                        var idx = list.Items.IndexOf(item);
                        if (idx < 0)
                        {
                            continue;
                        }

                        _plugin.AutoGatherListsManager.ChangeEnabled(list, item, false);
                        break;
                    }
                }
            }
            else if (clicked && Functions.CheckModifier(GatherBuddy.Config.GatherWindowDeleteModifier, false))
            {
                if (quantity > 0)
                {
                    foreach (var list in _plugin.AutoGatherListsManager.Lists)
                    {
                        if (!list.Enabled)
                        {
                            continue;
                        }

                        var idx = list.Items.IndexOf(item);
                        if (idx < 0)
                        {
                            continue;
                        }

                        _deleteListObj = list;
                        _deleteItemIdx = idx;
                        _deleteAutoGather = true;
                        break;
                    }
                }
                else
                {
                    for (var i = 0; i < _plugin.GatherWindowManager.Presets.Count; ++i)
                    {
                        var preset = _plugin.GatherWindowManager.Presets[i];
                        if (!preset.Enabled)
                        {
                            continue;
                        }

                        var idx = preset.Items.IndexOf(item);
                        if (idx < 0)
                        {
                            continue;
                        }

                        _deleteSet = i;
                        _deleteItemIdx = idx;
                        _deleteAutoGather = false;
                        break;
                    }
                }
            }
            else
            {
                Interface.CreateGatherWindowContextMenu(item, clicked, actionsLocked);
            }

            if (countdown != null)
            {
                ImGui.SameLine();
                ImGui.SetCursorPosX(timerX);
                DrawTime(loc, time, countdown, time.Start <= now, HasPredatorTimerIssue(item));
            }
        }

        ImGui.Indent(indent);
        if (demandProgress is { } progress)
            DrawDemandProgress(progress);
        else if (quantity > 0)
            DrawCount("Player", inventoryCount, quantity);
        ImGui.Unindent(indent);
    }

    private static void DrawDemandProgress(GatherInventoryDemandProgress progress)
    {
        if (progress.NeedsPlayerOnlyInventory)
            DrawCount("Player", progress.PlayerInventory, progress.PlayerOnlyTarget);
        if (progress.NeedsRetainerInventory)
        {
            DrawCount("Total", progress.TotalInventory, progress.RetainerAwareTarget);
            M3Tooltip.Hovered("Player inventory + retainers");
        }
        else if (!progress.NeedsPlayerOnlyInventory && (progress.HasPlayerOnlyTarget || progress.HasRetainerAwareTarget))
        {
            M3Text.Draw("Complete", M3TextStyle.Muted);
        }
    }

    private void DeleteItem()
    {
        if (_deleteItemIdx < 0)
        {
            return;
        }

        if (CraftingGatherBridge.LocksGatherWindowActions)
        {
            _deleteListObj = null;
            _deleteSet = -1;
        }
        else if (_deleteAutoGather && _deleteListObj != null)
        {
            _plugin.AutoGatherListsManager.RemoveItem(_deleteListObj, _deleteItemIdx);
            _deleteListObj = null;
        }
        else if (!_deleteAutoGather && _deleteSet >= 0)
        {
            var preset = _plugin.GatherWindowManager.Presets[_deleteSet];
            _plugin.GatherWindowManager.RemoveItem(preset, _deleteItemIdx);
            _deleteSet = -1;
        }
        _deleteItemIdx = -1;
    }

    private void CheckHotkeys()
    {
        if (_earliestKeyboardToggle > GatherBuddy.Time.ServerTime || !Functions.CheckKeyState(GatherBuddy.Config.GatherWindowHotkey, false))
        {
            return;
        }

        _earliestKeyboardToggle = GatherBuddy.Time.ServerTime.AddMilliseconds(500);
        GatherBuddy.Config.ShowGatherWindow = !GatherBuddy.Config.ShowGatherWindow;
        GatherBuddy.Config.Save();
    }

    private static bool CheckHoldKey()
    {
        if (!GatherBuddy.Config.OnlyShowGatherWindowHoldingKey || GatherBuddy.Config.GatherWindowHoldKey == VirtualKey.NO_KEY)
        {
            return false;
        }

        return !Dalamud.Keys[GatherBuddy.Config.GatherWindowHoldKey];
    }

    private static bool CheckDuty()
        => GatherBuddy.Config.HideGatherWindowInDuty && Functions.BoundByDuty();

    private bool CheckAvailable()
    {
        _data.Clear();

        var quantities = new Dictionary<IGatherable, long>();
        foreach (var (item, quantity) in _plugin.AutoGatherListsManager.ActiveItems)
        {
            quantities.TryGetValue(item, out var total);
            quantities[item] = total + quantity;
        }

        foreach (var item in _plugin.GatherWindowManager.ActiveItems)
        {
            quantities.TryAdd(item, 0);
        }

        foreach (var (item, quantity) in quantities)
        {
            var (loc, time) = GatherBuddy.UptimeManager.BestLocation(item);
            _data.Add((item, loc, time, (uint)quantity));
        }

        if (GatherBuddy.Config.SortGatherWindowByUptime)
        {
            _data.StableSort(static (x, y) => x.Uptime.Compare(y.Uptime));
        }

        return _data.Count == 0 || GatherBuddy.Config.ShowGatherWindowOnlyAvailable && _data.TrueForAll(f => f.Uptime.Start > GatherBuddy.Time.ServerTime);
    }

    public override void PreOpenCheck()
    {
        CheckHotkeys();
        IsOpen = GatherBuddy.Config.ShowGatherWindow;
    }

    public override bool DrawConditions()
        => !(CheckHoldKey() || CheckDuty() || CheckAvailable()) && Dalamud.ClientState.IsLoggedIn;

    public override void PreDraw()
    {
        if (_resetWindowPosition is { } resetPosition)
        {
            ImGui.SetNextWindowPos(resetPosition, ImGuiCond.Always);
            _resetWindowPosition = null;
        }

        if (_collapsed)
        {
            Flags |= ImGuiWindowFlags.AlwaysAutoResize;
        }
        else
        {
            Flags &= ~ImGuiWindowFlags.AlwaysAutoResize;
            ImGui.SetNextWindowSizeConstraints(new Vector2(300f, 105f) * M3.Scale, new Vector2(float.MaxValue));
            if (_restoreExpandedSize && _expandedSize is { } expandedSize)
                ImGui.SetNextWindowSize(expandedSize, ImGuiCond.Always);
            else
                ImGui.SetNextWindowSize(DefaultExpandedSize * M3.Scale, ImGuiCond.FirstUseEver);
            _restoreExpandedSize = false;
        }

        var background = ImGui.ColorConvertU32ToFloat4(MaterialUI.WindowBackground(ColorId.GatherWindowBackground));
        var blur = AllowBackgroundBlur ? _backgroundBlur.GetValueOrDefault() : 0f;
        if (blur > 0f && !BgAlpha.HasValue)
            background.W *= float.Lerp(0.97f, 0.55f, blur);
        ImGui.PushStyleColor(ImGuiCol.WindowBg, background);
        ImGui.PushStyleColor(ImGuiCol.Border, M3.U32(M3.Scheme.OutlineVariant));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowPadding, new Vector2(M3.Space3, M3.Space2));
        ImGui.PushStyleVar(ImGuiStyleVar.WindowRounding, M3.ShapeSmall);
        ImGui.PushStyleVar(ImGuiStyleVar.WindowBorderSize, 1f * M3.Scale);
        ImGui.PushStyleVar(ImGuiStyleVar.Alpha, ImGui.GetStyle().Alpha * (_windowOpacity ?? 1f));
        if (GatherBuddy.Config.LockGatherWindow)
        {
            Flags |= ImGuiWindowFlags.NoMove;
        }
        else
        {
            Flags &= ~
                ImGuiWindowFlags.NoMove;
        }

        if (_newPosition is { } position)
        {
            if (GatherBuddy.Config.GatherWindowBottomAnchor)
                ImGui.SetNextWindowPos(position);
            _newPosition = null;
        }
    }

    public override void PostDraw()
    {
        DeleteItem();
        ImGui.PopStyleVar(4);
        ImGui.PopStyleColor(2);
    }

    private void CheckAnchorPosition()
    {
        var drawnCollapsed = (Flags & ImGuiWindowFlags.AlwaysAutoResize) != 0;
        var size = ImGui.GetWindowSize();
        // Let native edge resizing own the position whenever the overlay stays expanded.
        if (GatherBuddy.Config.GatherWindowBottomAnchor && (drawnCollapsed || _lastDrawCollapsed)
            && _lastSize.Y > 0f && _lastSize.Y != size.Y)
        {
            _newPosition = ImGui.GetWindowPos() + new Vector2(0f, _lastSize.Y - size.Y);
        }

        _lastSize = size;
        _lastDrawCollapsed = drawnCollapsed;
    }

    private void DrawHeader(bool actionsLocked)
    {
        const string title = "Auto-Gather";
        var actions = _collapsed ? ExpandActions : CollapseActions;
        var controlsSize = M3Widgets.WindowActionsSize(actions.Length);
        var pinWidth = IsPinned && !IsClickthrough ? M3Widgets.IconButtonSize + M3.Space1 : 0f;
        controlsSize.X += pinWidth;
        var origin = ImGui.GetCursorScreenPos();
        var right = origin.X + ImGui.GetContentRegionAvail().X;
        var logoSize = 32f * M3.Scale;
        var titleX = origin.X + logoSize + M3.Space2;

        Vector2 titleSize;
        float rowHeight;
        using (ImRaii.PushFont(M3.TitleMedium))
        using (ImRaii.PushColor(ImGuiCol.Text, Ui.TextColor(MaterialUI.TextColor(ColorId.GatherWindowText, M3.Scheme.OnSurface))))
        {
            titleSize = ImGui.CalcTextSize(title);
            rowHeight = MathF.Max(logoSize, MathF.Max(titleSize.Y, controlsSize.Y));
            ImGui.SetCursorScreenPos(new Vector2(titleX, origin.Y + (rowHeight - titleSize.Y) / 2f));
            ImGui.TextUnformatted(title);
        }

        M3Brand.DrawLogo(ImGui.GetWindowDrawList(), origin + new Vector2(0f, (rowHeight - logoSize) / 2f), logoSize);
        var minimumRight = titleX + titleSize.X + M3.Space2 + controlsSize.X;
        var controlsRight = _collapsed ? minimumRight : MathF.Max(right, minimumRight);
        DrawWindowControls(new Vector2(controlsRight, origin.Y + (rowHeight - controlsSize.Y) / 2f), actions, pinWidth);
        ImGui.SetCursorScreenPos(origin);
        ImGui.Dummy(new Vector2(controlsRight - origin.X, rowHeight));

        // Double-clicking the header folds the window, like the title bar of the other windows.
        if (!IsClickthrough && !ImGui.IsAnyItemHovered() && ImGui.IsMouseDoubleClicked(ImGuiMouseButton.Left)
            && ImGui.IsMouseHoveringRect(origin, new Vector2(controlsRight, origin.Y + rowHeight)))
            ToggleCollapsed();

        // Right-clicking the header opens or closes the main interface, as the title used to.
        if (!actionsLocked && !IsClickthrough && !ImGui.IsAnyItemHovered() && ImGui.IsMouseClicked(ImGuiMouseButton.Right)
            && ImGui.IsMouseHoveringRect(origin, new Vector2(controlsRight, origin.Y + rowHeight)))
            _plugin.Interface.Toggle();
    }

    private void ToggleCollapsed()
    {
        if (_collapsed)
            _restoreExpandedSize = true;
        else
            _expandedSize = ImGui.GetWindowSize();
        _collapsed = !_collapsed;
    }

    private static void DrawCount(string label, int current, long target)
    {
        var prefix = $"{label}: {current:N0} /";
        var targetText = $"{target:N0}";
        var line = $"{prefix} {targetText}";
        if (ImGui.CalcTextSize(line).X > ImGui.GetContentRegionAvail().X)
            line = $"{prefix}\n{targetText}";

        M3Text.Draw(line, M3TextStyle.Muted);
    }

    private void DrawGatherStatus(bool actionsLocked)
    {
        var autoGather = GatherBuddy.AutoGather;
        var status = autoGather.AutoStatus == "No available items to gather" ? "No available items" : autoGather.AutoStatus;
        var label = autoGather.CurrentRequestedTarget is { } target ? $"Gathering {target.Name[GatherBuddy.Language]}" : status;
        var icon = FontAwesomeIcon.HourglassHalf;
        var reserved = M3Widgets.PillSize(string.Empty, icon).X;
        var shown = M3Navigation.Truncate(label, MathF.Max(0f, ImGui.GetContentRegionAvail().X - reserved));
        var tooltip = label == status ? label : $"{label}\n{status}";
        if (actionsLocked)
            tooltip += "\nVulcan controls Auto-Gather during this run.";
        else
            tooltip += "\nClick to enable/disable auto-gather. Right click to toggle interface.";

        var tone = autoGather.Enabled ? M3.Severity(M3Severity.Info) : M3.Scheme.OnSurfaceVariant;
        var toggle = M3Widgets.Pill("##gather_status", shown, tone, icon, tooltip, interactive: !actionsLocked);
        if (!actionsLocked)
            HandleGatherToggle(toggle);
    }

    private void HandleGatherToggle(bool toggle)
    {
        if (toggle)
        {
            if (GatherBuddy.AutoGather.Enabled && CraftingGatherBridge.IsGatherOnlySessionActive)
                CraftingGatherBridge.DisableGatherOnly();
            else
                GatherBuddy.AutoGather.Enabled = !GatherBuddy.AutoGather.Enabled;
        }

        if (ImGui.IsItemClicked(ImGuiMouseButton.Right))
            _plugin.Interface.Toggle();
    }

    private void DrawWindowControls(Vector2 topRight, ReadOnlySpan<M3WindowAction> actions, float pinWidth)
    {
        if (IsClickthrough)
        {
            DrawClickthroughRecovery(topRight);
            return;
        }

        if (pinWidth > 0f)
        {
            // Same unpin control the other windows show while pinned.
            ImGui.SetCursorScreenPos(new Vector2(topRight.X - pinWidth - M3Widgets.WindowActionsSize(actions.Length).X, topRight.Y));
            if (M3Widgets.IconButton("##unpin_gather", FontAwesomeIcon.Thumbtack, "Unpin window", tint: M3.Scheme.Primary))
                IsPinned = false;
        }

        var pressed = M3Widgets.WindowActions("##gather_window_actions", topRight, actions, out var closed,
            M3.Scheme.SurfaceContainerHigh, "Close Gather Window");
        if (pressed == 0)
        {
            ToggleCollapsed();
        }
        else if (pressed == 1)
        {
            ImGui.OpenPopup(WindowOptionsPopup);
        }

        if (closed)
        {
            GatherBuddy.Config.ShowGatherWindow = false;
            GatherBuddy.Config.Save();
            IsOpen = false;
        }
    }

    private void DrawClickthroughRecovery(Vector2 topRight)
    {
        var size = new Vector2(M3Widgets.IconButtonSize);
        var position = new Vector2(topRight.X - size.X, topRight.Y);
        var padding = ImGui.GetStyle().TouchExtraPadding;
        if (ImGui.IsMouseHoveringRect(position - padding, position + size + padding))
        {
            // Match RebornMaterial's recovery control: only this button accepts input.
            ImGuiP.GetCurrentWindow().Flags &= ~ImGuiWindowFlags.NoInputs;
            if (!ImGuiHelpers.CheckIsWindowOnMainViewport())
                ImGui.GetWindowViewport().Flags &= ~ImGuiViewportFlags.NoInputs;
        }

        ImGui.SetCursorScreenPos(position);
        using var alpha = ImRaii.PushStyle(ImGuiStyleVar.Alpha, 1f);
        if (M3Widgets.IconButton("##disable_gather_clickthrough", FontAwesomeIcon.MousePointer, "Disable clickthrough",
                tint: M3.Scheme.Primary))
            IsClickthrough = false;
    }

    private void ResetWindowLayout()
    {
        var viewport = ImGui.GetWindowViewport();
        if (viewport.IsNull)
            viewport = ImGui.GetMainViewport();

        var size = DefaultExpandedSize * M3.Scale;
        _resetWindowPosition = viewport.WorkPos + (viewport.WorkSize - size) * 0.5f;
        _expandedSize = size;
        _restoreExpandedSize = true;
        _collapsed = false;
        _lastSize = Vector2.Zero;
        _lastDrawCollapsed = false;
        _newPosition = null;
    }

    public override void Draw()
    {
        var blur = AllowBackgroundBlur ? _backgroundBlur.GetValueOrDefault() : 0f;
        if (blur > 0f)
        {
            var position = ImGui.GetWindowPos();
            ImGuiHelpers.PrependBlurBehind(ImGui.GetWindowDrawList(), position, position + ImGui.GetWindowSize(),
                blur * 3f, M3.ShapeSmall);
        }
        if (MaterialUI.UsesDefaultWindowBackground(ColorId.GatherWindowBackground))
            M3Draw.WindowBackdrop(M3.ShapeSmall, alpha: BgAlpha ?? float.Lerp(1f, 0.45f, blur));

        var actionsLocked = CraftingGatherBridge.LocksGatherWindowActions;
        using (ImRaii.PushStyle(ImGuiStyleVar.ItemSpacing, ImGui.GetStyle().ItemSpacing with { Y = M3.Space1 / 2f }))
            DrawHeader(actionsLocked);
        if (M3WindowFold.DrawOptionsPopup(this, WindowOptionsPopup, ref _windowOpacity, ref _backgroundBlur))
        {
            ResetWindowLayout();
            return;
        }
        if (_collapsed || !IsOpen)
        {
            CheckAnchorPosition();
            return;
        }

        using (ImRaii.PushColor(ImGuiCol.Separator, M3.Scheme.OutlineVariant))
            ImGui.Separator();

        DrawGatherStatus(actionsLocked);
        DrawItemList(actionsLocked);
        CheckAnchorPosition();
    }

    private void DrawItemList(bool actionsLocked)
    {
        using var body = ImRaii.Child("##gather_items", -Vector2.One, false);
        if (!body)
            return;

        foreach (var (item, loc, time, quantity) in _data)
            DrawItem(item, loc, time, quantity, actionsLocked);
    }
}
