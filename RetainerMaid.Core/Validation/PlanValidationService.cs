using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Validation;

public interface IPlanValidationService
{
    PlanValidationResult Validate(
        CharacterInventoryState state,
        ProposedLayout layout,
        MoveGraph moveGraph,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IMetadataService? metadataService = null);
}

public sealed class PlanValidationService : IPlanValidationService
{
    public PlanValidationResult Validate(
        CharacterInventoryState state,
        ProposedLayout layout,
        MoveGraph moveGraph,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IMetadataService? metadataService = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(layout);
        ArgumentNullException.ThrowIfNull(moveGraph);
        ArgumentNullException.ThrowIfNull(dispositions);

        var errors = new List<string>();
        var warnings = new List<string>(layout.Warnings);

        var containersById = state.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c, StringComparer.Ordinal);

        if (!moveGraph.IsFeasible)
        {
            errors.Add(moveGraph.InfeasibilityReason ?? "MoveGraph reported infeasible execution plan.");
        }

        // 1. Validate placements & user-protected items. System safety classifications
        // are not movement locks; only explicit user protection blocks movement.
        var userProtectedSourceKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var placement in layout.Placements)
        {
            var sourceKey = OwnershipAssessment.MakeSlotKey(
                placement.OriginalStack.ContainerId,
                placement.OriginalStack.SubContainerKey,
                placement.OriginalStack.SlotIndex);
            if (placement.IsProtected)
            {
                userProtectedSourceKeys.Add(sourceKey);
                if (!string.Equals(placement.SourceContainerId, placement.TargetContainerId, StringComparison.Ordinal))
                {
                    errors.Add($"Protected item #{placement.OriginalStack.ItemId} cannot be moved from '{placement.SourceContainerId}' to '{placement.TargetContainerId}'.");
                }
            }
        }

        // 2. Validate operations against user-protected items, container availability, and mutability
        var touchedContainers = new HashSet<string>(StringComparer.Ordinal);
        foreach (var op in moveGraph.Operations)
        {
            touchedContainers.Add(op.SourceContainerId);
            touchedContainers.Add(op.DestinationContainerId);

            if (op.Kind != MoveOperationKind.DepositFromPlayer && op.SourceSlotIndex >= 0)
            {
                var slotKey = OwnershipAssessment.MakeSlotKey(op.SourceContainerId, op.SourceSubContainerKey, op.SourceSlotIndex);
                if (userProtectedSourceKeys.Contains(slotKey))
                {
                    var isIntraArmourySort = string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal)
                        && containersById.TryGetValue(op.SourceContainerId, out var srcEntry)
                        && srcEntry.Snapshot.Type == ContainerType.ArmouryChest;
                    if (!isIntraArmourySort)
                    {
                        errors.Add($"Operation {op.OperationId} attempts to move protected item #{op.ItemId} from {slotKey}.");
                    }
                }
            }

            ValidateContainerForOp(op.OperationId, op.SourceContainerId, "source", containersById, errors);
            ValidateContainerForOp(op.OperationId, op.DestinationContainerId, "destination", containersById, errors);
        }

        // 3. Validate DAG dependencies & acyclicity
        ValidateDag(moveGraph.Operations, errors);

        // 4. Validate layout container capacities and player inventory 2-bag vacant reserve
        foreach (var summary in layout.Containers)
        {
            if (summary.Capacity > 0 && summary.PlannedOccupiedSlots > summary.Capacity)
            {
                errors.Add($"Container '{summary.DisplayName}' exceeds capacity ({summary.PlannedOccupiedSlots}/{summary.Capacity}).");
            }

            if (summary.Type == ContainerType.PlayerInventory && summary.Capacity >= PlayerInventoryPolicy.MinimumVacantSlots)
            {
                var maxRegularSlots = summary.Capacity - PlayerInventoryPolicy.MinimumVacantSlots;
                var nonSaleOccupied = layout.Placements.Count(p =>
                    string.Equals(p.TargetContainerId, summary.ContainerId, StringComparison.Ordinal)
                    && p.ConsolidateIntoSlotKey is null
                    && !PlayerInventoryPolicy.IsImmediateSalePlacement(p));
                if (nonSaleOccupied > maxRegularSlots)
                {
                    errors.Add(
                        $"Player Inventory must keep at least {PlayerInventoryPolicy.MinimumVacantBags} full inventories ({PlayerInventoryPolicy.MinimumVacantSlots} slots) vacant for staging and immediate-sale items ({nonSaleOccupied}/{maxRegularSlots} regular slots used).");
                }
            }
        }

        // 5. Simulate intermediate slot counts and unique-item constraints when MoveGraph is feasible
        if (moveGraph.IsFeasible)
        {
            var occupied = state.Containers.ToDictionary(
                c => c.Snapshot.ContainerId,
                c => c.Snapshot.Items.Count,
                StringComparer.Ordinal);

            string GetUniqueScope(string containerId)
                => containersById.TryGetValue(containerId, out var e)
                   && e.Snapshot.Type is ContainerType.PlayerInventory or ContainerType.ArmouryChest or ContainerType.Equipped
                    ? "scope:player"
                    : containerId;

            var uniqueInScope = new Dictionary<string, HashSet<uint>>(StringComparer.Ordinal);
            if (metadataService is not null)
            {
                foreach (var c in state.Containers)
                {
                    var scope = GetUniqueScope(c.Snapshot.ContainerId);
                    if (!uniqueInScope.TryGetValue(scope, out var set))
                    {
                        set = new HashSet<uint>();
                        uniqueInScope[scope] = set;
                    }

                    foreach (var item in c.Snapshot.Items)
                    {
                        if (metadataService.GetItemMetadata(item.ItemId)?.IsUnique == true)
                        {
                            set.Add(item.ItemId);
                        }
                    }
                }
            }

            foreach (var op in moveGraph.Operations)
            {
                if (op.Kind == MoveOperationKind.ConsolidateMerge)
                {
                    occupied[op.SourceContainerId] = Math.Max(0, occupied.GetValueOrDefault(op.SourceContainerId) - 1);
                    continue;
                }

                occupied[op.SourceContainerId] = occupied.GetValueOrDefault(op.SourceContainerId) - 1;
                occupied[op.DestinationContainerId] = occupied.GetValueOrDefault(op.DestinationContainerId) + 1;

                if (occupied[op.SourceContainerId] < 0)
                {
                    errors.Add($"Operation {op.OperationId} underflows source container '{op.SourceContainerId}'.");
                }

                if (containersById.TryGetValue(op.DestinationContainerId, out var dstEntry)
                    && dstEntry.Snapshot.Capacity > 0
                    && occupied[op.DestinationContainerId] > dstEntry.Snapshot.Capacity)
                {
                    errors.Add($"Operation {op.OperationId} exceeds capacity of '{dstEntry.Snapshot.DisplayName}' ({occupied[op.DestinationContainerId]}/{dstEntry.Snapshot.Capacity}).");
                }

                if (metadataService?.GetItemMetadata(op.ItemId)?.IsUnique == true)
                {
                    var srcScope = GetUniqueScope(op.SourceContainerId);
                    var dstScope = GetUniqueScope(op.DestinationContainerId);
                    if (!string.Equals(srcScope, dstScope, StringComparison.Ordinal))
                    {
                        if (uniqueInScope.TryGetValue(dstScope, out var dstSet) && dstSet.Contains(op.ItemId))
                        {
                            var dstName = containersById.TryGetValue(op.DestinationContainerId, out var de)
                                ? de.Snapshot.DisplayName
                                : op.DestinationContainerId;
                            errors.Add($"Operation {op.OperationId} would place duplicate unique item #{op.ItemId} into '{dstName}'.");
                        }
                        else
                        {
                            if (uniqueInScope.TryGetValue(srcScope, out var srcSet))
                            {
                                srcSet.Remove(op.ItemId);
                            }
                            if (!uniqueInScope.TryGetValue(dstScope, out var targetSet))
                            {
                                targetSet = new HashSet<uint>();
                                uniqueInScope[dstScope] = targetSet;
                            }
                            targetSet.Add(op.ItemId);
                        }
                    }
                }
            }
        }

        // 6. Quantity conservation across movable original inventory vs planned layout
        var movableContainerIds = state.Containers
            .Where(c => c.Snapshot.IsAvailable
                && c.Snapshot.Type is ContainerType.PlayerInventory
                    or ContainerType.Retainer
                    or ContainerType.Saddlebag
                    or ContainerType.PremiumSaddlebag
                    or ContainerType.ArmouryChest)
            .Select(c => c.Snapshot.ContainerId)
            .ToHashSet(StringComparer.Ordinal);

        var originalQtyByKey = state.Containers
            .Where(c => movableContainerIds.Contains(c.Snapshot.ContainerId))
            .SelectMany(c => c.Snapshot.Items)
            .GroupBy(i => string.IsNullOrEmpty(i.IdentityKey) ? $"item:{i.ItemId}:{(i.IsHq ? 1 : 0)}" : i.IdentityKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity), StringComparer.Ordinal);

        var plannedQtyByKey = layout.Placements
            .Where(p => movableContainerIds.Contains(p.SourceContainerId))
            .GroupBy(p => string.IsNullOrEmpty(p.OriginalStack.IdentityKey) ? $"item:{p.OriginalStack.ItemId}:{(p.OriginalStack.IsHq ? 1 : 0)}" : p.OriginalStack.IdentityKey, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Sum(x => x.PlannedQuantity), StringComparer.Ordinal);

        var allKeys = new HashSet<string>(originalQtyByKey.Keys, StringComparer.Ordinal);
        allKeys.UnionWith(plannedQtyByKey.Keys);

        var mismatches = allKeys
            .Where(k => originalQtyByKey.GetValueOrDefault(k) != plannedQtyByKey.GetValueOrDefault(k))
            .ToList();

        if (mismatches.Count > 0)
        {
            var sample = string.Join(", ", mismatches.Take(5).Select(k =>
                $"{k} (orig={originalQtyByKey.GetValueOrDefault(k)}, planned={plannedQtyByKey.GetValueOrDefault(k)})"));
            errors.Add($"Quantity conservation check failed between original inventory and proposed layout: {sample}.");
        }

        // 7. Freshness warnings for touched containers
        foreach (var id in touchedContainers)
        {
            if (containersById.TryGetValue(id, out var entry)
                && entry.Freshness is SnapshotFreshness.Cached or SnapshotFreshness.Stale)
            {
                warnings.Add($"Container '{entry.Snapshot.DisplayName}' is {entry.Freshness}; live verification is required before execution.");
            }
        }

        return new PlanValidationResult
        {
            Errors = errors,
            Warnings = warnings.Distinct(StringComparer.Ordinal).ToList(),
        };
    }

    private static void ValidateContainerForOp(
        string opId,
        string containerId,
        string role,
        Dictionary<string, ContainerStateEntry> containersById,
        List<string> errors)
    {
        if (!containersById.TryGetValue(containerId, out var entry))
        {
            errors.Add($"Operation {opId} references unknown {role} container '{containerId}'.");
            return;
        }

        var snap = entry.Snapshot;
        if (!snap.IsAvailable)
        {
            errors.Add($"Operation {opId} targets unavailable {role} container '{snap.DisplayName}'.");
        }

        var isMovableType = snap.Type is ContainerType.PlayerInventory
            or ContainerType.Saddlebag
            or ContainerType.PremiumSaddlebag
            or ContainerType.Retainer
            or ContainerType.ArmouryChest;

        if (!isMovableType)
        {
            errors.Add($"Operation {opId} targets non-movable {role} container '{snap.DisplayName}' ({snap.Type}).");
        }
    }

    private static void ValidateDag(IReadOnlyList<MoveOperation> operations, List<string> errors)
    {
        var byId = new Dictionary<string, MoveOperation>(operations.Count, StringComparer.Ordinal);
        foreach (var op in operations)
        {
            if (!byId.TryAdd(op.OperationId, op))
            {
                errors.Add($"Duplicate OperationId '{op.OperationId}' in MoveGraph.");
            }
        }

        var inDegree = operations.ToDictionary(o => o.OperationId, _ => 0, StringComparer.Ordinal);
        var dependents = operations.ToDictionary(o => o.OperationId, _ => new List<string>(), StringComparer.Ordinal);

        foreach (var op in operations)
        {
            foreach (var depId in op.DependsOnOperationIds)
            {
                if (!byId.ContainsKey(depId))
                {
                    errors.Add($"Operation {op.OperationId} depends on missing operation '{depId}'.");
                    continue;
                }

                inDegree[op.OperationId]++;
                dependents[depId].Add(op.OperationId);
            }
        }

        var queue = new Queue<string>(inDegree.Where(kvp => kvp.Value == 0).Select(kvp => kvp.Key));
        var visited = 0;

        while (queue.Count > 0)
        {
            var current = queue.Dequeue();
            visited++;
            foreach (var next in dependents[current])
            {
                inDegree[next]--;
                if (inDegree[next] == 0)
                {
                    queue.Enqueue(next);
                }
            }
        }

        if (visited != byId.Count)
        {
            errors.Add("MoveGraph contains a dependency cycle.");
        }
    }
}