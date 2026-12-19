using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

public enum AutomatedExecutionState
{
    Idle = 0,
    Running = 1,
    WaitingForRetainer = 2,
    WaitingForAck = 3,
    Paused = 4,
    Completed = 5,
    EmergencyStopped = 6,
    HaltedError = 7,
    HaltedUncertain = 8,
}

public sealed class AutomatedExecutionSettings
{
    public bool EnableAutomatedMode { get; set; }
    public TimeSpan OperationCooldown { get; set; } = TimeSpan.FromMilliseconds(300);
    public TimeSpan AckTimeout { get; set; } = TimeSpan.FromSeconds(5);
    public TimeSpan RetainerSwitchTimeout { get; set; } = TimeSpan.FromSeconds(20);
}

public sealed class AutomatedExecutionStateMachine
{
    private readonly ILiveMovementDriver _driver;
    private readonly IExecutionJournalRepository _journalRepository;
    private readonly IMetadataService _metadataService;
    private readonly AutomatedExecutionSettings _settings;
    private readonly ILogSink _log;

    private HashSet<string> _protectedSlotKeys = new(StringComparer.Ordinal);
    private ExecutionJournalEntry? _inFlightEntry;
    private MovementCommand? _inFlightCommand;
    private int _baselineSourceQty;
    private int _baselineDestTotalQty;
    private DateTimeOffset _ackDeadlineUtc;
    private DateTimeOffset? _retainerWaitDeadlineUtc;
    private DateTimeOffset _nextAllowedOpUtc = DateTimeOffset.MinValue;
    private bool _emergencyStopRequested;

    public AutomatedExecutionState State { get; private set; } = AutomatedExecutionState.Idle;
    public ExecutionRunRecord? ActiveRun { get; private set; }
    public string StatusMessage { get; private set; } = "Idle.";
    public ulong? WaitingForRetainerId { get; private set; }

    public bool IsActive => State is AutomatedExecutionState.Running
        or AutomatedExecutionState.WaitingForRetainer
        or AutomatedExecutionState.WaitingForAck;

