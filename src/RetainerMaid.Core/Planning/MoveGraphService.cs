using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Planning;

public interface IMoveGraphService
{
    MoveGraph BuildMoveGraph(CharacterInventoryState state, ProposedLayout layout);
}

public sealed class MoveGraphService : IMoveGraphService
{
    private const int PlayerInventoryBagSize = 35;
    private const int PlayerInventoryBufferBagCount = 2;

    private sealed record StagedMove(
        PlannedItemPlacement Move,
        MoveOperation StageOp,
        bool DestinationReserved,
        bool UsedBufferSlot);

    public MoveGraph BuildMoveGraph(CharacterInventoryState state, ProposedLayout layout)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(layout);

        var containersById = state.Containers
            .ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);

        var playerContainer = state.Containers
            .Select(c => c.Snapshot)
            .FirstOrDefault(s => s.Type == ContainerType.PlayerInventory);

        var playerId = playerContainer?.ContainerId ?? "player:inventory";
        var freeSlots = state.Containers.ToDictionary(
            c => c.Snapshot.ContainerId,
            c => Math.Max(0, c.Snapshot.Capacity - c.Snapshot.Items.Count),
            StringComparer.Ordinal);

        var initialFreePlayerSlots = freeSlots.GetValueOrDefault(playerId);
        // The last two player inventory bags may be used as temporary buffer space
        // when full destination containers create a capacity deadlock.
        var playerBufferFreeSlots = CountPlayerBufferFreeSlots(playerContainer);

        var operations = new List<MoveOperation>();
        var warnings = new List<string>(layout.Warnings);
        var retainerVisitOrder = new List<ulong>();
        var opCounter = 0;

        string NextOpId() => $"op_{++opCounter:D4}";

        void RecordRetainer(ulong? retainerId)
        {
            if (retainerId.HasValue && retainerId.Value != 0 && !retainerVisitOrder.Contains(retainerId.Value))
            {
                retainerVisitOrder.Add(retainerId.Value);
            }
        }

        ulong? GetRetainerId(string containerId)
            => containersById.TryGetValue(containerId, out var snap) ? snap.RetainerId : null;

        bool TryTakePlayerSlot(bool bufferOnly, out bool usedBuffer)
        {
            usedBuffer = false;
            var totalFree = freeSlots.GetValueOrDefault(playerId);
            if (totalFree <= 0 || (bufferOnly && playerBufferFreeSlots <= 0))
            {
                return false;
            }

            // Empty slots fill from the first bag onward, so buffer slots are consumed last.
            usedBuffer = bufferOnly || totalFree - 1 < playerBufferFreeSlots;
            freeSlots[playerId] = totalFree - 1;
            if (usedBuffer)
            {
                playerBufferFreeSlots--;
            }

            return true;
        }

        void ReleasePlayerSlot(bool wasBufferSlot)
        {
            freeSlots[playerId] = freeSlots.GetValueOrDefault(playerId) + 1;
            if (wasBufferSlot)
            {
                playerBufferFreeSlots++;
            }
        }

        MoveOperation AddStageOperation(PlannedItemPlacement move, int waveIndex, string reason)
        {
            var srcRetainer = GetRetainerId(move.SourceContainerId);
            RecordRetainer(srcRetainer);
            var stageOp = new MoveOperation
            {
                OperationId = NextOpId(),
                Kind = MoveOperationKind.StageToPlayer,
                ItemId = move.OriginalStack.ItemId,
                IdentityKey = move.OriginalStack.IdentityKey,
                Quantity = move.OriginalStack.Quantity,
                SourceContainerId = move.SourceContainerId,
                SourceSubContainerKey = move.OriginalStack.SubContainerKey,
                SourceSlotIndex = move.OriginalStack.SlotIndex,
                DestinationContainerId = playerId,
                RequiredRetainerId = srcRetainer,
                WaveIndex = waveIndex,
                Reason = reason,
            };
            operations.Add(stageOp);
            return stageOp;
        }

        void AddDepositOperation(PlannedItemPlacement move, MoveOperation stageOp, int waveIndex)
        {
            var dstRetainer = GetRetainerId(move.TargetContainerId);
            RecordRetainer(dstRetainer);
            operations.Add(new MoveOperation
            {
                OperationId = NextOpId(),
                Kind = MoveOperationKind.DepositFromPlayer,
                ItemId = move.OriginalStack.ItemId,
                IdentityKey = move.OriginalStack.IdentityKey,
                Quantity = move.OriginalStack.Quantity,
                SourceContainerId = playerId,
                SourceSubContainerKey = "Staging",
                SourceSlotIndex = -1,
                DestinationContainerId = move.TargetContainerId,
                RequiredRetainerId = dstRetainer,
                DependsOnOperationIds = [stageOp.OperationId],
                WaveIndex = waveIndex,
                Reason = move.Reason,
            });
        }

        // Partition placements into same-container consolidations, direct moves (involving player inventory), and cross-container moves.
        var sameContainerMerges = new List<PlannedItemPlacement>();
        var directMoves = new List<PlannedItemPlacement>();
        var crossMoves = new List<PlannedItemPlacement>();

        foreach (var p in layout.Placements)
        {
            if (p.ChangeKind == PlannedChangeKind.Consolidated
                && string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal))
            {
                sameContainerMerges.Add(p);
                continue;
            }

            if (p.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated
                && !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal))
            {
                var touchesPlayer = string.Equals(p.SourceContainerId, playerId, StringComparison.Ordinal)
                    || string.Equals(p.TargetContainerId, playerId, StringComparison.Ordinal);

                if (touchesPlayer)
                {
                    directMoves.Add(p);
                }
                else
                {
                    crossMoves.Add(p);
                }
            }
        }

        var waveIndex = 0;

        // Wave 0: Same-container stack consolidations (no staging needed)
        foreach (var merge in sameContainerMerges)
        {
            var reqRetainer = GetRetainerId(merge.SourceContainerId);
            RecordRetainer(reqRetainer);

            operations.Add(new MoveOperation
            {
                OperationId = NextOpId(),
                Kind = MoveOperationKind.ConsolidateMerge,
                ItemId = merge.OriginalStack.ItemId,
                IdentityKey = merge.OriginalStack.IdentityKey,
                Quantity = merge.OriginalStack.Quantity,
                SourceContainerId = merge.SourceContainerId,
                SourceSubContainerKey = merge.OriginalStack.SubContainerKey,
                SourceSlotIndex = merge.OriginalStack.SlotIndex,
                DestinationContainerId = merge.TargetContainerId,
                RequiredRetainerId = reqRetainer,
                WaveIndex = waveIndex,
                Reason = merge.Reason,
            });
        }

        var stagedMoves = new List<StagedMove>();
        var stagingInUse = 0;
        var peakStagingUsed = 0;

        // Iterative wave scheduling to prevent deadlocks and track peak player staging usage.
        while (directMoves.Count > 0 || crossMoves.Count > 0 || stagedMoves.Count > 0)
        {
            var progressed = false;

            // Deposit staged items whose destination can accept them.
            foreach (var staged in stagedMoves.ToList())
            {
                var targetId = staged.Move.TargetContainerId;
                if (!staged.DestinationReserved && freeSlots.GetValueOrDefault(targetId) <= 0)
                {
                    continue;
                }

                stagedMoves.Remove(staged);
                if (!staged.DestinationReserved)
                {
                    freeSlots[targetId] = freeSlots.GetValueOrDefault(targetId) - 1;
                }

                ReleasePlayerSlot(staged.UsedBufferSlot);
                stagingInUse--;
                AddDepositOperation(staged.Move, staged.StageOp, waveIndex);
                progressed = true;
            }

            // Prioritize deposits out of PlayerInventory first to maximize available staging space.
            foreach (var move in directMoves
                .OrderByDescending(m => string.Equals(m.SourceContainerId, playerId, StringComparison.Ordinal))
                .ToList())
            {
                if (string.Equals(move.SourceContainerId, playerId, StringComparison.Ordinal))
                {
                    if (freeSlots.GetValueOrDefault(move.TargetContainerId) <= 0)
                    {
                        continue;
                    }

                    freeSlots[move.TargetContainerId] = freeSlots.GetValueOrDefault(move.TargetContainerId) - 1;
                    ReleasePlayerSlot(IsPlayerBufferSlot(move.OriginalStack, playerContainer));
                }
                else
                {
                    if (!TryTakePlayerSlot(false, out _))
                    {
                        continue;
                    }

                    freeSlots[move.SourceContainerId] = freeSlots.GetValueOrDefault(move.SourceContainerId) + 1;
                }

                directMoves.Remove(move);
                var reqRetainer = GetRetainerId(move.SourceContainerId) ?? GetRetainerId(move.TargetContainerId);
                RecordRetainer(reqRetainer);

                operations.Add(new MoveOperation
                {
                    OperationId = NextOpId(),
                    Kind = move.ChangeKind == PlannedChangeKind.Consolidated ? MoveOperationKind.ConsolidateMerge : MoveOperationKind.DirectMove,
                    ItemId = move.OriginalStack.ItemId,
                    IdentityKey = move.OriginalStack.IdentityKey,
                    Quantity = move.OriginalStack.Quantity,
                    SourceContainerId = move.SourceContainerId,
                    SourceSubContainerKey = move.OriginalStack.SubContainerKey,
                    SourceSlotIndex = move.OriginalStack.SlotIndex,
                    DestinationContainerId = move.TargetContainerId,
                    RequiredRetainerId = reqRetainer,
                    WaveIndex = waveIndex,
                    Reason = move.Reason,
                });
                progressed = true;
            }

            // Batch cross-container transfers from one source through PlayerInventory.
            var firstSource = crossMoves
                .FirstOrDefault(m => freeSlots.GetValueOrDefault(m.TargetContainerId) > 0)
                ?.SourceContainerId;
            if (firstSource is not null)
            {
                var batchCandidates = crossMoves
                    .Where(m => string.Equals(m.SourceContainerId, firstSource, StringComparison.Ordinal))
                    .ToList();

                foreach (var move in batchCandidates)
                {
                    if (freeSlots.GetValueOrDefault(move.TargetContainerId) <= 0
                        || !TryTakePlayerSlot(false, out var usedBufferSlot))
                    {
                        continue;
                    }

                    crossMoves.Remove(move);
                    freeSlots[move.SourceContainerId] = freeSlots.GetValueOrDefault(move.SourceContainerId) + 1;
                    // Reserve the destination slot now so later waves cannot overbook it.
                    freeSlots[move.TargetContainerId] = freeSlots.GetValueOrDefault(move.TargetContainerId) - 1;
                    var stageOp = AddStageOperation(move, waveIndex, $"Stage to player inventory for transfer to {move.TargetContainerId}.");
                    stagedMoves.Add(new StagedMove(move, stageOp, DestinationReserved: true, usedBufferSlot));
                    stagingInUse++;
                    peakStagingUsed = Math.Max(peakStagingUsed, stagingInUse);
                    progressed = true;
                }
            }

            if (!progressed && crossMoves.Count > 0)
            {
                // Break a capacity deadlock by staging one item whose source space another move needs.
                var awaitedDestinations = crossMoves.Select(m => m.TargetContainerId)
                    .Concat(directMoves.Select(m => m.TargetContainerId))
                    .ToHashSet(StringComparer.Ordinal);
                var candidate = crossMoves.FirstOrDefault(m => awaitedDestinations.Contains(m.SourceContainerId));
                if (candidate is not null && TryTakePlayerSlot(bufferOnly: true, out var usedBufferSlot))
                {
                    crossMoves.Remove(candidate);
                    freeSlots[candidate.SourceContainerId] = freeSlots.GetValueOrDefault(candidate.SourceContainerId) + 1;
                    var stageOp = AddStageOperation(
                        candidate,
                        waveIndex,
                        $"Stage to player inventory buffer (last two bags) to break capacity deadlock for transfer to {candidate.TargetContainerId}.");
                    stagedMoves.Add(new StagedMove(candidate, stageOp, DestinationReserved: false, usedBufferSlot));
                    stagingInUse++;
                    peakStagingUsed = Math.Max(peakStagingUsed, stagingInUse);
                    progressed = true;
                }
            }

            if (!progressed)
            {
                var reason = freeSlots.GetValueOrDefault(playerId) <= 0 && crossMoves.Count > 0
                    ? "Insufficient player inventory staging space (0 free slots available for cross-container transfer)."
                    : "Capacity deadlock: destination container(s) are full and no pending outgoing moves can clear space first. No free buffer slots remain in the last two player inventory bags.";

                return new MoveGraph
                {
                    Operations = operations,
                    RetainersToVisit = retainerVisitOrder,
                    InitialFreePlayerSlots = initialFreePlayerSlots,
                    PeakStagingSlotsUsed = peakStagingUsed,
                    IsFeasible = false,
                    InfeasibilityReason = reason,
                    Warnings = warnings,
                };
            }

            waveIndex++;
        }

        return new MoveGraph
        {
            Operations = operations,
            RetainersToVisit = retainerVisitOrder,
            InitialFreePlayerSlots = initialFreePlayerSlots,
            PeakStagingSlotsUsed = peakStagingUsed,
            IsFeasible = true,
            Warnings = warnings,
        };
    }

    private static (int Start, int End) GetPlayerBufferRange(int capacity)
    {
        if (capacity <= 0)
        {
            return (0, 0);
        }

        var bufferSlots = Math.Min(capacity, PlayerInventoryBagSize * PlayerInventoryBufferBagCount);
        return (capacity - bufferSlots, capacity);
    }

    private static bool IsPlayerBufferSlot(ItemStack item, ContainerSnapshot? playerContainer)
    {
        if (playerContainer is null || playerContainer.Capacity <= 0)
        {
            return false;
        }

        var (start, end) = GetPlayerBufferRange(playerContainer.Capacity);
        if (start >= end)
        {
            return false;
        }

        var linear = SlotLinearMapper.ToLinear(
            ContainerType.PlayerInventory,
            item.SubContainerKey,
            item.SlotIndex,
            -1,
            playerContainer.Capacity);
        return linear >= start && linear < end;
    }

    private static int CountPlayerBufferFreeSlots(ContainerSnapshot? playerContainer)
    {
        if (playerContainer is null || playerContainer.Capacity <= 0)
        {
            return 0;
        }

        var (start, end) = GetPlayerBufferRange(playerContainer.Capacity);
        var occupiedInBuffer = playerContainer.Items.Count(item => IsPlayerBufferSlot(item, playerContainer));
        return Math.Max(0, (end - start) - occupiedInBuffer);
    }
}
