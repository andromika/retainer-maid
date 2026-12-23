using Dalamud.Plugin.Services;
using RetainerMaid.Automation;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.Services;

namespace RetainerMaid.Plugin.Automation;

/// <summary>
/// Self-contained automation module owning all automated movement, guided one-click auto-move,
/// container auto-sorting, and automated NPC vendor selling.
/// All operations are gated by <see cref="AutomationFeatureSettings.EnableAutomation"/> and
/// excluded completely from compilation when built with -p:EnableAutomation=false.
/// </summary>
public sealed class PluginAutomationModule : IAutomationService
{
    private static readonly TimeSpan PendingSortDelay = TimeSpan.FromMilliseconds(300);

    private readonly AutomationFeatureSettings _featureSettings;
    private readonly AutomatedExecutionSettings _automatedSettings = new();
    private readonly IMetadataService _metadataService;
    private readonly IGameUiStepHighlightService _stepHighlightService;
    private readonly DalamudMovementAdapter _movementAdapter;
    private readonly AutomatedExecutionStateMachine _automatedStateMachine;
    private readonly DalamudVendorAdapter _vendorAdapter;
    private readonly NpcSaleExecutionStateMachine _npcSaleStateMachine;

    private readonly Action<AutomatedRunFinishedEvent, DateTimeOffset> _onAutomatedRunFinished;
    private readonly Action _onRefreshAutomatedView;
    private readonly Action _onNpcSaleRunFinished;
    private readonly Action _onRefreshNpcSaleView;
    private readonly Action<string, bool> _onGuidedFeedback;
    private readonly Action _onGuidedOperationIssued;

    private readonly Queue<string> _pendingSortContainers = new();
    private DateTimeOffset _nextPendingSortUtc = DateTimeOffset.MinValue;
    private bool _autoHighlightEnabled = true;
    private string? _pendingGuidedOperationId;
    private string? _lastPendingGuidedMessage;

    public PluginAutomationModule(
        AutomationFeatureSettings featureSettings,
        NpcSaleSettings npcSaleSettings,
        ICondition condition,
        IPlayerState playerState,
        IGameGui gameGui,
        IObjectTable objectTable,
        IDataManager dataManager,
        DalamudInventoryAdapter discoveryAdapter,
        IExecutionJournalRepository journalRepository,
        INpcSaleAuditRepository saleAuditRepository,
        IMetadataService metadataService,
        IGameUiStepHighlightService stepHighlightService,
        ILogSink logSink,
        Action<AutomatedRunFinishedEvent, DateTimeOffset> onAutomatedRunFinished,
        Action onRefreshAutomatedView,
        Action onNpcSaleRunFinished,
        Action onRefreshNpcSaleView,
        Action<string, bool> onGuidedFeedback,
        Action onGuidedOperationIssued)
    {
        _featureSettings = featureSettings ?? throw new ArgumentNullException(nameof(featureSettings));
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _stepHighlightService = stepHighlightService ?? throw new ArgumentNullException(nameof(stepHighlightService));
        _onAutomatedRunFinished = onAutomatedRunFinished ?? throw new ArgumentNullException(nameof(onAutomatedRunFinished));
        _onRefreshAutomatedView = onRefreshAutomatedView ?? throw new ArgumentNullException(nameof(onRefreshAutomatedView));
        _onNpcSaleRunFinished = onNpcSaleRunFinished ?? throw new ArgumentNullException(nameof(onNpcSaleRunFinished));
        _onRefreshNpcSaleView = onRefreshNpcSaleView ?? throw new ArgumentNullException(nameof(onRefreshNpcSaleView));
        _onGuidedFeedback = onGuidedFeedback ?? throw new ArgumentNullException(nameof(onGuidedFeedback));
        _onGuidedOperationIssued = onGuidedOperationIssued ?? throw new ArgumentNullException(nameof(onGuidedOperationIssued));

        _automatedSettings.EnableAutomatedMode = _featureSettings.EnableAutomation;

        _movementAdapter = new DalamudMovementAdapter(
            condition,
            playerState,
            gameGui,
            objectTable,
            dataManager,
            discoveryAdapter,
            logSink);

        _automatedStateMachine = new AutomatedExecutionStateMachine(
            _movementAdapter,
            journalRepository,
            _metadataService,
            _automatedSettings,
            logSink);

        _vendorAdapter = new DalamudVendorAdapter(
            condition,
            playerState,
            gameGui,
            dataManager,
            discoveryAdapter,
            logSink);

        _npcSaleStateMachine = new NpcSaleExecutionStateMachine(
            _vendorAdapter,
            saleAuditRepository,
            npcSaleSettings,
            logSink);
    }

