namespace RetainerMaid.Core.ExecutionPlanner;

public enum UIContextType
{
    None = 0,
    RetainerBellMenu = 1,
    RetainerOpen = 2,
    SaddlebagOpen = 3,
}

public readonly record struct UIContext(
    UIContextType Type,
    string? RetainerId = null,
    ContainerType? SaddlebagTab = null)
{
    public static UIContext None => new(UIContextType.None);
    public static UIContext RetainerBellMenu => new(UIContextType.RetainerBellMenu);
    public static UIContext ForRetainer(string retainerId) => new(UIContextType.RetainerOpen, RetainerId: retainerId);
    public static UIContext ForSaddlebag(ContainerType tab) => new(UIContextType.SaddlebagOpen, SaddlebagTab: tab);
}

/// <summary>
/// Phase 3: Deterministic Plan Solver (Virtual Simulation).
/// Operates exclusively on a deep-cloned mutable VirtualState initialized from FrozenInitialState.
/// Produces deterministic, atomic ExecutionPlan steps with explicit UI context transitions,
/// saddlebag tab granularity, 80% buffer diversion, full-inventory diversion, and deadlock guards.
/// </summary>
public sealed class DeterministicPlanSolver
{
    private const int MaxPasses = 50;

    private static readonly ContainerType[] SaddlebagTabOrder =
    [
        ContainerType.SaddlebagStandardTab1,
        ContainerType.SaddlebagStandardTab2,
        ContainerType.SaddlebagPremiumTab1,
        ContainerType.SaddlebagPremiumTab2,
    ];

    private sealed class SolverContext
    {
        public required VirtualState State { get; set; }
        public required Dictionary<string, ContainerId> TargetMap { get; init; }
        public required IReadOnlyList<string> RetainerOrder { get; init; }
        public List<AtomicAction> Steps { get; } = [];
        public List<UntouchedUniqueItemRecord> UntouchedUniqueItems { get; } = [];
        public List<IgnoredItemRecord> IgnoredUnmovableItems { get; } = [];
        public UIContext CurrentUI { get; set; } = UIContext.None;
        public HashSet<string> StateHistory { get; } = new(StringComparer.Ordinal);
    }

    public PlannerResult<ExecutionPlan> Solve(
        WorldStateSnapshot frozenInitial,
        TargetPlan frozenTarget,
        IReadOnlyList<string> retainerOrder,
        UniqueConflictPolicy uniqueConflictPolicy = UniqueConflictPolicy.LeaveUntouched,
        IReadOnlyDictionary<string, ContainerId>? explicitInstanceTargets = null)
    {
        ArgumentNullException.ThrowIfNull(frozenInitial);
        ArgumentNullException.ThrowIfNull(frozenTarget);
        ArgumentNullException.ThrowIfNull(retainerOrder);

        var ctx = InitSolverContext(frozenInitial, frozenTarget, retainerOrder, explicitInstanceTargets);

        // Guard against unresolvable unique-item conflicts (Equipped/Armoury, locked/staying PlayerInventory, or destination).
        ApplyStaticUniqueConflictGuards(ctx);

        if (uniqueConflictPolicy == UniqueConflictPolicy.BlockPlanning && ctx.UntouchedUniqueItems.Count > 0)
        {
            return PlannerResult<ExecutionPlan>.Fail(BuildUniqueConflictError(ctx.UntouchedUniqueItems));
        }

        // Prune any items targeting permanently full containers (0 free slots and 0 movable items leaving).
        IgnoreItemsTargetingPermanentlyFullContainers(ctx);

        if (CountMisplacedItems(ctx) == 0)
        {
            return PlannerResult<ExecutionPlan>.Ok(new ExecutionPlan(
                [],
                frozenInitial,
                frozenTarget,
                retainerOrder,
                ctx.UntouchedUniqueItems,
                ctx.IgnoredUnmovableItems));
        }

        if (TotalGlobalFreeSlots(ctx.State) == 0)
        {
            IgnoreAllRemainingMisplacedItems(ctx, "All containers are 100% full; item left untouched.");
            return PlannerResult<ExecutionPlan>.Ok(new ExecutionPlan(
                [],
                frozenInitial,
                frozenTarget,
                retainerOrder,
                ctx.UntouchedUniqueItems,
                ctx.IgnoredUnmovableItems));
        }

        // Step 0: Flush any items currently in PlayerInventory that belong in Saddlebags
        FlushPlayerToSaddlebags(ctx);

        const int currentIndex = 0;
        var passCount = 0;

        // Track last checkpoint where misplaced count strictly decreased so cycles never emit wasted steps.
        var bestMisplacedCount = CountMisplacedItems(ctx);
        var checkpointStepCount = ctx.Steps.Count;
        var checkpointUI = ctx.CurrentUI;
        var checkpointState = ctx.State.ToSnapshot(frozenInitial.Timestamp);
        var checkpointTargetMap = new Dictionary<string, ContainerId>(ctx.TargetMap, StringComparer.Ordinal);

        while (CountMisplacedItems(ctx) > 0)
        {
            var passStartStepCount = ctx.Steps.Count;

            // Pull items from Saddlebags into PlayerInventory if they belong to Retainers/Player and space allows
            PullMisplacedFromSaddlebags(ctx, currentIndex);

            for (var stepOffset = 0; stepOffset < retainerOrder.Count; stepOffset++)
            {
                var idx = (currentIndex + stepOffset) % retainerOrder.Count;
                var retainerId = retainerOrder[idx];

                if (!RetainerNeedsVisit(ctx, retainerId))
                {
                    continue;
                }

                ProcessRetainer(ctx, idx);
                FlushPlayerToSaddlebags(ctx);

                // Check Full-Inventory No-Drop Diversion before moving to next retainer
                if (ctx.State.PlayerInventory.FreeSlots() == 0)
                {
                    var nextIdx = FindNextActiveRetainerIndex(ctx, idx);
                    if (nextIdx is { } resolvedNextIdx)
                    {
                        var nextRetainerId = retainerOrder[resolvedNextIdx];
                        if (CountItemsInPlayerFor(ctx, nextRetainerId) == 0)
                        {
                            var divertTarget = SelectFullInventoryDiversionTarget(ctx, idx);
                            if (divertTarget is not null)
                            {
                                ctx.Steps.Add(AtomicAction.DiversionNotice(
                                    DiversionReason.FullInventoryNoDropAtNext,
                                    divertTarget));

                                var divertIdx = IndexOfRetainer(retainerOrder, divertTarget);
                                ProcessRetainer(ctx, divertIdx);
                                FlushPlayerToSaddlebags(ctx);

                                // Return to interrupted retainer if it still has pending work
                                if (RetainerNeedsVisit(ctx, retainerId))
                                {
                                    ProcessRetainer(ctx, idx);
                                    FlushPlayerToSaddlebags(ctx);
                                }
                            }
                        }
                    }
                }
            }

            // Flush any saddlebag-bound items that remain in PlayerInventory
            FlushPlayerToSaddlebags(ctx);

            // Update progress checkpoint whenever misplaced count strictly drops
            var currentMisplaced = CountMisplacedItems(ctx);
            if (currentMisplaced < bestMisplacedCount)
            {
                bestMisplacedCount = currentMisplaced;
                checkpointStepCount = ctx.Steps.Count;
                checkpointUI = ctx.CurrentUI;
                checkpointState = ctx.State.ToSnapshot(frozenInitial.Timestamp);
                checkpointTargetMap = new Dictionary<string, ContainerId>(ctx.TargetMap, StringComparer.Ordinal);
            }

            if (currentMisplaced == 0)
            {
                break;
            }

            // If still misplaced and zero steps were emitted in this pass:
            // 1. Try 80% buffer diversion if PlayerInventory is full
            // 2. Try locking any residual unique-blocked items
            // 3. Try ignoring items targeting permanently full containers
            // 4. Otherwise ignore remaining unmovable items and finish cleanly (0% deadlocks).
            if (ctx.Steps.Count == passStartStepCount)
            {
                if (ctx.State.PlayerInventory.FreeSlots() == 0 && ExecuteBufferDiversion(ctx, originRetainerId: null))
                {
                    continue;
                }

                if (LockResidualUniqueBlockedItems(ctx))
                {
                    if (uniqueConflictPolicy == UniqueConflictPolicy.BlockPlanning)
                    {
                        return PlannerResult<ExecutionPlan>.Fail(BuildUniqueConflictError(ctx.UntouchedUniqueItems));
                    }

                    continue;
                }

                if (IgnoreItemsTargetingPermanentlyFullContainers(ctx))
                {
                    continue;
                }

                IgnoreAllRemainingMisplacedItems(ctx, "Item could not be moved due to space or container constraints; left untouched.");
                break;
            }

            // Cycle / Max-Pass Guard: roll back any no-progress tail steps to last checkpoint and ignore remaining unmovable items.
            passCount += 1;
            var stateHash = ctx.State.ComputeCanonicalStateHash();
            if (!ctx.StateHistory.Add(stateHash) || passCount >= MaxPasses)
            {
                if (ctx.Steps.Count > checkpointStepCount)
                {
                    ctx.Steps.RemoveRange(checkpointStepCount, ctx.Steps.Count - checkpointStepCount);
                    ctx.CurrentUI = checkpointUI;
                    RestoreContextFromCheckpoint(ctx, checkpointState, checkpointTargetMap);
                }

                IgnoreAllRemainingMisplacedItems(ctx, "Item could not be moved without cycling; left untouched.");
                break;
            }
        }

        CloseAllUI(ctx);
        return PlannerResult<ExecutionPlan>.Ok(new ExecutionPlan(
            ctx.Steps,
            frozenInitial,
            frozenTarget,
            retainerOrder,
            ctx.UntouchedUniqueItems,
            ctx.IgnoredUnmovableItems));
    }

