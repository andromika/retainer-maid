using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using CoreContainerType = RetainerMaid.Core.Inventory.ContainerType;

namespace RetainerMaid.Core.ExecutionPlanner;

public sealed class BridgedExecutionPlanResult
{
    public required ExecutionPlan ExecutionPlan { get; init; }
    public required ProposedLayout EffectiveLayout { get; init; }
    public required MoveGraph MoveGraph { get; init; }
}

/// <summary>
/// Bridges CharacterInventoryState + ReorganizationPlan (from Organizer) into the new
/// deadlock-free ExecutionPlanner (DeterministicPlanSolver) and projects the resulting
/// ExecutionPlan back into MoveGraph + ProposedLayout for the plugin UI and execution views.
/// </summary>
public static class ExecutionPlannerBridge
{
    private const int DefaultSaddlebagTabCapacity = 35;

    public static BridgedExecutionPlanResult BuildPlan(
        CharacterInventoryState state,
        ReorganizationPlan plannerPlan,
        IMetadataService metadataService,
        DateTimeOffset nowUtc,
        IReadOnlySet<string>? protectedSlotKeys = null,
        IReadOnlySet<(string ContainerId, uint ItemId, string IdentityKey)>? excludedContainerItems = null)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(plannerPlan);
        ArgumentNullException.ThrowIfNull(metadataService);

        protectedSlotKeys ??= new HashSet<string>(StringComparer.Ordinal);

