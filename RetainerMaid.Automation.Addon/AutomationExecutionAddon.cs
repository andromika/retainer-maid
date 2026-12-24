using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Plugin.Services;
using RetainerMaid.Core.Addons;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.Services;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Automation.Addon;

/// <summary>
/// Local-only execution mode addon providing Automated Mode on the Execution screen.
/// </summary>
public sealed class AutomationExecutionAddon : IExecutionModeAddon, ISettingsAddon
{
    private PluginAddonContext? _context;
    private AutomatedExecutionStateMachine? _stateMachine;
    private DalamudMovementAdapter? _movementAdapter;
    private IMetadataService? _metadataService;
    private IGameUiStepHighlightService? _stepHighlightService;
    private ExecutionCoordinator? _executionCoordinator;
    private ThemeManager? _themeManager;
    private DalamudInventoryAdapter? _discoveryAdapter;

    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private CalculatedExecutionPlan? _freshPlan;
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();

    private bool _automationEnabled;
    private bool _highlightEnabled = true;
    private bool _wasActive;
    private ReconciliationReport? _reconciliation;

    public string Name => "RetainerMaid Automation";
    public string ExecutionModeLabel => "AUTOMATED MODE";
    public bool IsExecutionActive => _stateMachine?.IsActive ?? false;

    public void Initialize(PluginAddonContext context)
    {
        _context = context;

        var condition = context.GetService<ICondition>();
        var playerState = context.GetService<IPlayerState>();
        var gameGui = context.GetService<IGameGui>();
        var objectTable = context.GetService<IObjectTable>();
        var dataManager = context.GetService<IDataManager>();
        _discoveryAdapter = context.GetService<DalamudInventoryAdapter>();
        var journalRepo = context.GetService<IExecutionJournalRepository>();
        _metadataService = context.GetService<IMetadataService>();
        _stepHighlightService = context.GetService<IGameUiStepHighlightService>();
        _executionCoordinator = context.GetService<ExecutionCoordinator>();
        _themeManager = context.GetService<ThemeManager>();
        var logSink = context.GetService<ILogSink>();

        if (condition is null
            || playerState is null
            || gameGui is null
            || objectTable is null
            || dataManager is null
            || _discoveryAdapter is null
            || journalRepo is null
            || _metadataService is null)
        {
            context.LogError("Automation addon missing required host services.");
            return;
        }

        _movementAdapter = new DalamudMovementAdapter(
            condition,
            playerState,
            gameGui,
            objectTable,
            dataManager,
            _discoveryAdapter,
            logSink);

        var settings = new AutomatedExecutionSettings
        {
            EnableAutomatedMode = true,
        };

        _stateMachine = new AutomatedExecutionStateMachine(
            _movementAdapter,
            journalRepo,
            _metadataService,
            settings,
            logSink);
    }

    public void UpdatePlanContext(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        CalculatedExecutionPlan? freshPlan,
        IReadOnlyDictionary<string, DispositionDecision> dispositions)
    {
        _state = state;
        _plan = plan;
        _freshPlan = freshPlan;
        _dispositions = dispositions ?? new Dictionary<string, DispositionDecision>();

        if (!IsExecutionActive && _stateMachine is not null && freshPlan is null)
        {
            _stateMachine.Reset();
            _reconciliation = null;
        }
    }

    public void Tick(DateTimeOffset now)
    {
        if (_stateMachine is null)
        {
            return;
        }

        _stateMachine.Tick(now);
        var active = _stateMachine.IsActive;

        if (active && _highlightEnabled && _stepHighlightService is not null)
        {
            SyncHighlight();
        }

        if (_wasActive && !active)
        {
            _stepHighlightService?.Clear();
            _context?.SetPlanLocked?.Invoke(false);
            _context?.RequestPlanUnlockAndRecalculate?.Invoke();
        }

        _wasActive = active;
    }

    public void StopExecution()
    {
        if (_stateMachine is null)
        {
            return;
        }

        _stateMachine.EmergencyStop(DateTimeOffset.UtcNow);
        _stepHighlightService?.Clear();
        _context?.SetPlanLocked?.Invoke(false);
        _context?.RequestPlanUnlockAndRecalculate?.Invoke();
        _wasActive = false;
    }