    private static bool CanStageInPlayerInventory(SolverContext ctx, ItemInstance item)
    {
        if (!item.IsUnique)
        {
            return true;
        }

        if (item.ItemId != 0 && ctx.State.ReadOnlyPlayerUniqueIds.Contains(item.ItemId))
        {
            return false;
        }

        return !ctx.State.HasUniqueConflict(ContainerId.PlayerInventory, item);
    }

    private static bool CanDepositInContainer(SolverContext ctx, ContainerId containerId, ItemInstance item)
    {
        if (!item.IsUnique)
        {
            return true;
        }

        return !ctx.State.HasUniqueConflict(containerId, item);
    }

    /// <summary>
    /// Guards against unresolvable unique-item conflicts before solving:
    /// 1. Blocking copy in Equipped Gear / Armoury Chest (ReadOnlyPlayerUniqueIds) -> Unresolvable.
    /// 2. Blocking copy in PlayerInventory that is Locked or Staying -> Unresolvable.
    ///    (Unlocked/Planned copies in PlayerInventory leaving for another container ARE resolvable via ordering!)
    /// 3. Blocking copy in destination uniqueness domain that is Locked or Staying, or duplicate target claim -> Unresolvable.
    /// </summary>
    private static void ApplyStaticUniqueConflictGuards(SolverContext ctx)
    {
        var claimedDestinationDomains = new HashSet<(string Domain, string UniqueKey)>();

        var misplacedUnique = ctx.State.Containers
            .OrderBy(kv => kv.Key)
            .SelectMany(kv => kv.Value.Items
                .Where(i => !i.IsLocked && i.IsUnique && ctx.TargetMap[i.InstanceId] != kv.Key)
                .OrderBy(i => i.SourceSlot)
                .ThenBy(i => i.InstanceId, StringComparer.Ordinal)
                .Select(i => (Source: kv.Key, Item: i)))
            .ToList();

        foreach (var (source, item) in misplacedUnique)
        {
            var dest = ctx.TargetMap[item.InstanceId];
            var destDomain = dest.GetUniquenessDomain();

            // 1. Read-only player-side Unique lock (Equipped Gear / Armoury Chest) blocks staging through PlayerInventory
            if (source.Type != ContainerType.PlayerInventory &&
                item.ItemId != 0 &&
                ctx.State.ReadOnlyPlayerUniqueIds.Contains(item.ItemId))
            {
                var loc = ctx.State.GetReadOnlyUniqueLocation(item.ItemId);
                MarkUniqueItemUntouched(
                    ctx,
                    source,
                    item,
                    dest,
                    blockingCopyLocation: loc,
                    reason: $"Unique item '{item.ItemName}' (ID {item.ItemId}) is blocked by a copy in {loc} and cannot stage through Player Inventory.");
                continue;
            }

            // 2. Destination domain already has a Locked or Staying copy of this Unique item
            var blockingDestCopy = ctx.State.FindConflictingUniqueItemInDomain(dest, item);
            if (blockingDestCopy is not null)
            {
                var destCopyStaying = blockingDestCopy.IsLocked ||
                    string.Equals(
                        ctx.TargetMap.GetValueOrDefault(blockingDestCopy.InstanceId, blockingDestCopy.SourceSlot.Container).GetUniquenessDomain(),
                        destDomain,
                        StringComparison.Ordinal);

                if (destCopyStaying)
                {
                    var loc = FormatContainerLocation(blockingDestCopy.SourceSlot);
                    MarkUniqueItemUntouched(
                        ctx,
                        source,
                        item,
                        dest,
                        blockingCopyLocation: loc,
                        reason: $"Unique item '{item.ItemName}' is already present in destination {loc}.");
                    continue;
                }
            }

            // 3. Multiple unlocked items targeting the same destination domain for the same unique identity
            if (!claimedDestinationDomains.Add((destDomain, item.UniqueKey)))
            {
                MarkUniqueItemUntouched(
                    ctx,
                    source,
                    item,
                    dest,
                    blockingCopyLocation: destDomain,
                    reason: $"Another copy of unique item '{item.ItemName}' is already targeted to '{destDomain}'.");
                continue;
            }

            // 4. Item must enter/transit PlayerInventory, and PlayerInventory holds a Locked or Staying copy
            if (source.Type != ContainerType.PlayerInventory)
            {
                var blockingPlayerCopy = ctx.State.FindConflictingUniqueItemInDomain(ContainerId.PlayerInventory, item);
                if (blockingPlayerCopy is not null)
                {
                    var playerCopyStaying = blockingPlayerCopy.IsLocked ||
                        ctx.TargetMap.GetValueOrDefault(blockingPlayerCopy.InstanceId, ContainerId.PlayerInventory).Type == ContainerType.PlayerInventory;

                    if (playerCopyStaying)
                    {
                        claimedDestinationDomains.Remove((destDomain, item.UniqueKey));
                        var loc = FormatContainerLocation(blockingPlayerCopy.SourceSlot);
                        MarkUniqueItemUntouched(
                            ctx,
                            source,
                            item,
                            dest,
                            blockingCopyLocation: loc,
                            reason: $"Unique item '{item.ItemName}' is blocked by a {(blockingPlayerCopy.IsLocked ? "locked" : "staying")} copy in {loc}.");
                    }
                }
            }
        }
    }

