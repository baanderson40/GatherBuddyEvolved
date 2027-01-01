using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Windowing;
using Dalamud.Interface.Utility.Raii;
using GatherBuddy.Crafting;
using GatherBuddy.RebornUI;
using RebornMaterial;
using System;
using System.Collections.Generic;
using System.Numerics;
using GatherBuddy.Automation;


namespace GatherBuddy.Gui;

public class CraftingStatusWindow : M3PanelWindow
{
    private const string WindowId = "Crafting Status###GatherBuddyCraftingStatus";
    private static readonly M3WindowAction[] CraftingStatusWindowActions =
    [
        new("##craft_vulcan", FontAwesomeIcon.Hammer, "Open Vulcan's crafting lists"),
    ];
    private static readonly Vector2 DefaultSize = new(360f, 260f);
    private new static readonly WindowSizeConstraints DefaultConstraints = new()
    {
        MinimumSize = new Vector2(300f, 160f),
        MaximumSize = new Vector2(420f, float.MaxValue),
    };

    private CraftingQueueProcessor? _queueProcessor;
    private bool? _pendingCollapseState = null;
    private bool _requestFocus = false;
    private IReadOnlyList<CraftingListItem>? _cachedEstimateQueue = null;
    private CraftingListConsumableSettings? _cachedEstimateConsumables = null;
    private long[] _cachedRemainingEstimatesByIndex = [];
    private int _cachedEstimateQueueCount = -1;
    private int _cachedEstimateActionDelayMs = -1;
    private long _cachedSolutionRevision = -1;
    private long _cachedEstimateQueueRevision = -1;
    private long _cachedTimingRevision = -1;
    private long _nextSolutionEstimateRefreshMs;
    private (int Mode, bool Specialist, int AdaptiveTier) _cachedEstimateSolverSettings;

    public CraftingStatusWindow()
        : base(WindowId, "Crafting Status", DefaultSize, DefaultConstraints)
    {
        IsOpen = false;
        ShowCloseButton = true;
        RespectCloseHotkey = true;
        BlocksGameInput = false;
    }

    public void SetQueueProcessor(CraftingQueueProcessor? processor)
    {
        _queueProcessor = processor;
        ResetRemainingEstimateCache();
        if (!HasActiveQueue)
        {
            IsOpen = false;
            _pendingCollapseState = null;
            _requestFocus = false;
            return;
        }

        OpenOrRestore();
    }

    public bool HasActiveQueue
        => _queueProcessor != null || CraftingGatherBridge.HasFolderRun || CraftingGatherBridge.HasPendingCraftingStart;

    public bool HasStatus
        => HasActiveQueue || GatherBuddy.AutoRetainerIntegration is { } integration
            && (integration.Coordinator.YieldRequested || integration.Completion.State != AutoRetainerCompletionState.Idle);

    public void OpenOrRestore()
    {
        if (!HasStatus)
        {
            return;
        }

        IsOpen = true;
        _pendingCollapseState = false;
        _requestFocus = true;
    }

    protected override (string Text, Vector4? Color) Status
        => (string.Empty, null);

    // A run in progress must not be dismissed; minimizing is still allowed.
    private bool RunInProgress
        => CraftingGatherBridge.HasFolderRun || CraftingGatherBridge.HasPendingCraftingStart
            || _queueProcessor is { } processor && processor.CurrentState is not (CraftingQueueProcessor.QueueState.Complete
                or CraftingQueueProcessor.QueueState.Cancelled or CraftingQueueProcessor.QueueState.BlockedByMaterials
                or CraftingQueueProcessor.QueueState.AcquisitionFailed);

    protected override void PreDrawFold()
    {
        var closable = !RunInProgress;
        ShowCloseButton = closable;
        RespectCloseHotkey = closable;
        var title = IsMinimized && _queueProcessor != null
            ? GetStatusHeader(_queueProcessor, _queueProcessor.CurrentState, _queueProcessor.Paused,
                GatherBuddy.AutoRetainerIntegration?.Coordinator is { YieldRequested: true } coordinator ? coordinator : null)
            : "Crafting Status";
        WindowName = $"{title}###GatherBuddyCraftingStatus";

        if (_pendingCollapseState.HasValue)
        {
            ImGui.SetNextWindowCollapsed(_pendingCollapseState.Value, ImGuiCond.Always);
            _pendingCollapseState = null;
        }

        if (_requestFocus)
        {
            ImGui.SetNextWindowFocus();
            _requestFocus = false;
        }
    }

    protected override M3WindowAction[] WindowActions
        => CraftingStatusWindowActions;

    protected override void OnWindowAction(int index)
    {
        if (index == 0)
            GatherBuddy.VulcanWindow?.RestoreWindow();
    }

