using System.Security.Cryptography;
using System.Text;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

public enum ExecutionMode
{
    Simulation = 0,
    Guided = 1,
    Automated = 2,
}

public enum ExecutionRunStatus
{
    Pending = 0,
    InProgress = 1,
    Paused = 2,
    Completed = 3,
    Cancelled = 4,
    Failed = 5,
    Interrupted = 6,
}

public enum OperationJournalStatus
{
    Pending = 0,
    VerifiedBefore = 1,
    Executed = 2,
    VerifiedAfter = 3,
    Failed = 4,
    Skipped = 5,
    Reconciled = 6,
}

public sealed class ExecutionJournalEntry
{
    public required string ExecutionId { get; init; }
    public required string OperationId { get; init; }
    public int SequenceOrder { get; init; }
    public int WaveIndex { get; init; }
    public MoveOperationKind Kind { get; init; }
    public uint ItemId { get; init; }
    public string IdentityKey { get; init; } = string.Empty;
    public int Quantity { get; init; }
    public string SourceContainerId { get; init; } = string.Empty;
    public string SourceSubContainerKey { get; init; } = string.Empty;
    public int SourceSlotIndex { get; init; }
    public string DestinationContainerId { get; init; } = string.Empty;
    public ulong? RequiredRetainerId { get; init; }
    public IReadOnlyList<string> DependsOnOperationIds { get; init; } = [];
    public string BeforeState { get; set; } = string.Empty;
    public string AfterState { get; set; } = string.Empty;
    public OperationJournalStatus Status { get; set; } = OperationJournalStatus.Pending;
    public string? ErrorMessage { get; set; }
    public DateTimeOffset TimestampUtc { get; set; }
}

public sealed class ExecutionRunRecord
{
    public required string ExecutionId { get; init; }
    public required ulong CharacterContentId { get; init; }
    public required string PlanHash { get; init; }
    public required ExecutionMode Mode { get; init; }
    public ExecutionRunStatus Status { get; set; } = ExecutionRunStatus.Pending;
    public DateTimeOffset StartedAtUtc { get; init; }
    public DateTimeOffset UpdatedAtUtc { get; set; }
    public List<ExecutionJournalEntry> Entries { get; init; } = [];
}

public sealed record ExecutionStepResult(
    bool Success,
    string BeforeState,
    string AfterState,
    string? ErrorMessage = null);

public enum ReconciliationStatus
{
    Completed = 0,
    ReadyToResume = 1,
    StateDiverged_ReplanRequired = 2,
}

public sealed class ReconciliationReport
{
    public required string ExecutionId { get; init; }
    public required ReconciliationStatus Status { get; init; }
    public required int CompletedCount { get; init; }
    public required int RemainingCount { get; init; }
    public IReadOnlyList<string> Findings { get; init; } = [];
    public required ExecutionRunRecord UpdatedRun { get; init; }
}

public sealed record ExecutionDeviationNote(
    string Category,
    string ItemName,
    uint ItemId,
    int Quantity,
    string Route,
    string Reason);

public sealed class ExecutionCompletionReport
{
    public required ExecutionMode Mode { get; init; }
    public required DateTimeOffset CompletedAtUtc { get; init; }
    public required int TotalPlannedOps { get; init; }
    public required int SucceededOps { get; init; }
    public required int SkippedOps { get; init; }
    public required int DeferredOps { get; init; }
    public required int PassesRun { get; init; }
    public IReadOnlyList<ExecutionDeviationNote> ItemsNotMoved { get; init; } = [];
    public IReadOnlyList<ExecutionDeviationNote> Deviations { get; init; } = [];

    public bool MatchedPlanExactly => ItemsNotMoved.Count == 0 && Deviations.Count == 0;

    public string SummaryLine
    {
        get
        {
            var modeLabel = Mode == ExecutionMode.Automated ? "Automated" : "Guided";
            if (MatchedPlanExactly)
            {
                return $"{modeLabel} execution completed: all {SucceededOps}/{TotalPlannedOps} operations moved as planned.";
            }

            var parts = new List<string> { $"{SucceededOps}/{TotalPlannedOps} moved" };
            if (ItemsNotMoved.Count > 0)
            {
                parts.Add($"{ItemsNotMoved.Count} did not move");
            }
            if (Deviations.Count > 0)
            {
                parts.Add($"{Deviations.Count} plan difference(s)");
            }
            if (PassesRun > 1)
            {
                parts.Add($"{PassesRun} passes");
            }

            return $"{modeLabel} execution completed with notes ({string.Join(", ", parts)}).";
        }
    }
}

