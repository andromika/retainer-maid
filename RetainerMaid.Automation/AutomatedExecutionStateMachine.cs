using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Automation;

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
    public TimeSpan OperationCooldown { get; set; } = TimeSpan.FromMilliseconds(320);
    public TimeSpan RetainerSwitchTimeout { get; set; } = TimeSpan.FromSeconds(20);
    public TimeSpan AckTimeout { get; set; } = TimeSpan.FromSeconds(3);
}

public sealed class AutomatedExecutionStateMachine
{
    private const int MaxDeferralsPerOperation = 3;
    private const int MaxRecalculationsPerPass = 6;
    public const int MaxPasses = 2;

    private sealed record SourceOverride(
        string SourceContainerId,
        string SourceSubContainerKey,
        int SourceSlotIndex,
        ulong? RequiredRetainerId);

    private readonly ILiveMovementDriver _driver;
    private readonly IExecutionJournalRepository _journalRepository;
    private readonly IMetadataService _metadataService;
    private readonly AutomatedExecutionSettings _settings;
    private readonly ILogSink _log;

    private CharacterInventoryState? _baselineState;
    private string _playerContainerId = "player:inventory";
    private HashSet<string> _protectedSlotKeys = new(StringComparer.Ordinal);
    private Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int> _desiredQuantities = new();
    private readonly Dictionary<string, ContainerSnapshot> _latestSnapshots = new(StringComparer.Ordinal);
    private readonly List<ExecutionJournalEntry> _queue = [];
    private readonly Dictionary<string, int> _deferralCounts = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SourceOverride> _sourceOverrides = new(StringComparer.Ordinal);
    private readonly HashSet<(string ContainerId, uint ItemId, string IdentityKey)> _excludedInCurrentPass = new();
    private readonly Dictionary<string, int> _spaceResolveAttempts = new(StringComparer.Ordinal);
    private int _recalcCountInPass;
    private int _resolutionCounter;
    private const int MaxSpaceResolutionAttempts = 12;

    private ExecutionJournalEntry? _inFlightEntry;
    private MovementCommand? _inFlightCommand;
    private DateTimeOffset? _ackDeadlineUtc;
    private string? _currentStopContainerId;
    private bool _touchedCurrentStop;
    private bool _sortedPlayerOnFinalExit;
    private int _baselineSourceQty;
    private int _baselineDestTotalQty;
    private DateTimeOffset? _retainerWaitDeadlineUtc;
    private DateTimeOffset _nextAllowedOpUtc = DateTimeOffset.MinValue;
    private bool _emergencyStopRequested;

    public AutomatedExecutionState State { get; private set; } = AutomatedExecutionState.Idle;
    public ExecutionRunRecord? ActiveRun { get; private set; }
    public IReadOnlyList<ExecutionMacroStep> MacroSteps { get; private set; } = [];
    public string StatusMessage { get; private set; } = "Idle.";
    public ulong? WaitingForRetainerId { get; private set; }
    public int CurrentPass { get; private set; } = 1;
    public int RecalculationCount { get; private set; }
    public int DeferredCount { get; private set; }
    public int SkippedCount { get; private set; }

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

        _baselineState = baselineState;
        _playerContainerId = baselineState.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(s => s.Type == ContainerType.PlayerInventory)
            ?.ContainerId ?? "player:inventory";

        _latestSnapshots.Clear();
        foreach (var c in baselineState.Containers)
        {
            _latestSnapshots[c.Snapshot.ContainerId] = c.Snapshot;
        }

        _desiredQuantities = ExecutionPlanReconciler.ComputeDesiredQuantities(baselineState, plan);
        MacroSteps = ExecutionPlanMacroStepsService.BuildSteps(baselineState, plan.MoveGraph);
        CurrentPass = 1;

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

        _queue.Clear();
        _queue.AddRange(entries);
        _deferralCounts.Clear();
        _sourceOverrides.Clear();
        _excludedInCurrentPass.Clear();
        _spaceResolveAttempts.Clear();
        _resolutionCounter = 0;
        _recalcCountInPass = 0;
        RecalculationCount = 0;
        DeferredCount = 0;
        SkippedCount = 0;

        _inFlightEntry = null;
        _inFlightCommand = null;
        _ackDeadlineUtc = null;
        _currentStopContainerId = null;
        _touchedCurrentStop = false;
        _sortedPlayerOnFinalExit = false;
        _emergencyStopRequested = false;
        WaitingForRetainerId = null;
        _retainerWaitDeadlineUtc = null;
        _nextAllowedOpUtc = nowUtc;
        State = AutomatedExecutionState.Running;
        StatusMessage = $"Started automated run ({MacroSteps.Count} plan step(s), {entries.Count} operation(s)).";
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

        // 4. Find next pending operation from the execution queue.
        var next = _queue.FirstOrDefault(e => e.Status == OperationJournalStatus.Pending);
        if (next is null)
        {
            // Sort the last visited container before exiting it.
            if (_currentStopContainerId is not null && _touchedCurrentStop)
            {
                var exitContainer = _currentStopContainerId;
                _touchedCurrentStop = false;
                _currentStopContainerId = null;
                if (_driver.TrySortContainer(exitContainer, out _))
                {
                    if (string.Equals(exitContainer, _playerContainerId, StringComparison.Ordinal))
                    {
                        _sortedPlayerOnFinalExit = true;
                    }
                    _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
                    StatusMessage = $"Sorted {exitContainer} on exit.";
                    return;
                }
            }

            // Before completing, run a second verification pass to ensure every planned item
            // actually landed in its designated container.
            if (CurrentPass < MaxPasses && TryStartVerificationPass(nowUtc))
            {
                _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
                return;
            }

            // Also sort Player Inventory on final exit if it wasn't already sorted above.
            if (!_sortedPlayerOnFinalExit)
            {
                _sortedPlayerOnFinalExit = true;
                if (_driver.TrySortContainer(_playerContainerId, out _))
                {
                    _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
                    StatusMessage = "Sorted Player Inventory on exit.";
                    return;
                }
            }

            ActiveRun.Status = ExecutionRunStatus.Completed;
            ActiveRun.UpdatedAtUtc = nowUtc;
            _journalRepository.UpdateRunStatus(ActiveRun.ExecutionId, ExecutionRunStatus.Completed, nowUtc);
            State = AutomatedExecutionState.Completed;
            WaitingForRetainerId = null;
            StatusMessage = SkippedCount > 0
                ? $"Automated execution completed after Pass {CurrentPass} ({SkippedCount} skipped, {DeferredCount} deferred)."
                : $"Automated execution completed and verified (Pass {CurrentPass}).";
            return;
        }