    private static bool LockResidualUniqueBlockedItems(SolverContext ctx)
    {
        var lockedAny = false;
        foreach (var (containerId, container) in ctx.State.Containers.OrderBy(kv => kv.Key))
        {
            var items = container.Items.ToList();
            foreach (var item in items)
            {
                if (item.IsLocked || !item.IsUnique)
                {
                    continue;
                }

                var dest = ctx.TargetMap[item.InstanceId];
                if (dest == containerId)
                {
                    continue;
                }

                var blockedInDest = !CanDepositInContainer(ctx, dest, item);
                var blockedInPlayer = containerId.Type != ContainerType.PlayerInventory &&
                                      !CanStageInPlayerInventory(ctx, item);

                if (blockedInDest || blockedInPlayer)
                {
                    string loc;
                    string reason;
                    if (containerId.Type != ContainerType.PlayerInventory &&
                        item.ItemId != 0 &&
                        ctx.State.ReadOnlyPlayerUniqueIds.Contains(item.ItemId))
                    {
                        loc = ctx.State.GetReadOnlyUniqueLocation(item.ItemId);
                        reason = $"Unique item '{item.ItemName}' (ID {item.ItemId}) is blocked by a copy in {loc}.";
                    }
                    else if (blockedInDest)
                    {
                        var copy = ctx.State.FindConflictingUniqueItemInDomain(dest, item);
                        loc = copy is not null ? FormatContainerLocation(copy.SourceSlot) : dest.GetUniquenessDomain();
                        reason = $"Unique item '{item.ItemName}' is already present in destination {loc}.";
                    }
                    else
                    {
                        var copy = ctx.State.FindConflictingUniqueItemInDomain(ContainerId.PlayerInventory, item);
                        loc = copy is not null ? FormatContainerLocation(copy.SourceSlot) : "Player Inventory";
                        reason = $"Unique item '{item.ItemName}' is blocked by a copy in {loc}.";
                    }

                    MarkUniqueItemUntouched(ctx, containerId, item, dest, loc, reason);
                    lockedAny = true;
                }
            }
        }

        return lockedAny;
    }

    private static void MarkUniqueItemUntouched(
        SolverContext ctx,
        ContainerId source,
        ItemInstance item,
        ContainerId intendedDest,
        string blockingCopyLocation,
        string reason)
    {
        ctx.State.LockItem(source, item.InstanceId);
        ctx.TargetMap[item.InstanceId] = source;
        ctx.UntouchedUniqueItems.Add(new UntouchedUniqueItemRecord(
            source,
            item.SourceSlot,
            item.ItemId,
            item.ItemName,
            item.ItemKey,
            item.UniqueKey,
            intendedDest,
            blockingCopyLocation,
            BlockedMove: $"{source} -> {intendedDest}",
            Reason: reason));
        ctx.IgnoredUnmovableItems.Add(new IgnoredItemRecord(
            source,
            item.SourceSlot,
            item.ItemId,
            item.ItemName,
            item.ItemKey,
            intendedDest,
            reason));
    }