    private static AutoRetainerCoordinator? ActiveHandoff
        => GatherBuddy.AutoRetainerIntegration?.Coordinator is { YieldRequested: true } coordinator ? coordinator : null;

    /// <summary>Caution section below the pill, styled like the Materials window's banners.</summary>
    private static void DrawFault(string id, string? text)
    {
        if (!string.IsNullOrWhiteSpace(text))
            M3Widgets.Banner(id, text, M3Severity.Warning, FontAwesomeIcon.ExclamationTriangle);
    }

    private static void DrawHandoffFault()
    {
        if (GatherBuddy.AutoRetainerIntegration is not { } integration || integration.Coordinator.State != AutoRetainerHandoffState.Failed)
            return;

        DrawFault("##ar_fault", integration.Coordinator.Status);
        M3Text.Draw("Stop AutoRetainer and return to the original character. Restore required AutoRetainer IPC if unavailable. Recovery leaves retained work paused; resume it manually after checking it.",
            M3TextStyle.Muted, true);
        if (M3Widgets.Button("##recoverAutoRetainer", "Recover AutoRetainer handoff", M3ButtonStyle.Tonal, FontAwesomeIcon.Sync))
            integration.Recover();
    }

    private static void DrawDetailsText(params string?[] lines)
    {
        if (!ImGui.CollapsingHeader("Details"))
            return;
        foreach (var line in lines)
            if (!string.IsNullOrWhiteSpace(line))
                M3Text.Draw(line, M3TextStyle.Muted, true);
    }

    /// <summary>Pill-only status for paths with no crafting processor: queued start, blocked folder, AutoRetainer handoff or completion.</summary>
    private bool DrawNoQueueStatus()
    {
        if (CraftingGatherBridge.PendingCraftingStartMessage is { } pending)
        {
            ReportFocus();
            if (ActiveHandoff is { } owner)
            {
                DrawHandoffPill(owner);
                DrawHandoffFault();
                DrawDetailsText(pending, owner.State == AutoRetainerHandoffState.Failed ? null : owner.Status);
            }
            else
            {
                DrawStatusPill(CraftingStatusPresentation.GetPendingStartHeader(), M3.Severity(M3Severity.Info), FontAwesomeIcon.HourglassHalf, false);
                DrawDetailsText(pending);
            }
            if (M3Widgets.Button("##cancel_pending_craft", "Cancel queued craft", M3ButtonStyle.Danger, FontAwesomeIcon.Stop))
                CraftingGatherBridge.StopQueue();
            return true;
        }
        return false;
    }

