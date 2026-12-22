using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

public enum ExecutionWorkOrderMode
{
    DryRun = 0,
    Guided = 1,
    Automated = 2,
}

/// <summary>
/// Safety-critical Execution Work Order interface unifying Dry Run simulation,
/// Guided step-by-step verified execution, and Automated movement state-machine monitoring
/// without ever bypassing PlanValidationService or ExecutionCoordinator.
/// </summary>
public sealed class ExecutionWindow
{
    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadataService;
    private readonly AutomatedExecutionSettings _automatedSettings;

    // Execution plan calculation callback
    private readonly Action _onCalculateExecutionPlan;

    // Dry-run callbacks
    private readonly Action _onLoadDryRun;

    // Guided callbacks
    private readonly Action _onStartGuided;
    private readonly Action<string> _onExecuteGuidedOperation;
    private readonly Action _onRefreshLiveScan;
    private readonly Action _onCompleteGuidedStep;
    private readonly Action _onSkipGuidedStep;
    private readonly Action _onToggleGuidedHighlight;
    private readonly Action _onCancelGuided;

    // Automated callbacks
    private readonly Action _onStartAutomated;
    private readonly Action _onResumeAutomated;
    private readonly Action _onToggleAutomatedHighlight;
    private readonly Action _onEmergencyStopAutomated;
    private readonly Action _onReconcileAutomated;
    private readonly ExecutionPlanStepsWindow _executionPlanSteps;

    private ExecutionWorkOrderMode _selectedMode = ExecutionWorkOrderMode.DryRun;
    private bool _showExecutionStepsPane;
    private bool _isPlanLocked;
    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private ExecutionPlanStatus _executionPlanStatus = ExecutionPlanStatus.NotCalculated;
    private CalculatedExecutionPlan? _calculatedPlan;
    private string? _invalidationReason;

    // Dry-run state
    private DryRunSimulationSession? _dryRunSession;

    // Guided state
    private GuidedExecutionSession? _guidedSession;
    private bool _guidedHighlightEnabled = true;
    private string _guidedFeedback = string.Empty;
    private bool _guidedFeedbackIsError;

    // Automated state
    private AutomatedExecutionState _autoState = AutomatedExecutionState.Idle;
    private bool _autoHighlightEnabled = true;
    private ExecutionRunRecord? _autoRun;
    private IReadOnlyList<ExecutionMacroStep> _autoMacroSteps = [];
    private string _autoStatusMessage = "Idle.";
    private ulong? _autoWaitingRetainerId;
    private int _autoCurrentPass = 1;
    private int _autoDeferredCount;
    private int _autoSkippedCount;
    private ReconciliationReport? _autoReconciliation;
    private ExecutionCompletionReport? _completionReport;
    private IReadOnlyList<string> _containersNeedingRefresh = [];

