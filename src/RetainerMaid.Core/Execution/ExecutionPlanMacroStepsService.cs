using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

public enum ExecutionMacroActionKind
{
    Consolidate = 0,
    Deposit = 1,
    Grab = 2,
}

public sealed record ExecutionMacroActionPhase(
    ExecutionMacroActionKind Kind,
    int ItemCount);

public sealed class ExecutionMacroStep
{
    public required int StepNumber { get; init; }
    public required string ContainerId { get; init; }
    public required string ContainerName { get; init; }
    public required ContainerType ContainerType { get; init; }
    public required int FirstWaveIndex { get; init; }
    public required int LastWaveIndex { get; init; }
    public required int GrabCount { get; init; }
    public required int DepositCount { get; init; }
    public required int ConsolidateCount { get; init; }
    public required int TotalOperations { get; init; }
    public required bool IncludesGcTurnIn { get; init; }
    public required bool IncludesTemporaryParking { get; init; }
    public required string Summary { get; init; }
    public IReadOnlyList<ExecutionMacroActionPhase> ActionPhases { get; init; } = [];
    public IReadOnlyList<MoveOperation> Operations { get; init; } = [];
}

/// <summary>
/// Aggregates low-level <see cref="MoveOperation"/> sequences into ordered per-inventory
/// macro steps (e.g. visit Retainer A: deposit 4 items, grab 2 items -> visit Retainer B: ...).
/// </summary>
public static class ExecutionPlanMacroStepsService
{
    public static IReadOnlyList<ExecutionMacroStep> BuildSteps(
        CharacterInventoryState state,
        MoveGraph moveGraph)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(moveGraph);

        if (moveGraph.Operations.Count == 0)
        {
            return [];
        }