    protected override void DrawContents()
    {
        if (DrawNoQueueStatus())
            return;
        if (CraftingGatherBridge.FolderCurrentListName is { } currentList)
        {
            DrawCurrentListName(currentList);
            if (ImGui.CollapsingHeader("List queue"))
            {
                foreach (var line in CraftingGatherBridge.ListQueueLines())
                    M3Text.Draw(line, M3TextStyle.Muted, true);
            }
        }
        if (CraftingGatherBridge.FolderBlockedReason is { } reason)
        {
            ReportFocus();
            var retrying = CraftingGatherBridge.FolderRetryPending;
            if (ActiveHandoff is { } owner)
            {
                DrawHandoffPill(owner);
                DrawHandoffFault();
                DrawDetailsText(reason, owner.State == AutoRetainerHandoffState.Failed ? null : owner.Status);
            }
            else
            {
                DrawStatusPill(CraftingStatusPresentation.GetFolderBlockedHeader(retrying),
                    M3.Severity(M3Severity.Warning), retrying ? FontAwesomeIcon.Sync : FontAwesomeIcon.ExclamationTriangle, false);
                DrawFault("##folder_fault", reason);
            }
            // An AutoRetainer start retry can be forced early; other retries are short polls.
            if (!retrying || CraftingGatherBridge.FolderAutoRetainerRetryPending)
            {
                if (M3Widgets.Button("##resume_folder", "Resume", M3ButtonStyle.Filled, FontAwesomeIcon.Play))
                    CraftingGatherBridge.ResumeFolder();
                ImGui.SameLine(0, M3.Space1);
            }
            if (M3Widgets.Button("##stop_folder", CraftingGatherBridge.IsRepeatingList ? "Stop repeats" : "Stop folder",
                    M3ButtonStyle.Danger, FontAwesomeIcon.Stop))
                CraftingGatherBridge.StopQueue();
            return;
        }
        if (_queueProcessor == null)
        {
            DrawAutoRetainerOnly();
            return;
        }

        ReportFocus();
        var currentState = _queueProcessor.CurrentState;
        var currentIndex = _queueProcessor.CurrentQueueIndex;
        var currentItem = _queueProcessor.CurrentRecipeItem;
        var complete = currentState == CraftingQueueProcessor.QueueState.Complete;
        var paused = _queueProcessor.Paused;
        var totalCount = _queueProcessor.QueueCount;
        var handoff = ActiveHandoff;
        var header = GetStatusHeader(_queueProcessor, currentState, paused, handoff, out var recipeName);

        var (_, stateTone, stateIcon) = DescribeState(currentState, paused);
        var isHunt = currentState == CraftingQueueProcessor.QueueState.HuntingMaterials;
        if (handoff != null)
        {
            var failed = handoff.State == AutoRetainerHandoffState.Failed;
            stateTone = M3.Severity(failed ? M3Severity.Warning : M3Severity.Info);
            stateIcon = failed ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.Sync;
            isHunt = false;
        }
        else if (isHunt && !paused)
            stateIcon = FontAwesomeIcon.Crosshairs;
        DrawStatusPill(header, stateTone, stateIcon, isHunt);
        DrawHandoffFault();

        if (handoff == null && currentState == CraftingQueueProcessor.QueueState.AcquisitionFailed)
            DrawFault("##acquisition_fault", _queueProcessor.AcquisitionStatus);
        if (handoff == null && paused && !string.IsNullOrWhiteSpace(_queueProcessor.PauseReason))
            DrawFault("##pause_fault", _queueProcessor.PauseReason);

        if (currentState == CraftingQueueProcessor.QueueState.AwaitingMarketboardApproval
            && _queueProcessor.MarketboardPurchaseProposal is { } proposal)
        {
            M3Text.Draw($"{proposal.ItemName} · {(proposal.IsHq ? "HQ" : "NQ")} × {proposal.Quantity:N0} on {proposal.WorldName}",
                M3TextStyle.Body, true);
            M3Text.Draw($"Shortage {proposal.RemainingShortage:N0}; stack limit {proposal.MaximumStackTotal:N0} gil; " +
                $"estimated total to cover shortage {proposal.EstimatedPlanTotal:N0} gil including tax.",
                M3TextStyle.Muted, true);
            if (M3Widgets.Button("##approveMarketboardStack", $"Approve stack (up to {proposal.MaximumStackTotal:N0} gil)",
                    M3ButtonStyle.Filled, FontAwesomeIcon.ShoppingCart))
                _queueProcessor.ApproveMarketboardPurchase();
        }

        if (currentState == CraftingQueueProcessor.QueueState.BlockedByMaterials)
        {
            var blockedText = "Remaining work is retained. Add materials and recheck without purchases, or explicitly retry acquisition under the captured run policy.";
            if (!string.IsNullOrWhiteSpace(_queueProcessor.AcquisitionStatus))
                blockedText = $"{_queueProcessor.AcquisitionStatus}\n{blockedText}";
            DrawFault("##blockedMaterials", blockedText);
            if (M3Widgets.Button("##recheckMaterials", "Recheck materials (no purchases)", M3ButtonStyle.Tonal, FontAwesomeIcon.Sync))
                _queueProcessor.RecheckAcquiredMaterials();
            if (_queueProcessor.CanRetryMaterialAcquisition
             && M3Widgets.Button("##retryAcquisition", "Retry acquisition", M3ButtonStyle.Outlined, FontAwesomeIcon.Redo,
                    tooltip: "May spend gil/current-GC seals allowed by the captured policy, then gather remaining supported materials. Earlier purchase spending still counts toward the run cap."))
                _queueProcessor.RetryMaterialAcquisition();
        }

        var progress = _queueProcessor.Progress;
        using (M3Card.Begin("##craftProgress", "Craft progress", FontAwesomeIcon.Tasks, M3.AccentFor(0)))
        {
            M3Text.Draw($"{progress.ConfirmedCrafts} / {progress.RequestedCrafts} crafts confirmed", M3TextStyle.Muted);
            M3Tooltip.Hovered("Counts expanded craft entries, not output item units. Only inventory-confirmed output advances successful crafts; explicit skips are excluded.");
            var progressWidth = MathF.Max(1f, ImGui.GetContentRegionAvail().X - M3Card.RightInset);
            M3Widgets.LinearProgress(new Vector2(progressWidth, 6f * M3.Scale), progress.RequestedCrafts > 0
                ? Math.Clamp((float)progress.ConfirmedCrafts / progress.RequestedCrafts, 0f, 1f) : 0f);
            M3Text.Draw($"{progress.RemainingCrafts} crafts remaining", M3TextStyle.Muted);
            if (progress.ExplicitSkips > 0)
                M3Text.Draw($"{progress.ExplicitSkips} explicitly skipped", M3TextStyle.Warning);
        }

        if (ShouldShowRemainingEstimate(currentState))
        {
            M3Text.Draw($"About {CraftingTimeEstimator.FormatDuration(GetRemainingEstimate(currentIndex))} left", M3TextStyle.Muted);
            M3Tooltip.Hovered("Estimate uses the active craft path for each queue item. Excludes gathering, repairs, and job switching.");
        }
        else if (!ShouldRetainRemainingEstimateCache(currentState))
        {
            ResetRemainingEstimateCache();
        }

        ImGui.Dummy(new Vector2(StatusContentWidth, M3.Space1));
        if (complete && !CraftingGatherBridge.HasFolderRun)
        {
            if (M3Widgets.Button("##craft_close", "Close", M3ButtonStyle.Filled, FontAwesomeIcon.Check))
            {
                IsOpen = false;
                _queueProcessor = null;
            }
            return;
        }

        var retainedStop = currentState is CraftingQueueProcessor.QueueState.BlockedByMaterials
            or CraftingQueueProcessor.QueueState.AcquisitionFailed or CraftingQueueProcessor.QueueState.Cancelled;
        if (!retainedStop && (!paused || handoff?.IsStopping != true))
        {
            if (paused)
            {
                using (ImRaii.Disabled(handoff != null))
                {
                    if (M3Widgets.Button("##craft_resume", "Resume", M3ButtonStyle.Filled, FontAwesomeIcon.Play))
                        _queueProcessor.Resume();
                }
            }
            else if (M3Widgets.Button("##craft_pause", "Pause", M3ButtonStyle.Tonal, FontAwesomeIcon.Pause,
                         tooltip: "Pause queue processing. An active crafting action may finish first."))
            {
                _queueProcessor.Pause();
            }

            ImGui.SameLine(0, M3.Space1);
        }

        var stopLabel = CraftingGatherBridge.IsRepeatingList ? "Stop repeats"
            : CraftingGatherBridge.HasFolderRun ? "Stop folder" : "Stop queue";
        if (M3Widgets.Button("##craft_stop", stopLabel, M3ButtonStyle.Danger, FontAwesomeIcon.Stop))
        {
            CraftingGatherBridge.StopQueue();
            return;
        }

        var completionEnabled = GatherBuddy.Config.AutoGatherConfig.EnableAutoRetainerWhenFinished;
        if (M3Widgets.RowSwitch("AutoRetainer when finished##craftCompletionHandoff", ref completionEnabled))
        {
            AutoRetainerCompletionPreference.SetEnabled(completionEnabled);
            GatherBuddy.Config.Save();
        }

        if (ImGui.CollapsingHeader("Details"))
        {
            if (currentItem != null)
            {
                var recipeProgress = CraftingStatusPresentation.GetRecipeProgress(_queueProcessor.Queue, currentIndex, currentItem.RecipeId);
                var label = handoff != null ? "Parked recipe" : CraftingStatusPresentation.IsRecipePhase(currentState) ? "Current recipe" : "Next queued recipe";
                M3Text.Draw($"{label}: {recipeProgress.ConfirmedCrafts} / {recipeProgress.RequestedCrafts} crafts confirmed", M3TextStyle.Body, true);
                if ((handoff != null || !CraftingStatusPresentation.IsRecipePhase(currentState)) && recipeName != null)
                    M3Text.Draw(recipeName, M3TextStyle.Muted, true);
            }
            M3Text.Draw($"Queue entries remaining: {Math.Max(0, totalCount - Math.Max(0, currentIndex))}", M3TextStyle.Muted);
            if (handoff != null && handoff.State != AutoRetainerHandoffState.Failed) M3Text.Draw(handoff.Status, M3TextStyle.Muted, true);
            if (!string.IsNullOrEmpty(_queueProcessor.RetainerCoordinationStatus)
                && currentState is CraftingQueueProcessor.QueueState.NavigatingToRetainerBell
                    or CraftingQueueProcessor.QueueState.WithdrawingFromRetainer
                    or CraftingQueueProcessor.QueueState.WaitingForRetainerTravel)
                M3Text.Draw(_queueProcessor.RetainerCoordinationStatus, M3TextStyle.Muted, true);
            if (!string.IsNullOrEmpty(_queueProcessor.RestockOutcomeText))
                M3Text.Draw(_queueProcessor.RestockOutcomeText, M3TextStyle.Muted, true);
            if (_queueProcessor.IsAcquiringMaterials && !string.IsNullOrWhiteSpace(_queueProcessor.AcquisitionStatus)
                && currentState is not (CraftingQueueProcessor.QueueState.BlockedByMaterials or CraftingQueueProcessor.QueueState.AcquisitionFailed))
                M3Text.Draw(_queueProcessor.AcquisitionStatus, M3TextStyle.Muted, true);
            if (currentState == CraftingQueueProcessor.QueueState.HuntingMaterials && GatherBuddy.MobHunt.Progress is { } huntProgress)
                M3Text.Draw($"{huntProgress.Acquired}/{huntProgress.Needed} drops acquired", M3TextStyle.Muted, true);
            if (currentState is CraftingQueueProcessor.QueueState.BlockedByMaterials or CraftingQueueProcessor.QueueState.AcquisitionFailed)
            {
                foreach (var shortage in _queueProcessor.AcquisitionShortages)
                    M3Text.Draw(shortage, M3TextStyle.Muted, true);
            }
        }
    }

