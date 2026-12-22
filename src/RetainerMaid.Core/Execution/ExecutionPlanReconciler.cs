using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

/// <summary>
/// Universal content-based execution reconciler shared by Guided (manual) and Automated execution.
/// Compares current inventory contents against the planner's final desired contents (slot order
/// ignored, container contents enforced) and computes the minimal remaining MoveGraph.
/// </summary>
public static class ExecutionPlanReconciler
{
    public static Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int> ComputeDesiredQuantities(
        CharacterInventoryState baselineState,
        ReorganizationPlan plan)
    {
        ArgumentNullException.ThrowIfNull(baselineState);
        ArgumentNullException.ThrowIfNull(plan);

        var desired = new Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int>();

        if (plan.Layout.Placements.Count > 0)
        {
            foreach (var p in plan.Layout.Placements)
            {
                var key = (p.TargetContainerId, p.OriginalStack.ItemId, NormalizeIdentity(p.OriginalStack));
                desired[key] = desired.GetValueOrDefault(key) + p.PlannedQuantity;
            }
            return desired;
        }

        // Fallback when plan.Layout.Placements is empty (e.g., synthetic MoveGraph):
        // start from baselineState quantities and apply MoveGraph.Operations.
        foreach (var c in baselineState.Containers)
        {
            foreach (var item in c.Snapshot.Items)
            {
                var key = (c.Snapshot.ContainerId, item.ItemId, NormalizeIdentity(item));
                desired[key] = desired.GetValueOrDefault(key) + item.Quantity;
            }
        }

        foreach (var op in plan.MoveGraph.Operations)
        {
            if (string.Equals(op.SourceContainerId, op.DestinationContainerId, StringComparison.Ordinal))
            {
                continue;
            }

            var srcKey = (op.SourceContainerId, op.ItemId, op.IdentityKey);
            var dstKey = (op.DestinationContainerId, op.ItemId, op.IdentityKey);
            desired[srcKey] = Math.Max(0, desired.GetValueOrDefault(srcKey) - op.Quantity);
            desired[dstKey] = desired.GetValueOrDefault(dstKey) + op.Quantity;
        }

        return desired;
    }

    public static MoveGraph? BuildRemainingMoveGraph(
        CharacterInventoryState currentState,
        IReadOnlyDictionary<(string ContainerId, uint ItemId, string IdentityKey), int> desiredQuantities,
        IReadOnlySet<string> protectedSlotKeys,
        IMetadataService? metadataService,
        DateTimeOffset nowUtc,
        IReadOnlySet<(string ContainerId, uint ItemId, string IdentityKey)>? excludedContainerItems = null,
        IMoveGraphService? moveGraphService = null)
    {
        var (layout, moveGraph) = BuildStraightPath(
            currentState,
            desiredQuantities,
            protectedSlotKeys,
            metadataService,
            nowUtc,
            excludedContainerItems,
            moveGraphService);
        return layout is not null && layout.PhysicalMoveCount > 0 ? moveGraph : null;
    }