    private static bool IgnoreItemsTargetingPermanentlyFullContainers(SolverContext ctx)
    {
        var ignoredAny = false;
        bool changed;
        do
        {
            changed = false;
            foreach (var (containerId, container) in ctx.State.Containers.OrderBy(kv => kv.Key))
            {
                var items = container.Items.ToList();
                foreach (var item in items)
                {
                    if (item.IsLocked)
                    {
                        continue;
                    }

                    var dest = ctx.TargetMap[item.InstanceId];
                    if (dest == containerId)
                    {
                        continue;
                    }

                    if (ctx.State.TryGet(dest, out var destContainer) &&
                        destContainer.FreeSlots() == 0 &&
                        !HasMisplacedItemsIn(ctx, dest))
                    {
                        var reason = $"Destination {dest} is permanently full (0 free slots and no outgoing items); item left untouched.";
                        ctx.State.LockItem(containerId, item.InstanceId);
                        ctx.TargetMap[item.InstanceId] = containerId;
                        ctx.IgnoredUnmovableItems.Add(new IgnoredItemRecord(
                            containerId,
                            item.SourceSlot,
                            item.ItemId,
                            item.ItemName,
                            item.ItemKey,
                            dest,
                            reason));
                        changed = true;
                        ignoredAny = true;
                    }
                }
            }
        }
        while (changed);

        return ignoredAny;
    }

    private static void IgnoreAllRemainingMisplacedItems(SolverContext ctx, string reason)
    {
        foreach (var (containerId, container) in ctx.State.Containers.OrderBy(kv => kv.Key))
        {
            var items = container.Items.ToList();
            foreach (var item in items)
            {
                if (item.IsLocked)
                {
                    continue;
                }

                var dest = ctx.TargetMap[item.InstanceId];
                if (dest == containerId)
                {
                    continue;
                }

                ctx.State.LockItem(containerId, item.InstanceId);
                ctx.TargetMap[item.InstanceId] = containerId;
                ctx.IgnoredUnmovableItems.Add(new IgnoredItemRecord(
                    containerId,
                    item.SourceSlot,
                    item.ItemId,
                    item.ItemName,
                    item.ItemKey,
                    dest,
                    reason));
            }
        }
    }

    private static void RestoreContextFromCheckpoint(
        SolverContext ctx,
        WorldStateSnapshot checkpointState,
        Dictionary<string, ContainerId> checkpointTargetMap)
    {
        ctx.State = new VirtualState(checkpointState);
        ctx.TargetMap.Clear();
        foreach (var (k, v) in checkpointTargetMap)
        {
            ctx.TargetMap[k] = v;
        }
    }

    private static string FormatContainerLocation(SlotRef slot) =>
        slot.Container.Type == ContainerType.PlayerInventory
            ? $"Player Inventory (Slot {slot.SlotIndex})"
            : $"{slot.Container} (Slot {slot.SlotIndex})";

    private static UniqueItemConflictError BuildUniqueConflictError(IReadOnlyList<UntouchedUniqueItemRecord> conflicts)
    {
        var details = string.Join("; ", conflicts.Select(c =>
            $"{c.ItemName}" + (c.ItemId != 0 ? $" (ID {c.ItemId})" : string.Empty) +
            $" [Blocked Move: {c.BlockedMove}, Blocking Copy: {c.BlockingCopyLocation}]"));
        return new UniqueItemConflictError(
            conflicts,
            $"Unique-item conflict(s) blocked planning: {details}");
    }

    private static SolverContext InitSolverContext(
        WorldStateSnapshot frozenInitial,
        TargetPlan frozenTarget,
        IReadOnlyList<string> retainerOrder,
        IReadOnlyDictionary<string, ContainerId>? explicitInstanceTargets)
    {
        var virtualState = new VirtualState(frozenInitial);
        var targetMap = explicitInstanceTargets is not null
            ? BuildExplicitTargetMap(virtualState, explicitInstanceTargets)
            : BuildTargetMap(virtualState, frozenTarget);

        return new SolverContext
        {
            State = virtualState,
            TargetMap = targetMap,
            RetainerOrder = retainerOrder,
        };
    }

    private static Dictionary<string, ContainerId> BuildExplicitTargetMap(
        VirtualState state,
        IReadOnlyDictionary<string, ContainerId> explicitTargets)
    {
        var targetMap = new Dictionary<string, ContainerId>(StringComparer.Ordinal);
        foreach (var (containerId, container) in state.Containers)
        {
            foreach (var item in container.Items)
            {
                if (item.IsLocked)
                {
                    continue;
                }

                if (explicitTargets.TryGetValue(item.InstanceId, out var dest) &&
                    state.Containers.ContainsKey(dest))
                {
                    targetMap[item.InstanceId] = dest;
                }
                else
                {
                    targetMap[item.InstanceId] = containerId;
                }
            }
        }

        return targetMap;
    }

    private static Dictionary<string, ContainerId> BuildTargetMap(VirtualState state, TargetPlan targetPlan)
    {
        var targetMap = new Dictionary<string, ContainerId>(StringComparer.Ordinal);

        // Remaining target quantities per (ItemKey, Destination)
        var demandByItemKey = new Dictionary<string, List<(ContainerId Dest, int RemainingQty)>>(StringComparer.Ordinal);
        foreach (var assignment in targetPlan.Assignments)
        {
            if (!demandByItemKey.TryGetValue(assignment.ItemKey, out var list))
            {
                list = [];
                demandByItemKey[assignment.ItemKey] = list;
            }

            list.Add((assignment.Destination, assignment.Quantity));
        }

        var unlockedItems = state.Containers
            .OrderBy(kv => kv.Key)
            .SelectMany(kv => kv.Value.Items
                .Where(i => !i.IsLocked)
                .OrderBy(i => i.SourceSlot)
                .ThenBy(i => i.InstanceId, StringComparer.Ordinal)
                .Select(i => (Container: kv.Key, Item: i)))
            .ToList();

        // Pass 1: Keep unlocked items that are already in a desired destination for their ItemKey
        var unassigned = new List<(ContainerId Container, ItemInstance Item)>();
        foreach (var entry in unlockedItems)
        {
            if (demandByItemKey.TryGetValue(entry.Item.ItemKey, out var demands))
            {
                var matchIdx = demands.FindIndex(d => d.Dest == entry.Container && d.RemainingQty >= entry.Item.Quantity);
                if (matchIdx >= 0)
                {
                    var d = demands[matchIdx];
                    demands[matchIdx] = (d.Dest, d.RemainingQty - entry.Item.Quantity);
                    targetMap[entry.Item.InstanceId] = entry.Container;
                    continue;
                }
            }

            unassigned.Add(entry);
        }

        // Pass 2: Assign remaining unlocked items to remaining demands deterministically
        foreach (var entry in unassigned)
        {
            if (demandByItemKey.TryGetValue(entry.Item.ItemKey, out var demands))
            {
                var matchIdx = demands.FindIndex(d => d.RemainingQty >= entry.Item.Quantity);
                if (matchIdx < 0)
                {
                    matchIdx = demands.FindIndex(d => d.RemainingQty > 0);
                }

                if (matchIdx >= 0)
                {
                    var d = demands[matchIdx];
                    var consume = Math.Min(d.RemainingQty, entry.Item.Quantity);
                    demands[matchIdx] = (d.Dest, d.RemainingQty - consume);
                    targetMap[entry.Item.InstanceId] = d.Dest;
                    continue;
                }
            }

            // No target demand for this unlocked item -> stays in its current container
            targetMap[entry.Item.InstanceId] = entry.Container;
        }

        return targetMap;
    }