    private static void DrawHandoffPill(AutoRetainerCoordinator handoff)
    {
        var failed = handoff.State == AutoRetainerHandoffState.Failed;
        DrawStatusPill(CraftingStatusPresentation.GetHandoffHeader(handoff.State),
            M3.Severity(failed ? M3Severity.Warning : M3Severity.Info),
            failed ? FontAwesomeIcon.ExclamationTriangle : FontAwesomeIcon.Sync, false);
    }

    private static void DrawAutoRetainerOnly()
    {
        if (GatherBuddy.AutoRetainerIntegration is not { } integration)
        {
            DrawStatusPill("Idle", M3.Severity(M3Severity.Info), FontAwesomeIcon.HourglassHalf, false);
            return;
        }

        if (ActiveHandoff is { } handoff)
        {
            var failed = handoff.State == AutoRetainerHandoffState.Failed;
            DrawHandoffPill(handoff);
            DrawHandoffFault();
            if (!failed)
                DrawDetailsText(handoff.Status);
            return;
        }

        var completion = integration.Completion;
        if (CraftingStatusPresentation.GetCompletionHeader(completion.State) is not { } label)
        {
            DrawStatusPill("Idle", M3.Severity(M3Severity.Info), FontAwesomeIcon.HourglassHalf, false);
            return;
        }

        var severity = completion.State switch
        {
            AutoRetainerCompletionState.Failed or AutoRetainerCompletionState.Cancelled => M3Severity.Warning,
            AutoRetainerCompletionState.HandedOff or AutoRetainerCompletionState.AlreadyEnabled => M3Severity.Success,
            _ => M3Severity.Info,
        };
        DrawStatusPill(label, M3.Severity(severity), severity switch
        {
            M3Severity.Warning => FontAwesomeIcon.ExclamationTriangle,
            M3Severity.Success => FontAwesomeIcon.CheckCircle,
            _ => FontAwesomeIcon.HourglassHalf,
        }, false);
        if (completion.State == AutoRetainerCompletionState.Failed)
            DrawFault("##ar_completion_fault", completion.Status);
        else
            DrawDetailsText(completion.Status);
    }