    public bool IsCompiledIn => true;
    public bool IsEnabled => _featureSettings.EnableAutomation;
    public bool IsAutomatedMovementActive => _automatedStateMachine.IsActive;
    public bool IsNpcSaleActive => _npcSaleStateMachine.IsActive;
    public bool IsAnyAutomationActive => _automatedStateMachine.IsActive || _npcSaleStateMachine.IsActive;

    public string? AwaitingGuidedVerificationOpId { get; set; }

    public AutomatedViewSnapshot GetAutomatedViewSnapshot() => new(
        MapAutoState(_automatedStateMachine.State),
        _automatedStateMachine.ActiveRun,
        _automatedStateMachine.MacroSteps,
        _automatedStateMachine.StatusMessage,
        _automatedStateMachine.WaitingForRetainerId,
        _automatedStateMachine.CurrentPass,
        _automatedStateMachine.DeferredCount,
        _automatedStateMachine.SkippedCount,
        _autoHighlightEnabled);

    public NpcSaleViewSnapshot GetNpcSaleViewSnapshot()
    {
        var vendor = IsEnabled
            ? _vendorAdapter.GetVendorStatus()
            : new VendorStatusInfo(false, string.Empty, 0);

        return new NpcSaleViewSnapshot(
            MapSaleState(_npcSaleStateMachine.State),
            _npcSaleStateMachine.StatusMessage,
            _npcSaleStateMachine.CompletedCount,
            _npcSaleStateMachine.TotalApprovedCount,
            _npcSaleStateMachine.VerifiedGilEarned,
            vendor.IsVendorOpen,
            vendor.VendorName,
            vendor.CurrentPlayerGil);
    }

    public void OnAutomationFlagChanged(bool enabled, DateTimeOffset nowUtc)
    {
        _featureSettings.EnableAutomation = enabled;
        _automatedSettings.EnableAutomatedMode = enabled;

        if (!enabled)
        {
            EmergencyStopAll(nowUtc);
        }
    }

    public void Tick(DateTimeOffset nowUtc, GuidedExecutionSession? activeGuidedSession, CharacterInventoryState? liveState)
    {
        if (!IsEnabled)
        {
            return;
        }

        DrainPendingSorts(nowUtc);
        TickPendingGuidedOperation(nowUtc, activeGuidedSession, liveState);

        if (_automatedStateMachine.IsActive)
        {
            var prevState = _automatedStateMachine.State;
            _automatedStateMachine.Tick(nowUtc);
            var isGuidedActive = activeGuidedSession is not null && !activeGuidedSession.IsFinished;
            SyncAutomatedHighlight(liveState, isGuidedActive);
            _onRefreshAutomatedView();

            if (prevState != _automatedStateMachine.State
                && _automatedStateMachine.State is AutomatedExecutionState.Completed
                    or AutomatedExecutionState.EmergencyStopped
                    or AutomatedExecutionState.HaltedUncertain
                    or AutomatedExecutionState.HaltedError)
            {
                var finished = new AutomatedRunFinishedEvent(
                    MapAutoState(_automatedStateMachine.State),
                    _automatedStateMachine.ActiveRun,
                    _automatedStateMachine.DeferredCount,
                    _automatedStateMachine.CurrentPass,
                    _automatedStateMachine.RecalculationCount);
                _onAutomatedRunFinished(finished, nowUtc);
            }
        }

        if (_npcSaleStateMachine.IsActive)
        {
            var prevSaleState = _npcSaleStateMachine.State;
            _npcSaleStateMachine.Tick(nowUtc);
            _onRefreshNpcSaleView();

            if (prevSaleState != _npcSaleStateMachine.State
                && _npcSaleStateMachine.State is NpcSaleExecutionState.Completed
                    or NpcSaleExecutionState.EmergencyStopped
                    or NpcSaleExecutionState.HaltedDiverged
                    or NpcSaleExecutionState.HaltedError
                    or NpcSaleExecutionState.HaltedUncertain)
            {
                _onNpcSaleRunFinished();
            }
        }
    }