        // 4b. If transitioning away from a visited inventory to a different one, sort the current
        // inventory in-game BEFORE closing/leaving it.
        var nextStopContainerId = GetStopContainerId(next);
        if (_currentStopContainerId is not null
            && _touchedCurrentStop
            && !string.Equals(_currentStopContainerId, nextStopContainerId, StringComparison.Ordinal))
        {
            var exitingContainer = _currentStopContainerId;
            _touchedCurrentStop = false;
            _currentStopContainerId = null;
            if (_driver.TrySortContainer(exitingContainer, out _))
            {
                _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
                StatusMessage = $"Sorted {exitingContainer} before exiting.";
                return;
            }
        }

        // 5. Verify dependencies — defer behind pending dependency or skip if dependency was skipped.
        var byId = ActiveRun.Entries.ToDictionary(e => e.OperationId, StringComparer.Ordinal);
        foreach (var depId in next.DependsOnOperationIds)
        {
            if (!byId.TryGetValue(depId, out var dep))
            {
                SkipOperation(next, $"Dependency '{depId}' not found.", nowUtc);
                return;
            }

            if (dep.Status == OperationJournalStatus.Skipped || dep.Status == OperationJournalStatus.Failed)
            {
                SkipOperation(next, $"Dependency '{depId}' was skipped.", nowUtc);
                return;
            }

            if (!IsCompleted(dep.Status))
            {
                DeferOperation(next, $"Waiting for dependency '{depId}'; deferred.", nowUtc, promoteOpId: depId);
                return;
            }
        }

        var effSrcContainerId = GetEffectiveSourceContainerId(next);
        var effSrcSubKey = GetEffectiveSourceSubKey(next);
        var effSrcSlot = GetEffectiveSourceSlotIndex(next);
        var effReqRetainerId = GetEffectiveRequiredRetainerId(next);

        // 6. Verify protected item guard (skip protected slots, never halt).
        if (effSrcSlot >= 0)
        {
            var slotKey = OwnershipAssessment.MakeSlotKey(effSrcContainerId, effSrcSubKey, effSrcSlot);
            if (_protectedSlotKeys.Contains(slotKey))
            {
                SkipOperation(next, $"Protected/Off-Limits slot {slotKey}.", nowUtc);
                return;
            }
        }

        // 7. Automatically navigate Summoning Bell / open required retainer if needed.
        if (effReqRetainerId.HasValue)
        {
            var nav = _driver.EnsureRetainerOpen(effReqRetainerId.Value, nowUtc);
            if (!HandleNavigationResult(next, nav, effReqRetainerId.Value, $"opening Retainer {effReqRetainerId.Value}", nowUtc))
            {
                return;
            }
        }

        // 7b. Ensure required container windows (e.g., Player Inventory, Chocobo Saddlebag) are open before interacting.
        var srcWin = _driver.EnsureContainerWindowOpen(effSrcContainerId, nowUtc);
        if (!HandleNavigationResult(next, srcWin, effReqRetainerId, $"opening {effSrcContainerId}", nowUtc))
        {
            return;
        }

        if (!string.Equals(next.DestinationContainerId, effSrcContainerId, StringComparison.Ordinal))
        {
            var dstWin = _driver.EnsureContainerWindowOpen(next.DestinationContainerId, nowUtc);
            if (!HandleNavigationResult(next, dstWin, effReqRetainerId, $"opening {next.DestinationContainerId}", nowUtc))
            {
                return;
            }
        }

        _retainerWaitDeadlineUtc = null;
        WaitingForRetainerId = null;
        State = AutomatedExecutionState.Running;

        // 8. Live source & destination verification.
        var liveSource = ReadAndCacheLiveContainer(effSrcContainerId, nowUtc);
        var liveDest = string.Equals(effSrcContainerId, next.DestinationContainerId, StringComparison.Ordinal)
            ? liveSource
            : ReadAndCacheLiveContainer(next.DestinationContainerId, nowUtc);

        if (liveSource is null || liveDest is null)
        {
            DeferOrSkipOperation(
                next,
                $"Live container '{(liveSource is null ? effSrcContainerId : next.DestinationContainerId)}' not loaded.",
                nowUtc);
            return;
        }

        // 8a. Prohibited unique-item collision guard: never allow two copies of a Unique item in the same inventory scope.
        if (WouldViolateLiveUniqueConstraint(next, liveSource, liveDest, nowUtc))
        {
            HandleUniqueCollision(next, liveDest, nowUtc);
            return;
        }

        // 8b. Live source item presence check — if missing, search other containers and defer.
        var matchedSourceItem = FindMatchingSourceItem(liveSource, next, effSrcSubKey, effSrcSlot);
        if (matchedSourceItem is null)
        {
            HandleMissingSourceItem(next, liveSource, liveDest, nowUtc);
            return;
        }

        // 8c. Live free-space check — if insufficient space, jump to the next deposit step and defer.
        var isNonMergeTransfer = !string.Equals(effSrcContainerId, next.DestinationContainerId, StringComparison.Ordinal)
            && next.Kind != MoveOperationKind.ConsolidateMerge;
        if (isNonMergeTransfer && liveDest.Capacity > 0 && liveDest.Items.Count >= liveDest.Capacity)
        {
            HandleInsufficientSpace(next, liveDest, nowUtc);
            return;
        }

        var maxStackSize = _metadataService.GetItemMetadata(next.ItemId)?.StackSize ?? 1;
        var effectiveEntry = BuildEffectiveEntry(next);
        var command = _driver.ResolveLiveSlotMove(effectiveEntry, liveSource, liveDest, maxStackSize);
        if (command is null)
        {
            // Source item was verified present above, so null here means destination has no available slot -> insufficient space!
            HandleInsufficientSpace(next, liveDest, nowUtc);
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
            next.Status = OperationJournalStatus.Pending;
            next.ErrorMessage = err;
            next.TimestampUtc = nowUtc;
            _journalRepository.UpsertJournalEntry(next);
            _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
            DeferOrSkipOperation(next, err ?? $"Driver rejected move for {next.OperationId}.", nowUtc);
            return;
        }

        next.Status = OperationJournalStatus.Executed;
        next.TimestampUtc = nowUtc;
        _journalRepository.UpsertJournalEntry(next);