    // Use the same available content width as the progress card and collapsing headers.
    private static float StatusContentWidth => MathF.Max(1f, ImGui.GetContentRegionAvail().X);

    private static void DrawCurrentListName(string name)
    {
        using var font = M3Text.Push(M3TextStyle.Heading);
        var shown = M3Navigation.Truncate(name, StatusContentWidth);
        ImGui.TextUnformatted(shown);
        if (shown != name)
            M3Tooltip.Hovered(name);
    }

    private static void DrawStatusPill(string header, Vector4 tone, FontAwesomeIcon icon, bool isHunt)
    {
        var width = StatusContentWidth;
        var pillChrome = M3Widgets.PillSize(string.Empty, icon);
        var shown = isHunt ? FitHuntHeader(header, icon, width) : header;
        shown = M3Navigation.Truncate(shown, MathF.Max(1f, width - pillChrome.X));

        ImGui.Dummy(new Vector2(width, pillChrome.Y));
        var min = ImGui.GetItemRectMin();
        var max = ImGui.GetItemRectMax();
        var drawList = ImGui.GetWindowDrawList();
        var rounding = pillChrome.Y * 0.5f;
        drawList.AddRectFilled(min, max, M3.U32(tone, 0.13f), rounding);
        drawList.AddRect(min, max, M3.U32(tone, 0.40f), rounding, ImDrawFlags.None, M3.Scale);

        var centerY = (min.Y + max.Y) * 0.5f;
        var inset = 12f * M3.Scale;
        var iconSize = M3Draw.MeasureIcon(icon);
        M3Draw.Icon(drawList, icon, new Vector2(min.X + inset, centerY - iconSize.Y * 0.5f), tone);
        drawList.AddText(new Vector2(min.X + pillChrome.X - inset, centerY - ImGui.GetTextLineHeight() * 0.5f),
            M3.TextU32(M3.Scheme.OnSurface, 0.95f), shown);

        if (shown != header)
            M3Tooltip.Hovered(header);
    }

