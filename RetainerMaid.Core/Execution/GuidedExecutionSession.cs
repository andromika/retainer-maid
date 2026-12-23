using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

/// <summary>
/// Snapshot of which in-game inventory windows are currently open and ready.
/// </summary>
public sealed record LiveInventoryUiState(
    bool IsPlayerInventoryOpen,
    bool IsRetainerInventoryOpen,
    ulong? ActiveRetainerId,
    bool IsSaddlebagOpen,
    bool IsArmouryOpen);

public enum GuidedSessionPhase
{
    WaitingForInventory = 0,
    WaitingForMoves = 1,
    Completed = 2,
    Cancelled = 3,
}

public enum GuidedStepStatus
{
    Pending = 0,
    Active = 1,
    Completed = 2,
    Skipped = 3,
}

public sealed class GuidedStepState
{
    public required ExecutionMacroStep Step { get; init; }
    public ulong? TargetRetainerId { get; init; }
    public GuidedStepStatus Status { get; set; } = GuidedStepStatus.Pending;
    public HashSet<string> CompletedOperationIds { get; } = new(StringComparer.Ordinal);

    public int TotalCount => Step.Operations.Count;
    public int CompletedCount => CompletedOperationIds.Count;
    public IReadOnlyList<MoveOperation> RemainingOperations =>
        Step.Operations.Where(op => !CompletedOperationIds.Contains(op.OperationId)).ToList();
}

public sealed record GuidedTickResult(
    bool Changed,
    bool StepAdvanced,
    bool HighlightNeedsUpdate,
    GuidedSessionPhase Phase,
    string StatusMessage);

/// <summary>
/// Manages macro-step Guided Execution: starts at the first incomplete Execution Plan Step,
/// waits for the player to open the designated inventory, tracks grab/deposit/merge progress
/// against live inventory snapshots, and advances automatically through each step.
/// </summary>
public sealed class GuidedExecutionSession
{
    public const int MaxPasses = 2;

    private readonly IExecutionJournalRepository? _journalRepository;
    private readonly IMetadataService? _metadataService;
    private readonly List<GuidedStepState> _steps = [];
    private readonly Dictionary<string, ExecutionJournalEntry> _entriesByOpId;
    private readonly Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int> _desiredQuantities;
    private readonly HashSet<string> _protectedSlotKeys;
    private readonly HashSet<(string ContainerId, uint ItemId, string IdentityKey)> _skippedInCurrentPass = new();
    private readonly string _playerContainerId;

    private CharacterInventoryState _latestState;
    private StepBaseline? _currentBaseline;
    private int _currentStepIndex = -1;
    private int _recalcCount;

    public GuidedExecutionSession(
        CharacterInventoryState initialState,
        ReorganizationPlan plan,
        ExecutionRunRecord run,
        IExecutionJournalRepository? journalRepository = null,
        IMetadataService? metadataService = null)
    {
        ArgumentNullException.ThrowIfNull(initialState);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(run);

        _latestState = initialState;
        Run = run;
        _journalRepository = journalRepository;
        _metadataService = metadataService;
        _entriesByOpId = run.Entries.ToDictionary(e => e.OperationId, StringComparer.Ordinal);
        _desiredQuantities = ExecutionPlanReconciler.ComputeDesiredQuantities(initialState, plan);
        _protectedSlotKeys = plan.Layout.Placements
            .Where(p => p.IsProtected)
            .Select(p => OwnershipAssessment.MakeSlotKey(
                p.OriginalStack.ContainerId,
                p.OriginalStack.SubContainerKey,
                p.OriginalStack.SlotIndex))
            .ToHashSet(StringComparer.Ordinal);

        _playerContainerId = initialState.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(s => s.Type == ContainerType.PlayerInventory)
            ?.ContainerId ?? "player:inventory";

        var snapshotsById = initialState.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);