        var containersById = state.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);

        var playerId = state.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(s => s.Type == ContainerType.PlayerInventory)
            ?.ContainerId ?? "player:inventory";

        var steps = new List<ExecutionMacroStep>();

        string? currentGroupKey = null;
        string? currentContainerId = null;
        var currentContainerIds = new HashSet<string>(StringComparer.Ordinal);
        var currentOps = new List<MoveOperation>();
        var currentPhases = new List<(ExecutionMacroActionKind Kind, int Count)>();
        var grabCount = 0;
        var depositCount = 0;
        var consolidateCount = 0;
        var includesGc = false;
        var includesParking = false;

        string GetStopGroupKey(string containerId)
        {
            if (containersById.TryGetValue(containerId, out var snap)
                && snap.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
            {
                return "saddlebag:shared";
            }

            return containerId;
        }

        void FlushCurrentStep()
        {
            if (currentContainerId is null || currentOps.Count == 0)
            {
                return;
            }

            containersById.TryGetValue(currentContainerId, out var snap);
            var isCombinedSaddlebag = string.Equals(currentGroupKey, "saddlebag:shared", StringComparison.Ordinal)
                && currentContainerIds.Count > 1;
            var containerName = isCombinedSaddlebag
                ? "Chocobo Saddlebag (Regular + Premium)"
                : snap?.DisplayName ?? currentContainerId;
            var containerType = isCombinedSaddlebag
                ? ContainerType.Saddlebag
                : snap?.Type ?? ContainerType.Retainer;
            var phases = currentPhases
                .Select(p => new ExecutionMacroActionPhase(p.Kind, p.Count))
                .ToList();

            var firstWave = currentOps[0].WaveIndex;
            var lastWave = currentOps[^1].WaveIndex;

            steps.Add(new ExecutionMacroStep
            {
                StepNumber = steps.Count + 1,
                ContainerId = isCombinedSaddlebag ? "saddlebag:shared" : currentContainerId,
                ContainerName = containerName,
                ContainerType = containerType,
                FirstWaveIndex = firstWave,
                LastWaveIndex = lastWave,
                GrabCount = grabCount,
                DepositCount = depositCount,
                ConsolidateCount = consolidateCount,
                TotalOperations = currentOps.Count,
                IncludesGcTurnIn = includesGc,
                IncludesTemporaryParking = includesParking,
                Summary = FormatSummary(containerType, containerName, phases),
                ActionPhases = phases,
                Operations = currentOps.ToList(),
            });

            currentGroupKey = null;
            currentContainerId = null;
            currentContainerIds.Clear();
            currentOps.Clear();
            currentPhases.Clear();
            grabCount = 0;
            depositCount = 0;
            consolidateCount = 0;
            includesGc = false;
            includesParking = false;
        }

        foreach (var op in moveGraph.Operations)
        {
            var (stopContainerId, actionKind) = ClassifyOperation(op, playerId);
            var groupKey = GetStopGroupKey(stopContainerId);

            if (currentGroupKey is not null
                && !string.Equals(currentGroupKey, groupKey, StringComparison.Ordinal))
            {
                FlushCurrentStep();
            }

            currentGroupKey = groupKey;
            currentContainerId ??= stopContainerId;
            currentContainerIds.Add(stopContainerId);
            currentOps.Add(op);

            switch (actionKind)
            {
                case ExecutionMacroActionKind.Grab:
                    grabCount++;
                    break;
                case ExecutionMacroActionKind.Deposit:
                    depositCount++;
                    break;
                case ExecutionMacroActionKind.Consolidate:
                    consolidateCount++;
                    break;
            }

            if (currentPhases.Count > 0 && currentPhases[^1].Kind == actionKind)
            {
                var last = currentPhases[^1];
                currentPhases[^1] = (last.Kind, last.Count + 1);
            }
            else
            {
                currentPhases.Add((actionKind, 1));
            }

            if (!string.IsNullOrWhiteSpace(op.Reason))
            {
                if (op.Reason.Contains("GC turn-in", StringComparison.OrdinalIgnoreCase)
                    || op.Reason.Contains("Grand Company", StringComparison.OrdinalIgnoreCase))
                {
                    includesGc = true;
                }

                if (op.Reason.Contains("temporary parking", StringComparison.OrdinalIgnoreCase)
                    || op.Reason.Contains("temporarily parked", StringComparison.OrdinalIgnoreCase)
                    || op.Reason.Contains("park in emptiest retainer", StringComparison.OrdinalIgnoreCase)
                    || op.Reason.Contains("Cycle break", StringComparison.OrdinalIgnoreCase))
                {
                    includesParking = true;
                }
            }
        }

        FlushCurrentStep();
        return steps;
    }

    private static (string StopContainerId, ExecutionMacroActionKind ActionKind) ClassifyOperation(
        MoveOperation op,
        string playerId)
    {
        if (string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal))
        {
            return (op.SourceContainerId, ExecutionMacroActionKind.Consolidate);
        }

        if (string.Equals(op.SourceContainerId, playerId, StringComparison.Ordinal))
        {
            return (op.DestinationContainerId, ExecutionMacroActionKind.Deposit);
        }

        if (string.Equals(op.DestinationContainerId, playerId, StringComparison.Ordinal))
        {
            return (op.SourceContainerId, ExecutionMacroActionKind.Grab);
        }

        return (op.SourceContainerId, ExecutionMacroActionKind.Grab);
    }

    private static string FormatSummary(
        ContainerType containerType,
        string containerName,
        IReadOnlyList<ExecutionMacroActionPhase> phases)
    {
        var prefix = containerType switch
        {
            ContainerType.Retainer => $"Go to {containerName}",
            ContainerType.PlayerInventory => $"In {containerName}",
            _ => $"Open {containerName}",
        };

        var parts = phases.Select(p => p.Kind switch
        {
            ExecutionMacroActionKind.Grab => $"grab {FormatCount(p.ItemCount, "item", "items")}",
            ExecutionMacroActionKind.Deposit => $"deposit {FormatCount(p.ItemCount, "item", "items")}",
            ExecutionMacroActionKind.Consolidate => $"merge {FormatCount(p.ItemCount, "stack", "stacks")}",
            _ => $"{p.ItemCount} op(s)",
        });

        return $"{prefix}: {string.Join(", then ", parts)}";
    }

    private static string FormatCount(int count, string singular, string plural)
        => count == 1 ? $"1 {singular}" : $"{count} {plural}";
}