    /// <summary>Shortens the item name, never the count, so the pill stays within <paramref name="maxWidth"/>.</summary>
    private static string FitHuntHeader(string header, FontAwesomeIcon icon, float maxWidth)
    {
        var split = header.LastIndexOf(" · ", StringComparison.Ordinal);
        if (split < 0 || M3Widgets.PillSize(header, icon).X <= maxWidth)
            return header;

        var name = header[..split];
        var count = header[split..];
        var room = maxWidth - M3Widgets.PillSize(count, icon).X;
        return room > 0f ? M3Navigation.Truncate(name, room) + count : header;
    }

    private static string GetStatusHeader(CraftingQueueProcessor processor, CraftingQueueProcessor.QueueState state,
        bool paused, AutoRetainerCoordinator? handoff)
        => GetStatusHeader(processor, state, paused, handoff, out _);

    private static uint? _lastCraftingRecipeId;

    private static string GetStatusHeader(CraftingQueueProcessor processor, CraftingQueueProcessor.QueueState state,
        bool paused, AutoRetainerCoordinator? handoff, out string? recipeName)
    {
        var currentItem = processor.CurrentRecipeItem;
        recipeName = null;
        if (currentItem != null
         && Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Recipe>()?.TryGetRow(currentItem.RecipeId, out var recipe) == true)
            recipeName = recipe.ItemResult.Value.Name.ExtractText();

        var gatherItemName = state == CraftingQueueProcessor.QueueState.WaitingForGather
            && ReferenceEquals(processor, CraftingGatherBridge.AutoRetainerQueue)
            && GatherBuddy.AutoGather.CurrentRequestedTarget is { } target
                ? target.Name[GatherBuddy.Language] : null;

        if (state == CraftingQueueProcessor.QueueState.HuntingMaterials && !paused && handoff == null)
            return CraftingStatusPresentation.GetHuntHeader(processor.ActiveHuntItemName ?? string.Empty);

        // The queue passes through the job-check state between crafts; only call it a switch when the job really differs.
        if (state == CraftingQueueProcessor.QueueState.WaitingForJobSwitch && currentItem != null
            && Dalamud.GameData.GetExcelSheet<Lumina.Excel.Sheets.Recipe>()?.TryGetRow(currentItem.RecipeId, out var jobRecipe) == true
            && Dalamud.Objects.LocalPlayer?.ClassJob.RowId == jobRecipe.CraftType.RowId + 8)
            state = CraftingQueueProcessor.QueueState.ReadyForCraft;

        // Repeated crafts of the same recipe keep showing Crafting instead of cycling through Preparing/Solving/Confirming.
        if (state == CraftingQueueProcessor.QueueState.Crafting) _lastCraftingRecipeId = currentItem?.RecipeId;
        else if (state is CraftingQueueProcessor.QueueState.ReadyForCraft or CraftingQueueProcessor.QueueState.WaitingForRaphaelSolution
                 or CraftingQueueProcessor.QueueState.WaitingForCraftResult or CraftingQueueProcessor.QueueState.WaitingForJobSwitch)
        {
            if (currentItem != null && _lastCraftingRecipeId == currentItem.RecipeId)
                state = CraftingQueueProcessor.QueueState.Crafting;
        }
        else _lastCraftingRecipeId = null;

        return CraftingStatusPresentation.GetHeader(state, paused, handoff?.State, recipeName,
            processor.ActivePurchaseItemName, gatherItemName);
    }