        var containersById = state.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);

        var retainerSnapshots = ContainerOrdering.OrderRetainersOldestFirst(
            state.Containers
                .Select(c => c.Snapshot)
                .Where(s => s.Type == CoreContainerType.Retainer && s.IsAvailable));
        var retainerOrder = retainerSnapshots.Select(s => s.ContainerId).ToList();

        // 1. Collect Read-Only Player-Side Unique Locks (Equipped Gear + Armoury Chest)
        var readOnlyUniqueIds = new HashSet<uint>();
        var readOnlyUniqueLocations = new Dictionary<uint, string>();
        foreach (var entry in state.Containers)
        {
            var snap = entry.Snapshot;
            if (snap.Type is not (CoreContainerType.Equipped or CoreContainerType.ArmouryChest))
            {
                continue;
            }

            foreach (var stack in snap.Items)
            {
                var meta = metadataService.GetItemMetadata(stack.ItemId);
                if (meta?.IsUnique == true)
                {
                    readOnlyUniqueIds.Add(stack.ItemId);
                    readOnlyUniqueLocations.TryAdd(
                        stack.ItemId,
                        snap.Type == CoreContainerType.Equipped
                            ? "Equipped Gear"
                            : $"Armoury Chest ({stack.SubContainerKey})");
                }
            }
        }

        // 2. Build WorldStateSnapshot with tab-level saddlebag granularity
        var plannerContainers = new List<ContainerState>();
        var stackByInstanceId = new Dictionary<string, ItemStack>(StringComparer.Ordinal);
        var initialContainerByInstanceId = new Dictionary<string, ContainerId>(StringComparer.Ordinal);
        var playerContainerIdStr = state.Containers
            .FirstOrDefault(c => c.Snapshot.Type == CoreContainerType.PlayerInventory)?.Snapshot.ContainerId
            ?? "player:inventory";
        var stdSaddlebagIdStr = state.Containers
            .FirstOrDefault(c => c.Snapshot.Type == CoreContainerType.Saddlebag)?.Snapshot.ContainerId
            ?? "player:saddlebag";
        var premSaddlebagIdStr = state.Containers
            .FirstOrDefault(c => c.Snapshot.Type == CoreContainerType.PremiumSaddlebag)?.Snapshot.ContainerId
            ?? "player:premium_saddlebag";

        foreach (var entry in state.Containers)
        {
            var snap = entry.Snapshot;
            switch (snap.Type)
            {
                case CoreContainerType.PlayerInventory:
                {
                    var items = BuildInstances(
                        ContainerId.PlayerInventory,
                        snap.Items,
                        snap.IsAvailable,
                        metadataService,
                        protectedSlotKeys,
                        excludedContainerItems,
                        stackByInstanceId,
                        initialContainerByInstanceId);
                    var capacity = Math.Max(snap.Capacity, items.Count);
                    plannerContainers.Add(new ContainerState(ContainerId.PlayerInventory, capacity, items));
                    break;
                }

                case CoreContainerType.Saddlebag when snap.IsAvailable:
                {
                    var tab1Stacks = snap.Items.Where(i => IsTab1(i.SubContainerKey)).ToList();
                    var tab2Stacks = snap.Items.Where(i => !IsTab1(i.SubContainerKey)).ToList();
                    var tab1Cap = Math.Max(snap.Capacity > 0 ? snap.Capacity / 2 : DefaultSaddlebagTabCapacity, tab1Stacks.Count);
                    var tab2Cap = Math.Max(snap.Capacity > 0 ? snap.Capacity - (snap.Capacity / 2) : DefaultSaddlebagTabCapacity, tab2Stacks.Count);

                    var tab1Items = BuildInstances(
                        ContainerId.SaddlebagStandardTab1,
                        tab1Stacks,
                        snap.IsAvailable,
                        metadataService,
                        protectedSlotKeys,
                        excludedContainerItems,
                        stackByInstanceId,
                        initialContainerByInstanceId);
                    var tab2Items = BuildInstances(
                        ContainerId.SaddlebagStandardTab2,
                        tab2Stacks,
                        snap.IsAvailable,
                        metadataService,
                        protectedSlotKeys,
                        excludedContainerItems,
                        stackByInstanceId,
                        initialContainerByInstanceId);

                    plannerContainers.Add(new ContainerState(ContainerId.SaddlebagStandardTab1, tab1Cap, tab1Items));
                    plannerContainers.Add(new ContainerState(ContainerId.SaddlebagStandardTab2, tab2Cap, tab2Items));
                    break;
                }

                case CoreContainerType.PremiumSaddlebag when snap.IsAvailable:
                {
                    var tab1Stacks = snap.Items.Where(i => IsTab1(i.SubContainerKey)).ToList();
                    var tab2Stacks = snap.Items.Where(i => !IsTab1(i.SubContainerKey)).ToList();
                    var tab1Cap = Math.Max(snap.Capacity > 0 ? snap.Capacity / 2 : DefaultSaddlebagTabCapacity, tab1Stacks.Count);
                    var tab2Cap = Math.Max(snap.Capacity > 0 ? snap.Capacity - (snap.Capacity / 2) : DefaultSaddlebagTabCapacity, tab2Stacks.Count);

                    var tab1Items = BuildInstances(
                        ContainerId.SaddlebagPremiumTab1,
                        tab1Stacks,
                        snap.IsAvailable,
                        metadataService,
                        protectedSlotKeys,
                        excludedContainerItems,
                        stackByInstanceId,
                        initialContainerByInstanceId);
                    var tab2Items = BuildInstances(
                        ContainerId.SaddlebagPremiumTab2,
                        tab2Stacks,
                        snap.IsAvailable,
                        metadataService,
                        protectedSlotKeys,
                        excludedContainerItems,
                        stackByInstanceId,
                        initialContainerByInstanceId);

                    plannerContainers.Add(new ContainerState(ContainerId.SaddlebagPremiumTab1, tab1Cap, tab1Items));
                    plannerContainers.Add(new ContainerState(ContainerId.SaddlebagPremiumTab2, tab2Cap, tab2Items));
                    break;
                }

                case CoreContainerType.Retainer when snap.IsAvailable:
                {
                    var retCid = ContainerId.ForRetainer(snap.ContainerId);
                    var items = BuildInstances(
                        retCid,
                        snap.Items,
                        snap.IsAvailable,
                        metadataService,
                        protectedSlotKeys,
                        excludedContainerItems,
                        stackByInstanceId,
                        initialContainerByInstanceId);
                    var capacity = Math.Max(snap.Capacity, items.Count);
                    plannerContainers.Add(new ContainerState(retCid, capacity, items));
                    break;
                }
            }
        }

        var snapshot = new WorldStateSnapshot(
            nowUtc,
            plannerContainers,
            readOnlyUniqueIds,
            readOnlyUniqueLocations);

        // 3. Build TargetPlan from Organizer placements (including staying items so the solver's
        //    Pass-1 matching automatically keeps items already in a desired container untouched).
        var targetAssignments = new List<TargetAssignment>();

        // Track planned occupancy for saddlebag tab distribution
        var plannedTabCounts = new Dictionary<ContainerId, int>();
        foreach (var c in plannerContainers)
        {
            if (c.Id.IsSaddlebag)
            {
                plannedTabCounts[c.Id] = 0;
            }
        }

        // First record items staying in their saddlebag tab
        foreach (var placement in plannerPlan.Layout.Placements)
        {
            var slotKey = OwnershipAssessment.MakeSlotKey(
                placement.OriginalStack.ContainerId,
                placement.OriginalStack.SubContainerKey,
                placement.OriginalStack.SlotIndex);

            if (!initialContainerByInstanceId.TryGetValue(slotKey, out var srcCid))
            {
                continue;
            }

            if (string.Equals(placement.SourceContainerId, placement.TargetContainerId, StringComparison.Ordinal))
            {
                if (srcCid.IsSaddlebag)
                {
                    plannedTabCounts[srcCid] = plannedTabCounts.GetValueOrDefault(srcCid) + 1;
                }

                if (!placement.IsProtected)
                {
                    targetAssignments.Add(new TargetAssignment(
                        MakeItemKey(placement.OriginalStack),
                        Math.Max(1, placement.OriginalStack.Quantity),
                        srcCid));
                }
            }
        }

        // Next record items targeting another container
        foreach (var placement in plannerPlan.Layout.Placements)
        {
            var slotKey = OwnershipAssessment.MakeSlotKey(
                placement.OriginalStack.ContainerId,
                placement.OriginalStack.SubContainerKey,
                placement.OriginalStack.SlotIndex);

            if (!initialContainerByInstanceId.TryGetValue(slotKey, out var srcCid) ||
                string.Equals(placement.SourceContainerId, placement.TargetContainerId, StringComparison.Ordinal))
            {
                continue;
            }

            if (placement.IsProtected ||
                !containersById.TryGetValue(placement.TargetContainerId, out var targetSnap))
            {
                continue;
            }

            ContainerId? resolvedDest = targetSnap.Type switch
            {
                CoreContainerType.PlayerInventory => ContainerId.PlayerInventory,
                CoreContainerType.Retainer when targetSnap.IsAvailable => ContainerId.ForRetainer(targetSnap.ContainerId),
                CoreContainerType.Saddlebag when targetSnap.IsAvailable => PickSaddlebagTab(
                    snapshot,
                    plannedTabCounts,
                    ContainerId.SaddlebagStandardTab1,
                    ContainerId.SaddlebagStandardTab2),
                CoreContainerType.PremiumSaddlebag when targetSnap.IsAvailable => PickSaddlebagTab(
                    snapshot,
                    plannedTabCounts,
                    ContainerId.SaddlebagPremiumTab1,
                    ContainerId.SaddlebagPremiumTab2),
                _ => null,
            };

            if (resolvedDest is { } dest && snapshot.Containers.ContainsKey(dest))
            {
                if (dest.IsSaddlebag)
                {
                    plannedTabCounts[dest] = plannedTabCounts.GetValueOrDefault(dest) + 1;
                }

                targetAssignments.Add(new TargetAssignment(
                    MakeItemKey(placement.OriginalStack),
                    Math.Max(1, placement.OriginalStack.Quantity),
                    dest));
            }
        }

        var targetPlan = new TargetPlan(targetAssignments);

        // 4. Solve with the new 100% deadlock-free DeterministicPlanSolver
        var solver = new DeterministicPlanSolver();
        var solveResult = solver.Solve(
            snapshot,
            targetPlan,
            retainerOrder,
            UniqueConflictPolicy.LeaveUntouched);

        var executionPlan = solveResult.IsSuccess
            ? solveResult.Value!
            : new ExecutionPlan([], snapshot, targetPlan, retainerOrder);

        // Compute final container of each moved instance by replaying the solved steps
        var finalStateReplay = new VirtualState(snapshot);
        foreach (var step in executionPlan.Steps)
        {
            finalStateReplay.ApplyAction(step);
        }

        var finalContainerByInstanceId = new Dictionary<string, ContainerId>(StringComparer.Ordinal);
        foreach (var (cid, vc) in finalStateReplay.Containers)
        {
            foreach (var inst in vc.Items)
            {
                finalContainerByInstanceId[inst.InstanceId] = cid;
            }
        }

        // 5. Project ExecutionPlan -> MoveGraph + EffectiveLayout
        var operations = new List<MoveOperation>();
        var lastOpIdByInstance = new Dictionary<string, string>(StringComparer.Ordinal);
        var movedInstances = new HashSet<string>(StringComparer.Ordinal);
        var retainersVisitedOrder = new List<ulong>();
        var retainersVisitedSet = new HashSet<ulong>();

        var waveIndex = 0;
        string? currentStopKey = null;
        var initialPlayerFree = snapshot.TryGet(ContainerId.PlayerInventory, out var pSnap) ? pSnap.FreeSlots() : 0;
        var currentPlayerOccupied = pSnap?.UsedSlots() ?? 0;
        var peakPlayerOccupied = currentPlayerOccupied;
        var opCounter = 0;

        foreach (var step in executionPlan.Steps)
        {
            if (step.Type is not (
                AtomicActionType.DepositToRetainer or
                AtomicActionType.RetrieveFromRetainer or
                AtomicActionType.MoveInventoryToSaddlebag or
                AtomicActionType.RetrieveFromSaddlebag))
            {
                continue;
            }

            var instanceId = step.ItemInstanceId!;
            if (!stackByInstanceId.TryGetValue(instanceId, out var origStack))
            {
                continue;
            }

            var (srcIdStr, dstIdStr, requiredRetainerId, stopKey) = step.Type switch
            {
                AtomicActionType.DepositToRetainer => (
                    playerContainerIdStr,
                    step.RetainerId!,
                    containersById.TryGetValue(step.RetainerId!, out var rs) ? rs.RetainerId : null,
                    step.RetainerId!),
                AtomicActionType.RetrieveFromRetainer => (
                    step.RetainerId!,
                    playerContainerIdStr,
                    containersById.TryGetValue(step.RetainerId!, out var rs) ? rs.RetainerId : null,
                    step.RetainerId!),
                AtomicActionType.MoveInventoryToSaddlebag => (
                    playerContainerIdStr,
                    ContainerId.IsPremiumSaddlebagType(step.TabId!.Value) ? premSaddlebagIdStr : stdSaddlebagIdStr,
                    (ulong?)null,
                    step.TabId!.Value.ToString()),
                AtomicActionType.RetrieveFromSaddlebag => (
                    ContainerId.IsPremiumSaddlebagType(step.TabId!.Value) ? premSaddlebagIdStr : stdSaddlebagIdStr,
                    playerContainerIdStr,
                    (ulong?)null,
                    step.TabId!.Value.ToString()),
                _ => throw new InvalidOperationException(),
            };

            if (currentStopKey is not null && !string.Equals(currentStopKey, stopKey, StringComparison.Ordinal))
            {
                waveIndex++;
            }

            currentStopKey = stopKey;

            if (requiredRetainerId is { } rid && retainersVisitedSet.Add(rid))
            {
                retainersVisitedOrder.Add(rid);
            }

            var isFirstMoveOfInstance = movedInstances.Add(instanceId);
            var isRetrieve = step.Type is AtomicActionType.RetrieveFromRetainer or AtomicActionType.RetrieveFromSaddlebag;
            var finalTarget = finalContainerByInstanceId.GetValueOrDefault(instanceId, initialContainerByInstanceId[instanceId]);

            MoveOperationKind kind;
            if (isRetrieve)
            {
                kind = finalTarget.Type == ContainerType.PlayerInventory
                    ? MoveOperationKind.DirectMove
                    : MoveOperationKind.StageToPlayer;
                currentPlayerOccupied++;
                peakPlayerOccupied = Math.Max(peakPlayerOccupied, currentPlayerOccupied);
            }
            else
            {
                kind = isFirstMoveOfInstance
                    ? MoveOperationKind.DirectMove
                    : MoveOperationKind.DepositFromPlayer;
                currentPlayerOccupied = Math.Max(0, currentPlayerOccupied - 1);
            }

            opCounter++;
            var opId = $"op:{opCounter:D4}";
            var deps = lastOpIdByInstance.TryGetValue(instanceId, out var prevOpId)
                ? (IReadOnlyList<string>)[prevOpId]
                : [];
            lastOpIdByInstance[instanceId] = opId;

            var normalizedIdentity = string.IsNullOrEmpty(origStack.IdentityKey)
                ? $"item:{origStack.ItemId}:{(origStack.IsHq ? 1 : 0)}"
                : origStack.IdentityKey;

            operations.Add(new MoveOperation
            {
                OperationId = opId,
                Kind = kind,
                ItemId = origStack.ItemId,
                IdentityKey = normalizedIdentity,
                Quantity = origStack.Quantity,
                SourceContainerId = srcIdStr,
                SourceSubContainerKey = isFirstMoveOfInstance ? origStack.SubContainerKey : string.Empty,
                SourceSlotIndex = isFirstMoveOfInstance ? origStack.SlotIndex : -1,
                DestinationContainerId = dstIdStr,
                RequiredRetainerId = requiredRetainerId,
                DependsOnOperationIds = deps,
                WaveIndex = waveIndex,
                Reason = step.Description,
            });
        }

        // 6. Build warnings from untouched unique items & ignored unmovable items
        var warnings = new List<string>();
        foreach (var u in executionPlan.UntouchedUniqueItems)
        {
            warnings.Add(
                $"Left Unique item untouched: {u.ItemName}" +
                (u.ItemId != 0 ? $" (#{u.ItemId})" : string.Empty) +
                $" [{u.BlockedMove}] — blocking copy in {u.BlockingCopyLocation}.");
        }

        var uniqueInstanceSet = new HashSet<string>(
            executionPlan.UntouchedUniqueItems.Select(u => $"{u.SourceSlot}:{u.ItemKey}"),
            StringComparer.Ordinal);

        foreach (var ig in executionPlan.IgnoredUnmovableItems)
        {
            if (uniqueInstanceSet.Contains($"{ig.SourceSlot}:{ig.ItemKey}"))
            {
                continue;
            }

            warnings.Add($"Left unmovable item untouched: {ig.ItemName} ({ig.CurrentContainer} -> {ig.IntendedDestination}) — {ig.Reason}");
        }

        var peakStaging = Math.Max(0, peakPlayerOccupied - (pSnap?.UsedSlots() ?? 0));
        var moveGraph = new MoveGraph
        {
            Operations = operations,
            RetainersToVisit = retainersVisitedOrder,
            InitialFreePlayerSlots = initialPlayerFree,
            PeakStagingSlotsUsed = peakStaging,
            IsFeasible = true,
            InfeasibilityReason = null,
            Deadlock = null,
            Warnings = warnings,
        };

        // 7. Build EffectiveLayout reflecting any untouched/ignored items as unchanged
        var ignoredSlotKeys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var ig in executionPlan.IgnoredUnmovableItems)
        {
            if (snapshot.TryGet(ig.CurrentContainer, out var cState))
            {
                var inst = cState.Items.FirstOrDefault(i => i.SourceSlot == ig.SourceSlot && string.Equals(i.ItemKey, ig.ItemKey, StringComparison.Ordinal));
                if (inst is not null)
                {
                    ignoredSlotKeys.Add(inst.InstanceId);
                }
            }
        }

        var updatedPlacements = plannerPlan.Layout.Placements.Select(p =>
        {
            var slotKey = OwnershipAssessment.MakeSlotKey(
                p.OriginalStack.ContainerId,
                p.OriginalStack.SubContainerKey,
                p.OriginalStack.SlotIndex);
            if (ignoredSlotKeys.Contains(slotKey) &&
                !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal))
            {
                return new PlannedItemPlacement
                {
                    OriginalStack = p.OriginalStack,
                    SourceContainerId = p.SourceContainerId,
                    TargetContainerId = p.SourceContainerId,
                    PlannedQuantity = p.PlannedQuantity,
                    ChangeKind = PlannedChangeKind.Unchanged,
                    Disposition = p.Disposition,
                    Reason = "Left untouched (unmovable / unique conflict).",
                    IsProtected = p.IsProtected,
                    IsUserPinned = p.IsUserPinned,
                    StageInInventory3Plus = false,
                    PreferredTargetLinearSlot = null,
                    ConsolidateIntoSlotKey = null,
                };
            }

            return p;
        }).ToList();

        var effectiveLayout = new ProposedLayout
        {
            CharacterContentId = plannerPlan.Layout.CharacterContentId,
            GeneratedAtUtc = nowUtc,
            Containers = plannerPlan.Layout.Containers,
            Placements = updatedPlacements,
            Warnings = plannerPlan.Layout.Warnings.Concat(warnings).Distinct(StringComparer.Ordinal).ToList(),
            Passes = plannerPlan.Layout.Passes,
            CraftingMaterialPruningCandidateKeys = plannerPlan.Layout.CraftingMaterialPruningCandidateKeys,
            PhysicalMoveCount = operations.Count,
            ConsolidationCount = plannerPlan.Layout.ConsolidationCount,
            SlotsFreedByConsolidation = plannerPlan.Layout.SlotsFreedByConsolidation,
            PlannedNpcSaleCount = plannerPlan.Layout.PlannedNpcSaleCount,
            RetainerVisitCount = retainersVisitedOrder.Count,
        };

        return new BridgedExecutionPlanResult
        {
            ExecutionPlan = executionPlan,
            EffectiveLayout = effectiveLayout,
            MoveGraph = moveGraph,
        };
    }

    private static List<ItemInstance> BuildInstances(
        ContainerId containerId,
        IReadOnlyList<ItemStack> stacks,
        bool isContainerAvailable,
        IMetadataService metadataService,
        IReadOnlySet<string> protectedSlotKeys,
        IReadOnlySet<(string ContainerId, uint ItemId, string IdentityKey)>? excludedContainerItems,
        Dictionary<string, ItemStack> stackByInstanceId,
        Dictionary<string, ContainerId> initialContainerByInstanceId)
    {
        var result = new List<ItemInstance>(stacks.Count);
        var linearSlot = 0;
        foreach (var stack in stacks
            .OrderBy(s => s.SubContainerKey, StringComparer.Ordinal)
            .ThenBy(s => s.SlotIndex))
        {
            var slotKey = OwnershipAssessment.MakeSlotKey(stack.ContainerId, stack.SubContainerKey, stack.SlotIndex);
            var meta = metadataService.GetItemMetadata(stack.ItemId);
            var isLocked = !isContainerAvailable
                || protectedSlotKeys.Contains(slotKey)
                || (excludedContainerItems is not null
                    && excludedContainerItems.Contains((stack.ContainerId, stack.ItemId, stack.IdentityKey)));

            var instance = new ItemInstance(
                itemKey: MakeItemKey(stack),
                quantity: Math.Max(1, stack.Quantity),
                sourceSlot: new SlotRef(containerId, linearSlot++),
                isLocked: isLocked,
                instanceId: slotKey,
                isUnique: meta?.IsUnique == true,
                uniqueKey: $"id:{stack.ItemId}",
                itemId: stack.ItemId,
                itemName: meta?.Name ?? $"Item #{stack.ItemId}");

            result.Add(instance);
            stackByInstanceId[slotKey] = stack;
            initialContainerByInstanceId[slotKey] = containerId;
        }

        return result;
    }

    private static bool IsTab1(string subContainerKey) =>
        subContainerKey.EndsWith('1') || string.IsNullOrWhiteSpace(subContainerKey);

    private static string MakeItemKey(ItemStack stack) =>
        string.IsNullOrWhiteSpace(stack.IdentityKey)
            ? $"{stack.ItemId}:{(stack.IsHq ? "HQ" : "NQ")}"
            : stack.IdentityKey;

    private static ContainerId? PickSaddlebagTab(
        WorldStateSnapshot snapshot,
        Dictionary<ContainerId, int> plannedCounts,
        ContainerId tab1,
        ContainerId tab2)
    {
        var has1 = snapshot.TryGet(tab1, out var s1);
        var has2 = snapshot.TryGet(tab2, out var s2);
        if (has1 && plannedCounts.GetValueOrDefault(tab1) < s1.TotalCapacity)
        {
            return tab1;
        }

        if (has2 && plannedCounts.GetValueOrDefault(tab2) < s2.TotalCapacity)
        {
            return tab2;
        }

        return has1 ? tab1 : (has2 ? tab2 : null);
    }
}
