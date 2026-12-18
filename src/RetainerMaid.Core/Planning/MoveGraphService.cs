using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Planning;

public interface IMoveGraphService
{
    MoveGraph BuildMoveGraph(CharacterInventoryState state, ProposedLayout layout);
}

public sealed class MoveGraphService : IMoveGraphService
{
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

        var peakStagingUsed = 0;

        // Iterative wave scheduling to prevent deadlocks and track peak player staging usage.
        while (directMoves.Count > 0 || crossMoves.Count > 0)
        {
            var progressed = false;

            // Prioritize deposits out of PlayerInventory first to maximize available staging space.
            var orderedDirect = directMoves
                .OrderByDescending(m => string.Equals(m.SourceContainerId, playerId, StringComparison.Ordinal))
                .ToList();

            foreach (var move in orderedDirect)
            {
                if (freeSlots.GetValueOrDefault(move.TargetContainerId) <= 0)
                {
                    continue;
                }

                directMoves.Remove(move);
                freeSlots[move.SourceContainerId] = freeSlots.GetValueOrDefault(move.SourceContainerId) + 1;
                freeSlots[move.TargetContainerId] = freeSlots.GetValueOrDefault(move.TargetContainerId) - 1;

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

                var netStagingUsed = Math.Max(0, initialFreePlayerSlots - freeSlots.GetValueOrDefault(playerId));
                peakStagingUsed = Math.Max(peakStagingUsed, netStagingUsed);
                progressed = true;
            }

            // Batch cross-container transfers through PlayerInventory when staging space and destination slots allow.
            if (crossMoves.Count > 0 && freeSlots.GetValueOrDefault(playerId) > 0)
            {
                var currentPlayerFree = freeSlots.GetValueOrDefault(playerId);
                var scheduledBatch = new List<(PlannedItemPlacement Move, MoveOperation StageOp)>();

                // Group by source container so we batch withdrawals from one retainer at a time.
                var firstSource = crossMoves.FirstOrDefault(m => freeSlots.GetValueOrDefault(m.TargetContainerId) > 0)?.SourceContainerId;
                if (firstSource is not null)
                {
                    var batchCandidates = crossMoves
                        .Where(m => string.Equals(m.SourceContainerId, firstSource, StringComparison.Ordinal))
                        .ToList();

                    foreach (var move in batchCandidates)
                    {
                        if (currentPlayerFree <= 0 || freeSlots.GetValueOrDefault(move.TargetContainerId) <= 0)
                        {
                            continue;
                        }

                        crossMoves.Remove(move);
                        currentPlayerFree--;
                        freeSlots[move.SourceContainerId] = freeSlots.GetValueOrDefault(move.SourceContainerId) + 1;
                        freeSlots[move.TargetContainerId] = freeSlots.GetValueOrDefault(move.TargetContainerId) - 1;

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
                            Reason = $"Stage to player inventory for transfer to {move.TargetContainerId}.",
                        };

                        operations.Add(stageOp);
                        scheduledBatch.Add((move, stageOp));
                        progressed = true;
                    }

                    if (scheduledBatch.Count > 0)
                    {
                        var totalStagingDuringWave = Math.Max(0, initialFreePlayerSlots - currentPlayerFree);
                        peakStagingUsed = Math.Max(peakStagingUsed, totalStagingDuringWave);

                        waveIndex++;
                        foreach (var (move, stageOp) in scheduledBatch)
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
                    }
                }
            }

            if (!progressed)
            {
                var reason = freeSlots.GetValueOrDefault(playerId) <= 0 && crossMoves.Count > 0
                    ? "Insufficient player inventory staging space (0 free slots available for cross-container transfer)."
                    : "Capacity deadlock: destination container(s) are full and no pending outgoing moves can clear space first.";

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
}