public static class ExecutionCompletionReportBuilder
{
    public static ExecutionCompletionReport Build(
        ExecutionMode mode,
        ExecutionRunRecord? run,
        CharacterInventoryState? state,
        RetainerMaid.Core.Metadata.IMetadataService metadataService,
        RetainerMaid.Core.ExecutionPlanner.ExecutionPlan? atomicPlan,
        int deferredCount,
        int passesRun,
        int recalculationCount,
        DateTimeOffset completedAtUtc)
    {
        var containerNames = state?.Containers.ToDictionary(
            c => c.Snapshot.ContainerId,
            c => c.Snapshot.DisplayName,
            StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        string NameOf(string containerId) =>
            containerNames.TryGetValue(containerId, out var name) ? name : containerId;

        string FormatContainerId(RetainerMaid.Core.ExecutionPlanner.ContainerId cid) =>
            cid.Type == RetainerMaid.Core.ExecutionPlanner.ContainerType.Retainer && cid.RetainerId is not null
                ? NameOf(cid.RetainerId)
                : cid.ToString();

        var itemsNotMoved = new List<ExecutionDeviationNote>();
        var deviations = new List<ExecutionDeviationNote>();

        var entries = run?.Entries ?? [];
        var succeeded = 0;
        var skipped = 0;

        foreach (var entry in entries)
        {
            var itemName = metadataService.GetItemMetadata(entry.ItemId)?.Name ?? $"Item #{entry.ItemId}";
            var route = $"{NameOf(entry.SourceContainerId)} -> {NameOf(entry.DestinationContainerId)}";

            if (entry.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Reconciled)
            {
                succeeded++;
                if (entry.OperationId.StartsWith("resolve:", StringComparison.OrdinalIgnoreCase))
                {
                    deviations.Add(new ExecutionDeviationNote(
                        "Relocated (Space Resolution)",
                        itemName,
                        entry.ItemId,
                        entry.Quantity,
                        route,
                        entry.ErrorMessage ?? "Relocated dynamically during execution to free space."));
                }
            }
            else if (entry.Status is OperationJournalStatus.Skipped or OperationJournalStatus.Failed)
            {
                skipped++;
                itemsNotMoved.Add(new ExecutionDeviationNote(
                    entry.Status == OperationJournalStatus.Failed ? "Failed" : "Skipped",
                    itemName,
                    entry.ItemId,
                    entry.Quantity,
                    route,
                    string.IsNullOrWhiteSpace(entry.ErrorMessage) ? "Skipped during execution." : entry.ErrorMessage));
            }
            else if (entry.Status is OperationJournalStatus.Pending or OperationJournalStatus.VerifiedBefore or OperationJournalStatus.Executed)
            {
                itemsNotMoved.Add(new ExecutionDeviationNote(
                    "Incomplete",
                    itemName,
                    entry.ItemId,
                    entry.Quantity,
                    route,
                    string.IsNullOrWhiteSpace(entry.ErrorMessage) ? "Operation did not finish." : entry.ErrorMessage));
            }
        }

        if (atomicPlan is not null)
        {
            var uniqueKeysSeen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var u in atomicPlan.UntouchedUniqueItems)
            {
                uniqueKeysSeen.Add($"{u.SourceSlot}:{u.ItemKey}");
                itemsNotMoved.Add(new ExecutionDeviationNote(
                    "Unique Conflict (Untouched)",
                    u.ItemName,
                    u.ItemId,
                    1,
                    $"{FormatContainerId(u.CurrentContainer)} -> {FormatContainerId(u.IntendedDestination)}",
                    $"Blocking copy in {u.BlockingCopyLocation}."));
            }

            foreach (var ig in atomicPlan.IgnoredUnmovableItems)
            {
                if (uniqueKeysSeen.Contains($"{ig.SourceSlot}:{ig.ItemKey}"))
                {
                    continue;
                }

                itemsNotMoved.Add(new ExecutionDeviationNote(
                    "Unmovable (Untouched)",
                    ig.ItemName,
                    ig.ItemId,
                    1,
                    $"{FormatContainerId(ig.CurrentContainer)} -> {FormatContainerId(ig.IntendedDestination)}",
                    ig.Reason));
            }
        }

        if (deferredCount > 0)
        {
            deviations.Add(new ExecutionDeviationNote(
                "Deferred / Retried",
                $"{deferredCount} operation(s)",
                0,
                deferredCount,
                "Execution Order",
                $"Deferred and retried {deferredCount} time(s) during execution."));
        }

        if (recalculationCount > 0)
        {
            deviations.Add(new ExecutionDeviationNote(
                "Mid-Run Recalculation",
                $"{recalculationCount} recalculation(s)",
                0,
                recalculationCount,
                "Execution Plan",
                $"Plan was recalculated {recalculationCount} time(s) mid-run to adapt to live inventory changes."));
        }

        if (passesRun > 1)
        {
            deviations.Add(new ExecutionDeviationNote(
                "Multi-Pass Execution",
                $"{passesRun} pass(es)",
                0,
                passesRun,
                "Execution Plan",
                $"Required {passesRun} passes to finish moving items."));
        }

        return new ExecutionCompletionReport
        {
            Mode = mode,
            CompletedAtUtc = completedAtUtc,
            TotalPlannedOps = entries.Count,
            SucceededOps = succeeded,
            SkippedOps = skipped,
            DeferredOps = deferredCount,
            PassesRun = Math.Max(1, passesRun),
            ItemsNotMoved = itemsNotMoved,
            Deviations = deviations,
        };
    }
}

public sealed class SimulationRunResult
{
    public required ExecutionRunRecord RunRecord { get; init; }
    public required CharacterInventoryState FinalState { get; init; }
    public IReadOnlyList<string> InvariantViolations { get; init; } = [];
    public bool Succeeded => RunRecord.Status == ExecutionRunStatus.Completed && InvariantViolations.Count == 0;
}

public static class PlanHasher
{
    public static string ComputeHash(MoveGraph graph)
    {
        ArgumentNullException.ThrowIfNull(graph);
        var sb = new StringBuilder();
        foreach (var op in graph.Operations)
        {
            sb.Append(op.OperationId).Append('|')
              .Append((int)op.Kind).Append('|')
              .Append(op.ItemId).Append('|')
              .Append(op.IdentityKey).Append('|')
              .Append(op.Quantity).Append('|')
              .Append(op.SourceContainerId).Append('|')
              .Append(op.SourceSubContainerKey).Append('|')
              .Append(op.SourceSlotIndex).Append('|')
              .Append(op.DestinationContainerId).Append('|')
              .Append(op.RequiredRetainerId?.ToString() ?? "").Append('|')
              .Append(string.Join(',', op.DependsOnOperationIds)).Append('\n');
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }
}