        var macroSteps = ExecutionPlanMacroStepsService.BuildSteps(initialState, plan.MoveGraph);
        foreach (var step in macroSteps)
        {
            snapshotsById.TryGetValue(step.ContainerId, out var snap);
            var retainerId = snap?.RetainerId
                ?? step.Operations.Select(o => o.RequiredRetainerId).FirstOrDefault(id => id.HasValue);

            var stepState = new GuidedStepState
            {
                Step = step,
                TargetRetainerId = retainerId,
            };

            foreach (var op in step.Operations)
            {
                if (_entriesByOpId.TryGetValue(op.OperationId, out var entry) && IsJournalCompleted(entry.Status))
                {
                    stepState.CompletedOperationIds.Add(op.OperationId);
                }
            }

            if (stepState.TotalCount > 0 && stepState.CompletedCount >= stepState.TotalCount)
            {
                var allSkipped = step.Operations.All(op =>
                    _entriesByOpId.TryGetValue(op.OperationId, out var e) && e.Status == OperationJournalStatus.Skipped);
                stepState.Status = allSkipped ? GuidedStepStatus.Skipped : GuidedStepStatus.Completed;
            }

            _steps.Add(stepState);
        }

        ActivateNextIncompleteStep(initialState);
    }

    public ExecutionRunRecord Run { get; }
    public IReadOnlyList<GuidedStepState> Steps => _steps;
    public int CurrentStepIndex => _currentStepIndex;
    public int CurrentPass { get; private set; } = 1;
    public GuidedStepState? CurrentStep => _currentStepIndex >= 0 && _currentStepIndex < _steps.Count ? _steps[_currentStepIndex] : null;
    public GuidedSessionPhase Phase { get; private set; } = GuidedSessionPhase.WaitingForInventory;
    public string StatusMessage { get; private set; } = string.Empty;
    public bool IsFinished => Phase is GuidedSessionPhase.Completed or GuidedSessionPhase.Cancelled;
    public int CompletedStepCount => _steps.Count(s => s.Status is GuidedStepStatus.Completed or GuidedStepStatus.Skipped);
    public int TotalOperationCount => _steps.Sum(s => s.TotalCount);
    public int CompletedOperationCount => _steps.Sum(s => s.CompletedCount);

    public GuidedTickResult Evaluate(
        CharacterInventoryState currentState,
        LiveInventoryUiState uiState,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(currentState);
        ArgumentNullException.ThrowIfNull(uiState);

        _latestState = currentState;

        if (IsFinished || CurrentStep is null)
        {
            return new GuidedTickResult(false, false, false, Phase, StatusMessage);
        }

        var stepState = CurrentStep;
        var prevPhase = Phase;
        var prevMessage = StatusMessage;
        var prevCompleted = stepState.CompletedOperationIds.ToHashSet(StringComparer.Ordinal);

        if (!IsTargetInventoryOpen(stepState, uiState))
        {
            Phase = GuidedSessionPhase.WaitingForInventory;
            StatusMessage = BuildWaitingForInventoryMessage(stepState.Step);
            var changed = Phase != prevPhase || !string.Equals(StatusMessage, prevMessage, StringComparison.Ordinal);
            return new GuidedTickResult(changed, false, false, Phase, StatusMessage);
        }

        Phase = GuidedSessionPhase.WaitingForMoves;

        if (_currentBaseline is null)
        {
            _currentBaseline = StepBaseline.Capture(currentState, stepState.Step);
        }
        else
        {
            // If the target container was cached when the step started and just became live-loaded,
            // refresh its baseline as long as no moves for this step have occurred in Player Inventory yet.
            _currentBaseline.TryRefreshNewlyLiveTargetContainers(currentState, stepState.Step, _playerContainerId);
        }

        var satisfiedOps = EvaluateSatisfiedOperations(currentState, stepState, _currentBaseline);
        var opsChanged = !prevCompleted.SetEquals(satisfiedOps);
        if (opsChanged)
        {
            stepState.CompletedOperationIds.Clear();
            foreach (var id in satisfiedOps)
            {
                stepState.CompletedOperationIds.Add(id);
            }
        }

        if (stepState.CompletedCount >= stepState.TotalCount)
        {
            CommitStepCompletion(stepState, OperationJournalStatus.VerifiedAfter, $"Guided verified at {nowUtc:HH:mm:ss} UTC", nowUtc);
            ActivateNextIncompleteStep(currentState, nowUtc);
            UpdateRunStatus(nowUtc);
            return new GuidedTickResult(true, true, true, Phase, StatusMessage);
        }

        StatusMessage = BuildWaitingForMovesMessage(stepState);
        var stateChanged = opsChanged || Phase != prevPhase || !string.Equals(StatusMessage, prevMessage, StringComparison.Ordinal);
        return new GuidedTickResult(stateChanged, false, opsChanged, Phase, StatusMessage);
    }

    public GuidedTickResult CompleteCurrentStepManually(DateTimeOffset nowUtc)
    {
        if (IsFinished || CurrentStep is null)
        {
            return new GuidedTickResult(false, false, false, Phase, StatusMessage);
        }

        var stepState = CurrentStep;
        foreach (var op in stepState.Step.Operations)
        {
            stepState.CompletedOperationIds.Add(op.OperationId);
        }

        CommitStepCompletion(stepState, OperationJournalStatus.VerifiedAfter, $"Manually confirmed at {nowUtc:HH:mm:ss} UTC", nowUtc);
        ActivateNextIncompleteStep(_latestState, nowUtc);
        UpdateRunStatus(nowUtc);
        return new GuidedTickResult(true, true, true, Phase, StatusMessage);
    }

    public GuidedTickResult SkipCurrentStep(string reason, DateTimeOffset nowUtc)
    {
        if (IsFinished || CurrentStep is null)
        {
            return new GuidedTickResult(false, false, false, Phase, StatusMessage);
        }

        var stepState = CurrentStep;
        foreach (var op in stepState.Step.Operations)
        {
            stepState.CompletedOperationIds.Add(op.OperationId);
            _skippedInCurrentPass.Add((op.SourceContainerId, op.ItemId, op.IdentityKey));
        }

        CommitStepCompletion(stepState, OperationJournalStatus.Skipped, reason, nowUtc);
        if (!TryRecalculateRemainingSteps(_latestState, nowUtc, respectExclusions: true))
        {
            ActivateNextIncompleteStep(_latestState, nowUtc);
        }
        UpdateRunStatus(nowUtc);
        return new GuidedTickResult(true, true, true, Phase, StatusMessage);
    }

    public void Cancel(DateTimeOffset nowUtc)
    {
        if (IsFinished)
        {
            return;
        }

        Phase = GuidedSessionPhase.Cancelled;
        StatusMessage = "Guided Mode stopped.";
        Run.Status = ExecutionRunStatus.Cancelled;
        Run.UpdatedAtUtc = nowUtc;
        _journalRepository?.UpdateRunStatus(Run.ExecutionId, ExecutionRunStatus.Cancelled, nowUtc);
    }

    private void ActivateNextIncompleteStep(CharacterInventoryState baselineState, DateTimeOffset? nowUtc = null)
    {
        _currentStepIndex = -1;
        _currentBaseline = null;

        for (var i = 0; i < _steps.Count; i++)
        {
            if (_steps[i].Status is GuidedStepStatus.Pending or GuidedStepStatus.Active)
            {
                _currentStepIndex = i;
                _steps[i].Status = GuidedStepStatus.Active;
                _currentBaseline = StepBaseline.Capture(baselineState, _steps[i].Step);
                Phase = GuidedSessionPhase.WaitingForInventory;
                StatusMessage = BuildWaitingForInventoryMessage(_steps[i].Step);
                return;
            }
        }

        // End of Pass 1: run a second verification pass if any non-skipped items are still misplaced.
        if (CurrentPass < MaxPasses && nowUtc.HasValue && TryStartPass2(baselineState, nowUtc.Value))
        {
            return;
        }

        Phase = GuidedSessionPhase.Completed;
        StatusMessage = _steps.Count == 0
            ? "No movement steps required — all items are already in place."
            : $"All {_steps.Count} execution plan step(s) completed!";
    }

    private bool TryRecalculateRemainingSteps(
        CharacterInventoryState currentState,
        DateTimeOffset nowUtc,
        bool respectExclusions)
    {
        var hasPendingAfterCurrent = _steps.Any(s => s.Status == GuidedStepStatus.Pending);
        if (!hasPendingAfterCurrent)
        {
            return false;
        }

        var graph = ExecutionPlanReconciler.BuildRemainingMoveGraph(
            currentState,
            _desiredQuantities,
            _protectedSlotKeys,
            _metadataService,
            nowUtc,
            respectExclusions ? _skippedInCurrentPass : null);

        if (graph is null || !graph.IsFeasible || graph.Operations.Count == 0)
        {
            return false;
        }

        // Remove superseded pending steps and replace with recalculated minimal steps.
        _steps.RemoveAll(s => s.Status == GuidedStepStatus.Pending);
        AppendGraphSteps(currentState, graph, $"gr{++_recalcCount}_", nowUtc);
        ActivateNextIncompleteStep(currentState, nowUtc);
        return true;
    }

    private bool TryStartPass2(CharacterInventoryState currentState, DateTimeOffset nowUtc)
    {
        // Only check items that weren't explicitly skipped by the user in Guided Mode,
        // or if any manually confirmed step still left items in the wrong container.
        var graph = ExecutionPlanReconciler.BuildRemainingMoveGraph(
            currentState,
            _desiredQuantities,
            _protectedSlotKeys,
            _metadataService,
            nowUtc,
            _skippedInCurrentPass.Count > 0 ? _skippedInCurrentPass : null);

        if (graph is null || !graph.IsFeasible || graph.Operations.Count == 0)
        {
            return false;
        }

        CurrentPass++;
        AppendGraphSteps(currentState, graph, $"gp{CurrentPass}_", nowUtc);
        ActivateNextIncompleteStep(currentState, nowUtc);
        StatusMessage = $"Pass {CurrentPass} verification — {StatusMessage}";
        return true;
    }

    private void AppendGraphSteps(
        CharacterInventoryState currentState,
        MoveGraph graph,
        string opPrefix,
        DateTimeOffset nowUtc)
    {
        var snapshotsById = currentState.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);

        var seqBase = Run.Entries.Count;
        var prefixedOps = graph.Operations.Select((op, idx) => new MoveOperation
        {
            OperationId = $"{opPrefix}{op.OperationId}",
            Kind = op.Kind,
            ItemId = op.ItemId,
            IdentityKey = op.IdentityKey,
            Quantity = op.Quantity,
            SourceContainerId = op.SourceContainerId,
            SourceSubContainerKey = op.SourceSubContainerKey,
            SourceSlotIndex = op.SourceSlotIndex,
            DestinationContainerId = op.DestinationContainerId,
            RequiredRetainerId = op.RequiredRetainerId,
            DependsOnOperationIds = op.DependsOnOperationIds.Select(d => $"{opPrefix}{d}").ToList(),
            WaveIndex = op.WaveIndex,
            Reason = op.Reason,
        }).ToList();

        for (var i = 0; i < prefixedOps.Count; i++)
        {
            var op = prefixedOps[i];
            var entry = new ExecutionJournalEntry
            {
                ExecutionId = Run.ExecutionId,
                OperationId = op.OperationId,
                SequenceOrder = seqBase + i,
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
            };
            Run.Entries.Add(entry);
            _entriesByOpId[entry.OperationId] = entry;
            _journalRepository?.UpsertJournalEntry(entry);
        }

        var prefixedGraph = new MoveGraph
        {
            Operations = prefixedOps,
            RetainersToVisit = graph.RetainersToVisit,
            InitialFreePlayerSlots = graph.InitialFreePlayerSlots,
            PeakStagingSlotsUsed = graph.PeakStagingSlotsUsed,
            IsFeasible = true,
            Warnings = graph.Warnings,
        };

        var stepOffset = _steps.Count;
        var macroSteps = ExecutionPlanMacroStepsService.BuildSteps(currentState, prefixedGraph);
        foreach (var step in macroSteps)
        {
            snapshotsById.TryGetValue(step.ContainerId, out var snap);
            var retainerId = snap?.RetainerId
                ?? step.Operations.Select(o => o.RequiredRetainerId).FirstOrDefault(id => id.HasValue);

            var renumbered = new ExecutionMacroStep
            {
                StepNumber = stepOffset + step.StepNumber,
                ContainerId = step.ContainerId,
                ContainerName = step.ContainerName,
                ContainerType = step.ContainerType,
                FirstWaveIndex = step.FirstWaveIndex,
                LastWaveIndex = step.LastWaveIndex,
                GrabCount = step.GrabCount,
                DepositCount = step.DepositCount,
                ConsolidateCount = step.ConsolidateCount,
                TotalOperations = step.TotalOperations,
                IncludesGcTurnIn = step.IncludesGcTurnIn,
                IncludesTemporaryParking = step.IncludesTemporaryParking,
                Summary = step.Summary,
                ActionPhases = step.ActionPhases,
                Operations = step.Operations,
            };

            _steps.Add(new GuidedStepState
            {
                Step = renumbered,
                TargetRetainerId = retainerId,
            });
        }
    }

    private void CommitStepCompletion(
        GuidedStepState stepState,
        OperationJournalStatus targetStatus,
        string afterState,
        DateTimeOffset nowUtc)
    {
        stepState.Status = targetStatus == OperationJournalStatus.Skipped
            ? GuidedStepStatus.Skipped
            : GuidedStepStatus.Completed;

        foreach (var op in stepState.Step.Operations)
        {
            if (!_entriesByOpId.TryGetValue(op.OperationId, out var entry))
            {
                continue;
            }

            if (IsJournalCompleted(entry.Status))
            {
                continue;
            }

            entry.Status = targetStatus;
            entry.AfterState = afterState;
            entry.ErrorMessage = null;
            entry.TimestampUtc = nowUtc;
            _journalRepository?.UpsertJournalEntry(entry);
        }
    }

    private void UpdateRunStatus(DateTimeOffset nowUtc)
    {
        Run.Status = Phase == GuidedSessionPhase.Completed
            ? ExecutionRunStatus.Completed
            : ExecutionRunStatus.InProgress;
        Run.UpdatedAtUtc = nowUtc;
        _journalRepository?.UpdateRunStatus(Run.ExecutionId, Run.Status, nowUtc);
    }

    private HashSet<string> EvaluateSatisfiedOperations(
        CharacterInventoryState currentState,
        GuidedStepState stepState,
        StepBaseline baseline)
    {
        var containersById = currentState.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c, StringComparer.Ordinal);

        var satisfied = new HashSet<string>(StringComparer.Ordinal);
        var consumedTransferQty = new Dictionary<(string Src, string Dst, uint ItemId, string IdentityKey), int>();
        var consumedMerges = new Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int>();

        // Preserve any operations that were already committed in the journal before this session started.
        foreach (var op in stepState.Step.Operations)
        {
            if (_entriesByOpId.TryGetValue(op.OperationId, out var entry) && IsJournalCompleted(entry.Status))
            {
                satisfied.Add(op.OperationId);
            }
        }

        foreach (var op in stepState.Step.Operations)
        {
            if (satisfied.Contains(op.OperationId))
            {
                continue;
            }

            if (!containersById.TryGetValue(op.SourceContainerId, out var srcEntry)
                || !containersById.TryGetValue(op.DestinationContainerId, out var dstEntry))
            {
                continue;
            }

            if (string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal))
            {
                // Merge/Consolidate operation: stack count in the container decreased by at least 1.
                if (srcEntry.Freshness != SnapshotFreshness.Fresh)
                {
                    continue;
                }

                var mergeKey = (op.SourceContainerId, op.ItemId, op.IdentityKey);
                var baselineStacks = baseline.GetStackCount(op.SourceContainerId, op.ItemId, op.IdentityKey);
                var currentStacks = CountMatchingStacks(srcEntry.Snapshot, op.ItemId, op.IdentityKey);
                var alreadyUsed = consumedMerges.GetValueOrDefault(mergeKey);

                if (baselineStacks - currentStacks >= alreadyUsed + 1)
                {
                    satisfied.Add(op.OperationId);
                    consumedMerges[mergeKey] = alreadyUsed + 1;
                }

                continue;
            }

            // Transfer operation (Grab or Deposit): require both source and destination live-verified
            // and verify the item left source AND arrived at destination.
            if (srcEntry.Freshness != SnapshotFreshness.Fresh || dstEntry.Freshness != SnapshotFreshness.Fresh)
            {
                continue;
            }

            var transferKey = (op.SourceContainerId, op.DestinationContainerId, op.ItemId, op.IdentityKey);
            var baselineSrcQty = baseline.GetQuantity(op.SourceContainerId, op.ItemId, op.IdentityKey);
            var currentSrcQty = SumMatchingQuantity(srcEntry.Snapshot, op.ItemId, op.IdentityKey);
            var baselineDstQty = baseline.GetQuantity(op.DestinationContainerId, op.ItemId, op.IdentityKey);
            var currentDstQty = SumMatchingQuantity(dstEntry.Snapshot, op.ItemId, op.IdentityKey);

            var srcDelta = baselineSrcQty - currentSrcQty;
            var dstDelta = currentDstQty - baselineDstQty;
            var movedQty = Math.Min(srcDelta, dstDelta);
            var consumed = consumedTransferQty.GetValueOrDefault(transferKey);

            if (movedQty >= consumed + op.Quantity)
            {
                satisfied.Add(op.OperationId);
                consumedTransferQty[transferKey] = consumed + op.Quantity;
            }
        }

        return satisfied;
    }

    private static bool IsTargetInventoryOpen(GuidedStepState stepState, LiveInventoryUiState uiState)
    {
        return stepState.Step.ContainerType switch
        {
            ContainerType.Retainer => uiState.IsRetainerInventoryOpen
                && (!stepState.TargetRetainerId.HasValue || uiState.ActiveRetainerId == stepState.TargetRetainerId.Value),
            ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => uiState.IsSaddlebagOpen,
            ContainerType.ArmouryChest => uiState.IsArmouryOpen,
            ContainerType.PlayerInventory => uiState.IsPlayerInventoryOpen,
            _ => true,
        };
    }

    private static string BuildWaitingForInventoryMessage(ExecutionMacroStep step)
    {
        return step.ContainerType switch
        {
            ContainerType.Retainer => $"Step {step.StepNumber}: Open '{step.ContainerName}' at the Summoning Bell (follow the highlighted retainer).",
            ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => $"Step {step.StepNumber}: Open your {step.ContainerName}.",
            ContainerType.ArmouryChest => $"Step {step.StepNumber}: Open your Armoury Chest.",
            ContainerType.PlayerInventory => $"Step {step.StepNumber}: Open your Player Inventory.",
            _ => $"Step {step.StepNumber}: Open {step.ContainerName}.",
        };
    }

    private string BuildWaitingForMovesMessage(GuidedStepState stepState)
    {
        var remaining = stepState.RemainingOperations;
        var remDeposit = remaining.Count(op =>
            !string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal)
            && string.Equals(op.SourceContainerId, _playerContainerId, StringComparison.Ordinal));
        var remGrab = remaining.Count(op =>
            !string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal)
            && !string.Equals(op.SourceContainerId, _playerContainerId, StringComparison.Ordinal));
        var remMerge = remaining.Count(op =>
            string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal));

        var parts = new List<string>(3);
        if (remDeposit > 0) parts.Add($"deposit {remDeposit}");
        if (remGrab > 0) parts.Add($"grab {remGrab}");
        if (remMerge > 0) parts.Add($"merge {remMerge}");

        var actionText = parts.Count > 0 ? string.Join(", ", parts) : "complete remaining items";
        return $"Step {stepState.Step.StepNumber} ({stepState.Step.ContainerName} open): {actionText} — {stepState.CompletedCount}/{stepState.TotalCount} done.";
    }

    private static int SumMatchingQuantity(ContainerSnapshot snapshot, uint itemId, string identityKey)
    {
        var total = 0;
        foreach (var item in snapshot.Items)
        {
            if (item.ItemId == itemId && string.Equals(item.IdentityKey, identityKey, StringComparison.Ordinal))
            {
                total += item.Quantity;
            }
        }
        return total;
    }

    private static int CountMatchingStacks(ContainerSnapshot snapshot, uint itemId, string identityKey)
    {
        var count = 0;
        foreach (var item in snapshot.Items)
        {
            if (item.ItemId == itemId && string.Equals(item.IdentityKey, identityKey, StringComparison.Ordinal))
            {
                count++;
            }
        }
        return count;
    }

    private static bool IsJournalCompleted(OperationJournalStatus status)
        => status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled;

    private sealed class StepBaseline
    {
        private readonly Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int> _quantities = new();
        private readonly Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int> _stackCounts = new();
        private readonly HashSet<string> _wasLive = new(StringComparer.Ordinal);

        public static StepBaseline Capture(CharacterInventoryState state, ExecutionMacroStep step)
        {
            var baseline = new StepBaseline();
            var containerIds = GetInvolvedContainerIds(step);
            var byId = state.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c, StringComparer.Ordinal);

            foreach (var cid in containerIds)
            {
                if (byId.TryGetValue(cid, out var entry))
                {
                    baseline.RecordContainer(entry);
                }
            }

            return baseline;
        }

        public void TryRefreshNewlyLiveTargetContainers(
            CharacterInventoryState currentState,
            ExecutionMacroStep step,
            string playerContainerId)
        {
            var byId = currentState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c, StringComparer.Ordinal);

            // Check if player inventory has already changed for any item in this step; if so, a move already happened.
            if (byId.TryGetValue(playerContainerId, out var playerEntry))
            {
                foreach (var op in step.Operations)
                {
                    var baseQty = GetQuantity(playerContainerId, op.ItemId, op.IdentityKey);
                    var curQty = SumMatchingQuantity(playerEntry.Snapshot, op.ItemId, op.IdentityKey);
                    if (baseQty != curQty)
                    {
                        return;
                    }
                }
            }

            foreach (var cid in GetInvolvedContainerIds(step))
            {
                if (string.Equals(cid, playerContainerId, StringComparison.Ordinal) || _wasLive.Contains(cid))
                {
                    continue;
                }

                if (byId.TryGetValue(cid, out var entry) && entry.Freshness == SnapshotFreshness.Fresh)
                {
                    RecordContainer(entry);
                }
            }
        }

        public int GetQuantity(string containerId, uint itemId, string identityKey)
            => _quantities.GetValueOrDefault((containerId, itemId, identityKey));

        public int GetStackCount(string containerId, uint itemId, string identityKey)
            => _stackCounts.GetValueOrDefault((containerId, itemId, identityKey));

        private void RecordContainer(ContainerStateEntry entry)
        {
            var cid = entry.Snapshot.ContainerId;
            if (entry.Freshness == SnapshotFreshness.Fresh)
            {
                _wasLive.Add(cid);
            }

            // Clear any prior entries for this container before recording fresh counts.
            var keysToRemove = _quantities.Keys.Where(k => string.Equals(k.ContainerId, cid, StringComparison.Ordinal)).ToList();
            foreach (var k in keysToRemove)
            {
                _quantities.Remove(k);
                _stackCounts.Remove(k);
            }

            foreach (var item in entry.Snapshot.Items)
            {
                var key = (cid, item.ItemId, item.IdentityKey);
                _quantities[key] = _quantities.GetValueOrDefault(key) + item.Quantity;
                _stackCounts[key] = _stackCounts.GetValueOrDefault(key) + 1;
            }
        }

        private static HashSet<string> GetInvolvedContainerIds(ExecutionMacroStep step)
        {
            var ids = new HashSet<string>(StringComparer.Ordinal);
            foreach (var op in step.Operations)
            {
                ids.Add(op.SourceContainerId);
                ids.Add(op.DestinationContainerId);
            }
            return ids;
        }
    }
}
