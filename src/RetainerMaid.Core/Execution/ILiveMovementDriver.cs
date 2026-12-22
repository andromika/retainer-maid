using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Execution;

public sealed class ExecutionPreconditionResult
{
    public bool CanExecute => BlockingReasons.Count == 0;
    public IReadOnlyList<string> BlockingReasons { get; init; } = [];
}

public sealed class MovementCommand
{
    public required string SourceContainerId { get; init; }
    public required string SourceSubContainerKey { get; init; }
    public required int SourceSlotIndex { get; init; }
    public required string DestinationContainerId { get; init; }
    public required string DestinationSubContainerKey { get; init; }
    public required int DestinationSlotIndex { get; init; }
    public required uint ExpectedItemId { get; init; }
    public required string ExpectedIdentityKey { get; init; }
    public required int ExpectedQuantity { get; init; }
    public bool IsMerge { get; init; }
}

public enum RetainerNavigationStatus
{
    Ready = 0,
    InProgress = 1,
    Blocked = 2,
}

public sealed record RetainerNavigationResult(RetainerNavigationStatus Status, string Message);

/// <summary>
/// Isolated interface for live in-game inventory checks, retainer bell navigation, and movement issuance.
/// </summary>
public interface ILiveMovementDriver
{
    ExecutionPreconditionResult CheckPreconditions();
    ulong? GetActiveRetainerId();
    RetainerNavigationResult EnsureRetainerOpen(ulong retainerId, DateTimeOffset nowUtc);
    RetainerNavigationResult EnsureContainerWindowOpen(string containerId, DateTimeOffset nowUtc);
    ContainerSnapshot? ReadLiveContainer(string containerId, DateTimeOffset nowUtc);
    MovementCommand? ResolveLiveSlotMove(
        ExecutionJournalEntry entry,
        ContainerSnapshot liveSource,
        ContainerSnapshot liveDest,
        int maxStackSize);
    bool TryIssueMove(MovementCommand command, out string? errorMessage);
    bool TrySortContainer(string containerId, out string? errorMessage);
    bool HasPendingServerOperations() => false;
}
