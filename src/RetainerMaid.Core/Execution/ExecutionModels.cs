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
