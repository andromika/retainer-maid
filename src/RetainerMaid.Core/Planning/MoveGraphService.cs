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

        static bool IsAbsorbedConsolidation(PlannedItemPlacement move)
            => move.ChangeKind == PlannedChangeKind.Consolidated
               && !string.IsNullOrWhiteSpace(move.ConsolidateIntoSlotKey);

        void AddDepositOperation(PlannedItemPlacement move, MoveOperation stageOp, int waveIndex)
        {
            var dstRetainer = GetRetainerId(move.TargetContainerId);
            RecordRetainer(dstRetainer);
            operations.Add(new MoveOperation
            {
                OperationId = NextOpId(),
                Kind = IsAbsorbedConsolidation(move) ? MoveOperationKind.ConsolidateMerge : MoveOperationKind.DepositFromPlayer,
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

        // Partition placements into same-container consolidations, direct moves (out of vs into player inventory), and cross-container moves.
        var sameContainerMerges = new List<PlannedItemPlacement>();
        var directOutOfPlayer = new List<PlannedItemPlacement>();
        var directIntoPlayer = new List<PlannedItemPlacement>();
        var crossMoves = new List<PlannedItemPlacement>();

        foreach (var p in layout.Placements)
        {
            if (p.ChangeKind == PlannedChangeKind.Consolidated
                && string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal))
            {
                sameContainerMerges.Add(p);
                continue;
            }

            if (p.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated or PlannedChangeKind.PlannedNpcSale
                && !string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal))
            {
                if (string.Equals(p.SourceContainerId, playerId, StringComparison.Ordinal))
                {
                    directOutOfPlayer.Add(p);
                }
                else if (string.Equals(p.TargetContainerId, playerId, StringComparison.Ordinal))
                {
                    directIntoPlayer.Add(p);
                }
                else
                {
                    crossMoves.Add(p);
                }
            }
        }

        var waveIndex = 0;

        string GetVisitGroupKey(string containerId)
            => containersById.TryGetValue(containerId, out var snap)
               && snap.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag
                ? "saddlebag:shared"
                : containerId;

        string? lastVisitedContainerId = null;

        // Wave 0a: Same-container stack consolidations (no staging needed; each merge frees 1 slot in its container)
        // Group by visit stop (combining Regular + Premium Saddlebag) so consecutive operations stay together.
        var orderedSameContainerMerges = sameContainerMerges
            .GroupBy(m => GetVisitGroupKey(m.SourceContainerId), StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .SelectMany(g => g.OrderBy(m => m.SourceContainerId, StringComparer.Ordinal))
            .ToList();

        foreach (var merge in orderedSameContainerMerges)
        {
            var reqRetainer = GetRetainerId(merge.SourceContainerId);
            RecordRetainer(reqRetainer);
            lastVisitedContainerId = merge.SourceContainerId;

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
            freeSlots[merge.SourceContainerId] = freeSlots.GetValueOrDefault(merge.SourceContainerId) + 1;
            if (string.Equals(merge.SourceContainerId, playerId, StringComparison.Ordinal)
                && IsPlayerBufferSlot(merge.OriginalStack, playerContainer))
            {
                playerBufferFreeSlots++;
            }
        }
        if (sameContainerMerges.Count > 0)
        {
            waveIndex++;
        }

        // Wave 0b: Prioritize Grand Company turn-in items first so turning them in frees slots before moving items around.
        static bool IsGcTurnInMove(PlannedItemPlacement p)
            => p.StageInInventory3Plus && p.Reason.Contains("Grand Company", StringComparison.OrdinalIgnoreCase);

        var gcDirectMoves = directIntoPlayer
            .Where(IsGcTurnInMove)
            .GroupBy(m => GetVisitGroupKey(m.SourceContainerId), StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal)
            .SelectMany(g => g.OrderBy(m => m.SourceContainerId, StringComparer.Ordinal))
            .ToList();
        var gcAlreadyInPlayer = layout.Placements.Count(p =>
            string.Equals(p.SourceContainerId, playerId, StringComparison.Ordinal) && IsGcTurnInMove(p));
        if (gcDirectMoves.Count > 0 || gcAlreadyInPlayer > 0)
        {
            var gcMoved = 0;
            var minReserveForCross = crossMoves.Count > 0 ? 1 : 0;
            foreach (var gcMove in gcDirectMoves)
            {
                if (freeSlots.GetValueOrDefault(playerId) <= minReserveForCross) break;
                if (!TryTakePlayerSlot(false, out _)) break;

                directIntoPlayer.Remove(gcMove);
                freeSlots[gcMove.SourceContainerId] = freeSlots.GetValueOrDefault(gcMove.SourceContainerId) + 1;
                var reqRetainer = GetRetainerId(gcMove.SourceContainerId);
                RecordRetainer(reqRetainer);
                lastVisitedContainerId = gcMove.SourceContainerId;

                operations.Add(new MoveOperation
                {
                    OperationId = NextOpId(),
                    Kind = MoveOperationKind.DirectMove,
                    ItemId = gcMove.OriginalStack.ItemId,
                    IdentityKey = gcMove.OriginalStack.IdentityKey,
                    Quantity = gcMove.OriginalStack.Quantity,
                    SourceContainerId = gcMove.SourceContainerId,
                    SourceSubContainerKey = gcMove.OriginalStack.SubContainerKey,
                    SourceSlotIndex = gcMove.OriginalStack.SlotIndex,
                    DestinationContainerId = playerId,
                    RequiredRetainerId = reqRetainer,
                    WaveIndex = waveIndex,
                    Reason = $"Priority Step 1 (GC turn-in): {gcMove.Reason}",
                });
                gcMoved++;
            }

            if (gcMoved > 0)
            {
                waveIndex++;
            }
            warnings.Add($"Turn in {gcMoved + gcAlreadyInPlayer} Grand Company item(s) first to guarantee extra free slots for moves.");
        }

        var stagedMoves = new List<StagedMove>();
        var stagingInUse = 0;
        var peakStagingUsed = 0;

        void AddDirectOperation(PlannedItemPlacement move, int wave)
        {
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
                WaveIndex = wave,
                Reason = move.Reason,
            });
        }

        // Visit a single destination container: empty player inventory into it as much as possible,
        // then withdraw as much as possible from it before leaving (repeating while both make progress).
        bool VisitContainer(string containerId, int wave, bool allowTakeCross, bool allowTakeDirectIntoPlayer, bool allowPiggybackDirectIntoPlayer = false)
        {
            var containerProgressed = false;
            var keepIterating = true;
            while (keepIterating)
            {
                keepIterating = false;

                // 1. Deposit staged items bound for this container.
                foreach (var staged in stagedMoves.Where(s => string.Equals(s.Move.TargetContainerId, containerId, StringComparison.Ordinal)).ToList())
                {
                    var isAbsorbed = IsAbsorbedConsolidation(staged.Move);
                    if (!isAbsorbed && !staged.DestinationReserved && freeSlots.GetValueOrDefault(containerId) <= 0) continue;

                    stagedMoves.Remove(staged);
                    if (!isAbsorbed && !staged.DestinationReserved)
                    {
                        freeSlots[containerId] = freeSlots.GetValueOrDefault(containerId) - 1;
                    }

                    ReleasePlayerSlot(staged.UsedBufferSlot);
                    stagingInUse--;
                    AddDepositOperation(staged.Move, staged.StageOp, wave);
                    containerProgressed = true;
                    keepIterating = true;
                }

                // 2. Empty direct PlayerInventory -> containerId items into this container.
                foreach (var move in directOutOfPlayer.Where(m => string.Equals(m.TargetContainerId, containerId, StringComparison.Ordinal)).ToList())
                {
                    var isAbsorbed = IsAbsorbedConsolidation(move);
                    if (!isAbsorbed && freeSlots.GetValueOrDefault(containerId) <= 0) continue;

                    directOutOfPlayer.Remove(move);
                    if (!isAbsorbed)
                    {
                        freeSlots[containerId] = freeSlots.GetValueOrDefault(containerId) - 1;
                    }
                    ReleasePlayerSlot(IsPlayerBufferSlot(move.OriginalStack, playerContainer));
                    AddDirectOperation(move, wave);
                    containerProgressed = true;
                    keepIterating = true;
                }

                // 3. Before leaving this container, take as many ready cross-container items from it as fit in PlayerInventory,
                // grouped by target container (preferring targets we already carry items for, then largest target batches)
                // so we maximize bulk deposits on subsequent visits.
                if (allowTakeCross)
                {
                    var stagedByTarget = stagedMoves
                        .GroupBy(s => s.Move.TargetContainerId, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                    var directOutByTarget = directOutOfPlayer
                        .GroupBy(m => m.TargetContainerId, StringComparer.Ordinal)
                        .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

                    var readyFromHere = crossMoves
                        .Where(m => string.Equals(m.SourceContainerId, containerId, StringComparison.Ordinal)
                            && (IsAbsorbedConsolidation(m) || freeSlots.GetValueOrDefault(m.TargetContainerId) > 0))
                        .GroupBy(m => m.TargetContainerId, StringComparer.Ordinal)
                        .OrderByDescending(g => stagedByTarget.GetValueOrDefault(g.Key) + directOutByTarget.GetValueOrDefault(g.Key) + g.Count())
                        .ThenByDescending(g => g.Count())
                        .ThenBy(g => g.Key, StringComparer.Ordinal)
                        .SelectMany(g => g)
                        .ToList();

                    foreach (var move in readyFromHere)
                    {
                        var isAbsorbed = IsAbsorbedConsolidation(move);
                        if ((!isAbsorbed && freeSlots.GetValueOrDefault(move.TargetContainerId) <= 0)
                            || !TryTakePlayerSlot(false, out var usedBufferSlot))
                        {
                            continue;
                        }

                        crossMoves.Remove(move);
                        freeSlots[containerId] = freeSlots.GetValueOrDefault(containerId) + 1;
                        if (!isAbsorbed)
                        {
                            freeSlots[move.TargetContainerId] = freeSlots.GetValueOrDefault(move.TargetContainerId) - 1;
                        }
                        var stageOp = AddStageOperation(move, wave, $"Stage to player inventory for transfer to {move.TargetContainerId}.");
                        stagedMoves.Add(new StagedMove(move, stageOp, DestinationReserved: !isAbsorbed, usedBufferSlot));
                        stagingInUse++;
                        peakStagingUsed = Math.Max(peakStagingUsed, stagingInUse);
                        containerProgressed = true;
                        keepIterating = true;
                    }
                }

                // 4. Take direct containerId -> PlayerInventory items when allowed, when this container
                // is full and still has incoming items waiting to deposit into it, OR when piggybacking
                // onto an existing visit with comfortable staging headroom (avoiding a separate return trip
                // later just to grab 1-2 leftover items).
                var hasBlockedDepositsHere = freeSlots.GetValueOrDefault(containerId) <= 0
                    && (stagedMoves.Any(s => string.Equals(s.Move.TargetContainerId, containerId, StringComparison.Ordinal))
                        || directOutOfPlayer.Any(m => string.Equals(m.TargetContainerId, containerId, StringComparison.Ordinal)));
                if (allowTakeDirectIntoPlayer || hasBlockedDepositsHere || (allowPiggybackDirectIntoPlayer && containerProgressed))
                {
                    var minReserve = (allowTakeDirectIntoPlayer || hasBlockedDepositsHere)
                        ? ((crossMoves.Count > 0 || stagedMoves.Count > 0) ? 1 : 0)
                        : ((crossMoves.Count > 0 || stagedMoves.Count > 0) ? Math.Min(15, crossMoves.Count + 1) : 0);
                    foreach (var move in directIntoPlayer.Where(m => string.Equals(m.SourceContainerId, containerId, StringComparison.Ordinal)).ToList())
                    {
                        if (freeSlots.GetValueOrDefault(playerId) <= minReserve) break;
                        if (!TryTakePlayerSlot(false, out _)) break;

                        directIntoPlayer.Remove(move);
                        freeSlots[containerId] = freeSlots.GetValueOrDefault(containerId) + 1;
                        AddDirectOperation(move, wave);
                        containerProgressed = true;
                        keepIterating = true;
                    }
                }
            }

            return containerProgressed;
        }

        // Iterative optimal per-destination wave scheduling:
        // Empty player inventory as much as possible in destinations, take as much as possible before leaving each destination,
        // and break any remaining capacity deadlocks cleanly into waves.
        var maxWaves = Math.Max(256, (directOutOfPlayer.Count + directIntoPlayer.Count + crossMoves.Count + 16) * 8);

        bool IsSaddlebagPair(string? a, string? b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b) || string.Equals(a, b, StringComparison.Ordinal))
            {
                return false;
            }

            if (!containersById.TryGetValue(a, out var snapA) || !containersById.TryGetValue(b, out var snapB))
            {
                return false;
            }

            return (snapA.Type == ContainerType.Saddlebag && snapB.Type == ContainerType.PremiumSaddlebag)
                || (snapA.Type == ContainerType.PremiumSaddlebag && snapB.Type == ContainerType.Saddlebag);
        }

        while ((directOutOfPlayer.Count > 0 || directIntoPlayer.Count > 0 || crossMoves.Count > 0 || stagedMoves.Count > 0)
            && waveIndex < maxWaves)
        {
            var progressed = false;

            // Phase A/B (Bulk-First Visit Selection):
            // Maximize the number of items deposited + grabbed in each container visit, and defer small
            // deposit-only micro-adjustments while other retainers still have bulk grabs (especially if
            // more items for that destination are still waiting to be grabbed from other retainers).
            var playerFreeNow = freeSlots.GetValueOrDefault(playerId);
            var candidateIds = new HashSet<string>(StringComparer.Ordinal);
            foreach (var s in stagedMoves)
            {
                if (IsAbsorbedConsolidation(s.Move) || s.DestinationReserved || freeSlots.GetValueOrDefault(s.Move.TargetContainerId) > 0)
                {
                    candidateIds.Add(s.Move.TargetContainerId);
                }
            }
            foreach (var m in directOutOfPlayer)
            {
                if (IsAbsorbedConsolidation(m) || freeSlots.GetValueOrDefault(m.TargetContainerId) > 0)
                {
                    candidateIds.Add(m.TargetContainerId);
                }
            }
            if (playerFreeNow > 0)
            {
                foreach (var m in crossMoves)
                {
                    if (IsAbsorbedConsolidation(m) || freeSlots.GetValueOrDefault(m.TargetContainerId) > 0)
                    {
                        candidateIds.Add(m.SourceContainerId);
                    }
                }
            }

            var deferredSingleGrabFallbackId = (string?)null;
            if (candidateIds.Count > 0)
            {
                var incomingCrossByTarget = crossMoves
                    .GroupBy(m => m.TargetContainerId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);

                var scoredCandidates = new List<(string ContainerId, int CanDeposit, int CanGrab, int TotalCrossOut, bool HasFutureIncoming, int TotalBatch)>();
                foreach (var cid in candidateIds)
                {
                    var freeHere = freeSlots.GetValueOrDefault(cid);
                    var reservedDeposits = stagedMoves.Count(s =>
                        string.Equals(s.Move.TargetContainerId, cid, StringComparison.Ordinal)
                        && (s.DestinationReserved || IsAbsorbedConsolidation(s.Move)));
                    var unreservedDeposits = stagedMoves.Count(s =>
                        string.Equals(s.Move.TargetContainerId, cid, StringComparison.Ordinal)
                        && !s.DestinationReserved && !IsAbsorbedConsolidation(s.Move))
                        + directOutOfPlayer.Count(m =>
                            string.Equals(m.TargetContainerId, cid, StringComparison.Ordinal)
                            && !IsAbsorbedConsolidation(m));
                    var absorbedDirectOut = directOutOfPlayer.Count(m =>
                        string.Equals(m.TargetContainerId, cid, StringComparison.Ordinal)
                        && IsAbsorbedConsolidation(m));

                    var canDeposit = reservedDeposits + absorbedDirectOut + Math.Min(freeHere, unreservedDeposits);
                    var playerFreeAfterDeposit = playerFreeNow + canDeposit;

                    // Compute exact grabbable count: each target container can only accept up to its current freeSlots.
                    var readyCrossOut = 0;
                    var totalCrossOut = 0;
                    foreach (var g in crossMoves
                        .Where(m => string.Equals(m.SourceContainerId, cid, StringComparison.Ordinal))
                        .GroupBy(m => m.TargetContainerId, StringComparer.Ordinal))
                    {
                        var groupCount = g.Count();
                        totalCrossOut += groupCount;
                        var absorbed = g.Count(IsAbsorbedConsolidation);
                        var nonAbsorbed = groupCount - absorbed;
                        readyCrossOut += absorbed + Math.Min(nonAbsorbed, freeSlots.GetValueOrDefault(g.Key));
                    }

                    var canGrab = Math.Min(playerFreeAfterDeposit, readyCrossOut);
                    var totalBatch = canDeposit + canGrab;
                    if (totalBatch <= 0) continue;

                    var hasFutureIncoming = incomingCrossByTarget.GetValueOrDefault(cid) > 0;
                    scoredCandidates.Add((cid, canDeposit, canGrab, totalCrossOut, hasFutureIncoming, totalBatch));
                }

                if (scoredCandidates.Count > 0)
                {
                    var anyBulkGrabsRemaining = playerFreeNow > 0 && scoredCandidates.Any(c => c.CanGrab > 1);
                    // Defer deposit-only stops when more items for them are still sitting in other retainers
                    // and PlayerInventory still has free space to grab those items first.
                    var preferred = anyBulkGrabsRemaining
                        ? scoredCandidates.Where(c => c.CanGrab > 1 || (c.CanDeposit > 0 && !c.HasFutureIncoming)).ToList()
                        : scoredCandidates;
                    if (preferred.Count == 0)
                    {
                        preferred = scoredCandidates;
                    }

                    // If PlayerInventory is full (0 free slots), we must pick a container where we can deposit first.
                    if (playerFreeNow <= 0)
                    {
                        preferred = preferred.Where(c => c.CanDeposit > 0).ToList();
                    }

                    var best = preferred
                        .OrderByDescending(c => IsSaddlebagPair(lastVisitedContainerId, c.ContainerId))
                        .ThenByDescending(c => c.TotalBatch)
                        .ThenByDescending(c => c.CanDeposit)
                        .ThenByDescending(c => c.CanGrab)
                        .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                        .FirstOrDefault();

                    // Avoid visiting a container just to grab 1 item when it has more items blocked by a tight target
                    // that can be cleared first in Phase C / D1 so we can grab everything in a single trip.
                    var shouldDeferPartialSingleGrab = !string.IsNullOrEmpty(best.ContainerId)
                        && !IsSaddlebagPair(lastVisitedContainerId, best.ContainerId)
                        && best.CanDeposit == 0
                        && best.CanGrab == 1
                        && best.TotalCrossOut > 1
                        && playerFreeNow >= 2
                        && crossMoves
                            .Where(m => string.Equals(m.SourceContainerId, best.ContainerId, StringComparison.Ordinal) && !IsAbsorbedConsolidation(m))
                            .Select(m => m.TargetContainerId)
                            .Distinct(StringComparer.Ordinal)
                            .Any(targetId =>
                                crossMoves.Any(o => string.Equals(o.SourceContainerId, targetId, StringComparison.Ordinal))
                                || directIntoPlayer.Any(o => string.Equals(o.SourceContainerId, targetId, StringComparison.Ordinal)));

                    if (shouldDeferPartialSingleGrab)
                    {
                        deferredSingleGrabFallbackId = best.ContainerId;
                    }
                    else if (!string.IsNullOrEmpty(best.ContainerId)
                        && VisitContainer(
                            best.ContainerId,
                            waveIndex,
                            allowTakeCross: true,
                            allowTakeDirectIntoPlayer: crossMoves.Count == 0 && stagedMoves.Count == 0,
                            allowPiggybackDirectIntoPlayer: true))
                    {
                        lastVisitedContainerId = best.ContainerId;
                        progressed = true;
                    }
                }
            }

            // Phase C: Pull direct Retainer -> PlayerInventory moves when all cross-moves are done, OR when pulling
            // frees space in a full container that other moves are waiting to deposit into (preserving >= 1 staging slot).
            if (!progressed && directIntoPlayer.Count > 0 && freeSlots.GetValueOrDefault(playerId) > 0)
            {
                var allCrossDone = crossMoves.Count == 0 && stagedMoves.Count == 0;
                var awaitedByDeposits = crossMoves.Select(m => m.TargetContainerId)
                    .Concat(directOutOfPlayer.Select(m => m.TargetContainerId))
                    .Concat(stagedMoves.Where(s => !s.DestinationReserved).Select(s => s.Move.TargetContainerId))
                    .ToHashSet(StringComparer.Ordinal);

                var sourcesToPull = directIntoPlayer
                    .Where(m => allCrossDone || awaitedByDeposits.Contains(m.SourceContainerId))
                    .GroupBy(m => m.SourceContainerId, StringComparer.Ordinal)
                    .OrderByDescending(g => IsSaddlebagPair(lastVisitedContainerId, g.Key))
                    .ThenByDescending(g =>
                        containersById.TryGetValue(g.Key, out var s)
                        && s.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag
                            ? directIntoPlayer.Count(m =>
                                (allCrossDone || awaitedByDeposits.Contains(m.SourceContainerId))
                                && containersById.TryGetValue(m.SourceContainerId, out var ms)
                                && ms.Type is ContainerType.Saddlebag or ContainerType.PremiumSaddlebag)
                            : g.Count())
                    .ThenByDescending(g => g.Count())
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Key)
                    .ToList();

                foreach (var srcId in sourcesToPull)
                {
                    if (VisitContainer(srcId, waveIndex, allowTakeCross: true, allowTakeDirectIntoPlayer: true))
                    {
                        lastVisitedContainerId = srcId;
                        progressed = true;
                    }
                }
            }

            // Phase D: Break any remaining capacity deadlock cleanly into waves.
            if (!progressed)
            {
                var awaitedDestinations = crossMoves.Select(m => m.TargetContainerId)
                    .Concat(directOutOfPlayer.Select(m => m.TargetContainerId))
                    .Concat(stagedMoves.Where(s => !s.DestinationReserved).Select(s => s.Move.TargetContainerId))
                    .ToHashSet(StringComparer.Ordinal);

                // D1: Stage as many items as fit from a full awaited source container into PlayerInventory
                // in a single bulk wave instead of small half-sized micro-waves.
                var breakSource = crossMoves
                    .Where(m => awaitedDestinations.Contains(m.SourceContainerId))
                    .GroupBy(m => m.SourceContainerId, StringComparer.Ordinal)
                    .OrderByDescending(g => g.Count())
                    .ThenBy(g => g.Key, StringComparer.Ordinal)
                    .Select(g => g.Key)
                    .FirstOrDefault()
                    ?? crossMoves.FirstOrDefault()?.SourceContainerId;

                if (breakSource is not null && freeSlots.GetValueOrDefault(playerId) > 0)
                {
                    var breakCandidates = crossMoves
                        .Where(m => string.Equals(m.SourceContainerId, breakSource, StringComparison.Ordinal))
                        .GroupBy(m => m.TargetContainerId, StringComparer.Ordinal)
                        .OrderByDescending(g => g.Count())
                        .ThenBy(g => g.Key, StringComparer.Ordinal)
                        .SelectMany(g => g)
                        .ToList();
                    var maxWaveBreak = Math.Max(1, Math.Min(breakCandidates.Count, freeSlots.GetValueOrDefault(playerId)));
                    var stagedInDeadlockWave = 0;

                    foreach (var candidate in breakCandidates)
                    {
                        if (stagedInDeadlockWave >= maxWaveBreak) break;
                        var gotSlot = TryTakePlayerSlot(bufferOnly: true, out var usedBufferSlot);
                        if (!gotSlot)
                        {
                            gotSlot = TryTakePlayerSlot(bufferOnly: false, out usedBufferSlot);
                            if (gotSlot)
                            {
                                warnings.Add("Broke capacity conflict into waves using available player inventory staging slots.");
                            }
                        }

                        if (!gotSlot) break;

                        crossMoves.Remove(candidate);
                        freeSlots[candidate.SourceContainerId] = freeSlots.GetValueOrDefault(candidate.SourceContainerId) + 1;
                        var stageOp = AddStageOperation(
                            candidate,
                            waveIndex,
                            $"Wave {waveIndex + 1}: stage to player inventory to break capacity conflict for transfer to {candidate.TargetContainerId}.");
                        stagedMoves.Add(new StagedMove(candidate, stageOp, DestinationReserved: false, usedBufferSlot));
                        stagingInUse++;
                        peakStagingUsed = Math.Max(peakStagingUsed, stagingInUse);
                        stagedInDeadlockWave++;
                        progressed = true;
                    }
                }

                // D1b: If no crossMove could break the deadlock, pull a directIntoPlayer move from an awaited
                // full container using any remaining free player slot (even if only 1 free slot remains).
                if (!progressed && directIntoPlayer.Count > 0 && freeSlots.GetValueOrDefault(playerId) > 0)
                {
                    var directBreak = directIntoPlayer.FirstOrDefault(m => awaitedDestinations.Contains(m.SourceContainerId))
                        ?? directIntoPlayer[0];
                    if (TryTakePlayerSlot(false, out _))
                    {
                        directIntoPlayer.Remove(directBreak);
                        freeSlots[directBreak.SourceContainerId] = freeSlots.GetValueOrDefault(directBreak.SourceContainerId) + 1;
                        AddDirectOperation(directBreak, waveIndex);
                        progressed = true;
                    }
                }

                // D2: If a destination D is full and items in PlayerInventory (directOutOfPlayer or stagedMoves)
                // want to go to D while D has outgoing moves waiting to be cleared, park those PlayerInventory items
                // into the emptiest available retainer to free maximum PlayerInventory space, then take as many
                // items as possible away from D in the next wave to make room.
                if (!progressed)
                {
                    var blockedFullDests = directOutOfPlayer
                        .Where(m => !IsAbsorbedConsolidation(m) && freeSlots.GetValueOrDefault(m.TargetContainerId) <= 0)
                        .Select(m => m.TargetContainerId)
                        .Concat(stagedMoves
                            .Where(s => !IsAbsorbedConsolidation(s.Move) && !s.DestinationReserved && freeSlots.GetValueOrDefault(s.Move.TargetContainerId) <= 0)
                            .Select(s => s.Move.TargetContainerId))
                        .Where(destId => crossMoves.Any(m => string.Equals(m.SourceContainerId, destId, StringComparison.Ordinal))
                            || directIntoPlayer.Any(m => string.Equals(m.SourceContainerId, destId, StringComparison.Ordinal)))
                        .GroupBy(id => id, StringComparer.Ordinal)
                        .OrderByDescending(g => g.Count())
                        .ThenBy(g => g.Key, StringComparer.Ordinal)
                        .Select(g => g.Key)
                        .ToList();

                    foreach (var fullDestId in blockedFullDests)
                    {
                        var emptiestContainer = state.Containers
                            .Select(c => c.Snapshot)
                            .Where(c => c.IsAvailable
                                && c.Type is ContainerType.Retainer or ContainerType.Saddlebag or ContainerType.PremiumSaddlebag
                                && !string.Equals(c.ContainerId, playerId, StringComparison.Ordinal)
                                && !string.Equals(c.ContainerId, fullDestId, StringComparison.Ordinal)
                                && freeSlots.GetValueOrDefault(c.ContainerId) > 0)
                            .OrderByDescending(c => c.Type == ContainerType.Retainer)
                            .ThenByDescending(c => freeSlots.GetValueOrDefault(c.ContainerId))
                            .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                            .FirstOrDefault();

                        if (emptiestContainer is null) continue;
                        var parkId = emptiestContainer.ContainerId;
                        var parkedCount = 0;

                        // Park as many directOutOfPlayer items bound for fullDestId as fit in the emptiest retainer.
                        foreach (var blockedOut in directOutOfPlayer
                            .Where(m => string.Equals(m.TargetContainerId, fullDestId, StringComparison.Ordinal))
                            .ToList())
                        {
                            if (freeSlots.GetValueOrDefault(parkId) <= 0) break;

                            directOutOfPlayer.Remove(blockedOut);
                            freeSlots[parkId] = freeSlots.GetValueOrDefault(parkId) - 1;
                            ReleasePlayerSlot(IsPlayerBufferSlot(blockedOut.OriginalStack, playerContainer));
                            var reqRetainer = GetRetainerId(parkId);
                            RecordRetainer(reqRetainer);

                            operations.Add(new MoveOperation
                            {
                                OperationId = NextOpId(),
                                Kind = MoveOperationKind.DirectMove,
                                ItemId = blockedOut.OriginalStack.ItemId,
                                IdentityKey = blockedOut.OriginalStack.IdentityKey,
                                Quantity = blockedOut.OriginalStack.Quantity,
                                SourceContainerId = playerId,
                                SourceSubContainerKey = blockedOut.OriginalStack.SubContainerKey,
                                SourceSlotIndex = blockedOut.OriginalStack.SlotIndex,
                                DestinationContainerId = parkId,
                                RequiredRetainerId = reqRetainer,
                                WaveIndex = waveIndex,
                                Reason = $"Wave {waveIndex + 1}: park in emptiest retainer ({emptiestContainer.DisplayName}) to free space for clearing {fullDestId}.",
                            });

                            crossMoves.Add(new PlannedItemPlacement
                            {
                                OriginalStack = new ItemStack
                                {
                                    ContainerId = parkId,
                                    SubContainerKey = "Staging",
                                    SlotIndex = -1,
                                    ItemId = blockedOut.OriginalStack.ItemId,
                                    Quantity = blockedOut.OriginalStack.Quantity,
                                    IsHq = blockedOut.OriginalStack.IsHq,
                                    IdentityKey = blockedOut.OriginalStack.IdentityKey,
                                },
                                SourceContainerId = parkId,
                                TargetContainerId = blockedOut.TargetContainerId,
                                PlannedQuantity = blockedOut.PlannedQuantity,
                                ChangeKind = PlannedChangeKind.Moved,
                                Disposition = blockedOut.Disposition,
                                Reason = blockedOut.Reason,
                            });
                            parkedCount++;
                            progressed = true;
                        }

                        // Park as many stagedMoves bound for fullDestId as fit in the emptiest retainer.
                        foreach (var parkedStaged in stagedMoves
                            .Where(s => string.Equals(s.Move.TargetContainerId, fullDestId, StringComparison.Ordinal))
                            .ToList())
                        {
                            if (freeSlots.GetValueOrDefault(parkId) <= 0) break;

                            stagedMoves.Remove(parkedStaged);
                            if (parkedStaged.DestinationReserved)
                            {
                                freeSlots[parkedStaged.Move.TargetContainerId] = freeSlots.GetValueOrDefault(parkedStaged.Move.TargetContainerId) + 1;
                            }
                            freeSlots[parkId] = freeSlots.GetValueOrDefault(parkId) - 1;
                            ReleasePlayerSlot(parkedStaged.UsedBufferSlot);
                            stagingInUse--;

                            var reqRetainer = GetRetainerId(parkId);
                            RecordRetainer(reqRetainer);
                            operations.Add(new MoveOperation
                            {
                                OperationId = NextOpId(),
                                Kind = MoveOperationKind.DepositFromPlayer,
                                ItemId = parkedStaged.Move.OriginalStack.ItemId,
                                IdentityKey = parkedStaged.Move.OriginalStack.IdentityKey,
                                Quantity = parkedStaged.Move.OriginalStack.Quantity,
                                SourceContainerId = playerId,
                                SourceSubContainerKey = "Staging",
                                SourceSlotIndex = -1,
                                DestinationContainerId = parkId,
                                RequiredRetainerId = reqRetainer,
                                DependsOnOperationIds = [parkedStaged.StageOp.OperationId],
                                WaveIndex = waveIndex,
                                Reason = $"Wave {waveIndex + 1}: park in emptiest retainer ({emptiestContainer.DisplayName}) to free space for clearing {fullDestId}.",
                            });

                            crossMoves.Add(new PlannedItemPlacement
                            {
                                OriginalStack = new ItemStack
                                {
                                    ContainerId = parkId,
                                    SubContainerKey = "Staging",
                                    SlotIndex = -1,
                                    ItemId = parkedStaged.Move.OriginalStack.ItemId,
                                    Quantity = parkedStaged.Move.OriginalStack.Quantity,
                                    IsHq = parkedStaged.Move.OriginalStack.IsHq,
                                    IdentityKey = parkedStaged.Move.OriginalStack.IdentityKey,
                                },
                                SourceContainerId = parkId,
                                TargetContainerId = parkedStaged.Move.TargetContainerId,
                                PlannedQuantity = parkedStaged.Move.PlannedQuantity,
                                ChangeKind = PlannedChangeKind.Moved,
                                Disposition = parkedStaged.Move.Disposition,
                                Reason = parkedStaged.Move.Reason,
                            });
                            parkedCount++;
                            progressed = true;
                        }

                        // Immediately take as many things away from fullDestId as possible into the newly-freed PlayerInventory slots!
                        if (parkedCount > 0 && freeSlots.GetValueOrDefault(playerId) > 0)
                        {
                            waveIndex++;
                            foreach (var outgoing in crossMoves
                                .Where(m => string.Equals(m.SourceContainerId, fullDestId, StringComparison.Ordinal))
                                .ToList())
                            {
                                if (!TryTakePlayerSlot(false, out var usedBufferSlot)) break;
                                crossMoves.Remove(outgoing);
                                freeSlots[fullDestId] = freeSlots.GetValueOrDefault(fullDestId) + 1;
                                var isAbsorbed = IsAbsorbedConsolidation(outgoing);
                                var hasRoomAtTarget = !isAbsorbed && freeSlots.GetValueOrDefault(outgoing.TargetContainerId) > 0;
                                if (hasRoomAtTarget)
                                {
                                    freeSlots[outgoing.TargetContainerId] = freeSlots.GetValueOrDefault(outgoing.TargetContainerId) - 1;
                                }
                                var stageOp = AddStageOperation(
                                    outgoing,
                                    waveIndex,
                                    $"Wave {waveIndex + 1}: clear {fullDestId} to make room for parked items.");
                                stagedMoves.Add(new StagedMove(outgoing, stageOp, DestinationReserved: hasRoomAtTarget, usedBufferSlot));
                                stagingInUse++;
                                peakStagingUsed = Math.Max(peakStagingUsed, stagingInUse);
                            }

                            foreach (var outgoingDirect in directIntoPlayer
                                .Where(m => string.Equals(m.SourceContainerId, fullDestId, StringComparison.Ordinal))
                                .ToList())
                            {
                                if (freeSlots.GetValueOrDefault(playerId) <= (crossMoves.Count > 0 || stagedMoves.Count > 0 ? 1 : 0)) break;
                                if (!TryTakePlayerSlot(false, out _)) break;
                                directIntoPlayer.Remove(outgoingDirect);
                                freeSlots[fullDestId] = freeSlots.GetValueOrDefault(fullDestId) + 1;
                                AddDirectOperation(outgoingDirect, waveIndex);
                            }
                            break;
                        }
                    }
                }
            }

            if (!progressed && deferredSingleGrabFallbackId is not null)
            {
                if (VisitContainer(
                    deferredSingleGrabFallbackId,
                    waveIndex,
                    allowTakeCross: true,
                    allowTakeDirectIntoPlayer: crossMoves.Count == 0 && stagedMoves.Count == 0,
                    allowPiggybackDirectIntoPlayer: true))
                {
                    progressed = true;
                }
            }

            if (!progressed)
            {
                return BuildDeadlockResult(
                    waveIndex,
                    operations,
                    retainerVisitOrder,
                    initialFreePlayerSlots,
                    peakStagingUsed,
                    stagingInUse,
                    playerId,
                    containersById,
                    freeSlots,
                    directOutOfPlayer,
                    directIntoPlayer,
                    crossMoves,
                    stagedMoves,
                    warnings,
                    reachedMaxWaves: false);
            }

            waveIndex++;
        }

        if (directOutOfPlayer.Count > 0 || directIntoPlayer.Count > 0 || crossMoves.Count > 0 || stagedMoves.Count > 0)
        {
            return BuildDeadlockResult(
                waveIndex,
                operations,
                retainerVisitOrder,
                initialFreePlayerSlots,
                peakStagingUsed,
                stagingInUse,
                playerId,
                containersById,
                freeSlots,
                directOutOfPlayer,
                directIntoPlayer,
                crossMoves,
                stagedMoves,
                warnings,
                reachedMaxWaves: true);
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

    private static MoveGraph BuildDeadlockResult(
        int waveIndex,
        List<MoveOperation> operations,
        List<ulong> retainerVisitOrder,
        int initialFreePlayerSlots,
        int peakStagingUsed,
        int stagingInUse,
        string playerId,
        Dictionary<string, ContainerSnapshot> containersById,
        Dictionary<string, int> freeSlots,
        List<PlannedItemPlacement> directOutOfPlayer,
        List<PlannedItemPlacement> directIntoPlayer,
        List<PlannedItemPlacement> crossMoves,
        List<StagedMove> stagedMoves,
        List<string> warnings,
        bool reachedMaxWaves)
    {
        string NameOf(string id) => containersById.TryGetValue(id, out var c) ? c.DisplayName : id;

        var blockedTransfers = new List<MoveGraphBlockedTransfer>();

        foreach (var g in stagedMoves
            .GroupBy(s => s.Move.TargetContainerId, StringComparer.Ordinal)
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key, StringComparer.Ordinal))
        {
            blockedTransfers.Add(new MoveGraphBlockedTransfer
            {
                SourceContainerId = playerId,
                SourceContainerName = NameOf(playerId),
                DestinationContainerId = g.Key,
                DestinationContainerName = NameOf(g.Key),
                ItemCount = g.Count(),
                IsStagedInPlayer = true,
            });
        }

        foreach (var g in directOutOfPlayer
            .Concat(directIntoPlayer)
            .Concat(crossMoves)
            .GroupBy(m => (m.SourceContainerId, m.TargetContainerId))
            .OrderByDescending(g => g.Count())
            .ThenBy(g => g.Key.SourceContainerId, StringComparer.Ordinal)
            .ThenBy(g => g.Key.TargetContainerId, StringComparer.Ordinal))
        {
            blockedTransfers.Add(new MoveGraphBlockedTransfer
            {
                SourceContainerId = g.Key.SourceContainerId,
                SourceContainerName = NameOf(g.Key.SourceContainerId),
                DestinationContainerId = g.Key.TargetContainerId,
                DestinationContainerName = NameOf(g.Key.TargetContainerId),
                ItemCount = g.Count(),
                IsStagedInPlayer = false,
            });
        }

        var involvedIds = new HashSet<string>(StringComparer.Ordinal) { playerId };
        foreach (var t in blockedTransfers)
        {
            involvedIds.Add(t.SourceContainerId);
            involvedIds.Add(t.DestinationContainerId);
        }

        var involvedContainers = involvedIds
            .Where(containersById.ContainsKey)
            .Select(id =>
            {
                var c = containersById[id];
                var free = freeSlots.GetValueOrDefault(id);
                var occupied = Math.Clamp(c.Capacity - free, 0, c.Capacity);
                return new MoveGraphContainerFillSnapshot
                {
                    ContainerId = id,
                    ContainerName = c.DisplayName,
                    OccupiedSlots = occupied,
                    Capacity = c.Capacity,
                };
            })
            .OrderBy(c => c.FreeSlots)
            .ThenBy(c => c.ContainerName, StringComparer.Ordinal)
            .ToList();

        var blockedTargets = crossMoves.Select(m => m.TargetContainerId)
            .Concat(directOutOfPlayer.Select(m => m.TargetContainerId))
            .Concat(stagedMoves.Select(s => s.Move.TargetContainerId))
            .Distinct(StringComparer.Ordinal)
            .Select(id => containersById.TryGetValue(id, out var c) ? $"{c.DisplayName} ({c.Capacity - freeSlots.GetValueOrDefault(id)}/{c.Capacity})" : id)
            .Take(3)
            .ToList();
        var targetSummary = blockedTargets.Count > 0 ? $" Blocked destinations: {string.Join(", ", blockedTargets)}." : string.Empty;
        var reason = reachedMaxWaves
            ? $"Wave scheduling limit reached without resolving remaining transfers.{targetSummary}"
            : freeSlots.GetValueOrDefault(playerId) <= 0 && crossMoves.Count > 0
                ? $"Insufficient player inventory staging space (0 free slots available for cross-container transfer).{targetSummary}"
                : $"Capacity deadlock: destination container(s) are full and no pending outgoing moves can clear space first.{targetSummary}";

        return new MoveGraph
        {
            Operations = operations,
            RetainersToVisit = retainerVisitOrder,
            InitialFreePlayerSlots = initialFreePlayerSlots,
            PeakStagingSlotsUsed = peakStagingUsed,
            IsFeasible = false,
            InfeasibilityReason = reason,
            Deadlock = new MoveGraphDeadlockInfo
            {
                StalledAtWaveIndex = waveIndex,
                CompletedOperationCount = operations.Count,
                PlayerFreeSlotsAtDeadlock = freeSlots.GetValueOrDefault(playerId),
                PlayerStagedItemsAtDeadlock = stagingInUse,
                Reason = reason,
                BlockedTransfers = blockedTransfers,
                InvolvedContainers = involvedContainers,
            },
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
