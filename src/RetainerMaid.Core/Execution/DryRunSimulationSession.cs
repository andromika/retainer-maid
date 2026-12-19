using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

/// <summary>
/// Interactive in-memory dry-run execution simulator running against SimulatedInventoryBackend
/// on a cloned snapshot without touching SQLite journals or real game state.
/// </summary>
public sealed class DryRunSimulationSession
{
    private readonly ReorganizationPlan _plan;
    private readonly IMetadataService _metadataService;
    private readonly IReadOnlyDictionary<string, DispositionDecision> _dispositions;
    private SimulatedInventoryBackend _backend;

    public CharacterInventoryState InitialState { get; }
    public CharacterInventoryState CurrentSimulatedState { get; private set; }
    public ExecutionRunRecord Run { get; private set; }
    public IReadOnlyList<string> InvariantViolations { get; private set; } = [];
    public string LastStepFeedback { get; private set; } = "Ready to simulate.";

    public ulong? SimulatedActiveRetainerId => _backend.ActiveRetainerId;
    public bool IsFinished => Run.Status is ExecutionRunStatus.Completed or ExecutionRunStatus.Cancelled or ExecutionRunStatus.Failed;

    public DryRunSimulationSession(
        CharacterInventoryState initialState,
        ReorganizationPlan plan,
        IMetadataService metadataService,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc)
    {
        InitialState = initialState ?? throw new ArgumentNullException(nameof(initialState));
        _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _dispositions = dispositions ?? throw new ArgumentNullException(nameof(dispositions));

        if (!plan.Validation.IsValid || !plan.MoveGraph.IsFeasible)
        {
            throw new InvalidOperationException("Cannot start a dry-run simulation for an invalid or infeasible plan.");
        }

        _backend = new SimulatedInventoryBackend(initialState);
        CurrentSimulatedState = _backend.CaptureCurrentState(nowUtc);
        Run = CreateRun(initialState.CharacterContentId, plan.MoveGraph, nowUtc);
    }