        _inFlightEntry = next;
        _inFlightCommand = command;
        _ackDeadlineUtc = nowUtc + (_settings.AckTimeout > TimeSpan.Zero ? _settings.AckTimeout : TimeSpan.FromSeconds(5));
        State = AutomatedExecutionState.WaitingForAck;
        StatusMessage = $"Issued {next.OperationId}; awaiting interface verification...";
    }

    private void HandleWaitingForAck(DateTimeOffset nowUtc)
    {
        var entry = _inFlightEntry!;
        var cmd = _inFlightCommand!;

        var liveSource = ReadAndCacheLiveContainer(cmd.SourceContainerId, nowUtc);
        var liveDest = string.Equals(cmd.SourceContainerId, cmd.DestinationContainerId, StringComparison.Ordinal)
            ? liveSource
            : ReadAndCacheLiveContainer(cmd.DestinationContainerId, nowUtc);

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
                _ackDeadlineUtc = null;
                _currentStopContainerId = GetStopContainerId(entry);
                _touchedCurrentStop = true;
                _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
                State = AutomatedExecutionState.Running;
                StatusMessage = $"Verified {entry.OperationId}.";
                return;
            }
        }

        // Timeout guard: never hang or halt the run in WaitingForAck; defer/retry and if still
        // unmovable, skip this single item and keep moving all remaining items.
        if (_ackDeadlineUtc.HasValue && nowUtc >= _ackDeadlineUtc.Value)
        {
            var itemName = _metadataService.GetItemMetadata(entry.ItemId)?.Name ?? $"Item #{entry.ItemId}";
            var diag = $"Timed out waiting for {entry.OperationId} ({itemName} x{cmd.ExpectedQuantity}: {cmd.SourceContainerId} -> {cmd.DestinationContainerId}).";

            _inFlightEntry = null;
            _inFlightCommand = null;
            _ackDeadlineUtc = null;
            _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
            State = AutomatedExecutionState.Running;
            _log.Warning($"[Auto] {diag}");
            DeferOrSkipOperation(entry, diag, nowUtc);
        }
    }

    /// <summary>
    /// Erases all execution state (queue, journal run, in-flight operation, counters) and
    /// returns the machine to Idle.
    /// </summary>
    public void Reset()
    {
        _baselineState = null;
        _desiredQuantities.Clear();
        _latestSnapshots.Clear();
        _protectedSlotKeys.Clear();
        _queue.Clear();
        _deferralCounts.Clear();
        _sourceOverrides.Clear();
        _excludedInCurrentPass.Clear();
        _spaceResolveAttempts.Clear();
        _recalcCountInPass = 0;
        _resolutionCounter = 0;
        _inFlightEntry = null;
        _inFlightCommand = null;
        _ackDeadlineUtc = null;
        _currentStopContainerId = null;
        _touchedCurrentStop = false;
        _sortedPlayerOnFinalExit = false;
        _baselineSourceQty = 0;
        _baselineDestTotalQty = 0;
        _retainerWaitDeadlineUtc = null;
        _nextAllowedOpUtc = DateTimeOffset.MinValue;
        _emergencyStopRequested = false;
        ActiveRun = null;
        MacroSteps = [];
        WaitingForRetainerId = null;
        CurrentPass = 1;
        RecalculationCount = 0;
        DeferredCount = 0;
        SkippedCount = 0;
        State = AutomatedExecutionState.Idle;
        StatusMessage = "Idle.";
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
                WaitingForRetainerId = null;
                _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
                State = AutomatedExecutionState.Running;
                DeferOrSkipOperation(next, $"Timed out {actionDescription}: {nav.Message}", nowUtc);
                return false;
            }

            _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
            WaitingForRetainerId = retainerId;
            State = AutomatedExecutionState.WaitingForRetainer;
            StatusMessage = nav.Message;
            return false;
        }

        return true;
    }

    private bool WouldViolateLiveUniqueConstraint(
        ExecutionJournalEntry entry,
        ContainerSnapshot liveSource,
        ContainerSnapshot liveDest,
        DateTimeOffset nowUtc)
    {
        if (_metadataService.GetItemMetadata(entry.ItemId)?.IsUnique != true)
        {
            return false;
        }

        var srcIsPlayerScope = liveSource.Type is ContainerType.PlayerInventory or ContainerType.ArmouryChest or ContainerType.Equipped;
        var dstIsPlayerScope = liveDest.Type is ContainerType.PlayerInventory or ContainerType.ArmouryChest or ContainerType.Equipped;

        if (srcIsPlayerScope && dstIsPlayerScope)
        {
            return false;
        }

        if (string.Equals(liveSource.ContainerId, liveDest.ContainerId, StringComparison.Ordinal))
        {
            return false;
        }

        if (liveDest.Items.Any(i => i.ItemId == entry.ItemId))
        {
            return true;
        }

        if (dstIsPlayerScope)
        {
            // FFXIV enforces player-side uniqueness across Player Inventory, Armoury Chest, and Equipped Gear.
            foreach (var scopeId in new[] { _playerContainerId, "player:armoury", "player:equipped" })
            {
                if (string.Equals(scopeId, liveDest.ContainerId, StringComparison.Ordinal))
                {
                    continue;
                }

                var snap = _driver.ReadLiveContainer(scopeId, nowUtc);
                if (snap is not null && snap.Items.Any(i => i.ItemId == entry.ItemId))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private void HandleUniqueCollision(
        ExecutionJournalEntry next,
        ContainerSnapshot liveDest,
        DateTimeOffset nowUtc)
    {
        var dstIsPlayerScope = liveDest.Type is ContainerType.PlayerInventory or ContainerType.ArmouryChest or ContainerType.Equipped;

        // Check if another pending operation moves this unique item OUT of the destination scope.
        var clearingOp = _queue.FirstOrDefault(op =>
            op.Status == OperationJournalStatus.Pending
            && !string.Equals(op.OperationId, next.OperationId, StringComparison.Ordinal)
            && op.ItemId == next.ItemId
            && !string.Equals(GetEffectiveSourceContainerId(op), op.DestinationContainerId, StringComparison.Ordinal)
            && (dstIsPlayerScope
                ? string.Equals(GetEffectiveSourceContainerId(op), _playerContainerId, StringComparison.Ordinal)
                  || string.Equals(GetEffectiveSourceContainerId(op), "player:armoury", StringComparison.Ordinal)
                : string.Equals(GetEffectiveSourceContainerId(op), liveDest.ContainerId, StringComparison.Ordinal)));

        if (clearingOp is not null && GetDeferralCount(next.OperationId) < MaxDeferralsPerOperation)
        {
            DeferOperation(
                next,
                $"Prohibited duplicate unique item #{next.ItemId} in '{liveDest.DisplayName}'; deferring until {clearingOp.OperationId} clears it.",
                nowUtc,
                promoteOpId: clearingOp.OperationId);
            return;
        }

        SkipOperation(
            next,
            $"Prohibited move: '{liveDest.DisplayName}' already holds unique item #{next.ItemId}.",
            nowUtc);
    }

    private void HandleMissingSourceItem(
        ExecutionJournalEntry next,
        ContainerSnapshot liveSource,
        ContainerSnapshot liveDest,
        DateTimeOffset nowUtc)
    {
        var found = FindItemElsewhere(next, liveSource.ContainerId, nowUtc);
        if (found is not null)
        {
            if (string.Equals(found.Value.ContainerId, next.DestinationContainerId, StringComparison.Ordinal))
            {
                // Item is already in its target container.
                next.Status = OperationJournalStatus.Reconciled;
                next.AfterState = $"Reconciled: already in '{found.Value.DisplayName}'";
                next.ErrorMessage = null;
                next.TimestampUtc = nowUtc;
                _journalRepository.UpsertJournalEntry(next);
                _queue.Remove(next);
                StatusMessage = $"Item #{next.ItemId} already in '{found.Value.DisplayName}'; reconciled {next.OperationId}.";
                _log.Info(StatusMessage);
                return;
            }

            if (GetDeferralCount(next.OperationId) < MaxDeferralsPerOperation)
            {
                // Re-target and recalculate remaining plan from live state so visit order stays minimal.
                if (TryRecalculateRemainingPlan(
                    nowUtc,
                    $"Item #{next.ItemId} missing from '{liveSource.DisplayName}'; found in '{found.Value.DisplayName}', recalculated remaining plan."))
                {
                    DeferredCount++;
                    return;
                }

                _sourceOverrides[next.OperationId] = new SourceOverride(
                    found.Value.ContainerId,
                    found.Value.Stack.SubContainerKey,
                    found.Value.Stack.SlotIndex,
                    found.Value.RetainerId ?? next.RequiredRetainerId);

                DeferOperation(
                    next,
                    $"Item #{next.ItemId} missing from '{liveSource.DisplayName}'; found in '{found.Value.DisplayName}', re-targeted and deferred.",
                    nowUtc);
                return;
            }
        }

        DeferOrSkipOperation(
            next,
            $"Item #{next.ItemId} x{next.Quantity} missing from '{liveSource.DisplayName}'.",
            nowUtc);
    }

    private void HandleInsufficientSpace(
        ExecutionJournalEntry next,
        ContainerSnapshot liveDest,
        DateTimeOffset nowUtc)
    {
        var completedIds = ActiveRun!.Entries
            .Where(e => IsCompleted(e.Status))
            .Select(e => e.OperationId)
            .ToHashSet(StringComparer.Ordinal);

        bool IsReady(ExecutionJournalEntry op) =>
            op.Status == OperationJournalStatus.Pending
            && !string.Equals(op.OperationId, next.OperationId, StringComparison.Ordinal)
            && op.DependsOnOperationIds.All(completedIds.Contains);

        var attempts = _spaceResolveAttempts.GetValueOrDefault(next.OperationId);
        if (attempts >= MaxSpaceResolutionAttempts)
        {
            DeferOrSkipOperation(
                next,
                $"Insufficient space in '{liveDest.DisplayName}' for {next.OperationId}.",
                nowUtc);
            return;
        }

        _spaceResolveAttempts[next.OperationId] = attempts + 1;

        // 1. Ready outgoing moves from the full destination free real slots.
        var freeingOps = _queue
            .Where(op => IsReady(op)
                && string.Equals(GetEffectiveSourceContainerId(op), liveDest.ContainerId, StringComparison.Ordinal)
                && !string.Equals(op.DestinationContainerId, liveDest.ContainerId, StringComparison.Ordinal))
            .ToList();
        if (freeingOps.Count > 0)
        {
            var previousDeferrals = GetDeferralCount(next.OperationId);
            DeferOperation(
                next,
                $"'{liveDest.DisplayName}' is full ({liveDest.Items.Count}/{liveDest.Capacity}); moving {freeingOps.Count} outgoing operation(s) first to free space.",
                nowUtc,
                promoteBatch: freeingOps);
            _deferralCounts[next.OperationId] = previousDeferrals;
            return;
        }

        // 2. Full inventories are resolved during automation: relocate a stack out of the full
        //    destination into any container with free space and update the desired plan to match.
        if (TryResolveFullDestination(next, liveDest, nowUtc))
        {
            return;
        }

        // 3. Free a player-inventory staging slot by running ready deposits out of the player inventory.
        var nextDeposit = _queue.FirstOrDefault(op =>
            IsReady(op)
            && string.Equals(GetEffectiveSourceContainerId(op), _playerContainerId, StringComparison.Ordinal)
            && !string.Equals(op.DestinationContainerId, _playerContainerId, StringComparison.Ordinal)
            && (!string.Equals(op.DestinationContainerId, liveDest.ContainerId, StringComparison.Ordinal)
                || liveDest.Type == ContainerType.PlayerInventory));

        if (nextDeposit is not null)
        {
            var depositTargetId = nextDeposit.DestinationContainerId;
            var depositBatch = _queue
                .Where(op =>
                    IsReady(op)
                    && string.Equals(GetEffectiveSourceContainerId(op), _playerContainerId, StringComparison.Ordinal)
                    && string.Equals(op.DestinationContainerId, depositTargetId, StringComparison.Ordinal))
                .ToList();

            var previousDeferrals = GetDeferralCount(next.OperationId);
            DeferOperation(
                next,
                $"Insufficient space in '{liveDest.DisplayName}' for {next.OperationId}; moving to deposit step ({depositTargetId}) and deferring.",
                nowUtc,
                promoteBatch: depositBatch);
            _deferralCounts[next.OperationId] = previousDeferrals;
            return;
        }

        DeferOrSkipOperation(
            next,
            $"Insufficient space in '{liveDest.DisplayName}' for {next.OperationId}.",
            nowUtc);
    }

    /// <summary>
    /// Resolves a full destination live: picks a stack in the full container that can leave
    /// (surplus items first, protected stacks never) and moves it to a container with a free
    /// slot. The desired plan is updated so the relocated stack stays in its new home and the
    /// blocked operation can continue immediately afterward.
    /// </summary>
    private bool TryResolveFullDestination(
        ExecutionJournalEntry next,
        ContainerSnapshot liveDest,
        DateTimeOffset nowUtc)
    {
        if (_baselineState is null || ActiveRun is null)
        {
            return false;
        }

        var snappedContainers = _baselineState.Containers.Select(c => c.Snapshot).ToList();
        var playerSnapshot = snappedContainers.FirstOrDefault(s => s.Type == ContainerType.PlayerInventory);
        var playerLive = playerSnapshot is null
            ? null
            : string.Equals(playerSnapshot.ContainerId, liveDest.ContainerId, StringComparison.Ordinal)
                ? liveDest
                : ReadAndCacheLiveContainer(playerSnapshot.ContainerId, nowUtc);
        var playerFree = playerLive is null || playerLive.Capacity <= 0
            ? 0
            : Math.Max(0, playerLive.Capacity - playerLive.Items.Count);

        var sinks = new List<ContainerSnapshot>();
        foreach (var snap in snappedContainers
            .Where(s => s.Type is ContainerType.PlayerInventory or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
            .OrderBy(s => s.Type == ContainerType.PlayerInventory ? 0 : s.Type == ContainerType.Saddlebag ? 1 : 2))
        {
            if (string.Equals(snap.ContainerId, liveDest.ContainerId, StringComparison.Ordinal) || !snap.IsAvailable)
            {
                continue;
            }

            var live = ReadAndCacheLiveContainer(snap.ContainerId, nowUtc);
            if (live is null || (live.Capacity > 0 && live.Items.Count >= live.Capacity))
            {
                continue;
            }

            if (!sinks.Any(s => string.Equals(s.ContainerId, live.ContainerId, StringComparison.Ordinal)))
            {
                sinks.Add(live);
            }
        }

        foreach (var snap in snappedContainers
            .Where(s => s.Type is ContainerType.Retainer or ContainerType.PlayerInventory or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
            .OrderBy(s => s.Type == ContainerType.Retainer ? 0 : 1)
            .ThenBy(s => s.ContainerId, StringComparer.Ordinal))
        {
            if (string.Equals(snap.ContainerId, liveDest.ContainerId, StringComparison.Ordinal)
                || !snap.IsAvailable
                || sinks.Any(s => string.Equals(s.ContainerId, snap.ContainerId, StringComparison.Ordinal)))
            {
                continue;
            }

            var cached = _latestSnapshots.GetValueOrDefault(snap.ContainerId, snap);
            if (cached.Capacity > 0 && cached.Items.Count >= cached.Capacity)
            {
                continue;
            }

            sinks.Add(cached);
        }

        if (sinks.Count == 0 || liveDest.Items.Count == 0)
        {
            return false;
        }

        var desiredForDest = new Dictionary<(uint ItemId, string IdentityKey), int>();
        foreach (var kvp in _desiredQuantities)
        {
            if (!string.Equals(kvp.Key.ContainerId, liveDest.ContainerId, StringComparison.Ordinal))
            {
                continue;
            }

            var key = (kvp.Key.ItemId, kvp.Key.IdentityKey);
            desiredForDest[key] = desiredForDest.GetValueOrDefault(key) + kvp.Value;
        }

        var liveQtyByKey = liveDest.Items
            .GroupBy(i => (i.ItemId, NormalizeIdentity(i)))
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

        var victims = liveDest.Items
            .Where(i => !_protectedSlotKeys.Contains(OwnershipAssessment.MakeSlotKey(
                liveDest.ContainerId, i.SubContainerKey, i.SlotIndex)))
            .Where(i => !(i.ItemId == next.ItemId
                && string.Equals(NormalizeIdentity(i), next.IdentityKey, StringComparison.Ordinal)))
            .Select(i =>
            {
                var idKey = NormalizeIdentity(i);
                var liveQty = liveQtyByKey.GetValueOrDefault((i.ItemId, idKey));
                var desired = desiredForDest.GetValueOrDefault((i.ItemId, idKey));
                return (Item: i, IdentityKey: idKey, Surplus: liveQty - desired);
            })
            .OrderByDescending(x => x.Surplus)
            .ThenBy(x => x.Item.Quantity)
            .ThenBy(x => x.Item.ItemId)
            .ThenBy(x => x.Item.SlotIndex)
            .ToList();

        foreach (var victim in victims)
        {
            var isUnique = _metadataService.GetItemMetadata(victim.Item.ItemId)?.IsUnique == true;
            foreach (var sink in sinks)
            {
                if (isUnique && SinkHoldsUniqueItem(sink, victim.Item.ItemId, snappedContainers))
                {
                    continue;
                }

                var sourceIsPlayer = liveDest.Type == ContainerType.PlayerInventory;
                var sinkIsPlayer = sink.Type == ContainerType.PlayerInventory;
                var needsStaging = !sourceIsPlayer && !sinkIsPlayer;
                if (needsStaging && playerFree <= 0)
                {
                    continue;
                }

                EmitSpaceResolutionOperations(next, liveDest, sink, victim.Item, victim.IdentityKey, needsStaging, nowUtc);
                return true;
            }
        }

        return false;
    }

    private static bool SinkHoldsUniqueItem(
        ContainerSnapshot sink,
        uint itemId,
        List<ContainerSnapshot> allSnapshots)
    {
        if (sink.Items.Any(i => i.ItemId == itemId))
        {
            return true;
        }

        if (sink.Type != ContainerType.PlayerInventory)
        {
            return false;
        }

        return allSnapshots.Any(c => c.Type is ContainerType.ArmouryChest or ContainerType.Equipped
            && c.Items.Any(i => i.ItemId == itemId));
    }

    private void EmitSpaceResolutionOperations(
        ExecutionJournalEntry next,
        ContainerSnapshot liveDest,
        ContainerSnapshot sink,
        ItemStack victim,
        string identityKey,
        bool needsStaging,
        DateTimeOffset nowUtc)
    {
        var prefix = $"s{++_resolutionCounter}_";
        var seqBase = ActiveRun!.Entries.Count;
        var newEntries = new List<ExecutionJournalEntry>();

        ulong? MoveRetainerId(ContainerSnapshot from, ContainerSnapshot to)
        {
            if (from.Type == ContainerType.Retainer)
            {
                return from.RetainerId;
            }

            if (to.Type == ContainerType.Retainer)
            {
                return to.RetainerId;
            }

            return null;
        }

        if (!needsStaging)
        {
            newEntries.Add(new ExecutionJournalEntry
            {
                ExecutionId = ActiveRun.ExecutionId,
                OperationId = $"{prefix}op_0001",
                SequenceOrder = seqBase,
                WaveIndex = next.WaveIndex,
                Kind = MoveOperationKind.DirectMove,
                ItemId = victim.ItemId,
                IdentityKey = identityKey,
                Quantity = victim.Quantity,
                SourceContainerId = liveDest.ContainerId,
                SourceSubContainerKey = victim.SubContainerKey,
                SourceSlotIndex = victim.SlotIndex,
                DestinationContainerId = sink.ContainerId,
                RequiredRetainerId = MoveRetainerId(liveDest, sink),
                DependsOnOperationIds = [],
                Status = OperationJournalStatus.Pending,
                TimestampUtc = nowUtc,
            });
        }
        else
        {
            var stageOp = new ExecutionJournalEntry
            {
                ExecutionId = ActiveRun.ExecutionId,
                OperationId = $"{prefix}op_0001",
                SequenceOrder = seqBase,
                WaveIndex = next.WaveIndex,
                Kind = MoveOperationKind.StageToPlayer,
                ItemId = victim.ItemId,
                IdentityKey = identityKey,
                Quantity = victim.Quantity,
                SourceContainerId = liveDest.ContainerId,
                SourceSubContainerKey = victim.SubContainerKey,
                SourceSlotIndex = victim.SlotIndex,
                DestinationContainerId = _playerContainerId,
                RequiredRetainerId = liveDest.RetainerId,
                DependsOnOperationIds = [],
                Status = OperationJournalStatus.Pending,
                TimestampUtc = nowUtc,
            };
            var depositOp = new ExecutionJournalEntry
            {
                ExecutionId = ActiveRun.ExecutionId,
                OperationId = $"{prefix}op_0002",
                SequenceOrder = seqBase + 1,
                WaveIndex = next.WaveIndex,
                Kind = MoveOperationKind.DepositFromPlayer,
                ItemId = victim.ItemId,
                IdentityKey = identityKey,
                Quantity = victim.Quantity,
                SourceContainerId = _playerContainerId,
                SourceSubContainerKey = "Staging",
                SourceSlotIndex = -1,
                DestinationContainerId = sink.ContainerId,
                RequiredRetainerId = sink.RetainerId,
                DependsOnOperationIds = [stageOp.OperationId],
                Status = OperationJournalStatus.Pending,
                TimestampUtc = nowUtc,
            };
            newEntries.Add(stageOp);
            newEntries.Add(depositOp);
        }

        foreach (var entry in newEntries)
        {
            ActiveRun.Entries.Add(entry);
            _journalRepository.UpsertJournalEntry(entry);
        }

        // The relocated stack now belongs to the sink container: keep the plan and the next
        // reconciliation pass in agreement with what automation just did.
        var sourceKey = (liveDest.ContainerId, victim.ItemId, identityKey);
        var remaining = _desiredQuantities.GetValueOrDefault(sourceKey) - victim.Quantity;
        if (remaining > 0)
        {
            _desiredQuantities[sourceKey] = remaining;
        }
        else
        {
            _desiredQuantities.Remove(sourceKey);
        }

        var sinkKey = (sink.ContainerId, victim.ItemId, identityKey);
        _desiredQuantities[sinkKey] = _desiredQuantities.GetValueOrDefault(sinkKey) + victim.Quantity;

        var previousDeferrals = GetDeferralCount(next.OperationId);
        DeferOperation(
            next,
            $"'{liveDest.DisplayName}' is full ({liveDest.Items.Count}/{liveDest.Capacity}); moving item #{victim.ItemId} to '{sink.DisplayName}' to free a slot for {next.OperationId}.",
            nowUtc,
            promoteBatch: newEntries);
        _deferralCounts[next.OperationId] = previousDeferrals;
        _log.Info($"[AutoSpace] {StatusMessage}");
    }

    private (string ContainerId, string DisplayName, ulong? RetainerId, ItemStack Stack)? FindItemElsewhere(
        ExecutionJournalEntry entry,
        string excludedSourceContainerId,
        DateTimeOffset nowUtc)
    {
        var candidateSnapshots = new List<ContainerSnapshot>();
        var seenIds = new HashSet<string>(StringComparer.Ordinal) { excludedSourceContainerId };

        // 1. Check live-readable containers first (Player Inventory, Armoury, Saddlebags, active retainer).
        var probeIds = new List<string>
        {
            _playerContainerId,
            "player:saddlebag",
            "player:premium_saddlebag",
            "player:armoury",
        };
        if (_baselineState is not null)
        {
            foreach (var c in _baselineState.Containers)
            {
                if (!probeIds.Contains(c.Snapshot.ContainerId, StringComparer.Ordinal))
                {
                    probeIds.Add(c.Snapshot.ContainerId);
                }
            }
        }

        foreach (var cid in probeIds)
        {
            if (!seenIds.Add(cid))
            {
                continue;
            }

            var live = _driver.ReadLiveContainer(cid, nowUtc);
            if (live is not null)
            {
                candidateSnapshots.Add(live);
                continue;
            }

            var cached = _baselineState?.Containers
                .Select(c => c.Snapshot)
                .FirstOrDefault(s => string.Equals(s.ContainerId, cid, StringComparison.Ordinal));
            if (cached is not null)
            {
                candidateSnapshots.Add(cached);
            }
        }

        // Prefer non-destination containers first (in case the item was moved to another staging container),
        // then check destination container last (to detect already-moved items).
        var ordered = candidateSnapshots
            .OrderBy(s => string.Equals(s.ContainerId, entry.DestinationContainerId, StringComparison.Ordinal))
            .ThenByDescending(s => s.Type == ContainerType.PlayerInventory)
            .ToList();

        foreach (var snap in ordered)
        {
            var match = snap.Items.FirstOrDefault(i =>
                i.ItemId == entry.ItemId
                && i.Quantity == entry.Quantity
                && string.Equals(NormalizeIdentity(i), entry.IdentityKey, StringComparison.Ordinal));

            match ??= snap.Items.FirstOrDefault(i =>
                i.ItemId == entry.ItemId
                && string.Equals(NormalizeIdentity(i), entry.IdentityKey, StringComparison.Ordinal));

            if (match is not null)
            {
                return (snap.ContainerId, snap.DisplayName, snap.RetainerId, match);
            }
        }

        return null;
    }

    private void DeferOrSkipOperation(ExecutionJournalEntry entry, string reason, DateTimeOffset nowUtc)
    {
        var hasOtherPending = _queue.Any(e =>
            e.Status == OperationJournalStatus.Pending
            && !string.Equals(e.OperationId, entry.OperationId, StringComparison.Ordinal));

        if (GetDeferralCount(entry.OperationId) < MaxDeferralsPerOperation && hasOtherPending)
        {
            DeferOperation(entry, $"{reason} Deferred.", nowUtc);
            return;
        }

        SkipOperation(entry, reason, nowUtc);
    }

    private void DeferOperation(
        ExecutionJournalEntry entry,
        string message,
        DateTimeOffset nowUtc,
        string? promoteOpId = null,
        List<ExecutionJournalEntry>? promoteBatch = null)
    {
        _deferralCounts[entry.OperationId] = GetDeferralCount(entry.OperationId) + 1;
        DeferredCount++;

        _queue.Remove(entry);
        _queue.Add(entry);

        if (promoteBatch is { Count: > 0 })
        {
            foreach (var op in promoteBatch)
            {
                _queue.Remove(op);
            }
            _queue.InsertRange(0, promoteBatch);
        }
        else if (!string.IsNullOrEmpty(promoteOpId))
        {
            var dep = _queue.FirstOrDefault(e => string.Equals(e.OperationId, promoteOpId, StringComparison.Ordinal));
            if (dep is not null)
            {
                _queue.Remove(dep);
                _queue.Insert(0, dep);
            }
        }

        entry.Status = OperationJournalStatus.Pending;
        entry.ErrorMessage = message;
        entry.TimestampUtc = nowUtc;
        _journalRepository.UpsertJournalEntry(entry);

        StatusMessage = message;
        _log.Warning($"[AutoDefer] {message}");
    }

    private void SkipOperation(ExecutionJournalEntry entry, string reason, DateTimeOffset nowUtc)
    {
        SkippedCount++;
        entry.Status = OperationJournalStatus.Skipped;
        entry.AfterState = $"Skipped: {reason}";
        entry.ErrorMessage = reason;
        entry.TimestampUtc = nowUtc;
        _journalRepository.UpsertJournalEntry(entry);

        _excludedInCurrentPass.Add((GetEffectiveSourceContainerId(entry), entry.ItemId, entry.IdentityKey));
        _queue.Remove(entry);
        StatusMessage = $"Skipped {entry.OperationId}: {reason}";
        _log.Warning($"[AutoSkip] {StatusMessage}");

        // If other operations remain in this pass, recalculate the remaining plan from current live contents
        // so downstream dependencies and retainer visit order stay optimal.
        if (_queue.Any(e => e.Status == OperationJournalStatus.Pending))
        {
            TryRecalculateRemainingPlan(nowUtc, $"Recalculated remaining plan after skipping {entry.OperationId}.");
        }
    }

    private ContainerSnapshot? ReadAndCacheLiveContainer(string containerId, DateTimeOffset nowUtc)
    {
        var snap = _driver.ReadLiveContainer(containerId, nowUtc);
        if (snap is not null)
        {
            _latestSnapshots[containerId] = snap;
        }
        return snap;
    }

    private CharacterInventoryState BuildCurrentStateSnapshot(DateTimeOffset nowUtc)
    {
        var containers = new List<ContainerStateEntry>();
        foreach (var c in _baselineState!.Containers)
        {
            var cid = c.Snapshot.ContainerId;
            var live = ReadAndCacheLiveContainer(cid, nowUtc);
            var snap = live ?? (_latestSnapshots.TryGetValue(cid, out var cached) ? cached : c.Snapshot);
            containers.Add(new ContainerStateEntry
            {
                Snapshot = snap,
                Freshness = live is not null ? SnapshotFreshness.Fresh : c.Freshness,
            });
        }

        return new CharacterInventoryState
        {
            CharacterContentId = _baselineState.CharacterContentId,
            CharacterName = _baselineState.CharacterName,
            HomeWorld = _baselineState.HomeWorld,
            DataCenter = _baselineState.DataCenter,
            EvaluatedAtUtc = nowUtc,
            Containers = containers,
        };
    }

    private bool TryRecalculateRemainingPlan(DateTimeOffset nowUtc, string message)
    {
        if (_recalcCountInPass >= MaxRecalculationsPerPass || _baselineState is null || ActiveRun is null)
        {
            return false;
        }

        var (currentState, graph) = BuildReconciliationMoveGraph(nowUtc, respectExclusions: true);
        if (currentState is null || graph is null || !graph.IsFeasible || graph.Operations.Count == 0)
        {
            return false;
        }

        foreach (var oldPending in _queue.Where(e => e.Status == OperationJournalStatus.Pending).ToList())
        {
            oldPending.Status = OperationJournalStatus.Reconciled;
            oldPending.AfterState = "Superseded by live plan recalculation.";
            oldPending.TimestampUtc = nowUtc;
            _journalRepository.UpsertJournalEntry(oldPending);
        }

        _queue.Clear();
        _sourceOverrides.Clear();
        _recalcCountInPass++;
        RecalculationCount++;

        var seqBase = ActiveRun.Entries.Count;
        var prefix = $"r{RecalculationCount}_";
        var newEntries = graph.Operations.Select((op, idx) => new ExecutionJournalEntry
        {
            ExecutionId = ActiveRun.ExecutionId,
            OperationId = $"{prefix}{op.OperationId}",
            SequenceOrder = seqBase + idx,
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
            DependsOnOperationIds = op.DependsOnOperationIds.Select(d => $"{prefix}{d}").ToList(),
            Status = OperationJournalStatus.Pending,
            TimestampUtc = nowUtc,
        }).ToList();

        foreach (var entry in newEntries)
        {
            ActiveRun.Entries.Add(entry);
            _queue.Add(entry);
            _journalRepository.UpsertJournalEntry(entry);
        }

        MacroSteps = ExecutionPlanMacroStepsService.BuildSteps(currentState, graph);
        StatusMessage = message;
        _log.Info($"[AutoRecalc #{RecalculationCount}] {message} ({newEntries.Count} op(s)).");
        return true;
    }

    private bool TryStartVerificationPass(DateTimeOffset nowUtc)
    {
        if (_baselineState is null || ActiveRun is null || _desiredQuantities.Count == 0)
        {
            return false;
        }

        var (currentState, pass2Graph) = BuildReconciliationMoveGraph(nowUtc, respectExclusions: false);
        if (currentState is null || pass2Graph is null || !pass2Graph.IsFeasible || pass2Graph.Operations.Count == 0)
        {
            return false;
        }

        CurrentPass++;
        _deferralCounts.Clear();
        _sourceOverrides.Clear();
        _excludedInCurrentPass.Clear();
        _recalcCountInPass = 0;
        _sortedPlayerOnFinalExit = false;

        var seqBase = ActiveRun.Entries.Count;
        var passPrefix = $"p{CurrentPass}_";
        var pass2Entries = pass2Graph.Operations.Select((op, idx) => new ExecutionJournalEntry
        {
            ExecutionId = ActiveRun.ExecutionId,
            OperationId = $"{passPrefix}{op.OperationId}",
            SequenceOrder = seqBase + idx,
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
            DependsOnOperationIds = op.DependsOnOperationIds.Select(d => $"{passPrefix}{d}").ToList(),
            Status = OperationJournalStatus.Pending,
            TimestampUtc = nowUtc,
        }).ToList();

        foreach (var entry in pass2Entries)
        {
            ActiveRun.Entries.Add(entry);
            _queue.Add(entry);
            _journalRepository.UpsertJournalEntry(entry);
        }

        MacroSteps = ExecutionPlanMacroStepsService.BuildSteps(currentState, pass2Graph);
        StatusMessage = $"Pass {CurrentPass} verification: moving {pass2Entries.Count} misplaced item(s) to their planned containers.";
        _log.Info($"[AutoPass{CurrentPass}] {StatusMessage}");
        return true;
    }

    private (CharacterInventoryState? State, MoveGraph? Graph) BuildReconciliationMoveGraph(
        DateTimeOffset nowUtc,
        bool respectExclusions)
    {
        if (_baselineState is null || _desiredQuantities.Count == 0)
        {
            return (null, null);
        }

        var currentState = BuildCurrentStateSnapshot(nowUtc);
        var graph = ExecutionPlanReconciler.BuildRemainingMoveGraph(
            currentState,
            _desiredQuantities,
            _protectedSlotKeys,
            _metadataService,
            nowUtc,
            respectExclusions ? _excludedInCurrentPass : null);
        return (currentState, graph);
    }

    private string GetStopContainerId(ExecutionJournalEntry entry)
    {
        var src = GetEffectiveSourceContainerId(entry);
        var dst = entry.DestinationContainerId;
        if (string.Equals(src, dst, StringComparison.Ordinal))
        {
            return src;
        }

        if (string.Equals(src, _playerContainerId, StringComparison.Ordinal))
        {
            return dst;
        }

        if (string.Equals(dst, _playerContainerId, StringComparison.Ordinal))
        {
            return src;
        }

        return src;
    }

    private int GetDeferralCount(string opId) => _deferralCounts.GetValueOrDefault(opId);

    private string GetEffectiveSourceContainerId(ExecutionJournalEntry entry)
        => _sourceOverrides.TryGetValue(entry.OperationId, out var ov) ? ov.SourceContainerId : entry.SourceContainerId;

    private string GetEffectiveSourceSubKey(ExecutionJournalEntry entry)
        => _sourceOverrides.TryGetValue(entry.OperationId, out var ov) ? ov.SourceSubContainerKey : entry.SourceSubContainerKey;

    private int GetEffectiveSourceSlotIndex(ExecutionJournalEntry entry)
        => _sourceOverrides.TryGetValue(entry.OperationId, out var ov) ? ov.SourceSlotIndex : entry.SourceSlotIndex;

    private ulong? GetEffectiveRequiredRetainerId(ExecutionJournalEntry entry)
    {
        if (_sourceOverrides.TryGetValue(entry.OperationId, out var ov))
        {
            if (ov.RequiredRetainerId.HasValue)
            {
                return ov.RequiredRetainerId;
            }
            var dstSnap = _baselineState?.Containers
                .Select(c => c.Snapshot)
                .FirstOrDefault(s => string.Equals(s.ContainerId, entry.DestinationContainerId, StringComparison.Ordinal));
            return dstSnap?.RetainerId;
        }

        return entry.RequiredRetainerId;
    }

    private ExecutionJournalEntry BuildEffectiveEntry(ExecutionJournalEntry entry)
    {
        if (!_sourceOverrides.TryGetValue(entry.OperationId, out var ov))
        {
            return entry;
        }

        return new ExecutionJournalEntry
        {
            ExecutionId = entry.ExecutionId,
            OperationId = entry.OperationId,
            SequenceOrder = entry.SequenceOrder,
            WaveIndex = entry.WaveIndex,
            Kind = entry.Kind,
            ItemId = entry.ItemId,
            IdentityKey = entry.IdentityKey,
            Quantity = entry.Quantity,
            SourceContainerId = ov.SourceContainerId,
            SourceSubContainerKey = ov.SourceSubContainerKey,
            SourceSlotIndex = ov.SourceSlotIndex,
            DestinationContainerId = entry.DestinationContainerId,
            RequiredRetainerId = GetEffectiveRequiredRetainerId(entry),
            DependsOnOperationIds = entry.DependsOnOperationIds,
            Status = entry.Status,
            TimestampUtc = entry.TimestampUtc,
        };
    }

    private static ItemStack? FindMatchingSourceItem(
        ContainerSnapshot liveSource,
        ExecutionJournalEntry entry,
        string sourceSubKey,
        int sourceSlotIndex)
    {
        if (sourceSlotIndex >= 0)
        {
            var exact = liveSource.Items.FirstOrDefault(i =>
                string.Equals(i.SubContainerKey, sourceSubKey, StringComparison.Ordinal)
                && i.SlotIndex == sourceSlotIndex
                && i.ItemId == entry.ItemId
                && i.Quantity == entry.Quantity
                && string.Equals(NormalizeIdentity(i), entry.IdentityKey, StringComparison.Ordinal));
            if (exact is not null)
            {
                return exact;
            }
        }

        return liveSource.Items.FirstOrDefault(i =>
            i.ItemId == entry.ItemId
            && i.Quantity == entry.Quantity
            && string.Equals(NormalizeIdentity(i), entry.IdentityKey, StringComparison.Ordinal));
    }

    private static bool IsCompleted(OperationJournalStatus status)
        => status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled;

    private static string NormalizeIdentity(ItemStack item)
        => string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
}