    private static (string Label, Vector4 Tone, FontAwesomeIcon Icon) DescribeState(CraftingQueueProcessor.QueueState state, bool paused)
    {
        if (paused && state != CraftingQueueProcessor.QueueState.Complete)
            return ("Paused", M3.Severity(M3Severity.Warning), FontAwesomeIcon.Pause);
        var label = state switch
        {
            CraftingQueueProcessor.QueueState.Idle => "Idle",
            CraftingQueueProcessor.QueueState.NavigatingToRetainerBell => "Retainer bell",
            CraftingQueueProcessor.QueueState.WaitingForGather => "Gathering materials",
            CraftingQueueProcessor.QueueState.HuntingMaterials => "Hunting materials",
            CraftingQueueProcessor.QueueState.PlanningMarketboard => "Checking Market Board",
            CraftingQueueProcessor.QueueState.AwaitingMarketboardApproval => "Market Board approval",
            CraftingQueueProcessor.QueueState.MarketboardTravel => "Market Board travel",
            CraftingQueueProcessor.QueueState.MarketboardPurchasing => "Market Board purchase",
            CraftingQueueProcessor.QueueState.MarketboardCleanup => "Market Board cleanup",
            CraftingQueueProcessor.QueueState.WaitingForJobSwitch => "Switching job",
            CraftingQueueProcessor.QueueState.Repairing => "Repairing",
            CraftingQueueProcessor.QueueState.ExtractingMateria => "Extracting materia",
            CraftingQueueProcessor.QueueState.WaitingForRaphaelSolution => "Solving",
            CraftingQueueProcessor.QueueState.ReadyForCraft => "Ready to craft",
            CraftingQueueProcessor.QueueState.Crafting => "Crafting",
            CraftingQueueProcessor.QueueState.Complete => "Complete",
            CraftingQueueProcessor.QueueState.BlockedByMaterials => "Materials blocked",
            CraftingQueueProcessor.QueueState.AcquisitionFailed => "Acquisition failed",
            _ => "Working",
        };
        return state == CraftingQueueProcessor.QueueState.Complete
            ? (label, M3.Severity(M3Severity.Success), FontAwesomeIcon.CheckCircle)
            : state is CraftingQueueProcessor.QueueState.Crafting or CraftingQueueProcessor.QueueState.ReadyForCraft
                ? (label, M3.Scheme.Primary, FontAwesomeIcon.Hammer)
                : (label, M3.Severity(M3Severity.Info), FontAwesomeIcon.HourglassHalf);
    }

    private void ResetRemainingEstimateCache()
    {
        _cachedEstimateQueue = null;
        _cachedEstimateConsumables = null;
        _cachedRemainingEstimatesByIndex = [];
        _cachedEstimateQueueCount = -1;
        _cachedEstimateActionDelayMs = -1;
    }

    private long GetRemainingEstimate(int currentIndex)
    {
        if (_queueProcessor == null)
        {
            return 0;
        }

        var queue = _queueProcessor.Queue;
        var consumables = _queueProcessor.ListConsumables;
        var actionDelayMs = GatherBuddy.Config.VulcanExecutionDelayMs;
        var solutionRevision = GatherBuddy.RaphaelSolveCoordinator.SolutionRevision;
        var queueRevision = _queueProcessor.EstimateQueueRevision;
        var timings = _queueProcessor.CraftTimings;
        var solverConfig = GatherBuddy.Config.RaphaelSolverConfig;
        var solverSettings = ((int)solverConfig.SolverMode, solverConfig.RaphaelAllowSpecialistActions,
            solverConfig.AdaptiveCollectabilityTier);
        var now = Environment.TickCount64;
        if (ReferenceEquals(_cachedEstimateQueue, queue)
         && ReferenceEquals(_cachedEstimateConsumables, consumables)
         && _cachedEstimateQueueCount == queue.Count
         && _cachedEstimateActionDelayMs == actionDelayMs
         && _cachedEstimateQueueRevision == queueRevision
         && _cachedTimingRevision == timings.Revision
         && _cachedEstimateSolverSettings == solverSettings
         && (_cachedSolutionRevision == solutionRevision || now < _nextSolutionEstimateRefreshMs))
        {
            return GetCachedRemainingEstimateAtIndex(currentIndex);
        }

        _cachedEstimateQueue = queue;
        _cachedEstimateConsumables = consumables;
        _cachedEstimateQueueCount = queue.Count;
        _cachedEstimateActionDelayMs = actionDelayMs;
        _cachedSolutionRevision = solutionRevision;
        _cachedEstimateQueueRevision = queueRevision;
        _cachedTimingRevision = timings.Revision;
        _cachedEstimateSolverSettings = solverSettings;
        // Coalesce background solve bursts; confirmed craft samples still refresh immediately.
        _nextSolutionEstimateRefreshMs = now + 500;
        _cachedRemainingEstimatesByIndex = BuildRemainingEstimates(queue, actionDelayMs, consumables, timings);
        return GetCachedRemainingEstimateAtIndex(currentIndex);
    }

    private long GetCachedRemainingEstimateAtIndex(int currentIndex)
    {
        if (_cachedRemainingEstimatesByIndex.Length == 0 || currentIndex >= _cachedRemainingEstimatesByIndex.Length)
        {
            return 0;
        }

        var safeIndex = Math.Clamp(currentIndex, 0, _cachedRemainingEstimatesByIndex.Length - 1);
        return _cachedRemainingEstimatesByIndex[safeIndex];
    }

