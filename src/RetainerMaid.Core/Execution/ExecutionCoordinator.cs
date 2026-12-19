using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

public sealed class ExecutionCoordinator
{
    private readonly IExecutionJournalRepository _journalRepository;
    private readonly ILogSink _log;

    public ExecutionCoordinator(IExecutionJournalRepository journalRepository, ILogSink? log = null)
    {
        _journalRepository = journalRepository ?? throw new ArgumentNullException(nameof(journalRepository));
        _log = log ?? NullLogSink.Instance;
    }

    public SimulationRunResult RunSimulation(
        CharacterInventoryState initialState,
        ReorganizationPlan plan,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        SimulatedInventoryBackend backend,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(initialState);
        ArgumentNullException.ThrowIfNull(plan);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(backend);

        if (!plan.Validation.IsValid || !plan.MoveGraph.IsFeasible)
        {
            throw new InvalidOperationException("Cannot simulate an invalid or infeasible reorganization plan.");
        }

        var run = CreateRunRecord(initialState.CharacterContentId, plan.MoveGraph, ExecutionMode.Simulation, nowUtc);
        _journalRepository.CreateExecutionRun(run);

        var protectedKeys = BuildProtectedSlotKeys(plan);
        return ExecuteSimulationRun(run, initialState, metadataService, dispositions, backend, nowUtc, cancellationToken, protectedKeys);
    }

    private static HashSet<string> BuildProtectedSlotKeys(ReorganizationPlan plan)
        => plan.Layout.Placements
            .Where(p => p.IsProtected)
            .Select(p => OwnershipAssessment.MakeSlotKey(
                p.OriginalStack.ContainerId,
                p.OriginalStack.SubContainerKey,
                p.OriginalStack.SlotIndex))
            .ToHashSet(StringComparer.Ordinal);

    public SimulationRunResult ResumeSimulation(
        ExecutionRunRecord existingRun,
        CharacterInventoryState baselineState,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        SimulatedInventoryBackend backend,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(existingRun);
        ArgumentNullException.ThrowIfNull(baselineState);
        ArgumentNullException.ThrowIfNull(metadataService);
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(backend);

        existingRun.Status = ExecutionRunStatus.InProgress;
        existingRun.UpdatedAtUtc = nowUtc;
        _journalRepository.UpdateRunStatus(existingRun.ExecutionId, ExecutionRunStatus.InProgress, nowUtc);

        return ExecuteSimulationRun(existingRun, baselineState, metadataService, dispositions, backend, nowUtc, cancellationToken);
    }

    public ExecutionRunRecord StartGuidedRun(
        CharacterInventoryState state,
        ReorganizationPlan plan,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(plan);

        if (!plan.Validation.IsValid || !plan.MoveGraph.IsFeasible)
        {
            throw new InvalidOperationException("Cannot start guided execution for an invalid or infeasible plan.");
        }

        var run = CreateRunRecord(state.CharacterContentId, plan.MoveGraph, ExecutionMode.Guided, nowUtc);
        _journalRepository.CreateExecutionRun(run);
        return run;
    }

    public ReconciliationReport ReconcileRun(
        ExecutionRunRecord run,
        CharacterInventoryState currentState,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(currentState);

        var findings = new List<string>();
        var containersById = currentState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c, StringComparer.Ordinal);
        var diverged = false;

        foreach (var entry in run.Entries.OrderBy(e => e.SequenceOrder))
        {
            if (IsCompleted(entry.Status))
            {
                continue;
            }

            if (diverged)
            {
                break;
            }

            var hasSourceContainer = containersById.TryGetValue(entry.SourceContainerId, out var srcEntry);
            var hasDestContainer = containersById.TryGetValue(entry.DestinationContainerId, out var dstEntry);

            if (!hasSourceContainer || !hasDestContainer)
            {
                diverged = true;
                findings.Add($"Op {entry.OperationId}: missing container metadata in current state.");
                break;
            }

            var sourcePresent = HasExpectedSourceStack(srcEntry!.Snapshot, entry);
            if (sourcePresent)
            {
                if (entry.Status == OperationJournalStatus.Failed)
                {
                    entry.Status = OperationJournalStatus.Pending;
                    entry.ErrorMessage = null;
                    entry.TimestampUtc = nowUtc;
                    _journalRepository.UpsertJournalEntry(entry);
                }

                findings.Add($"Op {entry.OperationId} is ready to resume from '{srcEntry.Snapshot.DisplayName}'.");
                break;
            }

            // Source item is gone — check if destination holds matching item (operation likely completed before interruption)
            var destHasItem = dstEntry!.Snapshot.Items.Any(i =>
                i.ItemId == entry.ItemId
                && string.Equals(i.IdentityKey, entry.IdentityKey, StringComparison.Ordinal));

            if (destHasItem && srcEntry.Freshness == SnapshotFreshness.Fresh)
            {
                entry.Status = OperationJournalStatus.Reconciled;
                entry.AfterState = $"Reconciled in {dstEntry.Snapshot.DisplayName}";
                entry.ErrorMessage = null;
                entry.TimestampUtc = nowUtc;
                _journalRepository.UpsertJournalEntry(entry);
                findings.Add($"Op {entry.OperationId}: reconciled (item absent from source and present in '{dstEntry.Snapshot.DisplayName}').");
                continue;
            }

            diverged = true;
            findings.Add($"Op {entry.OperationId}: state diverged — expected item #{entry.ItemId} missing from '{srcEntry.Snapshot.DisplayName}' and not confirmed in '{dstEntry.Snapshot.DisplayName}'. Re-plan required.");
        }