    public AutomatedExecutionStateMachine(
        ILiveMovementDriver driver,
        IExecutionJournalRepository journalRepository,
        IMetadataService metadataService,
        AutomatedExecutionSettings settings,
        ILogSink? log = null)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
        _journalRepository = journalRepository ?? throw new ArgumentNullException(nameof(journalRepository));
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _log = log ?? NullLogSink.Instance;
    }

    public bool Start(
        CharacterInventoryState baselineState,
        ReorganizationPlan plan,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(baselineState);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(dispositions);

        if (!_settings.EnableAutomatedMode)
        {
            StatusMessage = "Automated Mode is disabled. Enable explicit opt-in first.";
            return false;
        }

        if (!plan.Validation.IsValid || !plan.MoveGraph.IsFeasible || plan.MoveGraph.Operations.Count == 0)
        {
            StatusMessage = "Cannot start: plan is invalid, infeasible, or contains 0 operations.";
            return false;
        }

        var pre = _driver.CheckPreconditions();
        if (!pre.CanExecute)
        {
            StatusMessage = $"Preconditions blocked: {string.Join("; ", pre.BlockingReasons)}";
            return false;
        }

        _protectedSlotKeys = plan.Layout.Placements
            .Where(p => p.IsProtected)
            .Select(p => OwnershipAssessment.MakeSlotKey(
                p.OriginalStack.ContainerId,
                p.OriginalStack.SubContainerKey,
                p.OriginalStack.SlotIndex))
            .ToHashSet(StringComparer.Ordinal);

        var execId = Guid.NewGuid().ToString("N");
        var entries = plan.MoveGraph.Operations.Select((op, idx) => new ExecutionJournalEntry
        {
            ExecutionId = execId,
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
            DependsOnOperationIds = op.DependsOnOperationIds,
            Status = OperationJournalStatus.Pending,
            TimestampUtc = nowUtc,
        }).ToList();

        ActiveRun = new ExecutionRunRecord
        {
            ExecutionId = execId,
            CharacterContentId = baselineState.CharacterContentId,
            PlanHash = PlanHasher.ComputeHash(plan.MoveGraph),
            Mode = ExecutionMode.Automated,
            Status = ExecutionRunStatus.InProgress,
            StartedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            Entries = entries,
        };

        _journalRepository.CreateExecutionRun(ActiveRun);

        _inFlightEntry = null;
        _inFlightCommand = null;
        _emergencyStopRequested = false;
        WaitingForRetainerId = null;
        _retainerWaitDeadlineUtc = null;
        _nextAllowedOpUtc = nowUtc;
        State = AutomatedExecutionState.Running;
        StatusMessage = $"Started automated run ({entries.Count} operation(s)).";
        return true;
    }

    public bool ResumePaused(DateTimeOffset nowUtc)
    {
        if (ActiveRun is null || State != AutomatedExecutionState.Paused)
        {
            return false;
        }

        var pre = _driver.CheckPreconditions();
        if (!pre.CanExecute)
        {
            StatusMessage = $"Cannot resume: {string.Join("; ", pre.BlockingReasons)}";
            return false;
        }

        _emergencyStopRequested = false;
        _retainerWaitDeadlineUtc = null;
        ActiveRun.Status = ExecutionRunStatus.InProgress;
        ActiveRun.UpdatedAtUtc = nowUtc;
        _journalRepository.UpdateRunStatus(ActiveRun.ExecutionId, ExecutionRunStatus.InProgress, nowUtc);
        State = AutomatedExecutionState.Running;
        StatusMessage = "Resumed automated execution.";
        return true;
    }

    public void EmergencyStop(DateTimeOffset nowUtc)
    {
        _emergencyStopRequested = true;
        WaitingForRetainerId = null;
        _retainerWaitDeadlineUtc = null;

        if (ActiveRun is not null && State is not (AutomatedExecutionState.Completed or AutomatedExecutionState.EmergencyStopped))
        {
            ActiveRun.Status = ExecutionRunStatus.Cancelled;
            ActiveRun.UpdatedAtUtc = nowUtc;
            _journalRepository.UpdateRunStatus(ActiveRun.ExecutionId, ExecutionRunStatus.Cancelled, nowUtc);
        }

        if (State != AutomatedExecutionState.Completed)
        {
            State = AutomatedExecutionState.EmergencyStopped;
            StatusMessage = "EMERGENCY STOP triggered. Pending operations cancelled.";
        }
    }

    public void Tick(DateTimeOffset nowUtc)
    {
        if (ActiveRun is null || !IsActive)
        {
            return;
        }

        if (_emergencyStopRequested)
        {
            EmergencyStop(nowUtc);
            return;
        }

        // 1. If waiting for server acknowledgement on an issued move, verify live result.
        if (State == AutomatedExecutionState.WaitingForAck && _inFlightEntry is not null && _inFlightCommand is not null)
        {
            HandleWaitingForAck(nowUtc);
            return;
        }

        // 2. Enforce cooldown between operations.
        if (nowUtc < _nextAllowedOpUtc)
        {
            return;
        }

        // 3. Check player/game state preconditions before every operation.
        var pre = _driver.CheckPreconditions();
        if (!pre.CanExecute)
        {
            ActiveRun.Status = ExecutionRunStatus.Paused;
            ActiveRun.UpdatedAtUtc = nowUtc;
            _journalRepository.UpdateRunStatus(ActiveRun.ExecutionId, ExecutionRunStatus.Paused, nowUtc);
            State = AutomatedExecutionState.Paused;
            StatusMessage = $"Paused (precondition blocked): {string.Join("; ", pre.BlockingReasons)}";
            return;
        }

        // 4. Find next incomplete operation.
        var next = ActiveRun.Entries
            .OrderBy(e => e.SequenceOrder)
            .FirstOrDefault(e => e.Status == OperationJournalStatus.Pending);

        if (next is null)
        {
            ActiveRun.Status = ExecutionRunStatus.Completed;
            ActiveRun.UpdatedAtUtc = nowUtc;
            _journalRepository.UpdateRunStatus(ActiveRun.ExecutionId, ExecutionRunStatus.Completed, nowUtc);
            State = AutomatedExecutionState.Completed;
            WaitingForRetainerId = null;
            StatusMessage = "Automated execution completed and verified.";
            return;
        }

        // 5. Verify dependencies.
        var completedIds = ActiveRun.Entries
            .Where(e => IsCompleted(e.Status))
            .Select(e => e.OperationId)
            .ToHashSet(StringComparer.Ordinal);
        var missingDep = next.DependsOnOperationIds.FirstOrDefault(d => !completedIds.Contains(d));
        if (missingDep is not null)
        {
            HaltWithError(next, $"Dependency '{missingDep}' not completed.", nowUtc);
            return;
        }

        // 6. Verify protected item guard.
        if (next.SourceSlotIndex >= 0)
        {
            var slotKey = OwnershipAssessment.MakeSlotKey(next.SourceContainerId, next.SourceSubContainerKey, next.SourceSlotIndex);
            if (_protectedSlotKeys.Contains(slotKey))
            {
                HaltWithError(next, $"Safety violation: slot {slotKey} is protected/Off-Limits.", nowUtc);
                return;
            }
        }

        // 7. Automatically navigate Summoning Bell / open required retainer if needed.
        if (next.RequiredRetainerId.HasValue)
        {
            var nav = _driver.EnsureRetainerOpen(next.RequiredRetainerId.Value, nowUtc);
            if (!HandleNavigationResult(next, nav, next.RequiredRetainerId.Value, $"opening Retainer {next.RequiredRetainerId.Value}", nowUtc))
            {
                return;
            }
        }

        // 7b. Ensure required container windows (e.g., Player Inventory, Chocobo Saddlebag) are open before interacting.
        var srcWin = _driver.EnsureContainerWindowOpen(next.SourceContainerId, nowUtc);
        if (!HandleNavigationResult(next, srcWin, next.RequiredRetainerId, $"opening {next.SourceContainerId}", nowUtc))
        {
            return;
        }

        if (!string.Equals(next.DestinationContainerId, next.SourceContainerId, StringComparison.Ordinal))
        {
            var dstWin = _driver.EnsureContainerWindowOpen(next.DestinationContainerId, nowUtc);
            if (!HandleNavigationResult(next, dstWin, next.RequiredRetainerId, $"opening {next.DestinationContainerId}", nowUtc))
            {
                return;
            }
        }

        _retainerWaitDeadlineUtc = null;
        WaitingForRetainerId = null;
        State = AutomatedExecutionState.Running;

        // 8. Live source & destination verification + slot resolution.
        var liveSource = _driver.ReadLiveContainer(next.SourceContainerId, nowUtc);
        var liveDest = string.Equals(next.SourceContainerId, next.DestinationContainerId, StringComparison.Ordinal)
            ? liveSource
            : _driver.ReadLiveContainer(next.DestinationContainerId, nowUtc);

        if (liveSource is null || liveDest is null)
        {
            HaltWithError(next, $"Live container '{(liveSource is null ? next.SourceContainerId : next.DestinationContainerId)}' is not loaded.", nowUtc);
            return;
        }

        if (liveDest.Type == ContainerType.PlayerInventory
            && liveSource.Type != ContainerType.PlayerInventory
            && next.Kind != MoveOperationKind.ConsolidateMerge
            && liveDest.Items.Count >= liveDest.Capacity)
        {
            HaltWithError(next, "Insufficient live free space in Player Inventory (0 free slots) to retrieve item from retainer.", nowUtc);
            return;
        }

        var maxStackSize = _metadataService.GetItemMetadata(next.ItemId)?.StackSize ?? 1;
        var command = _driver.ResolveLiveSlotMove(next, liveSource, liveDest, maxStackSize);
        if (command is null)
        {
            HaltWithError(next, $"Live verification failed for {next.OperationId}: expected item #{next.ItemId} x{next.Quantity} or destination slot unavailable.", nowUtc);
            return;
        }

        _baselineSourceQty = liveSource.Items
            .FirstOrDefault(i => string.Equals(i.SubContainerKey, command.SourceSubContainerKey, StringComparison.Ordinal) && i.SlotIndex == command.SourceSlotIndex)
            ?.Quantity ?? 0;
        _baselineDestTotalQty = liveDest.Items
            .Where(i => string.Equals(NormalizeIdentity(i), command.ExpectedIdentityKey, StringComparison.Ordinal))
            .Sum(i => i.Quantity);

        next.BeforeState = $"{liveSource.DisplayName}[{command.SourceSubContainerKey}:{command.SourceSlotIndex}] -> {liveDest.DisplayName}[{command.DestinationSubContainerKey}:{command.DestinationSlotIndex}]";
        next.Status = OperationJournalStatus.VerifiedBefore;
        next.TimestampUtc = nowUtc;
        _journalRepository.UpsertJournalEntry(next);

        if (!_driver.TryIssueMove(command, out var err))
        {
            HaltWithError(next, err ?? $"Driver rejected move for {next.OperationId}.", nowUtc);
            return;
        }

        next.Status = OperationJournalStatus.Executed;
        next.TimestampUtc = nowUtc;
        _journalRepository.UpsertJournalEntry(next);

        _inFlightEntry = next;
        _inFlightCommand = command;
        _ackDeadlineUtc = nowUtc + _settings.AckTimeout;
        State = AutomatedExecutionState.WaitingForAck;
        StatusMessage = $"Issued {next.OperationId}; awaiting server verification...";
    }

    private void HandleWaitingForAck(DateTimeOffset nowUtc)
    {
        var entry = _inFlightEntry!;
        var cmd = _inFlightCommand!;

        var liveSource = _driver.ReadLiveContainer(cmd.SourceContainerId, nowUtc);
        var liveDest = string.Equals(cmd.SourceContainerId, cmd.DestinationContainerId, StringComparison.Ordinal)
            ? liveSource
            : _driver.ReadLiveContainer(cmd.DestinationContainerId, nowUtc);

        if (liveSource is not null && liveDest is not null)
        {
            var currentSourceItem = liveSource.Items.FirstOrDefault(i =>
                string.Equals(i.SubContainerKey, cmd.SourceSubContainerKey, StringComparison.Ordinal)
                && i.SlotIndex == cmd.SourceSlotIndex);

            var sourceMoved = currentSourceItem is null
                || !string.Equals(NormalizeIdentity(currentSourceItem), cmd.ExpectedIdentityKey, StringComparison.Ordinal)
                || currentSourceItem.Quantity < _baselineSourceQty;

            var currentDestTotalQty = liveDest.Items
                .Where(i => string.Equals(NormalizeIdentity(i), cmd.ExpectedIdentityKey, StringComparison.Ordinal))
                .Sum(i => i.Quantity);

            var sameContainer = string.Equals(cmd.SourceContainerId, cmd.DestinationContainerId, StringComparison.Ordinal);
            var destVerified = sameContainer
                ? currentDestTotalQty == _baselineDestTotalQty
                : currentDestTotalQty >= _baselineDestTotalQty + cmd.ExpectedQuantity;

            if (sourceMoved && destVerified)
            {
                entry.AfterState = $"Verified at {nowUtc:HH:mm:ss} UTC";
                entry.Status = OperationJournalStatus.VerifiedAfter;
                entry.ErrorMessage = null;
                entry.TimestampUtc = nowUtc;
                _journalRepository.UpsertJournalEntry(entry);

                _inFlightEntry = null;
                _inFlightCommand = null;
                _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
                State = AutomatedExecutionState.Running;
                StatusMessage = $"Verified {entry.OperationId}.";
                return;
            }
        }

        if (nowUtc >= _ackDeadlineUtc)
        {
            entry.Status = OperationJournalStatus.Failed;
            entry.ErrorMessage = "Acknowledgement timeout — result uncertain. Reconcile before retrying.";
            entry.TimestampUtc = nowUtc;
            _journalRepository.UpsertJournalEntry(entry);

            ActiveRun!.Status = ExecutionRunStatus.Interrupted;
            ActiveRun.UpdatedAtUtc = nowUtc;
            _journalRepository.UpdateRunStatus(ActiveRun.ExecutionId, ExecutionRunStatus.Interrupted, nowUtc);

            _inFlightEntry = null;
            _inFlightCommand = null;
            State = AutomatedExecutionState.HaltedUncertain;
            StatusMessage = $"HALTED (Uncertain): {entry.OperationId} timed out waiting for server confirmation. Do not retry blindly — reconcile first.";
            _log.Warning(StatusMessage);
        }
    }

    private bool HandleNavigationResult(
        ExecutionJournalEntry next,
        RetainerNavigationResult nav,
        ulong? retainerId,
        string actionDescription,
        DateTimeOffset nowUtc)
    {
        if (nav.Status == RetainerNavigationStatus.Blocked)
        {
            _retainerWaitDeadlineUtc = null;
            WaitingForRetainerId = retainerId;
            ActiveRun!.Status = ExecutionRunStatus.Paused;
            ActiveRun.UpdatedAtUtc = nowUtc;
            _journalRepository.UpdateRunStatus(ActiveRun.ExecutionId, ExecutionRunStatus.Paused, nowUtc);
            State = AutomatedExecutionState.Paused;
            StatusMessage = nav.Message;
            return false;
        }

        if (nav.Status == RetainerNavigationStatus.InProgress)
        {
            _retainerWaitDeadlineUtc ??= nowUtc + _settings.RetainerSwitchTimeout;
            if (nowUtc >= _retainerWaitDeadlineUtc.Value)
            {
                _retainerWaitDeadlineUtc = null;
                HaltWithError(next, $"Timed out {actionDescription}: {nav.Message}", nowUtc);
                return false;
            }

            WaitingForRetainerId = retainerId;
            State = AutomatedExecutionState.WaitingForRetainer;
            StatusMessage = nav.Message;
            return false;
        }

        return true;
    }

    private void HaltWithError(ExecutionJournalEntry entry, string error, DateTimeOffset nowUtc)
    {
        entry.Status = OperationJournalStatus.Failed;
        entry.ErrorMessage = error;
        entry.TimestampUtc = nowUtc;
        _journalRepository.UpsertJournalEntry(entry);

        ActiveRun!.Status = ExecutionRunStatus.Failed;
        ActiveRun.UpdatedAtUtc = nowUtc;
        _journalRepository.UpdateRunStatus(ActiveRun.ExecutionId, ExecutionRunStatus.Failed, nowUtc);

        _inFlightEntry = null;
        _inFlightCommand = null;
        State = AutomatedExecutionState.HaltedError;
        StatusMessage = $"HALTED: {error}";
        _log.Warning(StatusMessage);
    }

    private static bool IsCompleted(OperationJournalStatus status)
        => status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled;

    private static string NormalizeIdentity(ItemStack item)
        => string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
}
