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

    // Dry-run callbacks
    private readonly Action _onLoadDryRun;

    // Guided callbacks
    private readonly Action _onStartGuided;
    private readonly Action _onRefreshLiveScan;
    private readonly Action<string> _onVerifyGuidedStep;
    private readonly Action<string> _onSkipGuidedStep;
    private readonly Action _onReconcileGuided;
    private readonly Action _onCancelGuided;

    // Automated callbacks
    private readonly Action _onStartAutomated;
    private readonly Action _onResumeAutomated;
    private readonly Action _onEmergencyStopAutomated;
    private readonly Action _onReconcileAutomated;
    private readonly ExecutionPlanStepsWindow _executionPlanSteps;

    private ExecutionWorkOrderMode _selectedMode = ExecutionWorkOrderMode.DryRun;
    private bool _showExecutionStepsPane;
    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;

    // Dry-run state
    private DryRunSimulationSession? _dryRunSession;

    // Guided state
    private ExecutionRunRecord? _guidedRun;
    private ReconciliationReport? _guidedReconciliation;
    private string _guidedFeedback = string.Empty;
    private bool _guidedFeedbackIsError;

    // Automated state
    private AutomatedExecutionState _autoState = AutomatedExecutionState.Idle;
    private ExecutionRunRecord? _autoRun;
    private string _autoStatusMessage = "Idle.";
    private ulong? _autoWaitingRetainerId;
    private ReconciliationReport? _autoReconciliation;

    public ExecutionWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadataService,
        AutomatedExecutionSettings automatedSettings,
        Action onLoadDryRun,
        Action onStartGuided,
        Action onRefreshLiveScan,
        Action<string> onVerifyGuidedStep,
        Action<string> onSkipGuidedStep,
        Action onReconcileGuided,
        Action onCancelGuided,
        Action onStartAutomated,
        Action onResumeAutomated,
        Action onEmergencyStopAutomated,
        Action onReconcileAutomated,
        ExecutionPlanStepsWindow executionPlanSteps)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadataService = metadataService;
        _automatedSettings = automatedSettings;
        _onLoadDryRun = onLoadDryRun;
        _onStartGuided = onStartGuided;
        _onRefreshLiveScan = onRefreshLiveScan;
        _onVerifyGuidedStep = onVerifyGuidedStep;
        _onSkipGuidedStep = onSkipGuidedStep;
        _onReconcileGuided = onReconcileGuided;
        _onCancelGuided = onCancelGuided;
        _onStartAutomated = onStartAutomated;
        _onResumeAutomated = onResumeAutomated;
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

    public void UpdatePlanContext(CharacterInventoryState? state, ReorganizationPlan? plan)
    {
        _state = state;
        _plan = plan;
    }

    public void SetDryRunSession(DryRunSimulationSession? session)
    {
        _dryRunSession = session;
    }

    public void UpdateGuidedSession(CharacterInventoryState? state, ExecutionRunRecord? run, ReconciliationReport? reconciliation = null)
    {
        _state = state;
        _guidedRun = run;
        if (reconciliation is not null)
        {
            _guidedReconciliation = reconciliation;
        }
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
        ReconciliationReport? reconciliation = null)
    {
        _state = state;
        _plan = plan;
        _autoState = machineState;
        _autoRun = run;
        _autoStatusMessage = statusMessage;
        _autoWaitingRetainerId = waitingRetainerId;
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
                _executionPlanSteps.DrawPane(splitHeight, () => _showExecutionStepsPane = false);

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

        // Prominent Emergency Stop always visible in header
        var stopLabel = "EMERGENCY STOP";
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

        if (_guidedRun is not null && _guidedRun.Status is not (ExecutionRunStatus.Completed or ExecutionRunStatus.Cancelled))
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
        var plan = _plan;
        if (plan is null || _state is null || _state.CharacterContentId == 0)
        {
            ImGui.TextColored(p.TextMuted, "No reorganization plan loaded. Scan containers and inspect the Organizer first.");
            return;
        }

        if (plan.HasUnresolvedLimbo)
        {
            ImGui.TextColored(MaidColors.StatusReview,
                $"Decision Limbo Area · {plan.DecisionLimboSlotKeys.Count} leftover stack(s) must be resolved in the Planner before execution.");
            return;
        }

        if (!plan.IsComplete)
        {
            ImGui.TextColored(p.TextSecondary, $"Planner draft · {plan.UnassignedStackCount} stacks left to assign.");
            return;
        }

        var isValid = plan.Validation.IsValid && plan.MoveGraph.IsFeasible;
        StatusIndicator.DrawBadge(
            isValid ? MaidSemanticStatus.Successful : MaidSemanticStatus.Error,
            theme,
            isValid ? "PLAN VALIDATED" : "EXECUTION BLOCKED");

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

        var canLoad = _plan is { IsComplete: true } && _plan.Validation.IsValid && _plan.MoveGraph.IsFeasible;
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
        ImGui.TextColored(p.AccentSecondary, "GUIDED WORK ORDER — Perform each step manually in-game, then click Verify Step to confirm against live FFXIV inventory memory.");

        var canStart = _plan is { IsComplete: true } && _plan.Validation.IsValid && _plan.MoveGraph.IsFeasible && _plan.MoveGraph.Operations.Count > 0;
        using (ImRaii.Disabled(!canStart))
        {
            if (MaidButton.Primary("Start New Guided Work Order", theme))
            {
                _onStartGuided();
            }
        }

        if (_guidedRun is null)
        {
            ImGui.Spacing();
            DrawPreviewMoveGraphIfAvailable(theme);
            return;
        }

        ImGui.SameLine();
        if (MaidButton.Neutral("Refresh Live Scan", theme))
        {
            _onRefreshLiveScan();
        }
        ImGui.SameLine();
        if (MaidButton.Secondary("Reconcile Interrupted Run", theme))
        {
            _onReconcileGuided();
        }

        var containerNames = _state?.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        var completed = _guidedRun.Entries.Count(e => e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled);
        var nextEntry = _guidedRun.Entries
            .OrderBy(e => e.SequenceOrder)
            .FirstOrDefault(e => e.Status is OperationJournalStatus.Pending or OperationJournalStatus.Failed or OperationJournalStatus.VerifiedBefore);

        ImGui.Spacing();
        OperationTimeline.DrawCurrentOperationCard(
            nextEntry,
            completed,
            _guidedRun.Entries.Count,
            containerNames,
            _metadataService,
            _assets,
            theme,
            $"GUIDED • {_guidedRun.Status}",
            preconditionsOk: true,
            sourceVerified: nextEntry is not null || completed > 0,
            retainerConfirmed: nextEntry?.RequiredRetainerId is null,
            operationIssued: completed > 0,
            postVerified: _guidedRun.Status == ExecutionRunStatus.Completed);

        if (nextEntry is not null && _guidedRun.Status is not (ExecutionRunStatus.Completed or ExecutionRunStatus.Cancelled))
        {
            if (MaidButton.Primary(
                    FontAwesomeIcon.CheckCircle,
                    $"Verify & Complete {nextEntry.OperationId}",
                    theme,
                    id: $"verify_{nextEntry.OperationId}"))
            {
                _onVerifyGuidedStep(nextEntry.OperationId);
            }
            ImGui.SameLine();
            if (MaidButton.Neutral($"Skip {nextEntry.OperationId}", theme))
            {
                _onSkipGuidedStep(nextEntry.OperationId);
            }
        }

        if (!string.IsNullOrWhiteSpace(_guidedFeedback))
        {
            ImGui.TextColored(_guidedFeedbackIsError ? MaidColors.StatusError : MaidColors.StatusSuccess, _guidedFeedback);
        }

        DrawReconciliationSummary(_guidedReconciliation, theme);
        OperationTimeline.DrawJournalTimelineTable("##GuidedTimelineTbl", _guidedRun.Entries, containerNames, _metadataService, _assets, theme);
    }

    private void DrawAutomatedView(MaidTheme theme)
    {
        var p = theme.Palette;
        ImGui.TextColored(MaidColors.StatusReview, "AUTOMATED WORK ORDER — Executes one validated operation at a time with live pre/post verification and automatic Summoning Bell halting on divergence.");

        var optIn = _automatedSettings.EnableAutomatedMode;
        if (ImGui.Checkbox("Enable Automated Movement Execution (I have reviewed the Diff and Dry Run)", ref optIn))
        {
            _automatedSettings.EnableAutomatedMode = optIn;
        }

        var canStart = _automatedSettings.EnableAutomatedMode
            && !IsAutomatedRunning
            && _plan is { IsComplete: true }
            && _plan.Validation.IsValid
            && _plan.MoveGraph.IsFeasible
            && _plan.MoveGraph.Operations.Count > 0;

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

        if (_autoRun is null)
        {
            ImGui.Spacing();
            DrawPreviewMoveGraphIfAvailable(theme);
            return;
        }

        var containerNames = _state?.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);
        var completed = _autoRun.Entries.Count(e => e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled);
        var current = _autoRun.Entries
            .OrderBy(e => e.SequenceOrder)
            .FirstOrDefault(e => e.Status is OperationJournalStatus.Pending or OperationJournalStatus.VerifiedBefore or OperationJournalStatus.Executed);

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
        OperationTimeline.DrawJournalTimelineTable("##AutoTimelineTbl", _autoRun.Entries, containerNames, _metadataService, _assets, theme);
        _ = p;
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
        if (_plan is null || _plan.MoveGraph.Operations.Count == 0 || _state is null)
        {
            ImGui.TextColored(theme.Palette.TextMuted, "No pending move operations in the current plan.");
            return;
        }

        var names = _state.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal);
        var previewEntries = _plan.MoveGraph.Operations.Select((op, idx) => new ExecutionJournalEntry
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