    public bool StepNext(DateTimeOffset nowUtc)
    {
        if (IsFinished)
        {
            return false;
        }

        var next = Run.Entries
            .OrderBy(e => e.SequenceOrder)
            .FirstOrDefault(e => e.Status == OperationJournalStatus.Pending);

        if (next is null)
        {
            FinishRun(ExecutionRunStatus.Completed, nowUtc, "Dry-run completed with 0 invariant violations.");
            return false;
        }

        var completedIds = Run.Entries
            .Where(e => e.Status == OperationJournalStatus.VerifiedAfter)
            .Select(e => e.OperationId)
            .ToHashSet(StringComparer.Ordinal);

        var unmetDep = next.DependsOnOperationIds.FirstOrDefault(d => !completedIds.Contains(d));
        if (unmetDep is not null)
        {
            next.Status = OperationJournalStatus.Failed;
            next.ErrorMessage = $"Dependency '{unmetDep}' not satisfied.";
            next.TimestampUtc = nowUtc;
            FinishRun(ExecutionRunStatus.Failed, nowUtc, next.ErrorMessage);
            return false;
        }

        if (next.RequiredRetainerId.HasValue && _backend.ActiveRetainerId != next.RequiredRetainerId.Value)
        {
            if (!_backend.OpenRetainer(next.RequiredRetainerId.Value))
            {
                next.Status = OperationJournalStatus.Failed;
                next.ErrorMessage = $"Simulated bell could not open retainer {next.RequiredRetainerId.Value}.";
                next.TimestampUtc = nowUtc;
                FinishRun(ExecutionRunStatus.Failed, nowUtc, next.ErrorMessage);
                return false;
            }
        }

        var maxStack = _metadataService.GetItemMetadata(next.ItemId)?.StackSize ?? 1;
        var op = new MoveOperation
        {
            OperationId = next.OperationId,
            Kind = next.Kind,
            ItemId = next.ItemId,
            IdentityKey = next.IdentityKey,
            Quantity = next.Quantity,
            SourceContainerId = next.SourceContainerId,
            SourceSubContainerKey = next.SourceSubContainerKey,
            SourceSlotIndex = next.SourceSlotIndex,
            DestinationContainerId = next.DestinationContainerId,
            RequiredRetainerId = next.RequiredRetainerId,
            DependsOnOperationIds = next.DependsOnOperationIds,
            WaveIndex = next.WaveIndex,
        };

        var result = _backend.ExecuteMove(op, maxStack, nowUtc);
        CurrentSimulatedState = _backend.CaptureCurrentState(nowUtc);

        if (!result.Success)
        {
            next.Status = OperationJournalStatus.Failed;
            next.BeforeState = result.BeforeState;
            next.AfterState = result.AfterState;
            next.ErrorMessage = result.ErrorMessage;
            next.TimestampUtc = nowUtc;
            FinishRun(ExecutionRunStatus.Failed, nowUtc, result.ErrorMessage ?? $"Step {next.OperationId} failed.");
            return false;
        }

        var protectedKeys = _plan.Layout.Placements
            .Where(p => p.IsProtected)
            .Select(p => OwnershipAssessment.MakeSlotKey(
                p.OriginalStack.ContainerId,
                p.OriginalStack.SubContainerKey,
                p.OriginalStack.SlotIndex))
            .ToHashSet(StringComparer.Ordinal);
        var violations = SimulationInvariantChecker.CheckInvariants(InitialState, CurrentSimulatedState, _dispositions, protectedKeys);
        InvariantViolations = violations;

        if (violations.Count > 0)
        {
            next.Status = OperationJournalStatus.Failed;
            next.ErrorMessage = string.Join("; ", violations);
            next.TimestampUtc = nowUtc;
            FinishRun(ExecutionRunStatus.Failed, nowUtc, $"Invariant violation after {next.OperationId}: {next.ErrorMessage}");
            return false;
        }

        next.BeforeState = result.BeforeState;
        next.AfterState = result.AfterState;
        next.Status = OperationJournalStatus.VerifiedAfter;
        next.ErrorMessage = null;
        next.TimestampUtc = nowUtc;
        Run.UpdatedAtUtc = nowUtc;

        if (Run.Entries.All(e => e.Status == OperationJournalStatus.VerifiedAfter))
        {
            FinishRun(ExecutionRunStatus.Completed, nowUtc, $"Completed {next.OperationId}. All {Run.Entries.Count} operations passed invariants.");
        }
        else
        {
            LastStepFeedback = $"Simulated {next.OperationId}: {result.BeforeState} => {result.AfterState}";
        }

        return true;
    }

    public void RunAllRemaining(DateTimeOffset nowUtc)
    {
        while (!IsFinished)
        {
            if (!StepNext(nowUtc))
            {
                break;
            }
        }
    }

    public void Cancel(DateTimeOffset nowUtc)
    {
        if (IsFinished)
        {
            return;
        }

        FinishRun(ExecutionRunStatus.Cancelled, nowUtc, "Dry-run stopped at safe operation boundary.");
    }

    public void Reset(DateTimeOffset nowUtc)
    {
        _backend = new SimulatedInventoryBackend(InitialState);
        CurrentSimulatedState = _backend.CaptureCurrentState(nowUtc);
        InvariantViolations = [];
        Run = CreateRun(InitialState.CharacterContentId, _plan.MoveGraph, nowUtc);
        LastStepFeedback = "Simulator reset to initial snapshot.";
    }

    private void FinishRun(ExecutionRunStatus status, DateTimeOffset nowUtc, string feedback)
    {
        _backend.CloseRetainer();
        CurrentSimulatedState = _backend.CaptureCurrentState(nowUtc);
        Run.Status = status;
        Run.UpdatedAtUtc = nowUtc;
        LastStepFeedback = feedback;
    }

    private static ExecutionRunRecord CreateRun(ulong characterContentId, MoveGraph graph, DateTimeOffset nowUtc)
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
            Mode = ExecutionMode.Simulation,
            Status = ExecutionRunStatus.InProgress,
            StartedAtUtc = nowUtc,
            UpdatedAtUtc = nowUtc,
            Entries = entries,
        };
    }
}