    public void DrawExecutionMode()
    {
        if (_themeManager is null || _stateMachine is null)
        {
            ImGui.TextDisabled("Automation addon is not initialized.");
            return;
        }

        var theme = _themeManager.Current;
        var p = theme.Palette;
        var s = theme.Style;
        var autoState = _stateMachine.State;
        var autoRun = _stateMachine.ActiveRun;

        ImGui.TextColored(
            MaidColors.StatusReview,
            "AUTOMATED MODE — Executes the Execution Plan Steps one verified operation at a time with unique-item guards and non-halting deferral/recovery.");

        var execPlan = _freshPlan?.Plan;
        var canStart = _automationEnabled
            && !IsExecutionActive
            && _freshPlan is not null
            && execPlan is { IsComplete: true }
            && execPlan.Validation.IsValid
            && execPlan.MoveGraph.IsFeasible
            && execPlan.MoveGraph.Operations.Count > 0;

        using (ImRaii.Disabled(!canStart))
        {
            if (MaidButton.Primary("Start Automated Work Order", theme))
            {
                StartAutomatedRun();
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(autoState != AutomatedExecutionState.Paused))
        {
            if (MaidButton.Secondary("Resume Paused Work Order", theme))
            {
                _stateMachine.ResumePaused(DateTimeOffset.UtcNow);
                SyncHighlight();
            }
        }

        ImGui.SameLine();
        if (MaidButton.Secondary(
            FontAwesomeIcon.Highlighter,
            _highlightEnabled ? "Highlighter: ON" : "Highlighter: OFF",
            theme,
            id: "autoToggleHighlight"))
        {
            _highlightEnabled = !_highlightEnabled;
            if (!_highlightEnabled)
            {
                _stepHighlightService?.Clear();
            }
            else
            {
                SyncHighlight();
            }
        }

        if (autoRun is not null && autoState is AutomatedExecutionState.HaltedUncertain or AutomatedExecutionState.HaltedError or AutomatedExecutionState.Paused)
        {
            ImGui.SameLine();
            if (MaidButton.Neutral("Reconcile Against Live Inventory", theme) && _executionCoordinator is not null && _state is not null)
            {
                _reconciliation = _executionCoordinator.ReconcileRun(autoRun, _state, DateTimeOffset.UtcNow);
            }
        }

        var statusSem = autoState switch
        {
            AutomatedExecutionState.Completed => MaidSemanticStatus.Successful,
            AutomatedExecutionState.Running or AutomatedExecutionState.WaitingForAck or AutomatedExecutionState.WaitingForRetainer => MaidSemanticStatus.Pending,
            AutomatedExecutionState.Paused => MaidSemanticStatus.RequiresReview,
            AutomatedExecutionState.EmergencyStopped or AutomatedExecutionState.HaltedError or AutomatedExecutionState.HaltedUncertain => MaidSemanticStatus.Error,
            _ => MaidSemanticStatus.Unknown,
        };

        ImGui.SameLine();
        StatusIndicator.DrawInline(statusSem, $"{autoState}: {_stateMachine.StatusMessage}");

        if (_stateMachine.WaitingForRetainerId.HasValue)
        {
            var retName = _state?.Containers.FirstOrDefault(c => c.Snapshot.RetainerId == _stateMachine.WaitingForRetainerId.Value)?.Snapshot.DisplayName
                ?? $"Retainer {_stateMachine.WaitingForRetainerId.Value}";
            MaidIcon.DrawInline(
                FontAwesomeIcon.Hourglass,
                MaidColors.StatusCached,
                $"Summoning Bell switching to '{retName}'...");
        }

        if (autoRun is null)
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextMuted, "Calculate a fresh Execution Plan and click 'Start Automated Work Order' to begin.");
            return;
        }