    public void EmergencyStopAll(DateTimeOffset nowUtc)
    {
        _pendingSortContainers.Clear();
        CancelPendingGuidedOperation();

        if (_automatedStateMachine.IsActive || _automatedStateMachine.State == AutomatedExecutionState.Paused)
        {
            _automatedStateMachine.EmergencyStop(nowUtc);
            _onRefreshAutomatedView();
        }

        if (_npcSaleStateMachine.IsActive || _npcSaleStateMachine.State == NpcSaleExecutionState.Paused)
        {
            _npcSaleStateMachine.EmergencyStop(nowUtc);
            _onRefreshNpcSaleView();
        }
    }

    public void ResetMovementOnPlannerChange()
    {
        _pendingSortContainers.Clear();
        CancelPendingGuidedOperation();
        _automatedStateMachine.Reset();
    }

    public void ResetOnLogout(DateTimeOffset nowUtc)
    {
        EmergencyStopAll(nowUtc);
        _automatedStateMachine.Reset();
    }

    public bool StartAutomatedExecution(
        CalculatedExecutionPlan calc,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc)
    {
        if (!IsEnabled)
        {
            return false;
        }

        _automatedSettings.EnableAutomatedMode = true;
        return _automatedStateMachine.Start(calc.InventoryState, calc.Plan, dispositions, nowUtc);
    }

    public void ResumeAutomatedExecution(DateTimeOffset nowUtc)
    {
        if (!IsEnabled)
        {
            return;
        }

        _automatedStateMachine.ResumePaused(nowUtc);
    }

    public void EmergencyStopAutomatedExecution(DateTimeOffset nowUtc)
    {
        _automatedStateMachine.EmergencyStop(nowUtc);
    }

    public void ToggleAutomatedHighlight(CharacterInventoryState? state, bool isGuidedActive)
    {
        _autoHighlightEnabled = !_autoHighlightEnabled;
        SyncAutomatedHighlight(state, isGuidedActive);
    }

    public AutomatedViewSnapshot? ReconcileAutomatedExecution(
        ExecutionCoordinator coordinator,
        CharacterInventoryState currentState,
        DateTimeOffset nowUtc)
    {
        if (_automatedStateMachine.ActiveRun is null)
        {
            return null;
        }

        var report = coordinator.ReconcileRun(_automatedStateMachine.ActiveRun, currentState, nowUtc);
        return new AutomatedViewSnapshot(
            MapAutoState(_automatedStateMachine.State),
            report.UpdatedRun,
            _automatedStateMachine.MacroSteps,
            _automatedStateMachine.StatusMessage,
            _automatedStateMachine.WaitingForRetainerId,
            _automatedStateMachine.CurrentPass,
            _automatedStateMachine.DeferredCount,
            _automatedStateMachine.SkippedCount,
            _autoHighlightEnabled,
            report);
    }

    public void SyncAutomatedHighlight(CharacterInventoryState? state, bool isGuidedActive)
    {
        if (!_autoHighlightEnabled
            || !_automatedStateMachine.IsActive
            || _automatedStateMachine.ActiveRun is null)
        {
            if (!isGuidedActive)
            {
                _stepHighlightService.Clear();
            }
            return;
        }

        var macroSteps = _automatedStateMachine.MacroSteps;
        if (state is null || macroSteps.Count == 0)
        {
            return;
        }

        var entriesByOpId = _automatedStateMachine.ActiveRun.Entries
            .ToDictionary(e => e.OperationId, StringComparer.Ordinal);

        ExecutionMacroStep? activeStep = null;
        List<MoveOperation>? remainingOps = null;
        foreach (var step in macroSteps)
        {
            var pending = step.Operations
                .Where(op => !entriesByOpId.TryGetValue(op.OperationId, out var e)
                    || e.Status is not (OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled))
                .ToList();
            if (pending.Count > 0)
            {
                activeStep = step;
                remainingOps = pending;
                break;
            }
        }

        if (activeStep is null || remainingOps is null || remainingOps.Count == 0)
        {
            _stepHighlightService.Clear();
            return;
        }

        var req = StepHighlightRequest.FromMacroStep(state, activeStep, remainingOps);
        _stepHighlightService.Highlight(req);
    }