        var completedCount = run.Entries.Count(e => IsCompleted(e.Status));
        var remainingCount = run.Entries.Count - completedCount;

        ReconciliationStatus recStatus;
        if (diverged)
        {
            recStatus = ReconciliationStatus.StateDiverged_ReplanRequired;
            run.Status = ExecutionRunStatus.Interrupted;
        }
        else if (remainingCount == 0)
        {
            recStatus = ReconciliationStatus.Completed;
            run.Status = ExecutionRunStatus.Completed;
        }
        else
        {
            recStatus = ReconciliationStatus.ReadyToResume;
            run.Status = ExecutionRunStatus.Paused;
        }

        run.UpdatedAtUtc = nowUtc;
        _journalRepository.UpdateRunStatus(run.ExecutionId, run.Status, nowUtc);

        return new ReconciliationReport
        {
            ExecutionId = run.ExecutionId,
            Status = recStatus,
            CompletedCount = completedCount,
            RemainingCount = remainingCount,
            Findings = findings,
            UpdatedRun = run,
        };
    }

    public bool TryVerifyGuidedStep(
        ExecutionRunRecord run,
        string operationId,
        CharacterInventoryState currentState,
        DateTimeOffset nowUtc,
        out string feedback)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(currentState);

        var entry = run.Entries.FirstOrDefault(e => string.Equals(e.OperationId, operationId, StringComparison.Ordinal));
        if (entry is null)
        {
            feedback = $"Operation '{operationId}' not found.";
            return false;
        }

        if (IsCompleted(entry.Status))
        {
            feedback = $"Operation '{operationId}' is already {entry.Status}.";
            return true;
        }

        var completedIds = run.Entries.Where(e => IsCompleted(e.Status)).Select(e => e.OperationId).ToHashSet(StringComparer.Ordinal);
        var unmetDep = entry.DependsOnOperationIds.FirstOrDefault(dep => !completedIds.Contains(dep));
        if (unmetDep is not null)
        {
            feedback = $"Cannot verify '{operationId}' before dependency '{unmetDep}' is completed.";
            return false;
        }

        var containersById = currentState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c, StringComparer.Ordinal);
        if (!containersById.TryGetValue(entry.SourceContainerId, out var srcEntry)
            || !containersById.TryGetValue(entry.DestinationContainerId, out var dstEntry))
        {
            feedback = "Required container missing from current snapshot.";
            return false;
        }

        // Strict live verification: if source container is live, the source stack must no longer be present unchanged.
        if (srcEntry.Freshness == SnapshotFreshness.Fresh && HasExpectedSourceStack(srcEntry.Snapshot, entry))
        {
            feedback = $"Item #{entry.ItemId} (qty {entry.Quantity}) is still in '{srcEntry.Snapshot.DisplayName}'. Move it in-game, then click Verify.";
            return false;
        }

        if (srcEntry.Freshness != SnapshotFreshness.Fresh && dstEntry.Freshness != SnapshotFreshness.Fresh)
        {
            feedback = $"Neither '{srcEntry.Snapshot.DisplayName}' nor '{dstEntry.Snapshot.DisplayName}' is live-verified. Open the retainer or press Scan before verifying.";
            return false;
        }

        if (dstEntry.Freshness == SnapshotFreshness.Fresh
            && !dstEntry.Snapshot.Items.Any(i => i.ItemId == entry.ItemId && string.Equals(i.IdentityKey, entry.IdentityKey, StringComparison.Ordinal)))
        {
            feedback = $"Destination '{dstEntry.Snapshot.DisplayName}' is live-scanned but does not yet contain item #{entry.ItemId}.";
            return false;
        }

        entry.BeforeState = $"{srcEntry.Snapshot.DisplayName} -> {dstEntry.Snapshot.DisplayName}";
        entry.AfterState = $"Guided verified at {nowUtc:HH:mm:ss} UTC";
        entry.Status = OperationJournalStatus.VerifiedAfter;
        entry.ErrorMessage = null;
        entry.TimestampUtc = nowUtc;
        _journalRepository.UpsertJournalEntry(entry);

        if (run.Entries.All(e => IsCompleted(e.Status)))
        {
            run.Status = ExecutionRunStatus.Completed;
        }
        else
        {
            run.Status = ExecutionRunStatus.InProgress;
        }

        run.UpdatedAtUtc = nowUtc;
        _journalRepository.UpdateRunStatus(run.ExecutionId, run.Status, nowUtc);

        feedback = $"Verified {entry.OperationId}.";
        return true;
    }

    public void SkipGuidedStep(ExecutionRunRecord run, string operationId, string reason, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(run);
        var entry = run.Entries.FirstOrDefault(e => string.Equals(e.OperationId, operationId, StringComparison.Ordinal));
        if (entry is null)
        {
            return;
        }

        entry.Status = OperationJournalStatus.Skipped;
        entry.AfterState = reason;
        entry.TimestampUtc = nowUtc;
        _journalRepository.UpsertJournalEntry(entry);

        run.Status = run.Entries.All(e => IsCompleted(e.Status)) ? ExecutionRunStatus.Completed : ExecutionRunStatus.InProgress;
        run.UpdatedAtUtc = nowUtc;
        _journalRepository.UpdateRunStatus(run.ExecutionId, run.Status, nowUtc);
    }

    public void CancelRun(ExecutionRunRecord run, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(run);
        run.Status = ExecutionRunStatus.Cancelled;
        run.UpdatedAtUtc = nowUtc;
        _journalRepository.UpdateRunStatus(run.ExecutionId, ExecutionRunStatus.Cancelled, nowUtc);
    }

    private SimulationRunResult ExecuteSimulationRun(
        ExecutionRunRecord run,
        CharacterInventoryState initialState,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        SimulatedInventoryBackend backend,
        DateTimeOffset nowUtc,
        CancellationToken cancellationToken,
        IReadOnlyCollection<string>? userProtectedSlotKeys = null)
    {
        var allViolations = new List<string>();
        var completedIds = run.Entries
            .Where(e => IsCompleted(e.Status))
            .Select(e => e.OperationId)
            .ToHashSet(StringComparer.Ordinal);

        foreach (var entry in run.Entries.OrderBy(e => e.SequenceOrder))
        {
            if (IsCompleted(entry.Status))
            {
                continue;
            }

            if (cancellationToken.IsCancellationRequested)
            {
                run.Status = ExecutionRunStatus.Cancelled;
                run.UpdatedAtUtc = nowUtc;
                _journalRepository.UpdateRunStatus(run.ExecutionId, ExecutionRunStatus.Cancelled, nowUtc);
                break;
            }

            var missingDep = entry.DependsOnOperationIds.FirstOrDefault(d => !completedIds.Contains(d));
            if (missingDep is not null)
            {
                entry.Status = OperationJournalStatus.Failed;
                entry.ErrorMessage = $"Dependency '{missingDep}' not satisfied.";
                entry.TimestampUtc = nowUtc;
                _journalRepository.UpsertJournalEntry(entry);

                run.Status = ExecutionRunStatus.Failed;
                run.UpdatedAtUtc = nowUtc;
                _journalRepository.UpdateRunStatus(run.ExecutionId, ExecutionRunStatus.Failed, nowUtc);
                break;
            }

            if (entry.RequiredRetainerId.HasValue && backend.ActiveRetainerId != entry.RequiredRetainerId.Value)
            {
                if (!backend.OpenRetainer(entry.RequiredRetainerId.Value))
                {
                    entry.Status = OperationJournalStatus.Failed;
                    entry.ErrorMessage = $"Failed to open required retainer {entry.RequiredRetainerId.Value}.";
                    entry.TimestampUtc = nowUtc;
                    _journalRepository.UpsertJournalEntry(entry);

                    run.Status = ExecutionRunStatus.Failed;
                    run.UpdatedAtUtc = nowUtc;
                    _journalRepository.UpdateRunStatus(run.ExecutionId, ExecutionRunStatus.Failed, nowUtc);
                    break;
                }
            }

            var maxStack = metadataService.GetItemMetadata(entry.ItemId)?.StackSize ?? 1;
            var op = new MoveOperation
            {
                OperationId = entry.OperationId,
                Kind = entry.Kind,
                ItemId = entry.ItemId,
                IdentityKey = entry.IdentityKey,
                Quantity = entry.Quantity,
                SourceContainerId = entry.SourceContainerId,
                SourceSubContainerKey = entry.SourceSubContainerKey,
                SourceSlotIndex = entry.SourceSlotIndex,
                DestinationContainerId = entry.DestinationContainerId,
                RequiredRetainerId = entry.RequiredRetainerId,
                DependsOnOperationIds = entry.DependsOnOperationIds,
                WaveIndex = entry.WaveIndex,
            };

            entry.Status = OperationJournalStatus.VerifiedBefore;
            entry.TimestampUtc = nowUtc;
            _journalRepository.UpsertJournalEntry(entry);

            var stepResult = backend.ExecuteMove(op, maxStack, nowUtc);
            if (!stepResult.Success)
            {
                entry.Status = OperationJournalStatus.Failed;
                entry.BeforeState = stepResult.BeforeState;
                entry.AfterState = stepResult.AfterState;
                entry.ErrorMessage = stepResult.ErrorMessage;
                entry.TimestampUtc = nowUtc;
                _journalRepository.UpsertJournalEntry(entry);

                run.Status = ExecutionRunStatus.Failed;
                run.UpdatedAtUtc = nowUtc;
                _journalRepository.UpdateRunStatus(run.ExecutionId, ExecutionRunStatus.Failed, nowUtc);
                break;
            }

            var postState = backend.CaptureCurrentState(nowUtc);
            var stepViolations = SimulationInvariantChecker.CheckInvariants(initialState, postState, dispositions, userProtectedSlotKeys);
            if (stepViolations.Count > 0)
            {
                allViolations.AddRange(stepViolations);
                entry.Status = OperationJournalStatus.Failed;
                entry.ErrorMessage = string.Join("; ", stepViolations);
                entry.TimestampUtc = nowUtc;
                _journalRepository.UpsertJournalEntry(entry);

                run.Status = ExecutionRunStatus.Failed;
                run.UpdatedAtUtc = nowUtc;
                _journalRepository.UpdateRunStatus(run.ExecutionId, ExecutionRunStatus.Failed, nowUtc);
                break;
            }

            entry.BeforeState = stepResult.BeforeState;
            entry.AfterState = stepResult.AfterState;
            entry.Status = OperationJournalStatus.VerifiedAfter;
            entry.ErrorMessage = null;
            entry.TimestampUtc = nowUtc;
            _journalRepository.UpsertJournalEntry(entry);
            completedIds.Add(entry.OperationId);
        }

        if (run.Status == ExecutionRunStatus.InProgress && run.Entries.All(e => IsCompleted(e.Status)))
        {
            run.Status = ExecutionRunStatus.Completed;
            run.UpdatedAtUtc = nowUtc;
            _journalRepository.UpdateRunStatus(run.ExecutionId, ExecutionRunStatus.Completed, nowUtc);
        }

        backend.CloseRetainer();
        var finalState = backend.CaptureCurrentState(nowUtc);
        _log.Debug($"Simulation {run.ExecutionId} finished with status {run.Status} ({completedIds.Count}/{run.Entries.Count} ops, {allViolations.Count} violations).");

        return new SimulationRunResult
        {
            RunRecord = run,
            FinalState = finalState,
            InvariantViolations = allViolations,
        };
    }

    private static ExecutionRunRecord CreateRunRecord(ulong characterContentId, MoveGraph graph, ExecutionMode mode, DateTimeOffset nowUtc)
    {
        var execId = Guid.NewGuid().ToString("N");
        var entries = graph.Operations.Select((op, idx) => new ExecutionJournalEntry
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

        return new ExecutionRunRecord
        {
            ExecutionId = execId,
            CharacterContentId = characterContentId,
            PlanHash = PlanHasher.ComputeHash(graph),
            Mode = mode,
            Status = ExecutionRunStatus.InProgress,
            StartedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            Entries = entries,
        };
    }

    private static bool IsCompleted(OperationJournalStatus status)
        => status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled;

    private static bool HasExpectedSourceStack(ContainerSnapshot src, ExecutionJournalEntry entry)
    {
        if (entry.SourceSlotIndex >= 0)
        {
            return src.Items.Any(i =>
                string.Equals(i.SubContainerKey, entry.SourceSubContainerKey, StringComparison.Ordinal)
                && i.SlotIndex == entry.SourceSlotIndex
                && i.ItemId == entry.ItemId
                && i.Quantity == entry.Quantity
                && string.Equals(i.IdentityKey, entry.IdentityKey, StringComparison.Ordinal));
        }

        return src.Items.Any(i =>
            i.ItemId == entry.ItemId
            && i.Quantity == entry.Quantity
            && string.Equals(i.IdentityKey, entry.IdentityKey, StringComparison.Ordinal));
    }
}