    private static long[] BuildRemainingEstimates(IReadOnlyList<CraftingListItem> queue, int actionDelayMs,
        CraftingListConsumableSettings? consumables, CraftTimingHistory timings)
    {
        if (queue.Count == 0)
        {
            return [];
        }

        var remainingByIndex = new long[queue.Count];
        // Expanded queue copies share one effective setup per recipe/original group.
        var estimatesByGroup = new Dictionary<(uint Recipe, bool Original), long>();
        long remainingMs = 0;
        for (var i = queue.Count - 1; i >= 0; i--)
        {
            var item = queue[i];
            if (!item.Options.Skipping)
            {
                var group = (item.RecipeId, item.IsOriginalRecipe);
                if (!estimatesByGroup.TryGetValue(group, out var estimate))
                    estimatesByGroup[group] = estimate = CraftingTimeEstimator.EstimateItemMs(item, actionDelayMs, consumables, timings);
                remainingMs += estimate;
            }
            remainingByIndex[i] = remainingMs;
        }

        return remainingByIndex;
    }

    private static bool ShouldShowRemainingEstimate(CraftingQueueProcessor.QueueState state)
    {
        // Shown for the whole per-craft cycle so the window layout does not jump between crafts.
        return state == CraftingQueueProcessor.QueueState.ReadyForCraft
            || state == CraftingQueueProcessor.QueueState.Crafting
            || state == CraftingQueueProcessor.QueueState.WaitingForJobSwitch
            || state == CraftingQueueProcessor.QueueState.WaitingForRaphaelSolution
            || state == CraftingQueueProcessor.QueueState.WaitingForCraftResult;
    }

    private static bool ShouldRetainRemainingEstimateCache(CraftingQueueProcessor.QueueState state)
    {
        return state == CraftingQueueProcessor.QueueState.ReadyForCraft
            || state == CraftingQueueProcessor.QueueState.Crafting
            || state == CraftingQueueProcessor.QueueState.WaitingForJobSwitch
            || state == CraftingQueueProcessor.QueueState.WaitingForRaphaelSolution
            || state == CraftingQueueProcessor.QueueState.WaitingForCraftResult
            || state == CraftingQueueProcessor.QueueState.Repairing
            || state == CraftingQueueProcessor.QueueState.ExtractingMateria;
    }

    private static string GetStateDisplayName(CraftingQueueProcessor.QueueState state)
    {
        return state switch
        {
            CraftingQueueProcessor.QueueState.Idle => "Idle",
            CraftingQueueProcessor.QueueState.NavigatingToRetainerBell => "Navigating to Retainer Bell",
            CraftingQueueProcessor.QueueState.WaitingForGather => "Gathering Materials",
            CraftingQueueProcessor.QueueState.WaitingForJobSwitch => "Switching Job",
            CraftingQueueProcessor.QueueState.Repairing => "Repairing Equipment",
            CraftingQueueProcessor.QueueState.ExtractingMateria => "Extracting Materia",
            CraftingQueueProcessor.QueueState.WaitingForRaphaelSolution => "Solving with Raphael",
            CraftingQueueProcessor.QueueState.ReadyForCraft => "Ready to Craft",
            CraftingQueueProcessor.QueueState.Crafting => "Crafting",
            CraftingQueueProcessor.QueueState.Complete => "Complete",
            _ => "Unknown"
        };
    }

    private (int currentCraft, int totalCrafts) GetCurrentRecipeCraftNumbers()
    {
        if (_queueProcessor == null)
        {
            return (0, 0);
        }

        var currentItem = _queueProcessor.CurrentRecipeItem;
        if (currentItem == null)
        {
            return (0, 0);
        }

        var currentIndex = _queueProcessor.CurrentQueueIndex;
        var currentRecipeId = currentItem.RecipeId;

        var firstIndex = currentIndex;
        while (firstIndex > 0)
        {
            var prevItem = GetQueueItemAt(firstIndex - 1);
            if (prevItem == null || prevItem.RecipeId != currentRecipeId)
            {
                break;
            }

            firstIndex--;
        }

        var lastIndex = currentIndex;
        while (lastIndex < _queueProcessor.QueueCount - 1)
        {
            var nextItem = GetQueueItemAt(lastIndex + 1);
            if (nextItem == null || nextItem.RecipeId != currentRecipeId)
            {
                break;
            }

            lastIndex++;
        }

        var currentCraftNumber = currentIndex - firstIndex + 1;
        var totalCrafts = lastIndex - firstIndex + 1;

        return (currentCraftNumber, totalCrafts);
    }

    private CraftingListItem? GetQueueItemAt(int index)
    {
        if (_queueProcessor == null || index < 0 || index >= _queueProcessor.QueueCount)
        {
            return null;
        }

        return _queueProcessor.Queue[index];
    }

}