    public void RequestGuidedOperation(
        string operationId,
        GuidedExecutionSession? session,
        CharacterInventoryState? liveState,
        DateTimeOffset nowUtc)
    {
        if (!IsEnabled || session is null || session.IsFinished || string.IsNullOrWhiteSpace(operationId))
        {
            return;
        }

        _pendingGuidedOperationId = operationId;
        _lastPendingGuidedMessage = null;
        TickPendingGuidedOperation(nowUtc, session, liveState);
    }

    public void CancelPendingGuidedOperation()
    {
        _pendingGuidedOperationId = null;
        AwaitingGuidedVerificationOpId = null;
        _lastPendingGuidedMessage = null;
    }

    public void EnqueueSortContainerOnExit(string containerId)
    {
        if (!IsEnabled)
        {
            return;
        }

        if (string.Equals(containerId, "saddlebag:shared", StringComparison.Ordinal))
        {
            EnqueuePendingSort(DalamudInventoryAdapter.PlayerSaddlebagId);
            EnqueuePendingSort(DalamudInventoryAdapter.PlayerPremiumSaddlebagId);
            return;
        }

        EnqueuePendingSort(containerId);
    }

    public void EnqueuePendingSort(string containerId)
    {
        if (!IsEnabled)
        {
            return;
        }

        if (!string.IsNullOrWhiteSpace(containerId) && !_pendingSortContainers.Contains(containerId))
        {
            _pendingSortContainers.Enqueue(containerId);
        }
    }

    public void ClearPendingSorts() => _pendingSortContainers.Clear();

    public void StartNpcSales(
        ulong characterContentId,
        NpcSaleSession session,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc)
    {
        if (!IsEnabled)
        {
            return;
        }

        _npcSaleStateMachine.Start(characterContentId, session, dispositions, nowUtc);
    }

    public void ResumeNpcSales(DateTimeOffset nowUtc)
    {
        if (!IsEnabled)
        {
            return;
        }

        _npcSaleStateMachine.ResumePaused(nowUtc);
    }

    public void EmergencyStopNpcSales(DateTimeOffset nowUtc)
    {
        _npcSaleStateMachine.EmergencyStop(nowUtc);
    }

    private void DrainPendingSorts(DateTimeOffset now)
    {
        if (_pendingSortContainers.Count == 0 || now < _nextPendingSortUtc)
        {
            return;
        }

        var containerId = _pendingSortContainers.Dequeue();
        if (_movementAdapter.TrySortContainer(containerId, out _))
        {
            _nextPendingSortUtc = now + PendingSortDelay;
        }
    }