    public ExecutionWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadataService,
        AutomatedExecutionSettings automatedSettings,
        Action onCalculateExecutionPlan,
        Action onLoadDryRun,
        Action onStartGuided,
        Action<string> onExecuteGuidedOperation,
        Action onRefreshLiveScan,
        Action onCompleteGuidedStep,
        Action onSkipGuidedStep,
        Action onToggleGuidedHighlight,
        Action onCancelGuided,
        Action onStartAutomated,
        Action onResumeAutomated,
        Action onToggleAutomatedHighlight,
        Action onEmergencyStopAutomated,
        Action onReconcileAutomated,
        ExecutionPlanStepsWindow executionPlanSteps)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadataService = metadataService;
        _automatedSettings = automatedSettings;
        _onCalculateExecutionPlan = onCalculateExecutionPlan;
        _onLoadDryRun = onLoadDryRun;
        _onStartGuided = onStartGuided;
        _onExecuteGuidedOperation = onExecuteGuidedOperation;
        _onRefreshLiveScan = onRefreshLiveScan;
        _onCompleteGuidedStep = onCompleteGuidedStep;
        _onSkipGuidedStep = onSkipGuidedStep;
        _onToggleGuidedHighlight = onToggleGuidedHighlight;
        _onCancelGuided = onCancelGuided;
        _onStartAutomated = onStartAutomated;
        _onResumeAutomated = onResumeAutomated;
        _onToggleAutomatedHighlight = onToggleAutomatedHighlight;
        _onEmergencyStopAutomated = onEmergencyStopAutomated;
        _onReconcileAutomated = onReconcileAutomated;
        _executionPlanSteps = executionPlanSteps;
    }

    public ExecutionWorkOrderMode SelectedMode
    {
        get => _selectedMode;
        set => _selectedMode = value;
    }

    public bool IsAutomatedRunning => _autoState is AutomatedExecutionState.Running
        or AutomatedExecutionState.WaitingForRetainer
        or AutomatedExecutionState.WaitingForAck;

    public void SetPlanLocked(bool isLocked)
    {
        _isPlanLocked = isLocked;
    }

    public void UpdatePlanContext(CharacterInventoryState? state, ReorganizationPlan? plan)
    {
        _state = state;
        _plan = plan;
    }

    public void UpdateExecutionPlanState(
        ExecutionPlanStatus status,
        CalculatedExecutionPlan? freshPlan,
        string? invalidationReason)
    {
        _executionPlanStatus = status;
        _calculatedPlan = status == ExecutionPlanStatus.Fresh ? freshPlan : null;
        _invalidationReason = invalidationReason;
    }

    private bool HasFreshExecutionPlan => _executionPlanStatus == ExecutionPlanStatus.Fresh && _calculatedPlan is not null;
    private ReorganizationPlan? ActiveExecutionPlan => HasFreshExecutionPlan ? _calculatedPlan!.Plan : null;
    private CharacterInventoryState? ActiveExecutionState => HasFreshExecutionPlan ? _calculatedPlan!.InventoryState : null;

    public void SetDryRunSession(DryRunSimulationSession? session)
    {
        _dryRunSession = session;
    }

    public void SetCompletionReport(ExecutionCompletionReport? report)
    {
        _completionReport = report;
    }

    public void UpdateRefreshPrompt(IReadOnlyList<string> containersNeedingRefresh)
    {
        _containersNeedingRefresh = containersNeedingRefresh ?? [];
    }

    public void UpdateGuidedSession(
        CharacterInventoryState? state,
        GuidedExecutionSession? session,
        bool highlightEnabled = true)
    {
        _state = state;
        _guidedSession = session;
        _guidedHighlightEnabled = highlightEnabled;
    }

    public void SetGuidedFeedback(string message, bool isError)
    {
        _guidedFeedback = message;
        _guidedFeedbackIsError = isError;
    }

    public void UpdateAutomatedView(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        AutomatedExecutionState machineState,
        ExecutionRunRecord? run,
        string statusMessage,
        ulong? waitingRetainerId,
        ReconciliationReport? reconciliation = null,
        IReadOnlyList<ExecutionMacroStep>? macroSteps = null,
        int deferredCount = 0,
        int skippedCount = 0,
        int currentPass = 1,
        bool highlightEnabled = true)
    {
        _state = state;
        _plan = plan;
        _autoState = machineState;
        _autoHighlightEnabled = highlightEnabled;
        _autoRun = run;
        _autoStatusMessage = statusMessage;
        _autoWaitingRetainerId = waitingRetainerId;
        if (macroSteps is not null)
        {
            _autoMacroSteps = macroSteps;
        }
        _autoDeferredCount = deferredCount;
        _autoSkippedCount = skippedCount;
        _autoCurrentPass = currentPass;
        if (reconciliation is not null)
        {
            _autoReconciliation = reconciliation;
        }
    }

    public void Draw()
    {
        var theme = _themeManager.Current;
        var p = theme.Palette;
        var s = theme.Style;

        // Top Mode Bar + Always-Visible Emergency Stop
        DrawTopModeHeader(theme);
        MaidPanel.DrawLaceSeparator(theme);

        // Plan Validation & Preconditions Strip
        DrawPreconditionsSummary(theme);
        ImGui.Spacing();

        if (_showExecutionStepsPane)
        {
            var availRegion = ImGui.GetContentRegionAvail();
            var tableChrome = (s.CellPadding.Y * 2f) + (2f * s.Scale);
            var splitHeight = MathF.Max(140f * s.Scale, availRegion.Y - tableChrome);
            if (ImGui.BeginTable("##ExecutionWithSteps", 2, ImGuiTableFlags.Resizable | ImGuiTableFlags.BordersInnerV))
            {
                var rightWidth = MathF.Min(
                    400f * s.Scale,
                    MathF.Max(260f * s.Scale, availRegion.X * 0.40f));
                ImGui.TableSetupColumn("##ExecMainCol", ImGuiTableColumnFlags.WidthStretch, 1.0f);
                ImGui.TableSetupColumn("##ExecStepsCol", ImGuiTableColumnFlags.WidthFixed, rightWidth);

                ImGui.TableNextColumn();
                using (var mainScroll = ImRaii.Child("##ExecutionMainScroll", new Vector2(0, splitHeight), false))
                {
                    if (mainScroll)
                    {
                        DrawSelectedModeView(theme);
                    }
                }

                ImGui.TableNextColumn();
                _executionPlanSteps.DrawPane(
                    splitHeight,
                    () => _showExecutionStepsPane = false,
                    overrideState: ActiveExecutionState,
                    overridePlan: ActiveExecutionPlan,
                    useOverridePlan: true,
                    unavailableMessage: _executionPlanStatus == ExecutionPlanStatus.Invalidated
                        ? (_invalidationReason ?? "Execution plan invalidated. Click 'Calculate Execution Plan' to recalculate from scratch.")
                        : "No execution plan calculated yet. Click 'Calculate Execution Plan' above.");

                ImGui.EndTable();
            }
        }
        else
        {
            DrawSelectedModeView(theme);
        }

        _ = p;
        _ = s;
    }

    private void DrawSelectedModeView(MaidTheme theme)
    {
        switch (_selectedMode)
        {
            case ExecutionWorkOrderMode.DryRun:
                DrawDryRunView(theme);
                break;
            case ExecutionWorkOrderMode.Guided:
                DrawGuidedView(theme);
                break;
            case ExecutionWorkOrderMode.Automated:
                DrawAutomatedView(theme);
                break;
        }
    }

    private void DrawTopModeHeader(MaidTheme theme)
    {
        var s = theme.Style;

        if (DrawModeButton("DRY RUN", _selectedMode == ExecutionWorkOrderMode.DryRun, theme))
        {
            _selectedMode = ExecutionWorkOrderMode.DryRun;
        }
        ImGui.SameLine(0, 6f * s.Scale);

        if (DrawModeButton("GUIDED MODE", _selectedMode == ExecutionWorkOrderMode.Guided, theme))
        {
            _selectedMode = ExecutionWorkOrderMode.Guided;
        }
        ImGui.SameLine(0, 6f * s.Scale);

        if (DrawModeButton("AUTOMATED MODE", _selectedMode == ExecutionWorkOrderMode.Automated, theme))
        {
            _selectedMode = ExecutionWorkOrderMode.Automated;
        }

        // Prominent Abort / Emergency Stop always visible in header
        var stopLabel = _isPlanLocked ? "ABORT & UNLOCK PLAN" : "EMERGENCY STOP";
        var stopW = ImGui.CalcTextSize(stopLabel).X + MaidIcon.CalcSize(FontAwesomeIcon.Stop).X + (48f * s.Scale);
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > stopW + 10f)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + avail - stopW);
        }
        else
        {
            ImGui.SameLine();
        }

        if (MaidButton.Danger(FontAwesomeIcon.Stop, stopLabel, theme, id: "emergencyStop"))
        {
            TriggerActiveEmergencyStop();
        }
    }

    private void TriggerActiveEmergencyStop()
    {
        if (IsAutomatedRunning || _autoState == AutomatedExecutionState.Paused)
        {
            _onEmergencyStopAutomated();
        }

        if (_guidedSession is not null && !_guidedSession.IsFinished)
        {
            _onCancelGuided();
        }

        if (_dryRunSession is not null && !_dryRunSession.IsFinished)
        {
            _dryRunSession.Cancel(DateTimeOffset.UtcNow);
        }
    }

    private static bool DrawModeButton(string label, bool active, MaidTheme theme)
        => active ? MaidButton.Primary(label, theme) : MaidButton.Neutral(label, theme);

    private void DrawPreconditionsSummary(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (_containersNeedingRefresh.Count > 0)
        {
            using (var panel = MaidPanel.BeginSubtlePanel("##InventoryRefreshPrompt", theme, Vector2.Zero, border: true))
            {
                StatusIndicator.DrawBadge(MaidSemanticStatus.RequiresReview, theme, "REFRESH NEEDED");
                ImGui.SameLine(0, 8f * s.Scale);
                ImGui.TextColored(
                    MaidColors.StatusReview,
                    "Open these inventories in-game to refresh live item counts (prevents stale/extra items):");
                ImGui.SameLine(0, 8f * s.Scale);
                if (MaidButton.Small("Scan Now##ScanNowRefresh", theme))
                {
                    _onRefreshLiveScan();
                }

                ImGui.PushStyleColor(ImGuiCol.Text, p.TextPrimary);
                ImGui.TextWrapped(string.Join(", ", _containersNeedingRefresh));
                ImGui.PopStyleColor();
            }
            ImGui.Spacing();
        }

        var plannerPlan = _plan;
        if (plannerPlan is null || _state is null || _state.CharacterContentId == 0)
        {
            ImGui.TextColored(p.TextMuted, "No reorganization plan loaded. Scan containers and inspect the Organizer first.");
            return;
        }

        if (plannerPlan.HasUnresolvedLimbo)
        {
            ImGui.TextColored(MaidColors.StatusReview,
                $"Decision Limbo Area · {plannerPlan.DecisionLimboSlotKeys.Count} leftover stack(s) must be resolved in the Planner before calculating an execution plan.");
            return;
        }

        if (!plannerPlan.IsComplete)
        {
            ImGui.TextColored(p.TextSecondary, $"Planner draft · {plannerPlan.UnassignedStackCount} stacks left to assign.");
            return;
        }

        var isGuidedRunning = _guidedSession is not null && !_guidedSession.IsFinished;
        var canCalculate = !IsAutomatedRunning && !isGuidedRunning && !_isPlanLocked;
        var calcLabel = _executionPlanStatus switch
        {
            ExecutionPlanStatus.Invalidated => "Recalculate Execution Plan",
            ExecutionPlanStatus.Fresh => "Recalculate Execution Plan",
            _ => "Calculate Execution Plan",
        };

        using (ImRaii.Disabled(!canCalculate))
        {
            var clicked = _executionPlanStatus == ExecutionPlanStatus.Fresh
                ? MaidButton.Secondary(FontAwesomeIcon.Calculator, calcLabel, theme, id: "calcExecPlan")
                : MaidButton.Primary(FontAwesomeIcon.Calculator, calcLabel, theme, id: "calcExecPlan");
            if (clicked)
            {
                _onCalculateExecutionPlan();
            }
        }

        ImGui.SameLine(0, 8f * s.Scale);

        if (!HasFreshExecutionPlan)
        {
            var isInvalidated = _executionPlanStatus == ExecutionPlanStatus.Invalidated;
            StatusIndicator.DrawBadge(
                isInvalidated ? MaidSemanticStatus.Error : MaidSemanticStatus.RequiresReview,
                theme,
                isInvalidated ? "PLAN INVALIDATED" : "NOT CALCULATED");
            ImGui.SameLine(0, 8f * s.Scale);
            ImGui.TextColored(
                isInvalidated ? MaidColors.StatusError : MaidColors.StatusReview,
                isInvalidated
                    ? (_invalidationReason ?? "Planner changed. Recalculate the execution plan from scratch before running any mode.")
                    : "Click 'Calculate Execution Plan' to build an execution plan from the current planner state.");
            return;
        }

        var plan = ActiveExecutionPlan!;
        var isValid = plan.Validation.IsValid && plan.MoveGraph.IsFeasible;
        StatusIndicator.DrawBadge(
            isValid ? MaidSemanticStatus.Successful : MaidSemanticStatus.Error,
            theme,
            isValid ? "PLAN VALIDATED" : "EXECUTION BLOCKED");

        if (_isPlanLocked)
        {
            ImGui.SameLine();
            MaidBadge.Draw(FontAwesomeIcon.Lock, "PLAN LOCKED (IMMUTABLE)", MaidColors.StatusReview, theme);
        }

        ImGui.SameLine();
        ImGui.TextColored(
            p.TextSecondary,
            $"Operations: {plan.MoveGraph.Operations.Count}   |   Retainers to Visit: {plan.MoveGraph.RetainersToVisit.Count}   |   Staging: {plan.MoveGraph.PeakStagingSlotsUsed}/{plan.MoveGraph.InitialFreePlayerSlots} free player slots   |   Warnings: {plan.Validation.Warnings.Count}");
        ImGui.SameLine();
        if (MaidButton.Small(FontAwesomeIcon.ListOl, "Show Execution Plan Steps", theme, active: _showExecutionStepsPane, id: "execShowMacroSteps"))
        {
            _showExecutionStepsPane = !_showExecutionStepsPane;
        }

        if (!isValid)
        {
            foreach (var err in plan.Validation.Errors.Take(3))
            {
                MaidIcon.DrawInline(FontAwesomeIcon.TimesCircle, MaidColors.StatusError, err);
            }
            if (!string.IsNullOrWhiteSpace(plan.MoveGraph.InfeasibilityReason) && plan.Validation.Errors.Count == 0)
            {
                MaidIcon.DrawInline(FontAwesomeIcon.TimesCircle, MaidColors.StatusError, plan.MoveGraph.InfeasibilityReason);
            }
        }
    }

    private void DrawDryRunView(MaidTheme theme)
    {
        var p = theme.Palette;
        ImGui.TextColored(p.AccentSecondary, "DRY RUN WORK ORDER — Simulates every wave in memory on a cloned snapshot with SimulationInvariantChecker. Zero in-game items are touched.");

        var execPlan = ActiveExecutionPlan;
        var canLoad = HasFreshExecutionPlan && execPlan is { IsComplete: true } && execPlan.Validation.IsValid && execPlan.MoveGraph.IsFeasible;
        using (ImRaii.Disabled(!canLoad))
        {
            if (MaidButton.Secondary("Load Current Plan into Dry Run", theme))
            {
                _onLoadDryRun();
            }
        }

        if (_dryRunSession is null)
        {
            ImGui.Spacing();
            DrawPreviewMoveGraphIfAvailable(theme);
            return;
        }

        var session = _dryRunSession;
        ImGui.SameLine();
        using (ImRaii.Disabled(session.IsFinished))
        {
            if (MaidButton.Primary("Step Next Operation", theme))
            {
                session.StepNext(DateTimeOffset.UtcNow);
            }
            ImGui.SameLine();
            if (MaidButton.Neutral("Run All Remaining", theme))
            {
                session.RunAllRemaining(DateTimeOffset.UtcNow);
            }
        }
        ImGui.SameLine();
        if (MaidButton.Neutral("Reset Simulation", theme))
        {
            session.Reset(DateTimeOffset.UtcNow);
        }

        var run = session.Run;
        var containerNames = session.InitialState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal);
        var completed = run.Entries.Count(e => e.Status == OperationJournalStatus.VerifiedAfter);
        var current = run.Entries.OrderBy(e => e.SequenceOrder).FirstOrDefault(e => e.Status == OperationJournalStatus.Pending);

        ImGui.Spacing();
        OperationTimeline.DrawCurrentOperationCard(
            current,
            completed,
            run.Entries.Count,
            containerNames,
            _metadataService,
            _assets,
            theme,
            "DRY RUN",
            preconditionsOk: session.InvariantViolations.Count == 0,
            sourceVerified: completed > 0 || current is not null,
            retainerConfirmed: session.SimulatedActiveRetainerId.HasValue || current?.RequiredRetainerId is null,
            operationIssued: completed > 0,
            postVerified: session.IsFinished && session.InvariantViolations.Count == 0);

        if (session.InvariantViolations.Count == 0)
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.CheckCircle,
                MaidColors.StatusSuccess,
                $"Invariants Verified (0 violations) — {session.LastStepFeedback}");
        }
        else
        {
            foreach (var v in session.InvariantViolations)
            {
                MaidIcon.DrawInline(FontAwesomeIcon.TimesCircle, MaidColors.StatusError, $"Invariant Violation: {v}");
            }
        }

        OperationTimeline.DrawJournalTimelineTable("##DryRunTimelineTbl", run.Entries, containerNames, _metadataService, _assets, theme);
    }

    private void DrawGuidedView(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        ImGui.TextColored(
            p.AccentSecondary,
            "GUIDED MODE — Follows the Execution Plan Steps with the in-game highlighter. Starts at Step 1, waits for you to open each inventory, and advances automatically as you grab and deposit items.");

        var execPlan = ActiveExecutionPlan;
        var canStart = HasFreshExecutionPlan && execPlan is { IsComplete: true } && execPlan.Validation.IsValid && execPlan.MoveGraph.IsFeasible && execPlan.MoveGraph.Operations.Count > 0;
        var isRunning = _guidedSession is not null && !_guidedSession.IsFinished;
        using (ImRaii.Disabled(!canStart))
        {
            if (MaidButton.Primary(
                FontAwesomeIcon.Play,
                isRunning ? "Restart Guided Mode" : "Start Guided Mode",
                theme,
                id: "startGuidedMode"))
            {
                _onStartGuided();
            }
        }

        if (_completionReport is not null && _completionReport.Mode == ExecutionMode.Guided)
        {
            ImGui.Spacing();
            DrawCompletionReportCard(_completionReport, theme);
        }

        if (_guidedSession is null)
        {
            ImGui.Spacing();
            DrawPreviewMacroStepsIfAvailable(theme);
            return;
        }

        ImGui.SameLine();
        if (MaidButton.Neutral(FontAwesomeIcon.Sync, "Refresh Scan", theme, id: "guidedRefreshScan"))
        {
            _onRefreshLiveScan();
        }

        if (!_guidedSession.IsFinished)
        {
            ImGui.SameLine();
            if (MaidButton.Secondary(
                FontAwesomeIcon.Highlighter,
                _guidedHighlightEnabled ? "Highlighter: ON" : "Highlighter: OFF",
                theme,
                id: "guidedToggleHighlight"))
            {
                _onToggleGuidedHighlight();
            }

            ImGui.SameLine();
            if (MaidButton.Danger(FontAwesomeIcon.Stop, "Abort Guided Mode & Unlock Plan", theme, id: "guidedStop"))
            {
                _onCancelGuided();
            }
        }

        ImGui.Spacing();
        MaidProgressBar.DrawOperationProgress(
            _guidedSession.CompletedOperationCount,
            _guidedSession.TotalOperationCount,
            theme,
            $"Steps {_guidedSession.CompletedStepCount}/{_guidedSession.Steps.Count}   ·   Items {_guidedSession.CompletedOperationCount}/{_guidedSession.TotalOperationCount}");

        ImGui.Spacing();

        var containerNames = _state?.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var playerId = _state?.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(c => c.Type == ContainerType.PlayerInventory)
            ?.ContainerId ?? "player:inventory";

        DrawActiveGuidedStepCard(_guidedSession, containerNames, playerId, theme);

        if (!string.IsNullOrWhiteSpace(_guidedFeedback))
        {
            ImGui.TextColored(_guidedFeedbackIsError ? MaidColors.StatusError : p.TextSecondary, _guidedFeedback);
        }

        ImGui.Spacing();
        ImGui.TextColored(p.TextPrimary, $"Execution Plan Steps ({_guidedSession.CompletedStepCount}/{_guidedSession.Steps.Count} done)");
        ImGui.Spacing();

        using var listScroll = ImRaii.Child("##GuidedStepsListScroll", new Vector2(0, -1), false);
        if (!listScroll)
        {
            return;
        }

        foreach (var stepState in _guidedSession.Steps)
        {
            DrawGuidedStepRow(stepState, containerNames, playerId, theme);
            ImGui.Dummy(new Vector2(0, 4f * s.Scale));
        }
    }

    private void DrawActiveGuidedStepCard(
        GuidedExecutionSession session,
        IReadOnlyDictionary<string, string> containerNames,
        string playerId,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (session.Phase == GuidedSessionPhase.Completed)
        {
            using var border = ImRaii.PushColor(ImGuiCol.Border, MaidColors.StatusSuccess);
            using var panel = MaidPanel.BeginSubtlePanel("##GuidedCompletedCard", theme, Vector2.Zero, border: true);
            StatusIndicator.DrawBadge(MaidSemanticStatus.Successful, theme, "COMPLETED");
            ImGui.SameLine(0, 8f * s.Scale);
            ImGui.TextColored(MaidColors.StatusSuccess, session.StatusMessage);
            return;
        }

        if (session.Phase == GuidedSessionPhase.Cancelled)
        {
            using var border = ImRaii.PushColor(ImGuiCol.Border, MaidColors.StatusError);
            using var panel = MaidPanel.BeginSubtlePanel("##GuidedCancelledCard", theme, Vector2.Zero, border: true);
            StatusIndicator.DrawBadge(MaidSemanticStatus.Error, theme, "STOPPED");
            ImGui.SameLine(0, 8f * s.Scale);
            ImGui.TextColored(p.TextSecondary, "Guided Mode stopped. Highlighter cleared.");
            return;
        }

        var current = session.CurrentStep;
        if (current is null)
        {
            return;
        }

        var step = current.Step;
        var isWaitingInv = session.Phase == GuidedSessionPhase.WaitingForInventory;
        var borderColor = isWaitingInv ? MaidColors.StatusReview : p.AccentPrimary;

        using var activeBorder = ImRaii.PushColor(ImGuiCol.Border, borderColor);
        using var card = MaidPanel.BeginSubtlePanel("##GuidedActiveStepCard", theme, Vector2.Zero, border: true);

        MaidBadge.Draw(FontAwesomeIcon.ListOl, $"Step {step.StepNumber} of {session.Steps.Count}", p.AccentPrimary, theme);
        ImGui.SameLine(0, 8f * s.Scale);
        MaidIcon.DrawInline(GetContainerIcon(step.ContainerType), p.TextPrimary, step.ContainerName);
        ImGui.SameLine(0, 8f * s.Scale);
        StatusIndicator.DrawBadge(
            isWaitingInv ? MaidSemanticStatus.RequiresReview : MaidSemanticStatus.Successful,
            theme,
            isWaitingInv ? "OPEN INVENTORY" : "INVENTORY OPEN");

        if (step.IncludesGcTurnIn)
        {
            ImGui.SameLine(0, 6f * s.Scale);
            MaidBadge.Draw(FontAwesomeIcon.Coins, "GC Turn-In", MaidColors.DiffNpcSale, theme);
        }

        if (step.IncludesTemporaryParking)
        {
            ImGui.SameLine(0, 6f * s.Scale);
            MaidBadge.Draw(FontAwesomeIcon.ExchangeAlt, "Temp Parking", MaidColors.StatusReview, theme);
        }

        ImGui.Spacing();
        ImGui.PushStyleColor(ImGuiCol.Text, isWaitingInv ? MaidColors.StatusReview : p.AccentSecondary);
        ImGui.TextWrapped(session.StatusMessage);
        ImGui.PopStyleColor();

        if (_guidedHighlightEnabled)
        {
            ImGui.TextColored(p.TextMuted, "Highlighter active: Purple = Grab from container   ·   Green = Deposit from Player Inventory");
        }

        ImGui.Spacing();

        // Live checklist of items in this step
        foreach (var op in step.Operations)
        {
            var isDone = current.CompletedOperationIds.Contains(op.OperationId);
            DrawGuidedOperationLine(
                op,
                isDone,
                containerNames,
                playerId,
                theme,
                onExecute: isDone || session.IsFinished ? null : _onExecuteGuidedOperation);
        }

        ImGui.Spacing();
        if (MaidButton.Secondary(FontAwesomeIcon.Check, "Complete Step Manually", theme, id: "guidedManualComplete"))
        {
            _onCompleteGuidedStep();
        }
        ImGui.SameLine();
        if (MaidButton.Neutral(FontAwesomeIcon.Forward, "Skip Step", theme, id: "guidedSkipStep"))
        {
            _onSkipGuidedStep();
        }
    }

    private void DrawGuidedStepRow(
        GuidedStepState stepState,
        IReadOnlyDictionary<string, string> containerNames,
        string playerId,
        MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var step = stepState.Step;

        using var idScope = ImRaii.PushId(step.StepNumber);
        var borderCol = stepState.Status switch
        {
            GuidedStepStatus.Active => p.AccentPrimary,
            GuidedStepStatus.Completed => MaidColors.StatusSuccess,
            _ => p.BorderSubtle,
        };

        using var borderPush = ImRaii.PushColor(ImGuiCol.Border, borderCol);
        using var panel = MaidPanel.BeginSubtlePanel($"##GuidedStepCard_{step.StepNumber}", theme, Vector2.Zero, border: true);

        var (statusIcon, statusLabel, statusColor) = stepState.Status switch
        {
            GuidedStepStatus.Completed => (FontAwesomeIcon.CheckCircle, $"Step {step.StepNumber} · Done", MaidColors.StatusSuccess),
            GuidedStepStatus.Skipped => (FontAwesomeIcon.Forward, $"Step {step.StepNumber} · Skipped", MaidColors.StatusReview),
            GuidedStepStatus.Active => (FontAwesomeIcon.PlayCircle, $"Step {step.StepNumber} · Active", p.AccentPrimary),
            _ => (FontAwesomeIcon.ListOl, $"Step {step.StepNumber}", p.TextMuted),
        };

        MaidBadge.Draw(statusIcon, statusLabel, statusColor, theme);
        ImGui.SameLine(0, 8f * s.Scale);
        MaidIcon.DrawInline(GetContainerIcon(step.ContainerType), p.TextPrimary, step.ContainerName);
        ImGui.SameLine(0, 8f * s.Scale);
        ImGui.TextColored(p.TextMuted, $"({stepState.CompletedCount}/{stepState.TotalCount} items)");

        ImGui.PushStyleColor(ImGuiCol.Text, p.TextSecondary);
        ImGui.TextWrapped(step.Summary);
        ImGui.PopStyleColor();

        DrawMacroStepCountPills(step, theme);

        if (ImGui.TreeNode($"Show items ({step.TotalOperations})##guidedStepOps_{step.StepNumber}"))
        {
            var canExecute = stepState.Status == GuidedStepStatus.Active;
            foreach (var op in step.Operations)
            {
                var isDone = stepState.CompletedOperationIds.Contains(op.OperationId);
                DrawGuidedOperationLine(
                    op,
                    isDone,
                    containerNames,
                    playerId,
                    theme,
                    onExecute: canExecute && !isDone ? _onExecuteGuidedOperation : null);
            }
            ImGui.TreePop();
        }
    }

    private void DrawGuidedOperationLine(
        MoveOperation op,
        bool isDone,
        IReadOnlyDictionary<string, string> containerNames,
        string playerId,
        MaidTheme theme,
        Action<string>? onExecute = null)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var meta = _metadataService.GetItemMetadata(op.ItemId);
        var itemName = meta?.Name ?? $"Item #{op.ItemId}";

        var isMerge = string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal);
        var isDeposit = !isMerge && string.Equals(op.SourceContainerId, playerId, StringComparison.Ordinal);
        var verb = isMerge ? "Merge" : isDeposit ? "Deposit" : "Grab";

        var statusIcon = isDone
            ? FontAwesomeIcon.CheckCircle
            : isMerge
                ? FontAwesomeIcon.Compress
                : isDeposit
                    ? FontAwesomeIcon.ArrowDown
                    : FontAwesomeIcon.ArrowUp;

        var statusColor = isDone
            ? MaidColors.StatusSuccess
            : isMerge
                ? MaidColors.DiffConsolidation
                : isDeposit
                    ? MaidColors.StatusFresh
                    : p.AccentSecondary;

        if (onExecute is not null)
        {
            if (MaidButton.Small(statusIcon, verb, theme, id: $"guidedExec_{op.OperationId}"))
            {
                onExecute(op.OperationId);
            }
            ImGui.SameLine(0, 6f * s.Scale);
        }
        else
        {
            MaidIcon.DrawInline(statusIcon, statusColor, string.Empty);
            ImGui.SameLine(0, 4f * s.Scale);
        }

        if (meta is not null && _assets.TryGetItemIcon(meta.IconId, isHq: false, out var tex) && tex is not null)
        {
            ImGui.Image(tex.Handle, new Vector2(s.SmallIconSize, s.SmallIconSize));
            ImGui.SameLine(0, 5f * s.Scale);
        }

        var srcName = containerNames.GetValueOrDefault(op.SourceContainerId, op.SourceContainerId);
        var dstName = containerNames.GetValueOrDefault(op.DestinationContainerId, op.DestinationContainerId);
        var textColor = isDone ? p.TextMuted : p.TextPrimary;
        ImGui.TextColored(textColor, $"{itemName} ×{op.Quantity}");
        ImGui.SameLine(0, 8f * s.Scale);
        ImGui.TextColored(p.TextMuted, $"{srcName} → {dstName}");
    }

    private void DrawPreviewMacroStepsIfAvailable(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        if (!HasFreshExecutionPlan)
        {
            ImGui.TextColored(
                _executionPlanStatus == ExecutionPlanStatus.Invalidated ? MaidColors.StatusError : p.TextMuted,
                _executionPlanStatus == ExecutionPlanStatus.Invalidated
                    ? "Execution plan invalidated because the planner changed. Click 'Recalculate Execution Plan' above."
                    : "Click 'Calculate Execution Plan' above to calculate the execution steps from the current planner state.");
            return;
        }

        var execPlan = ActiveExecutionPlan!;
        var execState = ActiveExecutionState!;
        if (execPlan.MoveGraph.Operations.Count == 0)
        {
            ImGui.TextColored(p.TextMuted, "No pending move operations in the calculated execution plan.");
            return;
        }

        var steps = _calculatedPlan!.MacroSteps;
        var containerNames = execState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal);
        var playerId = execState.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(c => c.Type == ContainerType.PlayerInventory)
            ?.ContainerId ?? "player:inventory";

        ImGui.TextColored(p.TextSecondary, $"Execution Plan Steps Preview ({steps.Count} step(s), {execPlan.MoveGraph.Operations.Count} item op(s)):");
        ImGui.Spacing();

        using var scroll = ImRaii.Child("##GuidedPreviewStepsScroll", new Vector2(0, -1), false);
        if (!scroll)
        {
            return;
        }

        foreach (var step in steps)
        {
            using var idScope = ImRaii.PushId(step.StepNumber);
            using var panel = MaidPanel.BeginSubtlePanel($"##GuidedPreviewStepCard_{step.StepNumber}", theme, Vector2.Zero, border: true);

            MaidBadge.Draw(FontAwesomeIcon.ListOl, $"Step {step.StepNumber}", p.AccentPrimary, theme);
            ImGui.SameLine(0, 8f * s.Scale);
            MaidIcon.DrawInline(GetContainerIcon(step.ContainerType), p.TextPrimary, step.ContainerName);

            ImGui.PushStyleColor(ImGuiCol.Text, p.TextSecondary);
            ImGui.TextWrapped(step.Summary);
            ImGui.PopStyleColor();

            DrawMacroStepCountPills(step, theme);

            if (ImGui.TreeNode($"Show items ({step.TotalOperations})##guidedPreviewOps_{step.StepNumber}"))
            {
                foreach (var op in step.Operations)
                {
                    DrawGuidedOperationLine(op, isDone: false, containerNames, playerId, theme);
                }
                ImGui.TreePop();
            }

            ImGui.Dummy(new Vector2(0, 4f * s.Scale));
        }
    }

    private static void DrawMacroStepCountPills(ExecutionMacroStep step, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var drewPill = false;
        if (step.ConsolidateCount > 0)
        {
            MaidBadge.Draw(FontAwesomeIcon.Compress, $"Merge {step.ConsolidateCount}", MaidColors.DiffConsolidation, theme);
            drewPill = true;
        }
        if (step.DepositCount > 0)
        {
            if (drewPill) ImGui.SameLine(0, 6f * s.Scale);
            MaidBadge.Draw(FontAwesomeIcon.ArrowDown, $"Deposit {step.DepositCount}", MaidColors.StatusFresh, theme);
            drewPill = true;
        }
        if (step.GrabCount > 0)
        {
            if (drewPill) ImGui.SameLine(0, 6f * s.Scale);
            MaidBadge.Draw(FontAwesomeIcon.ArrowUp, $"Grab {step.GrabCount}", p.AccentSecondary, theme);
        }
    }

    private static FontAwesomeIcon GetContainerIcon(ContainerType type) => type switch
    {
        ContainerType.Retainer => FontAwesomeIcon.UserTie,
        ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => FontAwesomeIcon.Suitcase,
        ContainerType.ArmouryChest => FontAwesomeIcon.ShieldAlt,
        _ => FontAwesomeIcon.Briefcase,
    };

    private void DrawAutomatedView(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        ImGui.TextColored(
            MaidColors.StatusReview,
            "AUTOMATED MODE — Executes the Execution Plan Steps one verified operation at a time with unique-item guards and non-halting deferral/recovery.");

        var optIn = _automatedSettings.EnableAutomatedMode;
        if (ImGui.Checkbox("Enable Automated Movement Execution (I have reviewed the Diff and Dry Run)", ref optIn))
        {
            _automatedSettings.EnableAutomatedMode = optIn;
        }

        var execPlan = ActiveExecutionPlan;
        var canStart = _automatedSettings.EnableAutomatedMode
            && !IsAutomatedRunning
            && HasFreshExecutionPlan
            && execPlan is { IsComplete: true }
            && execPlan.Validation.IsValid
            && execPlan.MoveGraph.IsFeasible
            && execPlan.MoveGraph.Operations.Count > 0;

        using (ImRaii.Disabled(!canStart))
        {
            if (MaidButton.Primary("Start Automated Work Order", theme))
            {
                _onStartAutomated();
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(_autoState != AutomatedExecutionState.Paused))
        {
            if (MaidButton.Secondary("Resume Paused Work Order", theme))
            {
                _onResumeAutomated();
            }
        }

        ImGui.SameLine();
        if (MaidButton.Secondary(
            FontAwesomeIcon.Highlighter,
            _autoHighlightEnabled ? "Highlighter: ON" : "Highlighter: OFF",
            theme,
            id: "autoToggleHighlight"))
        {
            _onToggleAutomatedHighlight();
        }

        if (_autoRun is not null && _autoState is AutomatedExecutionState.HaltedUncertain or AutomatedExecutionState.HaltedError or AutomatedExecutionState.Paused)
        {
            ImGui.SameLine();
            if (MaidButton.Neutral("Reconcile Against Live Inventory", theme))
            {
                _onReconcileAutomated();
            }
        }

        var statusSem = _autoState switch
        {
            AutomatedExecutionState.Completed => MaidSemanticStatus.Successful,
            AutomatedExecutionState.Running or AutomatedExecutionState.WaitingForAck or AutomatedExecutionState.WaitingForRetainer => MaidSemanticStatus.Pending,
            AutomatedExecutionState.Paused => MaidSemanticStatus.RequiresReview,
            AutomatedExecutionState.EmergencyStopped or AutomatedExecutionState.HaltedError or AutomatedExecutionState.HaltedUncertain => MaidSemanticStatus.Error,
            _ => MaidSemanticStatus.Unknown,
        };

        ImGui.SameLine();
        StatusIndicator.DrawInline(statusSem, $"{_autoState}: {_autoStatusMessage}");

        if (_autoWaitingRetainerId.HasValue)
        {
            var retName = _state?.Containers.FirstOrDefault(c => c.Snapshot.RetainerId == _autoWaitingRetainerId.Value)?.Snapshot.DisplayName
                ?? $"Retainer {_autoWaitingRetainerId.Value}";
            MaidIcon.DrawInline(
                FontAwesomeIcon.Hourglass,
                MaidColors.StatusCached,
                $"Summoning Bell switching to '{retName}'...");
        }

        if (_completionReport is not null && _completionReport.Mode == ExecutionMode.Automated)
        {
            ImGui.Spacing();
            DrawCompletionReportCard(_completionReport, theme);
        }

        if (_autoRun is null)
        {
            ImGui.Spacing();
            DrawPreviewMacroStepsIfAvailable(theme);
            return;
        }

        var containerNames = _state?.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var playerId = _state?.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(c => c.Type == ContainerType.PlayerInventory)
            ?.ContainerId ?? "player:inventory";

        var entriesByOpId = _autoRun.Entries.ToDictionary(e => e.OperationId, StringComparer.Ordinal);
        var completed = _autoRun.Entries.Count(e => e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled);
        var current = _autoRun.Entries
            .OrderBy(e => e.SequenceOrder)
            .FirstOrDefault(e => e.Status is OperationJournalStatus.Pending or OperationJournalStatus.VerifiedBefore or OperationJournalStatus.Executed);

        var macroSteps = _autoMacroSteps;
        if (macroSteps.Count == 0 && _calculatedPlan is not null)
        {
            macroSteps = _calculatedPlan.MacroSteps;
        }

        var completedSteps = macroSteps.Count(st => st.Operations.All(op =>
            entriesByOpId.TryGetValue(op.OperationId, out var e)
            && e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled));

        ImGui.Spacing();
        var progressSuffix = (_autoDeferredCount > 0 || _autoSkippedCount > 0)
            ? $"   ·   Deferred {_autoDeferredCount}   ·   Skipped {_autoSkippedCount}"
            : string.Empty;
        var passPrefix = _autoCurrentPass > 1 ? $"Pass {_autoCurrentPass}   ·   " : string.Empty;
        MaidProgressBar.DrawOperationProgress(
            completed,
            _autoRun.Entries.Count,
            theme,
            $"{passPrefix}Steps {completedSteps}/{macroSteps.Count}   ·   Ops {completed}/{_autoRun.Entries.Count}{progressSuffix}");

        ImGui.Spacing();
        OperationTimeline.DrawCurrentOperationCard(
            current,
            completed,
            _autoRun.Entries.Count,
            containerNames,
            _metadataService,
            _assets,
            theme,
            $"AUTOMATED • {_autoState}",
            preconditionsOk: _autoState is not (AutomatedExecutionState.HaltedError or AutomatedExecutionState.HaltedUncertain),
            sourceVerified: _autoState is AutomatedExecutionState.Running or AutomatedExecutionState.WaitingForAck or AutomatedExecutionState.Completed,
            retainerConfirmed: !_autoWaitingRetainerId.HasValue,
            operationIssued: _autoState is AutomatedExecutionState.WaitingForAck or AutomatedExecutionState.Completed,
            postVerified: _autoState == AutomatedExecutionState.Completed);

        DrawReconciliationSummary(_autoReconciliation, theme);

        if (macroSteps.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextPrimary, $"Execution Plan Steps ({completedSteps}/{macroSteps.Count} done)");
            ImGui.Spacing();

            foreach (var step in macroSteps)
            {
                var stepDoneCount = step.Operations.Count(op =>
                    entriesByOpId.TryGetValue(op.OperationId, out var e)
                    && e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled);
                var allDone = stepDoneCount >= step.Operations.Count && step.Operations.Count > 0;
                var allSkipped = allDone && step.Operations.All(op =>
                    entriesByOpId.TryGetValue(op.OperationId, out var e) && e.Status == OperationJournalStatus.Skipped);
                var isActive = !allDone && current is not null && step.Operations.Any(op =>
                    string.Equals(op.OperationId, current.OperationId, StringComparison.Ordinal));

                var stepState = new GuidedStepState
                {
                    Step = step,
                    Status = allSkipped
                        ? GuidedStepStatus.Skipped
                        : allDone
                            ? GuidedStepStatus.Completed
                            : isActive
                                ? GuidedStepStatus.Active
                                : GuidedStepStatus.Pending,
                };
                foreach (var op in step.Operations)
                {
                    if (entriesByOpId.TryGetValue(op.OperationId, out var e)
                        && e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled)
                    {
                        stepState.CompletedOperationIds.Add(op.OperationId);
                    }
                }

                DrawGuidedStepRow(stepState, containerNames, playerId, theme);
                ImGui.Dummy(new Vector2(0, 4f * s.Scale));
            }
        }

        if (ImGui.TreeNode($"Operation Journal ({_autoRun.Entries.Count} ops)##AutoJournalTree"))
        {
            OperationTimeline.DrawJournalTimelineTable("##AutoTimelineTbl", _autoRun.Entries, containerNames, _metadataService, _assets, theme);
            ImGui.TreePop();
        }
    }

    private void DrawCompletionReportCard(ExecutionCompletionReport report, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        using var panel = MaidPanel.BeginSubtlePanel("##ExecutionCompletionReportCard", theme, Vector2.Zero, border: true);

        var badgeStatus = report.MatchedPlanExactly
            ? MaidSemanticStatus.Successful
            : MaidSemanticStatus.RequiresReview;
        var badgeText = report.MatchedPlanExactly
            ? "EXECUTION COMPLETED"
            : "COMPLETED WITH NOTES";

        StatusIndicator.DrawBadge(badgeStatus, theme, badgeText);
        ImGui.SameLine(0, 8f * s.Scale);
        ImGui.TextColored(
            report.MatchedPlanExactly ? MaidColors.StatusSuccess : MaidColors.StatusReview,
            report.SummaryLine);

        ImGui.SameLine(0, 10f * s.Scale);
        if (MaidButton.Small("Dismiss##DismissCompletionReport", theme))
        {
            _completionReport = null;
            return;
        }

        if (report.ItemsNotMoved.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(MaidColors.StatusError, $"Items supposed to move that didn't ({report.ItemsNotMoved.Count}):");
            foreach (var item in report.ItemsNotMoved)
            {
                var qtyPrefix = item.Quantity > 1 ? $"{item.Quantity}x " : string.Empty;
                ImGui.BulletText($"[{item.Category}] {qtyPrefix}{item.ItemName} ({item.Route}) — {item.Reason}");
            }
        }

        if (report.Deviations.Count > 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(MaidColors.StatusReview, $"Differences from original plan ({report.Deviations.Count}):");
            foreach (var dev in report.Deviations)
            {
                ImGui.BulletText($"[{dev.Category}] {dev.ItemName} ({dev.Route}) — {dev.Reason}");
            }
        }

        if (report.MatchedPlanExactly)
        {
            ImGui.PushStyleColor(ImGuiCol.Text, p.TextSecondary);
            ImGui.TextWrapped("Every planned item moved to its target inventory with zero deviations or skipped items.");
            ImGui.PopStyleColor();
        }
    }

    private static void DrawReconciliationSummary(ReconciliationReport? report, MaidTheme theme)
    {
        if (report is null)
        {
            return;
        }

        var sem = report.Status switch
        {
            ReconciliationStatus.Completed => MaidSemanticStatus.Successful,
            ReconciliationStatus.ReadyToResume => MaidSemanticStatus.Cached,
            _ => MaidSemanticStatus.Error,
        };
        StatusIndicator.DrawInline(sem, $"Reconciliation: {report.Status} ({report.CompletedCount} completed, {report.RemainingCount} remaining)");
        foreach (var f in report.Findings.Take(4))
        {
            ImGui.TextColored(theme.Palette.TextSecondary, $"  • {f}");
        }
    }

    private void DrawPreviewMoveGraphIfAvailable(MaidTheme theme)
    {
        if (!HasFreshExecutionPlan)
        {
            ImGui.TextColored(
                _executionPlanStatus == ExecutionPlanStatus.Invalidated ? MaidColors.StatusError : theme.Palette.TextMuted,
                _executionPlanStatus == ExecutionPlanStatus.Invalidated
                    ? "Execution plan invalidated because the planner changed. Click 'Recalculate Execution Plan' above."
                    : "Click 'Calculate Execution Plan' above to calculate the move graph from the current planner state.");
            return;
        }

        var execPlan = ActiveExecutionPlan!;
        var execState = ActiveExecutionState!;
        if (execPlan.MoveGraph.Operations.Count == 0)
        {
            ImGui.TextColored(theme.Palette.TextMuted, "No pending move operations in the calculated execution plan.");
            return;
        }

        var names = execState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal);
        var previewEntries = execPlan.MoveGraph.Operations.Select((op, idx) => new ExecutionJournalEntry
        {
            ExecutionId = "preview",
            OperationId = op.OperationId,
            SequenceOrder = idx,
            WaveIndex = op.WaveIndex,
            Kind = op.Kind,
            ItemId = op.ItemId,
            IdentityKey = op.IdentityKey,
            Quantity = op.Quantity,
            SourceContainerId = op.SourceContainerId,
            SourceSubContainerKey = op.SourceSubContainerKey,
            SourceSlotIndex = op.SourceSlotIndex,
            DestinationContainerId = op.DestinationContainerId,
            RequiredRetainerId = op.RequiredRetainerId,
            Status = OperationJournalStatus.Pending,
            BeforeState = op.Reason,
            AfterState = string.Empty,
            TimestampUtc = DateTimeOffset.UtcNow,
        }).ToList();

        ImGui.TextColored(theme.Palette.TextSecondary, $"Planned Work Order Preview ({previewEntries.Count} operation(s)):");
        OperationTimeline.DrawJournalTimelineTable("##PreviewMoveGraphTbl", previewEntries, names, _metadataService, _assets, theme);
    }
}