    private static void ProcessRetainer(SolverContext ctx, int retainerIdx)
    {
        var retainerId = ctx.RetainerOrder[retainerIdx];
        var retainerContainerId = ContainerId.ForRetainer(retainerId);
        var attemptedUniqueUnblocks = new HashSet<string>(StringComparer.Ordinal);

        while (true)
        {
            // 1. Identify incoming items in PlayerInventory destined for R (skipping unique conflicts)
            var toDeposit = GetUnlockedItemsIn(ctx, ContainerId.PlayerInventory, whereTargetIs: retainerContainerId)
                .Where(i => CanDepositInContainer(ctx, retainerContainerId, i))
                .OrderBy(i => i.ItemKey, StringComparer.Ordinal)
                .ThenBy(i => i.SourceSlot)
                .ThenBy(i => i.InstanceId, StringComparer.Ordinal)
                .ToList();

            var retainerContainer = ctx.State.Get(retainerContainerId);

            // Case A: Retainer has enough space to receive ALL incoming items
            if (toDeposit.Count > 0 && retainerContainer.FreeSlots() >= toDeposit.Count)
            {
                foreach (var item in toDeposit)
                {
                    MovePlayerToRetainer(ctx, item, retainerId);
                }

                toDeposit.Clear();
            }
            // Case B: Partial or No Space in R for incoming items
            else if (toDeposit.Count > 0)
            {
                while (toDeposit.Count > 0 && retainerContainer.FreeSlots() > 0)
                {
                    var next = toDeposit[0];
                    toDeposit.RemoveAt(0);
                    MovePlayerToRetainer(ctx, next, retainerId);
                }

                if (toDeposit.Count > 0)
                {
                    ExtractPlayerAndSaddlebagItemsFromRetainer(ctx, retainerId);

                    while (toDeposit.Count > 0 && retainerContainer.FreeSlots() > 0)
                    {
                        var next = toDeposit[0];
                        toDeposit.RemoveAt(0);
                        MovePlayerToRetainer(ctx, next, retainerId);
                    }
                }
            }

            // 2. Deadlock Check: Both R and PlayerInventory are 100% full
            //    Only attempt 80% buffer diversion if R actually has outgoing misplaced items to pull once PlayerInventory frees space.
            if (retainerContainer.FreeSlots() == 0 && ctx.State.PlayerInventory.FreeSlots() == 0)
            {
                if (HasMisplacedItemsIn(ctx, retainerContainerId))
                {
                    if (ExecuteBufferDiversion(ctx, retainerId))
                    {
                        // After returning from buffer retainer, re-run the loop from step 1
                        continue;
                    }
                }

                // No buffer retainer available or R has no outgoing items -> do not deadlock; exit R cleanly
                break;
            }

            // 3. Prioritized Collection from R -> PlayerInventory (enforcing CanStageInPlayerInventory)
            var allMisplacedInR = GetMisplacedUnlockedItemsIn(ctx, retainerContainerId).ToList();
            var misplacedInR = allMisplacedInR
                .Where(item => CanStageInPlayerInventory(ctx, item))
                .OrderBy(item => CollectionPriorityScore(ctx, item, retainerIdx))
                .ThenBy(item => item.SourceSlot)
                .ThenBy(item => item.InstanceId, StringComparer.Ordinal)
                .ToList();

            var collectedAny = false;
            foreach (var item in misplacedInR)
            {
                if (ctx.State.PlayerInventory.FreeSlots() == 0)
                {
                    break;
                }

                // Preserve at least 1 shuttle slot in PlayerInventory while non-Player-destined
                // items still need to move, unless we can immediately swap with a pending toDeposit item.
                if (toDeposit.Count == 0 &&
                    ctx.State.PlayerInventory.FreeSlots() == 1 &&
                    ctx.TargetMap[item.InstanceId].Type == ContainerType.PlayerInventory &&
                    HasNonPlayerMisplacedItems(ctx))
                {
                    continue;
                }

                MoveRetainerToPlayer(ctx, item, retainerId);
                collectedAny = true;

                // Immediately deposit any remaining toDeposit items into the slot just freed
                if (toDeposit.Count > 0 && retainerContainer.FreeSlots() > 0)
                {
                    var next = toDeposit[0];
                    toDeposit.RemoveAt(0);
                    MovePlayerToRetainer(ctx, next, retainerId);
                }
            }

            // 3b. Unique-Unblock Diversion: if R still has misplaced Unique items blocked ONLY by a
            //     movable copy in PlayerInventory destined for another container, deposit that copy first!
            if (!collectedAny && ctx.State.PlayerInventory.FreeSlots() > 0)
            {
                if (TryExecuteUniqueUnblockDiversion(ctx, retainerId, allMisplacedInR, attemptedUniqueUnblocks))
                {
                    continue;
                }
            }

            if (!collectedAny && (toDeposit.Count == 0 || retainerContainer.FreeSlots() == 0))
            {
                break;
            }
        }
    }