    private void TickPendingGuidedOperation(
        DateTimeOffset now,
        GuidedExecutionSession? guidedSession,
        CharacterInventoryState? state)
    {
        if (_pendingGuidedOperationId is null)
        {
            return;
        }

        if (guidedSession is null || guidedSession.IsFinished)
        {
            _pendingGuidedOperationId = null;
            return;
        }

        var current = guidedSession.CurrentStep;
        if (current is null || current.CompletedOperationIds.Contains(_pendingGuidedOperationId))
        {
            _pendingGuidedOperationId = null;
            return;
        }

        var op = current.Step.Operations.FirstOrDefault(o =>
            string.Equals(o.OperationId, _pendingGuidedOperationId, StringComparison.Ordinal));
        if (op is null)
        {
            _pendingGuidedOperationId = null;
            return;
        }

        var pre = _movementAdapter.CheckPreconditions();
        if (!pre.CanExecute)
        {
            FailPendingGuidedOperation($"Cannot {GuidedActionVerb(op)}: {string.Join("; ", pre.BlockingReasons)}");
            return;
        }

        ulong? retainerId = op.RequiredRetainerId;
        if (!retainerId.HasValue)
        {
            foreach (var cid in new[] { op.SourceContainerId, op.DestinationContainerId })
            {
                var snap = state?.Containers.Select(c => c.Snapshot)
                    .FirstOrDefault(s => string.Equals(s.ContainerId, cid, StringComparison.Ordinal));
                if (snap?.RetainerId is ulong rid)
                {
                    retainerId = rid;
                    break;
                }
            }
        }

        if (retainerId.HasValue)
        {
            var nav = _movementAdapter.EnsureRetainerOpen(retainerId.Value, now);
            if (nav.Status == RetainerNavigationStatus.Blocked)
            {
                FailPendingGuidedOperation(nav.Message);
                return;
            }
            if (nav.Status == RetainerNavigationStatus.InProgress)
            {
                ShowPendingGuidedMessage(nav.Message);
                return;
            }
        }

        foreach (var cid in new[] { op.SourceContainerId, op.DestinationContainerId }.Distinct(StringComparer.Ordinal))
        {
            if (cid.StartsWith("retainer:", StringComparison.Ordinal))
            {
                continue;
            }

            var nav = _movementAdapter.EnsureContainerWindowOpen(cid, now);
            if (nav.Status == RetainerNavigationStatus.Blocked)
            {
                FailPendingGuidedOperation(nav.Message);
                return;
            }
            if (nav.Status == RetainerNavigationStatus.InProgress)
            {
                ShowPendingGuidedMessage(nav.Message);
                return;
            }
        }

        var liveSource = _movementAdapter.ReadLiveContainer(op.SourceContainerId, now);
        var liveDest = string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal)
            ? liveSource
            : _movementAdapter.ReadLiveContainer(op.DestinationContainerId, now);
        if (liveSource is null || liveDest is null)
        {
            FailPendingGuidedOperation($"Cannot {GuidedActionVerb(op)}: live inventory is not loaded yet.");
            return;
        }

        var entry = guidedSession.Run.Entries.FirstOrDefault(e =>
            string.Equals(e.OperationId, op.OperationId, StringComparison.Ordinal))
            ?? new ExecutionJournalEntry
            {
                ExecutionId = guidedSession.Run.ExecutionId,
                OperationId = op.OperationId,
                Kind = op.Kind,
                ItemId = op.ItemId,
                IdentityKey = op.IdentityKey,
                Quantity = op.Quantity,
                SourceContainerId = op.SourceContainerId,
                SourceSubContainerKey = op.SourceSubContainerKey,
                SourceSlotIndex = op.SourceSlotIndex,
                DestinationContainerId = op.DestinationContainerId,
                RequiredRetainerId = retainerId,
                Status = OperationJournalStatus.Pending,
                TimestampUtc = now,
            };

        var maxStack = _metadataService.GetItemMetadata(op.ItemId)?.StackSize ?? 1;
        var command = _movementAdapter.ResolveLiveSlotMove(entry, liveSource, liveDest, maxStack);
        if (command is null)
        {
            FailPendingGuidedOperation($"Cannot {GuidedActionVerb(op)} item #{op.ItemId} ×{op.Quantity}: source item is missing or the destination has no free slot.");
            return;
        }

        if (!_movementAdapter.TryIssueMove(command, out var err))
        {
            FailPendingGuidedOperation(err ?? $"Cannot {GuidedActionVerb(op)} item #{op.ItemId} ×{op.Quantity}.");
            return;
        }