    /// <summary>
    /// Computes a minimal straight-path layout and MoveGraph directly from <paramref name="currentState"/>
    /// to <paramref name="desiredQuantities"/>. Items already in their target container are never moved;
    /// only net surplus stacks are routed directly to net deficit containers.
    /// </summary>
    public static (ProposedLayout? Layout, MoveGraph MoveGraph) BuildStraightPath(
        CharacterInventoryState currentState,
        IReadOnlyDictionary<(string ContainerId, uint ItemId, string IdentityKey), int> desiredQuantities,
        IReadOnlySet<string> protectedSlotKeys,
        IMetadataService? metadataService,
        DateTimeOffset nowUtc,
        IReadOnlySet<(string ContainerId, uint ItemId, string IdentityKey)>? excludedContainerItems = null,
        IMoveGraphService? moveGraphService = null)
    {
        ArgumentNullException.ThrowIfNull(currentState);
        ArgumentNullException.ThrowIfNull(desiredQuantities);
        ArgumentNullException.ThrowIfNull(protectedSlotKeys);

        if (desiredQuantities.Count == 0)
        {
            return (null, new MoveGraph { IsFeasible = true });
        }

        var movableContainerIds = currentState.Containers
            .Where(c => c.Snapshot.IsAvailable
                && c.Snapshot.Type is ContainerType.PlayerInventory
                    or ContainerType.Retainer
                    or ContainerType.Saddlebag
                    or ContainerType.PremiumSaddlebag
                    or ContainerType.ArmouryChest)
            .Select(c => c.Snapshot.ContainerId)
            .ToHashSet(StringComparer.Ordinal);

        var actualQuantities = new Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int>();
        foreach (var c in currentState.Containers)
        {
            if (!movableContainerIds.Contains(c.Snapshot.ContainerId))
            {
                continue;
            }

            foreach (var item in c.Snapshot.Items)
            {
                var key = (c.Snapshot.ContainerId, item.ItemId, NormalizeIdentity(item));
                actualQuantities[key] = actualQuantities.GetValueOrDefault(key) + item.Quantity;
            }
        }

        var deficitsByItem = new Dictionary<(uint ItemId, string IdentityKey), List<(string ContainerId, int Needed)>>();
        foreach (var kvp in desiredQuantities)
        {
            var (cid, itemId, idKey) = kvp.Key;
            if (!movableContainerIds.Contains(cid))
            {
                continue;
            }

            var actual = actualQuantities.GetValueOrDefault(kvp.Key);
            var deficit = kvp.Value - actual;
            if (deficit > 0)
            {
                var itemKey = (itemId, idKey);
                if (!deficitsByItem.TryGetValue(itemKey, out var list))
                {
                    list = [];
                    deficitsByItem[itemKey] = list;
                }
                list.Add((cid, deficit));
            }
        }

        var placements = new List<PlannedItemPlacement>();
        var surplusRemaining = new Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int>();
        foreach (var kvp in actualQuantities)
        {
            var surplus = kvp.Value - desiredQuantities.GetValueOrDefault(kvp.Key);
            if (surplus > 0)
            {
                surplusRemaining[kvp.Key] = surplus;
            }
        }

        var movedCount = 0;
        foreach (var c in currentState.Containers)
        {
            var cid = c.Snapshot.ContainerId;
            // Process larger stacks first so exact/large surplus quantities match deficits before smaller stacks
            // that should stay in place.
            foreach (var stack in c.Snapshot.Items.OrderByDescending(s => s.Quantity))
            {
                var idKey = NormalizeIdentity(stack);
                var containerItemKey = (cid, stack.ItemId, idKey);
                var slotKey = OwnershipAssessment.MakeSlotKey(cid, stack.SubContainerKey, stack.SlotIndex);
                var isProtected = protectedSlotKeys.Contains(slotKey);
                var isExcluded = excludedContainerItems is not null && excludedContainerItems.Contains(containerItemKey);

                var targetCid = cid;
                var moved = false;

                if (!isProtected
                    && !isExcluded
                    && movableContainerIds.Contains(cid)
                    && surplusRemaining.GetValueOrDefault(containerItemKey) >= stack.Quantity
                    && deficitsByItem.TryGetValue((stack.ItemId, idKey), out var deficits))
                {
                    // Prefer an exact deficit match first, then the smallest deficit >= stack.Quantity.
                    var matchIdx = deficits.FindIndex(d => d.Needed == stack.Quantity);
                    if (matchIdx < 0)
                    {
                        var bestNeeded = int.MaxValue;
                        for (var di = 0; di < deficits.Count; di++)
                        {
                            if (deficits[di].Needed >= stack.Quantity && deficits[di].Needed < bestNeeded)
                            {
                                bestNeeded = deficits[di].Needed;
                                matchIdx = di;
                            }
                        }
                    }

                    if (matchIdx >= 0)
                    {
                        var match = deficits[matchIdx];
                        targetCid = match.ContainerId;
                        moved = !string.Equals(targetCid, cid, StringComparison.Ordinal);
                        if (moved)
                        {
                            surplusRemaining[containerItemKey] -= stack.Quantity;
                            var remNeed = match.Needed - stack.Quantity;
                            if (remNeed > 0)
                            {
                                deficits[matchIdx] = (match.ContainerId, remNeed);
                            }
                            else
                            {
                                deficits.RemoveAt(matchIdx);
                            }
                            movedCount++;
                        }
                    }
                }

                placements.Add(new PlannedItemPlacement
                {
                    OriginalStack = stack,
                    SourceContainerId = cid,
                    TargetContainerId = targetCid,
                    PlannedQuantity = stack.Quantity,
                    ChangeKind = moved ? PlannedChangeKind.Moved : (isProtected ? PlannedChangeKind.Protected : PlannedChangeKind.Unchanged),
                    IsProtected = isProtected,
                    Reason = moved ? "Direct move from current inventory to planned container." : "Already in target container.",
                });
            }
        }

        var layout = new ProposedLayout
        {
            CharacterContentId = currentState.CharacterContentId,
            GeneratedAtUtc = nowUtc,
            Placements = placements,
            PhysicalMoveCount = movedCount,
        };

        if (movedCount == 0)
        {
            return (layout, new MoveGraph { IsFeasible = true });
        }

        var graph = (moveGraphService ?? new MoveGraphService()).BuildMoveGraph(currentState, layout, metadataService);
        return (layout, graph);
    }

    public static string NormalizeIdentity(ItemStack item)
        => string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
}