    private static bool TryExecuteUniqueUnblockDiversion(
        SolverContext ctx,
        string originRetainerId,
        List<ItemInstance> misplacedInOrigin,
        HashSet<string> attemptedUnblocks)
    {
        var originContainerId = ContainerId.ForRetainer(originRetainerId);

        foreach (var blockedItem in misplacedInOrigin
            .Where(i => i.IsUnique && !CanStageInPlayerInventory(ctx, i))
            .OrderBy(i => i.ItemKey, StringComparer.Ordinal)
            .ThenBy(i => i.SourceSlot))
        {
            // Cannot unblock if the blocking copy is in Equipped Gear / Armoury Chest
            if (blockedItem.ItemId != 0 && ctx.State.ReadOnlyPlayerUniqueIds.Contains(blockedItem.ItemId))
            {
                continue;
            }

            var playerCopy = ctx.State.FindConflictingUniqueItemInDomain(ContainerId.PlayerInventory, blockedItem);
            if (playerCopy is null || playerCopy.IsLocked)
            {
                continue;
            }

            if (!attemptedUnblocks.Add(playerCopy.InstanceId))
            {
                continue;
            }

            var playerCopyDest = ctx.TargetMap[playerCopy.InstanceId];
            if (playerCopyDest.Type == ContainerType.PlayerInventory || playerCopyDest == originContainerId)
            {
                continue;
            }

            // Case 1: Blocking copy belongs to a Saddlebag tab with space
            if (playerCopyDest.IsSaddlebag &&
                CanDepositInContainer(ctx, playerCopyDest, playerCopy) &&
                ctx.State.Get(playerCopyDest).FreeSlots() > 0)
            {
                MovePlayerToSaddlebag(ctx, playerCopy, playerCopyDest.Type);
                EnsureRetainerOpen(ctx, originRetainerId);
                return true;
            }

            // Case 2: Blocking copy belongs to another retainer R_other
            if (playerCopyDest.Type == ContainerType.Retainer &&
                CanDepositInContainer(ctx, playerCopyDest, playerCopy))
            {
                var otherRetainerId = playerCopyDest.RetainerId!;
                ctx.Steps.Add(AtomicAction.DiversionNotice(DiversionReason.UniqueUnblock, otherRetainerId));
                var otherIdx = IndexOfRetainer(ctx.RetainerOrder, otherRetainerId);
                ProcessRetainer(ctx, otherIdx);
                FlushPlayerToSaddlebags(ctx);
                EnsureRetainerOpen(ctx, originRetainerId);
                return true;
            }
        }

        return false;
    }

    private static (int Tier, int Distance, string ItemKey) CollectionPriorityScore(
        SolverContext ctx,
        ItemInstance item,
        int currentRetainerIdx)
    {
        var dest = ctx.TargetMap[item.InstanceId];

        // Tier 0: PlayerInventory or any Saddlebag tab
        if (dest.Type == ContainerType.PlayerInventory || dest.IsSaddlebag)
        {
            return (0, 0, item.ItemKey);
        }

        // Tier 1: Other Retainer, ordered by circular distance from currentRetainerIdx
        var destIdx = IndexOfRetainer(ctx.RetainerOrder, dest.RetainerId!);
        var count = ctx.RetainerOrder.Count;
        var distance = (destIdx - currentRetainerIdx + count) % count;
        return (1, distance, item.ItemKey);
    }

    private static bool ExecuteBufferDiversion(SolverContext ctx, string? originRetainerId)
    {
        var candidates = ctx.RetainerOrder
            .Where(id => !string.Equals(id, originRetainerId, StringComparison.Ordinal))
            .Where(id =>
            {
                var c = ctx.State.Get(ContainerId.ForRetainer(id));
                var maxAllowed = (int)Math.Floor(c.TotalCapacity * 0.80);
                return c.UsedSlots() < maxAllowed;
            })
            .OrderByDescending(id => ctx.State.Get(ContainerId.ForRetainer(id)).FreeSlots())
            .ThenBy(id => IndexOfRetainer(ctx.RetainerOrder, id))
            .ToList();

        if (candidates.Count == 0)
        {
            return false;
        }

        ContainerId? originContainerId = originRetainerId is not null
            ? ContainerId.ForRetainer(originRetainerId)
            : null;

        // Pick the first eligible buffer retainer that can accept at least one unlocked item from PlayerInventory
        string? selectedBufferId = null;
        List<ItemInstance>? selectedDumpCandidates = null;

        foreach (var candidateId in candidates)
        {
            var candidateContainerId = ContainerId.ForRetainer(candidateId);
            var dumpable = ctx.State.PlayerInventory.Items
                .Where(i => !i.IsLocked && CanDepositInContainer(ctx, candidateContainerId, i))
                .OrderBy(item =>
                {
                    var target = ctx.TargetMap[item.InstanceId];
                    if (target == candidateContainerId)
                    {
                        return 0;
                    }

                    if (originContainerId is null || target != originContainerId.Value)
                    {
                        return 1;
                    }

                    return 2;
                })
                .ThenBy(item => item.ItemKey, StringComparer.Ordinal)
                .ThenBy(item => item.SourceSlot)
                .ThenBy(item => item.InstanceId, StringComparer.Ordinal)
                .ToList();

            if (dumpable.Count > 0)
            {
                selectedBufferId = candidateId;
                selectedDumpCandidates = dumpable;
                break;
            }
        }

        if (selectedBufferId is null || selectedDumpCandidates is null)
        {
            return false;
        }

        var bufferContainerId = ContainerId.ForRetainer(selectedBufferId);
        var bufferContainer = ctx.State.Get(bufferContainerId);
        var maxAllowedUsed = (int)Math.Floor(bufferContainer.TotalCapacity * 0.80);

        ctx.Steps.Add(AtomicAction.DiversionNotice(DiversionReason.BufferDump80Percent, selectedBufferId));

        foreach (var item in selectedDumpCandidates)
        {
            if (bufferContainer.UsedSlots() >= maxAllowedUsed)
            {
                break;
            }

            MovePlayerToRetainer(ctx, item, selectedBufferId);
        }

        if (originRetainerId is not null)
        {
            EnsureRetainerOpen(ctx, originRetainerId);
        }

        return true;
    }

    private static string? SelectFullInventoryDiversionTarget(SolverContext ctx, int currentIdx)
    {
        var count = ctx.RetainerOrder.Count;
        var candidates = ctx.RetainerOrder
            .Select(id => new
            {
                Id = id,
                DropCount = CountItemsInPlayerFor(ctx, id),
                Distance = (IndexOfRetainer(ctx.RetainerOrder, id) - currentIdx + count) % count,
                FreeSlots = ctx.State.Get(ContainerId.ForRetainer(id)).FreeSlots(),
            })
            .Where(c => c.DropCount > 0)
            .OrderByDescending(c => c.DropCount)
            .ThenBy(c => c.Distance)
            .ThenByDescending(c => c.FreeSlots)
            .ToList();

        return candidates.Count == 0 ? null : candidates[0].Id;
    }