        var itemName = _metadataService.GetItemMetadata(op.ItemId)?.Name ?? $"Item #{op.ItemId}";
        _pendingGuidedOperationId = null;
        AwaitingGuidedVerificationOpId = op.OperationId;
        _lastPendingGuidedMessage = null;
        _onGuidedOperationIssued();
        _onGuidedFeedback($"{GuidedActionVerb(op)}: {itemName} ×{op.Quantity}. Waiting for interface verification.", false);
    }

    private void ShowPendingGuidedMessage(string message)
    {
        if (string.Equals(_lastPendingGuidedMessage, message, StringComparison.Ordinal))
        {
            return;
        }

        _lastPendingGuidedMessage = message;
        _onGuidedFeedback(message, false);
    }

    private void FailPendingGuidedOperation(string message)
    {
        _pendingGuidedOperationId = null;
        _lastPendingGuidedMessage = null;
        _onGuidedFeedback(message, true);
    }

    private static string GuidedActionVerb(MoveOperation op)
    {
        if (string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal))
        {
            return "Merge";
        }

        var srcPlayer = string.Equals(op.SourceContainerId, DalamudInventoryAdapter.PlayerInventoryId, StringComparison.Ordinal);
        var dstPlayer = string.Equals(op.DestinationContainerId, DalamudInventoryAdapter.PlayerInventoryId, StringComparison.Ordinal);
        var srcSaddle = string.Equals(op.SourceContainerId, DalamudInventoryAdapter.PlayerSaddlebagId, StringComparison.Ordinal)
            || string.Equals(op.SourceContainerId, DalamudInventoryAdapter.PlayerPremiumSaddlebagId, StringComparison.Ordinal);
        var dstSaddle = string.Equals(op.DestinationContainerId, DalamudInventoryAdapter.PlayerSaddlebagId, StringComparison.Ordinal)
            || string.Equals(op.DestinationContainerId, DalamudInventoryAdapter.PlayerPremiumSaddlebagId, StringComparison.Ordinal);
        var srcRetainer = op.SourceContainerId.StartsWith("retainer:", StringComparison.Ordinal);
        var dstRetainer = op.DestinationContainerId.StartsWith("retainer:", StringComparison.Ordinal);

        if (srcPlayer && dstRetainer) return "Entrust to Retainer";
        if (srcRetainer && dstPlayer) return "Retrieve from Retainer";
        if (srcPlayer && dstSaddle) return "Put on Saddlebag";
        if (srcSaddle && dstPlayer) return "Remove from Saddlebag";
        if (srcPlayer) return "Deposit";
        if (dstPlayer) return "Grab";
        return "Move";
    }

    private static AutomatedViewState MapAutoState(AutomatedExecutionState state) => state switch
    {
        AutomatedExecutionState.Running => AutomatedViewState.Running,
        AutomatedExecutionState.WaitingForRetainer => AutomatedViewState.WaitingForRetainer,
        AutomatedExecutionState.WaitingForAck => AutomatedViewState.WaitingForAck,
        AutomatedExecutionState.Paused => AutomatedViewState.Paused,
        AutomatedExecutionState.Completed => AutomatedViewState.Completed,
        AutomatedExecutionState.EmergencyStopped => AutomatedViewState.EmergencyStopped,
        AutomatedExecutionState.HaltedError => AutomatedViewState.HaltedError,
        AutomatedExecutionState.HaltedUncertain => AutomatedViewState.HaltedUncertain,
        _ => AutomatedViewState.Idle,
    };

    private static NpcSaleViewState MapSaleState(NpcSaleExecutionState state) => state switch
    {
        NpcSaleExecutionState.Running => NpcSaleViewState.Running,
        NpcSaleExecutionState.WaitingForAck => NpcSaleViewState.WaitingForAck,
        NpcSaleExecutionState.Paused => NpcSaleViewState.Paused,
        NpcSaleExecutionState.Completed => NpcSaleViewState.Completed,
        NpcSaleExecutionState.EmergencyStopped => NpcSaleViewState.EmergencyStopped,
        NpcSaleExecutionState.HaltedDiverged => NpcSaleViewState.HaltedDiverged,
        NpcSaleExecutionState.HaltedError => NpcSaleViewState.HaltedError,
        NpcSaleExecutionState.HaltedUncertain => NpcSaleViewState.HaltedUncertain,
        _ => NpcSaleViewState.Idle,
    };
}
