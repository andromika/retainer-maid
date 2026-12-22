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
        public required VirtualState State { get; init; }
        public required Dictionary<string, ContainerId> TargetMap { get; init; }
        public required IReadOnlyList<string> RetainerOrder { get; init; }
        public List<AtomicAction> Steps { get; } = [];
        public UIContext CurrentUI { get; set; } = UIContext.None;
        public HashSet<string> StateHistory { get; } = new(StringComparer.Ordinal);
    }

    public PlannerResult<ExecutionPlan> Solve(
        WorldStateSnapshot frozenInitial,
        TargetPlan frozenTarget,
        IReadOnlyList<string> retainerOrder)
    {
        ArgumentNullException.ThrowIfNull(frozenInitial);
        ArgumentNullException.ThrowIfNull(frozenTarget);
        ArgumentNullException.ThrowIfNull(retainerOrder);

        var ctx = InitSolverContext(frozenInitial, frozenTarget, retainerOrder);

        if (CountMisplacedItems(ctx) == 0)
        {
            return PlannerResult<ExecutionPlan>.Ok(new ExecutionPlan([], frozenInitial, frozenTarget, retainerOrder));
        }

        if (TotalGlobalFreeSlots(ctx.State) == 0)
        {
            return PlannerResult<ExecutionPlan>.Fail(new InsufficientGlobalSpaceError(
                NeededSlots: 1,
                Message: "All containers are 100% full. Free at least 1 slot."));
        }

        // Step 0: Flush any items currently in PlayerInventory that belong in Saddlebags
        FlushPlayerToSaddlebags(ctx);

        const int currentIndex = 0;
        var passCount = 0;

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

                var visitResult = ProcessRetainer(ctx, idx);
                if (!visitResult.IsSuccess)
                {
                    return PlannerResult<ExecutionPlan>.Fail(visitResult.Error!);
                }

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
                                var divertRes = ProcessRetainer(ctx, divertIdx);
                                if (!divertRes.IsSuccess)
                                {
                                    return PlannerResult<ExecutionPlan>.Fail(divertRes.Error!);
                                }

                                FlushPlayerToSaddlebags(ctx);

                                // Return to interrupted retainer if it still has pending work
                                if (RetainerNeedsVisit(ctx, retainerId))
                                {
                                    var returnRes = ProcessRetainer(ctx, idx);
                                    if (!returnRes.IsSuccess)
                                    {
                                        return PlannerResult<ExecutionPlan>.Fail(returnRes.Error!);
                                    }

                                    FlushPlayerToSaddlebags(ctx);
                                }
                            }
                        }
                    }
                }
            }

            // Flush any saddlebag-bound items that remain in PlayerInventory
            FlushPlayerToSaddlebags(ctx);

            // If still misplaced and PlayerInventory is 100% full with no steps emitted,
            // attempt an 80% buffer diversion to unblock PlayerInventory.
            if (CountMisplacedItems(ctx) > 0 &&
                ctx.Steps.Count == passStartStepCount &&
                ctx.State.PlayerInventory.FreeSlots() == 0)
            {
                var bufRes = ExecuteBufferDiversion(ctx, originRetainerId: null);
                if (!bufRes.IsSuccess)
                {
                    return PlannerResult<ExecutionPlan>.Fail(bufRes.Error!);
                }
            }

            // Progress & Cycle Verification
            passCount += 1;
            if (ctx.Steps.Count == passStartStepCount)
            {
                return PlannerResult<ExecutionPlan>.Fail(new SolverDeadlockError(
                    "Zero actions emitted in full pass.",
                    ctx.State.ToSnapshot(frozenInitial.Timestamp)));
            }

            var stateHash = ctx.State.ComputeCanonicalStateHash();
            if (!ctx.StateHistory.Add(stateHash) || passCount >= MaxPasses)
            {
                return PlannerResult<ExecutionPlan>.Fail(new SolverDeadlockError(
                    "Cycle detected or max passes exceeded.",
                    ctx.State.ToSnapshot(frozenInitial.Timestamp)));
            }
        }

        CloseAllUI(ctx);
        return PlannerResult<ExecutionPlan>.Ok(new ExecutionPlan(ctx.Steps, frozenInitial, frozenTarget, retainerOrder));
    }

    private static SolverContext InitSolverContext(
        WorldStateSnapshot frozenInitial,
        TargetPlan frozenTarget,
        IReadOnlyList<string> retainerOrder)
    {
        var virtualState = new VirtualState(frozenInitial);
        var targetMap = BuildTargetMap(virtualState, frozenTarget);

        return new SolverContext
        {
            State = virtualState,
            TargetMap = targetMap,
            RetainerOrder = retainerOrder,
        };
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

    private static PlannerResult<bool> ProcessRetainer(SolverContext ctx, int retainerIdx)
    {
        var retainerId = ctx.RetainerOrder[retainerIdx];
        var retainerContainerId = ContainerId.ForRetainer(retainerId);

        while (true)
        {
            // 1. Identify incoming items in PlayerInventory destined for R
            var toDeposit = GetUnlockedItemsIn(ctx, ContainerId.PlayerInventory, whereTargetIs: retainerContainerId)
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
            if (retainerContainer.FreeSlots() == 0 && ctx.State.PlayerInventory.FreeSlots() == 0)
            {
                var hasRemainingWorkAtR = toDeposit.Count > 0 || HasMisplacedItemsIn(ctx, retainerContainerId);
                if (hasRemainingWorkAtR)
                {
                    var bufRes = ExecuteBufferDiversion(ctx, retainerId);
                    if (!bufRes.IsSuccess)
                    {
                        return bufRes;
                    }

                    // After returning from buffer retainer, re-run the loop from step 1
                    continue;
                }
            }

            // 3. Prioritized Collection from R -> PlayerInventory
            var misplacedInR = GetMisplacedUnlockedItemsIn(ctx, retainerContainerId)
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

            if (!collectedAny && (toDeposit.Count == 0 || retainerContainer.FreeSlots() == 0))
            {
                break;
            }
        }

        return PlannerResult<bool>.Ok(true);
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

    private static PlannerResult<bool> ExecuteBufferDiversion(SolverContext ctx, string? originRetainerId)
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
            return PlannerResult<bool>.Fail(new InsufficientGlobalSpaceError(
                NeededSlots: 1,
                Message: "Deadlock: Origin retainer and PlayerInventory are full, and no other retainer is below 80% capacity."));
        }

        var bufferId = candidates[0];
        var bufferContainerId = ContainerId.ForRetainer(bufferId);
        var bufferContainer = ctx.State.Get(bufferContainerId);
        var maxAllowedUsed = (int)Math.Floor(bufferContainer.TotalCapacity * 0.80);

        ctx.Steps.Add(AtomicAction.DiversionNotice(DiversionReason.BufferDump80Percent, bufferId));

        ContainerId? originContainerId = originRetainerId is not null
            ? ContainerId.ForRetainer(originRetainerId)
            : null;

        var dumpCandidates = ctx.State.PlayerInventory.Items
            .Where(i => !i.IsLocked)
            .OrderBy(item =>
            {
                var target = ctx.TargetMap[item.InstanceId];
                if (target == bufferContainerId)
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

        if (dumpCandidates.Count == 0)
        {
            return PlannerResult<bool>.Fail(new InsufficientGlobalSpaceError(
                NeededSlots: 1,
                Message: "Deadlock: PlayerInventory contains only locked/unexpected items; cannot free space."));
        }

        foreach (var item in dumpCandidates)
        {
            if (bufferContainer.UsedSlots() >= maxAllowedUsed)
            {
                break;
            }

            MovePlayerToRetainer(ctx, item, bufferId);
        }

        if (originRetainerId is not null)
        {
            EnsureRetainerOpen(ctx, originRetainerId);
        }

        return PlannerResult<bool>.Ok(true);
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
            .Where(item => !item.IsLocked)
            .Where(item =>
            {
                var dest = ctx.TargetMap[item.InstanceId];
                if (dest.Type == ContainerType.PlayerInventory)
                {
                    return true;
                }

                if (dest.IsSaddlebag && ctx.State.TryGet(dest, out var tab))
                {
                    return tab.FreeSlots() > 0;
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
        ctx.Steps.Add(AtomicAction.DepositToRetainer(item.ItemKey, item.InstanceId, item.Quantity, fromSlot, retainerId));
    }

    private static void MoveRetainerToPlayer(SolverContext ctx, ItemInstance item, string retainerId)
    {
        EnsureRetainerOpen(ctx, retainerId);
        var fromSlot = item.SourceSlot;
        ctx.State.Transfer(ContainerId.ForRetainer(retainerId), ContainerId.PlayerInventory, item.InstanceId);
        ctx.Steps.Add(AtomicAction.RetrieveFromRetainer(item.ItemKey, item.InstanceId, item.Quantity, retainerId, fromSlot));
    }

    private static void MovePlayerToSaddlebag(SolverContext ctx, ItemInstance item, ContainerType tabId)
    {
        EnsureSaddlebagOpen(ctx, tabId);
        var fromSlot = item.SourceSlot;
        ctx.State.Transfer(ContainerId.PlayerInventory, new ContainerId(tabId), item.InstanceId);
        ctx.Steps.Add(AtomicAction.MoveInventoryToSaddlebag(item.ItemKey, item.InstanceId, item.Quantity, fromSlot, tabId));
    }

    private static void MoveSaddlebagToPlayer(SolverContext ctx, ItemInstance item, ContainerType tabId)
    {
        EnsureSaddlebagOpen(ctx, tabId);
        var fromSlot = item.SourceSlot;
        ctx.State.Transfer(new ContainerId(tabId), ContainerId.PlayerInventory, item.InstanceId);
        ctx.Steps.Add(AtomicAction.RetrieveFromSaddlebag(item.ItemKey, item.InstanceId, item.Quantity, tabId, fromSlot));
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