        var completed = autoRun.Entries.Count(e => e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled);
        var macroSteps = _freshPlan?.MacroSteps ?? [];
        var entriesByOpId = autoRun.Entries.ToDictionary(e => e.OperationId, StringComparer.Ordinal);
        var completedSteps = macroSteps.Count(st => st.Operations.All(op =>
            entriesByOpId.TryGetValue(op.OperationId, out var e)
            && e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled));

        ImGui.Spacing();
        var progressSuffix = (_stateMachine.DeferredCount > 0 || _stateMachine.SkippedCount > 0)
            ? $"   ·   Deferred {_stateMachine.DeferredCount}   ·   Skipped {_stateMachine.SkippedCount}"
            : string.Empty;
        var passPrefix = _stateMachine.CurrentPass > 1 ? $"Pass {_stateMachine.CurrentPass}   ·   " : string.Empty;
        MaidProgressBar.DrawOperationProgress(
            completed,
            autoRun.Entries.Count,
            theme,
            $"{passPrefix}Steps {completedSteps}/{macroSteps.Count}   ·   Ops {completed}/{autoRun.Entries.Count}{progressSuffix}");

        if (_reconciliation is not null)
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextSecondary, $"Reconciliation ({_reconciliation.Status}): {_reconciliation.CompletedCount} completed, {_reconciliation.RemainingCount} remaining.");
        }

        if (ImGui.TreeNode($"Operation Journal ({autoRun.Entries.Count} ops)##AutoAddonJournal"))
        {
            foreach (var entry in autoRun.Entries)
            {
                var name = _metadataService?.GetItemMetadata(entry.ItemId)?.Name ?? $"Item #{entry.ItemId}";
                ImGui.TextColored(p.TextSecondary, $"[{entry.Status}] {name} ×{entry.Quantity}: {entry.SourceContainerId} -> {entry.DestinationContainerId}");
            }
            ImGui.TreePop();
        }
    }

    public void DrawSafetySettings()
    {
        if (_themeManager is null)
        {
            return;
        }

        var p = _themeManager.Current.Palette;
        var enabled = _automationEnabled;
        if (ImGui.Checkbox("Enable Automated Actions (Automated Movement)", ref enabled))
        {
            _automationEnabled = enabled;
            if (!enabled && IsExecutionActive)
            {
                StopExecution();
            }
        }
        ImGui.TextColored(
            p.TextMuted,
            "Master switch for automated movement in Execution Mode. Disabling halts any active automated run immediately.");
    }

    public void Dispose()
    {
        if (_stateMachine is not null && _stateMachine.IsActive)
        {
            _stateMachine.EmergencyStop(DateTimeOffset.UtcNow);
        }

        _stepHighlightService?.Clear();
    }

    private void StartAutomatedRun()
    {
        if (_stateMachine is null || _freshPlan is null || _freshPlan.Plan is not { IsComplete: true })
        {
            return;
        }

        var now = DateTimeOffset.UtcNow;
        if (_stateMachine.Start(_freshPlan.InventoryState, _freshPlan.Plan, _dispositions, now))
        {
            _reconciliation = null;
            _wasActive = true;
            _context?.SetPlanLocked?.Invoke(true);
            SyncHighlight();
        }
    }

    private void SyncHighlight()
    {
        if (_stepHighlightService is null || _stateMachine is null || !_highlightEnabled)
        {
            return;
        }

        var run = _stateMachine.ActiveRun;
        var macroSteps = _stateMachine.MacroSteps;
        if (!_stateMachine.IsActive || run is null || _state is null || macroSteps.Count == 0)
        {
            _stepHighlightService.Clear();
            return;
        }

        var entriesByOpId = run.Entries.ToDictionary(e => e.OperationId, StringComparer.Ordinal);
        foreach (var step in macroSteps)
        {
            var pending = step.Operations
                .Where(op => !entriesByOpId.TryGetValue(op.OperationId, out var e)
                    || e.Status is not (OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled))
                .ToList();
            if (pending.Count > 0)
            {
                _stepHighlightService.Highlight(StepHighlightRequest.FromMacroStep(_state, step, pending));
                return;
            }
        }

        _stepHighlightService.Clear();
    }
}