    private static void FlushPlayerToSaddlebags(SolverContext ctx)
    {
        foreach (var tabType in GetUnlockedSaddlebagTabs(ctx.State))
        {
            var tabContainerId = new ContainerId(tabType);
            var tabContainer = ctx.State.Get(tabContainerId);
            var itemsForTab = GetUnlockedItemsIn(ctx, ContainerId.PlayerInventory, whereTargetIs: tabContainerId)
                .Where(i => CanDepositInContainer(ctx, tabContainerId, i))
                .OrderBy(i => i.ItemKey, StringComparer.Ordinal)
                .ThenBy(i => i.SourceSlot)
                .ThenBy(i => i.InstanceId, StringComparer.Ordinal)
                .ToList();

            foreach (var item in itemsForTab)
            {
                if (tabContainer.FreeSlots() == 0)
                {
                    break;
                }

                MovePlayerToSaddlebag(ctx, item, tabType);
            }
        }
    }

    private static void PullMisplacedFromSaddlebags(SolverContext ctx, int currentRetainerIdx)
    {
        foreach (var tabType in GetUnlockedSaddlebagTabs(ctx.State))
        {
            var tabContainerId = new ContainerId(tabType);
            var misplaced = GetMisplacedUnlockedItemsIn(ctx, tabContainerId)
                .Where(item => CanStageInPlayerInventory(ctx, item))
                .OrderBy(item => CollectionPriorityScore(ctx, item, currentRetainerIdx))
                .ThenBy(item => item.SourceSlot)
                .ThenBy(item => item.InstanceId, StringComparer.Ordinal)
                .ToList();

            foreach (var item in misplaced)
            {
                if (ctx.State.PlayerInventory.FreeSlots() == 0)
                {
                    return;
                }

                if (ctx.State.PlayerInventory.FreeSlots() == 1 &&
                    ctx.TargetMap[item.InstanceId].Type == ContainerType.PlayerInventory &&
                    HasNonPlayerMisplacedItems(ctx))
                {
                    continue;
                }

                MoveSaddlebagToPlayer(ctx, item, tabType);
            }
        }
    }

    private static void ExtractPlayerAndSaddlebagItemsFromRetainer(SolverContext ctx, string retainerId)
    {
        var retainerContainerId = ContainerId.ForRetainer(retainerId);
        var candidates = ctx.State.Get(retainerContainerId).Items
            .Where(item => !item.IsLocked && CanStageInPlayerInventory(ctx, item))
            .Where(item =>
            {
                var dest = ctx.TargetMap[item.InstanceId];
                if (dest.Type == ContainerType.PlayerInventory)
                {
                    return true;
                }

                if (dest.IsSaddlebag && ctx.State.TryGet(dest, out var tab))
                {
                    return tab.FreeSlots() > 0 && CanDepositInContainer(ctx, dest, item);
                }

                return false;
            })
            .OrderBy(i => i.ItemKey, StringComparer.Ordinal)
            .ThenBy(i => i.SourceSlot)
            .ThenBy(i => i.InstanceId, StringComparer.Ordinal)
            .ToList();

        foreach (var item in candidates)
        {
            if (ctx.State.PlayerInventory.FreeSlots() == 0)
            {
                break;
            }

            MoveRetainerToPlayer(ctx, item, retainerId);
        }
    }

    // --- UI Transition Helpers ---

    private static void EnsureRetainerOpen(SolverContext ctx, string retainerId)
    {
        if (ctx.CurrentUI.Type == UIContextType.RetainerOpen &&
            string.Equals(ctx.CurrentUI.RetainerId, retainerId, StringComparison.Ordinal))
        {
            return;
        }

        if (ctx.CurrentUI.Type == UIContextType.SaddlebagOpen)
        {
            ctx.Steps.Add(AtomicAction.CloseSaddlebag());
            ctx.CurrentUI = UIContext.None;
        }

        if (ctx.CurrentUI.Type == UIContextType.RetainerOpen)
        {
            ctx.Steps.Add(AtomicAction.CloseRetainer(ctx.CurrentUI.RetainerId!));
            ctx.CurrentUI = UIContext.RetainerBellMenu;
        }

        if (ctx.CurrentUI.Type == UIContextType.None)
        {
            ctx.Steps.Add(AtomicAction.OpenRetainerBell());
            ctx.CurrentUI = UIContext.RetainerBellMenu;
        }

        ctx.Steps.Add(AtomicAction.SelectRetainer(retainerId));
        ctx.CurrentUI = UIContext.ForRetainer(retainerId);
    }

    private static void EnsureSaddlebagOpen(SolverContext ctx, ContainerType tabId)
    {
        if (ctx.CurrentUI.Type == UIContextType.SaddlebagOpen && ctx.CurrentUI.SaddlebagTab == tabId)
        {
            return;
        }

        if (ctx.CurrentUI.Type == UIContextType.RetainerOpen)
        {
            ctx.Steps.Add(AtomicAction.CloseRetainer(ctx.CurrentUI.RetainerId!));
            ctx.CurrentUI = UIContext.RetainerBellMenu;
        }

        if (ctx.CurrentUI.Type == UIContextType.RetainerBellMenu)
        {
            ctx.Steps.Add(AtomicAction.CloseRetainerBell());
            ctx.CurrentUI = UIContext.None;
        }

        if (ctx.CurrentUI.Type == UIContextType.SaddlebagOpen)
        {
            ctx.Steps.Add(AtomicAction.CloseSaddlebag());
            ctx.CurrentUI = UIContext.None;
        }

        ctx.Steps.Add(AtomicAction.OpenSaddlebag(tabId));
        ctx.CurrentUI = UIContext.ForSaddlebag(tabId);
    }

