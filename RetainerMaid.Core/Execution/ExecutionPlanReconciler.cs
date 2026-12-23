// planner reconciler.cs

using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

/// <summary>
/// Universal content-based execution reconciler shared by Guided (manual) and Automated execution.
/// Uses inventory-bounded de-clogging (with Saddlebag/PremiumSaddlebag spill) to free full destinations
/// while preserving strict per-stack quantity conservation.
/// </summary>
public static class ExecutionPlanReconciler
{
    private sealed class ContainerSlotState
    {
        public required string ContainerId { get; init; }
        public required ContainerType Type { get; init; }
        public required int Capacity { get; init; }
        public required int OccupiedSlots { get; set; }

        public int FreeSlots => Math.Max(0, Capacity - OccupiedSlots);
    }

    private sealed record StackRef(string ContainerId, ItemStack Stack, string SlotKey, bool IsProtected);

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

        var movableContainers = currentState.Containers
            .Where(c => c.Snapshot.IsAvailable
                && c.Snapshot.Type is ContainerType.PlayerInventory
                    or ContainerType.Retainer
                    or ContainerType.Saddlebag
                    or ContainerType.PremiumSaddlebag
                    or ContainerType.ArmouryChest)
            .GroupBy(c => c.Snapshot.ContainerId, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToDictionary(c => c.Snapshot.ContainerId, StringComparer.Ordinal);

        if (movableContainers.Count == 0)
        {
            return (null, new MoveGraph { IsFeasible = true });
        }

        var slots = new Dictionary<string, ContainerSlotState>(StringComparer.Ordinal);
        var workingStacksByContainer = new Dictionary<string, List<StackRef>>(StringComparer.Ordinal);
        var actualQuantities = new Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int>();

        foreach (var (cid, container) in movableContainers)
        {
            var snap = container.Snapshot;
            slots[cid] = new ContainerSlotState
            {
                ContainerId = cid,
                Type = snap.Type,
                Capacity = snap.Capacity,
                OccupiedSlots = snap.Items.Count,
            };

            var list = new List<StackRef>(snap.Items.Count);
            foreach (var item in snap.Items)
            {
                var slotKey = OwnershipAssessment.MakeSlotKey(cid, item.SubContainerKey, item.SlotIndex);
                var isProtected = protectedSlotKeys.Contains(slotKey);
                list.Add(new StackRef(cid, item, slotKey, isProtected));

                var key = (cid, item.ItemId, NormalizeIdentity(item));
                actualQuantities[key] = actualQuantities.GetValueOrDefault(key) + item.Quantity;
            }
            workingStacksByContainer[cid] = list;
        }

        var deficitsByItem = new Dictionary<(uint ItemId, string IdentityKey), List<(string ContainerId, int Needed)>>();
        foreach (var (key, desiredQty) in desiredQuantities)
        {
            var (cid, itemId, idKey) = key;
            if (!slots.ContainsKey(cid))
            {
                continue;
            }

            var deficit = desiredQty - actualQuantities.GetValueOrDefault(key);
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

        var surplusRemaining = new Dictionary<(string ContainerId, uint ItemId, string IdentityKey), int>();
        foreach (var (key, actualQty) in actualQuantities)
        {
            var surplus = actualQty - desiredQuantities.GetValueOrDefault(key);
            if (surplus > 0)
            {
                surplusRemaining[key] = surplus;
            }
        }

        var remainingStackQty = new Dictionary<StackRef, int>();
        var assignmentsByStack = new Dictionary<StackRef, Dictionary<string, int>>();
        var decloggedStacks = new HashSet<StackRef>();

        foreach (var (cid, list) in workingStacksByContainer)
        {
            foreach (var s in list)
            {
                remainingStackQty[s] = s.Stack.Quantity;
                assignmentsByStack[s] = new Dictionary<string, int>(StringComparer.Ordinal);
            }
        }

        var movedCount = 0;

        // Pass 1: Direct deficit moves with inventory/saddlebag de-clogging when needed.
        var orderedSources = workingStacksByContainer
            .SelectMany(kvp => kvp.Value.Select(s => (ContainerId: kvp.Key, Ref: s)))
            .OrderByDescending(x => x.Ref.Stack.Quantity)
            .ToList();

        foreach (var (cid, sRef) in orderedSources)
        {
            var remQty = remainingStackQty[sRef];
            if (remQty <= 0 || sRef.IsProtected || decloggedStacks.Contains(sRef))
            {
                continue;
            }

            var idKey = NormalizeIdentity(sRef.Stack);
            var itemKey = (sRef.Stack.ItemId, idKey);
            var containerItemKey = (cid, sRef.Stack.ItemId, idKey);
            if (excludedContainerItems is not null && excludedContainerItems.Contains(containerItemKey))
            {
                continue;
            }

            var surplus = surplusRemaining.GetValueOrDefault(containerItemKey);
            var transferable = Math.Min(remQty, surplus);
            if (transferable <= 0 || !deficitsByItem.TryGetValue(itemKey, out var deficits) || deficits.Count == 0)
            {
                continue;
            }

            var matchIdx = SelectBestDeficitIndex(deficits, transferable);
            if (matchIdx < 0)
            {
                continue;
            }

            var match = deficits[matchIdx];
            var targetCid = match.ContainerId;
            if (string.Equals(targetCid, cid, StringComparison.Ordinal))
            {
                continue;
            }

            var dstSlot = slots[targetCid];
            var maxStack = ResolveMaxStackSize(metadataService, sRef.Stack.ItemId);
            var moveQty = Math.Min(transferable, match.Needed);
            var neededSlots = EstimateSlotsForQuantity(moveQty, maxStack);

            if (dstSlot.FreeSlots < neededSlots)
            {
                var slotsToFree = neededSlots - dstSlot.FreeSlots;
                DeclogContainerRecursive(
                    blockedCid: targetCid,
                    slotsToFree: slotsToFree,
                    slots: slots,
                    workingStacksByContainer: workingStacksByContainer,
                    remainingStackQty: remainingStackQty,
                    assignmentsByStack: assignmentsByStack,
                    decloggedStacks: decloggedStacks,
                    excludedContainerItems: excludedContainerItems,
                    desiredQuantities: desiredQuantities,
                    ref movedCount,
                    visited: new HashSet<string>(StringComparer.Ordinal),
                    depth: 0);
            }

            if (dstSlot.FreeSlots < neededSlots)
            {
                continue;
            }

            var freesSourceSlot = moveQty == remQty;
            remainingStackQty[sRef] = remQty - moveQty;
            surplusRemaining[containerItemKey] -= moveQty;
            UpdateDeficitList(deficits, matchIdx, match.Needed - moveQty);

            dstSlot.OccupiedSlots += neededSlots;
            if (freesSourceSlot)
            {
                slots[cid].OccupiedSlots = Math.Max(0, slots[cid].OccupiedSlots - 1);
            }

            var stackTargets = assignmentsByStack[sRef];
            stackTargets[targetCid] = stackTargets.GetValueOrDefault(targetCid) + moveQty;
            movedCount++;
        }

        // Materialize placements with strict per-stack quantity conservation.
        var placements = new List<PlannedItemPlacement>();
        foreach (var (cid, list) in workingStacksByContainer)
        {
            foreach (var sRef in list)
            {
                var originalQty = sRef.Stack.Quantity;
                var stackTargets = assignmentsByStack[sRef];

                // Ensure any prior direct assignment on a declogged stack is dropped (already handled by guard,
                // but enforce strictly here).
                var entries = stackTargets
                    .Where(kvp => kvp.Value > 0)
                    .Select(kvp => (TargetCid: kvp.Key, Qty: kvp.Value))
                    .ToList();

                var assignedSum = entries.Sum(e => e.Qty);
                if (assignedSum > originalQty && assignedSum > 0)
                {
                    var scale = (double)originalQty / assignedSum;
                    var running = 0;
                    for (var i = 0; i < entries.Count; i++)
                    {
                        var clamped = (i == entries.Count - 1)
                            ? Math.Max(0, originalQty - running)
                            : (int)Math.Floor(entries[i].Qty * scale);
                        running += clamped;
                        entries[i] = (entries[i].TargetCid, clamped);
                    }
                    assignedSum = entries.Sum(e => e.Qty);
                }

                foreach (var (targetCid, qty) in entries)
                {
                    if (qty <= 0)
                    {
                        continue;
                    }

                    var isSame = string.Equals(targetCid, cid, StringComparison.Ordinal);
                    placements.Add(new PlannedItemPlacement
                    {
                        OriginalStack = sRef.Stack,
                        SourceContainerId = cid,
                        TargetContainerId = targetCid,
                        PlannedQuantity = qty,
                        ChangeKind = isSame
                            ? (sRef.IsProtected ? PlannedChangeKind.Protected : PlannedChangeKind.Unchanged)
                            : PlannedChangeKind.Moved,
                        IsProtected = sRef.IsProtected,
                        Reason = isSame
                            ? "Kept in container."
                            : decloggedStacks.Contains(sRef)
                                ? "Declogged to free destination slots."
                                : "Routed to planned container.",
                    });
                }

                var remainder = originalQty - assignedSum;
                if (remainder > 0)
                {
                    placements.Add(new PlannedItemPlacement
                    {
                        OriginalStack = sRef.Stack,
                        SourceContainerId = cid,
                        TargetContainerId = cid,
                        PlannedQuantity = remainder,
                        ChangeKind = sRef.IsProtected ? PlannedChangeKind.Protected : PlannedChangeKind.Unchanged,
                        IsProtected = sRef.IsProtected,
                        Reason = assignedSum > 0
                            ? "Remainder kept in source container after split."
                            : "Already in container or deferred pending free slots.",
                    });
                }
            }
        }

        var frozenPlacements = placements.ToList();
        var layout = new ProposedLayout
        {
            CharacterContentId = currentState.CharacterContentId,
            GeneratedAtUtc = nowUtc,
            Placements = frozenPlacements,
            PhysicalMoveCount = movedCount,
        };

        if (movedCount == 0)
        {
            return (layout, new MoveGraph { IsFeasible = true });
        }

        var graph = (moveGraphService ?? new MoveGraphService()).BuildMoveGraph(currentState, layout, metadataService);

        // Guard against MoveGraphService mutating or duplicating layout.Placements in-place.
        layout = new ProposedLayout
        {
            CharacterContentId = currentState.CharacterContentId,
            GeneratedAtUtc = nowUtc,
            Placements = frozenPlacements,
            PhysicalMoveCount = movedCount,
        };

        return (layout, graph);
    }

    private const int MaxDeclogDepth = 6;

    /// <summary>
    /// Frees slots in <paramref name="blockedCid"/> recursively: when no sink has a free slot,
    /// the sink itself is declogged first. Every step accounts for real slot capacity and
    /// preserves per-stack quantities.
    /// </summary>
    private static bool DeclogContainerRecursive(
        string blockedCid,
        int slotsToFree,
        Dictionary<string, ContainerSlotState> slots,
        Dictionary<string, List<StackRef>> workingStacksByContainer,
        Dictionary<StackRef, int> remainingStackQty,
        Dictionary<StackRef, Dictionary<string, int>> assignmentsByStack,
        HashSet<StackRef> decloggedStacks,
        IReadOnlySet<(string ContainerId, uint ItemId, string IdentityKey)>? excludedContainerItems,
        IReadOnlyDictionary<(string ContainerId, uint ItemId, string IdentityKey), int> desiredQuantities,
        ref int movedCount,
        HashSet<string> visited,
        int depth)
    {
        if (depth > MaxDeclogDepth
            || !slots.TryGetValue(blockedCid, out var blockedSlot)
            || !workingStacksByContainer.TryGetValue(blockedCid, out var candidates))
        {
            return false;
        }

        if (blockedSlot.FreeSlots >= slotsToFree)
        {
            return true;
        }

        visited.Add(blockedCid);

        var orderedCandidates = candidates
            .Where(s => !s.IsProtected
                && remainingStackQty.GetValueOrDefault(s) > 0
                && assignmentsByStack[s].Values.Sum() == 0)
            .Where(s =>
            {
                var idKey = NormalizeIdentity(s.Stack);
                var itemKey = (blockedCid, s.Stack.ItemId, idKey);
                if (excludedContainerItems is not null && excludedContainerItems.Contains(itemKey))
                {
                    return false;
                }
                return desiredQuantities.GetValueOrDefault(itemKey) == 0;
            })
            .OrderBy(s => remainingStackQty[s])
            .ToList();

        foreach (var s in orderedCandidates)
        {
            if (blockedSlot.FreeSlots >= slotsToFree)
            {
                break;
            }

            var qty = remainingStackQty[s];
            if (qty <= 0)
            {
                continue;
            }

            var sinks = slots.Values
                .Where(t => !string.Equals(t.ContainerId, blockedCid, StringComparison.Ordinal)
                    && !visited.Contains(t.ContainerId)
                    && t.Type is ContainerType.PlayerInventory
                        or ContainerType.Saddlebag
                        or ContainerType.PremiumSaddlebag
                        or ContainerType.Retainer)
                .OrderBy(t => t.Type switch
                {
                    ContainerType.PlayerInventory => 0,
                    ContainerType.Saddlebag => 1,
                    ContainerType.PremiumSaddlebag => 2,
                    ContainerType.Retainer => 3,
                    _ => 9,
                })
                .ThenByDescending(t => t.FreeSlots)
                .ToList();

            ContainerSlotState? chosen = null;
            foreach (var sink in sinks)
            {
                if (sink.FreeSlots <= 0)
                {
                    var freed = DeclogContainerRecursive(
                        blockedCid: sink.ContainerId,
                        slotsToFree: 1,
                        slots: slots,
                        workingStacksByContainer: workingStacksByContainer,
                        remainingStackQty: remainingStackQty,
                        assignmentsByStack: assignmentsByStack,
                        decloggedStacks: decloggedStacks,
                        excludedContainerItems: excludedContainerItems,
                        desiredQuantities: desiredQuantities,
                        ref movedCount,
                        visited: new HashSet<string>(visited, StringComparer.Ordinal),
                        depth: depth + 1);
                    if (!freed || sink.FreeSlots <= 0)
                    {
                        continue;
                    }
                }

                chosen = sink;
                break;
            }

            if (chosen is null)
            {
                continue;
            }

            remainingStackQty[s] = 0;
            chosen.OccupiedSlots += 1;
            blockedSlot.OccupiedSlots = Math.Max(0, blockedSlot.OccupiedSlots - 1);

            assignmentsByStack[s].Clear();
            assignmentsByStack[s][chosen.ContainerId] = qty;
            decloggedStacks.Add(s);
            movedCount++;
        }

        return blockedSlot.FreeSlots >= slotsToFree;
    }

    public static string NormalizeIdentity(ItemStack item)
        => string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;

    private static int SelectBestDeficitIndex(List<(string ContainerId, int Needed)> deficits, int transferableQty)
    {
        var exactIdx = deficits.FindIndex(d => d.Needed == transferableQty);
        if (exactIdx >= 0)
        {
            return exactIdx;
        }

        var bestIdx = -1;
        var bestNeeded = int.MaxValue;
        for (var i = 0; i < deficits.Count; i++)
        {
            var needed = deficits[i].Needed;
            if (needed >= transferableQty && needed < bestNeeded)
            {
                bestNeeded = needed;
                bestIdx = i;
            }
        }

        if (bestIdx >= 0)
        {
            return bestIdx;
        }

        var maxNeeded = 0;
        for (var i = 0; i < deficits.Count; i++)
        {
            if (deficits[i].Needed > maxNeeded)
            {
                maxNeeded = deficits[i].Needed;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private static void UpdateDeficitList(List<(string ContainerId, int Needed)> deficits, int index, int remainingNeeded)
    {
        if (remainingNeeded > 0)
        {
            deficits[index] = (deficits[index].ContainerId, remainingNeeded);
        }
        else
        {
            deficits.RemoveAt(index);
        }
    }

    private static int EstimateSlotsForQuantity(int quantity, int maxStackSize)
    {
        if (quantity <= 0)
        {
            return 0;
        }
        var cap = Math.Max(1, maxStackSize);
        return (quantity + cap - 1) / cap;
    }

    private static int ResolveMaxStackSize(IMetadataService? metadataService, uint itemId)
    {
        if (metadataService is null)
        {
            return 999;
        }

        var method = metadataService.GetType().GetMethod("GetMaxStackSize", [typeof(uint)]);
        if (method?.Invoke(metadataService, [itemId]) is int size && size > 0)
        {
            return size;
        }

        return 999;
    }
}