    private static void CloseAllUI(SolverContext ctx)
    {
        if (ctx.CurrentUI.Type == UIContextType.RetainerOpen)
        {
            ctx.Steps.Add(AtomicAction.CloseRetainer(ctx.CurrentUI.RetainerId!));
            ctx.CurrentUI = UIContext.RetainerBellMenu;
        }

        if (ctx.CurrentUI.Type == UIContextType.RetainerBellMenu)
        {
            ctx.Steps.Add(AtomicAction.CloseRetainerBell());
            ctx.CurrentUI = UIContext.None;
        }

        if (ctx.CurrentUI.Type == UIContextType.SaddlebagOpen)
        {
            ctx.Steps.Add(AtomicAction.CloseSaddlebag());
            ctx.CurrentUI = UIContext.None;
        }
    }

    // --- Atomic Move Primitives ---

    private static void MovePlayerToRetainer(SolverContext ctx, ItemInstance item, string retainerId)
    {
        EnsureRetainerOpen(ctx, retainerId);
        var fromSlot = item.SourceSlot;
        ctx.State.Transfer(ContainerId.PlayerInventory, ContainerId.ForRetainer(retainerId), item.InstanceId);
        ctx.Steps.Add(AtomicAction.DepositToRetainer(item.ItemKey, item.InstanceId, item.Quantity, fromSlot, retainerId, item.IsUnique, item.UniqueKey, item.ItemId, item.ItemName));
    }

    private static void MoveRetainerToPlayer(SolverContext ctx, ItemInstance item, string retainerId)
    {
        EnsureRetainerOpen(ctx, retainerId);
        var fromSlot = item.SourceSlot;
        ctx.State.Transfer(ContainerId.ForRetainer(retainerId), ContainerId.PlayerInventory, item.InstanceId);
        ctx.Steps.Add(AtomicAction.RetrieveFromRetainer(item.ItemKey, item.InstanceId, item.Quantity, retainerId, fromSlot, item.IsUnique, item.UniqueKey, item.ItemId, item.ItemName));
    }

    private static void MovePlayerToSaddlebag(SolverContext ctx, ItemInstance item, ContainerType tabId)
    {
        EnsureSaddlebagOpen(ctx, tabId);
        var fromSlot = item.SourceSlot;
        ctx.State.Transfer(ContainerId.PlayerInventory, new ContainerId(tabId), item.InstanceId);
        ctx.Steps.Add(AtomicAction.MoveInventoryToSaddlebag(item.ItemKey, item.InstanceId, item.Quantity, fromSlot, tabId, item.IsUnique, item.UniqueKey, item.ItemId, item.ItemName));
    }

    private static void MoveSaddlebagToPlayer(SolverContext ctx, ItemInstance item, ContainerType tabId)
    {
        EnsureSaddlebagOpen(ctx, tabId);
        var fromSlot = item.SourceSlot;
        ctx.State.Transfer(new ContainerId(tabId), ContainerId.PlayerInventory, item.InstanceId);
        ctx.Steps.Add(AtomicAction.RetrieveFromSaddlebag(item.ItemKey, item.InstanceId, item.Quantity, tabId, fromSlot, item.IsUnique, item.UniqueKey, item.ItemId, item.ItemName));
    }

    // --- Query Helpers ---

    private static IEnumerable<ContainerType> GetUnlockedSaddlebagTabs(VirtualState state)
    {
        foreach (var tab in SaddlebagTabOrder)
        {
            if (state.Containers.ContainsKey(new ContainerId(tab)))
            {
                yield return tab;
            }
        }
    }

    private static IEnumerable<ItemInstance> GetUnlockedItemsIn(
        SolverContext ctx,
        ContainerId containerId,
        ContainerId whereTargetIs)
    {
        return ctx.State.Get(containerId).Items
            .Where(i => !i.IsLocked && ctx.TargetMap[i.InstanceId] == whereTargetIs);
    }

    private static IEnumerable<ItemInstance> GetMisplacedUnlockedItemsIn(SolverContext ctx, ContainerId containerId)
    {
        return ctx.State.Get(containerId).Items
            .Where(i => !i.IsLocked && ctx.TargetMap[i.InstanceId] != containerId);
    }

    private static bool HasMisplacedItemsIn(SolverContext ctx, ContainerId containerId) =>
        GetMisplacedUnlockedItemsIn(ctx, containerId).Any();

    private static int CountItemsInPlayerFor(SolverContext ctx, string retainerId)
    {
        var target = ContainerId.ForRetainer(retainerId);
        return ctx.State.PlayerInventory.Items.Count(i => !i.IsLocked && ctx.TargetMap[i.InstanceId] == target);
    }

    private static bool RetainerNeedsVisit(SolverContext ctx, string retainerId)
    {
        var retainerContainerId = ContainerId.ForRetainer(retainerId);
        return CountItemsInPlayerFor(ctx, retainerId) > 0 || HasMisplacedItemsIn(ctx, retainerContainerId);
    }

    private static int? FindNextActiveRetainerIndex(SolverContext ctx, int currentIdx)
    {
        var count = ctx.RetainerOrder.Count;
        for (var offset = 1; offset < count; offset++)
        {
            var idx = (currentIdx + offset) % count;
            if (RetainerNeedsVisit(ctx, ctx.RetainerOrder[idx]))
            {
                return idx;
            }
        }

        return null;
    }

    private static int CountMisplacedItems(SolverContext ctx)
    {
        var total = 0;
        foreach (var (containerId, container) in ctx.State.Containers)
        {
            foreach (var item in container.Items)
            {
                if (!item.IsLocked && ctx.TargetMap[item.InstanceId] != containerId)
                {
                    total++;
                }
            }
        }

        return total;
    }

    private static bool HasNonPlayerMisplacedItems(SolverContext ctx)
    {
        foreach (var (containerId, container) in ctx.State.Containers)
        {
            foreach (var item in container.Items)
            {
                if (!item.IsLocked)
                {
                    var target = ctx.TargetMap[item.InstanceId];
                    if (target != containerId && target.Type != ContainerType.PlayerInventory)
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static int TotalGlobalFreeSlots(VirtualState state) =>
        state.Containers.Values.Sum(c => c.FreeSlots());

    private static int IndexOfRetainer(IReadOnlyList<string> retainerOrder, string retainerId)
    {
        for (var i = 0; i < retainerOrder.Count; i++)
        {
            if (string.Equals(retainerOrder[i], retainerId, StringComparison.Ordinal))
            {
                return i;
            }
        }

        throw new KeyNotFoundException($"Retainer '{retainerId}' not found in RetainerOrder.");
    }
}
