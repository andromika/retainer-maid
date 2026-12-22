using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Planning;

public enum PlannerWizardGoal { Organize, ReduceRetainers, ReviewTrash }

public enum PremiumSaddlebagReductionMode
{
    /// <summary>Premium Saddlebag is excluded as a destination during retainer reduction.</summary>
    Excluded = 0,
    /// <summary>Keep the Premium Saddlebag considered as active (only valid when keeping 3 or more retainers).</summary>
    KeepActive = 1,
    /// <summary>Use the Premium Saddlebag as an offloading area for items not needed in the near future.</summary>
    OffloadArchive = 2,
}

public sealed record ReduceRetainersOptions(
    int RetainersToKeep = 2,
    bool KeepExceedingInNextUnlockableRetainer = true,
    PremiumSaddlebagReductionMode PremiumSaddlebagMode = PremiumSaddlebagReductionMode.Excluded);

public sealed record RetainerReductionSelection(
    IReadOnlyList<ContainerSnapshot> KeptRetainers,
    ContainerSnapshot? NextUnlockableRetainer,
    IReadOnlyList<ContainerSnapshot>? OffloadRetainers = null);

public sealed record PlannerWizardSuggestion(
    IReadOnlyDictionary<string, string> Destinations,
    IReadOnlyList<string> TrashReviewKeys,
    IReadOnlyList<string> UnassignedKeys,
    string? NextUnlockableRetainerId = null,
    string? OffloadPremiumSaddlebagId = null,
    IReadOnlyList<string>? OffloadRetainerIds = null,
    IReadOnlySet<string>? NonMainContainerIds = null);

public static class PlannerWizard
{
    private static readonly HashSet<string> ArchiveCuratedRuleIds = new(StringComparer.Ordinal)
    {
        "expired-invitations",
        "old-medicine",
        "field-materials",
        "tokens",
    };

    private static readonly HashSet<string> ActiveCuratedRuleIds = new(StringComparer.Ordinal)
    {
        "invitations",
        "rare-dyes",
        "dyes-glam",
        "gc-ticket",
        "staple-items",
        "deep-pots",
        "top-food",
        "top-medicine",
        "rng",
    };

    /// <summary>
    /// Orders retainers from oldest to newest registered using canonical registration order.
    /// </summary>
    public static IReadOnlyList<ContainerSnapshot> OrderRetainersByRegistrationOrder(
        IEnumerable<ContainerSnapshot> containers)
        => ContainerOrdering.OrderRetainersOldestFirst(containers);

    /// <summary>
    /// Mandatorily selects the oldest registered retainers to keep (matching FFXIV's subscription
    /// lock rules, where newer retainers are locked first) and identifies the next unlockable retainer.
    /// </summary>
    public static RetainerReductionSelection SelectRetainersForReduction(
        IEnumerable<ContainerSnapshot> containers,
        int retainersToKeep)
    {
        var ordered = OrderRetainersByRegistrationOrder(containers);
        if (ordered.Count == 0)
        {
            return new([], null, []);
        }

        var count = Math.Clamp(retainersToKeep, 1, ordered.Count);
        var kept = ordered.Take(count).ToList();
        var offload = ordered.Skip(count).ToList();
        var nextUnlockable = offload.FirstOrDefault();
        return new(kept, nextUnlockable, offload);
    }

    /// <summary>
    /// Computes the set of container IDs that will not be part of main availability during retainer
    /// reduction (dropped retainers and, unless kept active, the Premium Saddlebag).
    /// </summary>
    public static HashSet<string> ComputeNonMainContainerIds(
        IEnumerable<ContainerSnapshot> containers,
        ReduceRetainersOptions? reduceOptions = null)
    {
        var list = containers.ToList();
        var effective = reduceOptions ?? new ReduceRetainersOptions();
        var selection = SelectRetainersForReduction(list, effective.RetainersToKeep);
        var effectivePremiumMode = NormalizePremiumSaddlebagMode(
            effective.PremiumSaddlebagMode,
            selection.KeptRetainers.Count);

        var nonMain = new HashSet<string>(StringComparer.Ordinal);
        if (selection.OffloadRetainers is not null)
        {
            foreach (var r in selection.OffloadRetainers)
                nonMain.Add(r.ContainerId);
        }

        if (effectivePremiumMode != PremiumSaddlebagReductionMode.KeepActive)
        {
            foreach (var c in list.Where(c => c.Type == ContainerType.PremiumSaddlebag))
                nonMain.Add(c.ContainerId);
        }

        return nonMain;
    }

    public static PremiumSaddlebagReductionMode NormalizePremiumSaddlebagMode(
        PremiumSaddlebagReductionMode mode,
        int retainersToKeep)
        => mode == PremiumSaddlebagReductionMode.KeepActive && retainersToKeep < 3
            ? PremiumSaddlebagReductionMode.Excluded
            : mode;

    public static PlannerWizardSuggestion Suggest(
        CharacterInventoryState state, IMetadataService metadata, PlanningSettings settings,
        IReadOnlyDictionary<string, DispositionDecision> decisions, IReadOnlyDictionary<string, StackLayoutOverride> overrides,
        PlannerWizardGoal goal, IReadOnlyDictionary<string, HashSet<StorageGroup>> groups,
        IReadOnlySet<string>? gearsetLockedKeys = null,
        ReduceRetainersOptions? reduceOptions = null)
    {
        var containers = ContainerOrdering.OrderContainers(
            state.Containers.Select(c => c.Snapshot)
                .Where(c => DesiredLayoutService.IsPlannerInventory(c, settings))).ToList();

        var effectiveReduce = reduceOptions ?? new ReduceRetainersOptions();
        RetainerReductionSelection? reductionSelection = null;
        HashSet<string>? keptRetainerIds = null;
        List<ContainerSnapshot> offloadRetainers = [];
        ContainerSnapshot? nextUnlockableRetainer = null;
        ContainerSnapshot? premiumOffloadContainer = null;
        HashSet<string>? nonMainContainerIds = null;
        var effectivePremiumMode = PremiumSaddlebagReductionMode.Excluded;

        if (goal == PlannerWizardGoal.ReduceRetainers)
        {
            reductionSelection = SelectRetainersForReduction(containers, effectiveReduce.RetainersToKeep);
            keptRetainerIds = reductionSelection.KeptRetainers
                .Select(r => r.ContainerId)
                .ToHashSet(StringComparer.Ordinal);
            offloadRetainers = effectiveReduce.KeepExceedingInNextUnlockableRetainer && reductionSelection.OffloadRetainers is not null
                ? reductionSelection.OffloadRetainers.ToList()
                : [];
            nextUnlockableRetainer = offloadRetainers.FirstOrDefault();
            effectivePremiumMode = NormalizePremiumSaddlebagMode(
                effectiveReduce.PremiumSaddlebagMode,
                reductionSelection.KeptRetainers.Count);
            if (effectivePremiumMode == PremiumSaddlebagReductionMode.OffloadArchive)
            {
                premiumOffloadContainer = containers.FirstOrDefault(c => c.Type == ContainerType.PremiumSaddlebag);
            }
            nonMainContainerIds = ComputeNonMainContainerIds(containers, effectiveReduce);
        }

        var targets = containers.Where(c =>
            goal != PlannerWizardGoal.ReduceRetainers
            || (c.Type == ContainerType.Retainer
                ? keptRetainerIds?.Contains(c.ContainerId) == true
                : c.Type != ContainerType.PremiumSaddlebag
                  || effectivePremiumMode == PremiumSaddlebagReductionMode.KeepActive)).ToList();

        var allDestinations = new List<ContainerSnapshot>(targets);
        foreach (var offloadRetainer in offloadRetainers)
        {
            if (allDestinations.All(c => c.ContainerId != offloadRetainer.ContainerId))
                allDestinations.Add(offloadRetainer);
        }
        if (premiumOffloadContainer is not null && allDestinations.All(c => c.ContainerId != premiumOffloadContainer.ContainerId))
            allDestinations.Add(premiumOffloadContainer);

        var free = allDestinations.ToDictionary(
            c => c.ContainerId,
            c => c.Type == ContainerType.PlayerInventory
                ? PlayerInventoryPolicy.EffectiveRegularCapacity(c.Capacity, settings.PlayerInventoryFreeSlotReserve)
                : c.Capacity,
            StringComparer.Ordinal);
        var playerImmediateSaleFree = targets
            .Where(c => c.Type == ContainerType.PlayerInventory)
            .ToDictionary(
                c => c.ContainerId,
                c => Math.Max(0, c.Capacity - free[c.ContainerId]),
                StringComparer.Ordinal);
        var armouryFree = targets.Where(c => c.Type == ContainerType.ArmouryChest).ToDictionary(
            c => c.ContainerId,
            _ => SlotLinearMapper.ArmouryCategories.ToDictionary(cat => cat.SubContainerKey, cat => cat.Capacity, StringComparer.Ordinal),
            StringComparer.Ordinal);
        var unique = allDestinations.ToDictionary(c => c.ContainerId, _ => new HashSet<uint>(), StringComparer.Ordinal);
        var destinations = new Dictionary<string, string>(StringComparer.Ordinal);
        var trash = new List<string>();
        var unassigned = new List<string>();
        var containerTypes = containers.ToDictionary(c => c.ContainerId, c => c.Type, StringComparer.Ordinal);
        var stacks = containers.SelectMany(c => c.Items
            .Where(s => !(c.Type == ContainerType.ArmouryChest
                && string.Equals(s.SubContainerKey, SlotLinearMapper.ArmourySoulCrystalKey, StringComparison.Ordinal)))
            .Select(s => new
            {
                Stack = s, Key = OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
                Meta = metadata.GetItemMetadata(s.ItemId),
            }))
            .OrderByDescending(s => overrides.GetValueOrDefault(s.Key)?.IsProtectedOverride == true
                || gearsetLockedKeys?.Contains(s.Key) == true
                || containerTypes.GetValueOrDefault(s.Stack.ContainerId) == ContainerType.ArmouryChest)
            .ToList();

        if (goal == PlannerWizardGoal.Organize && groups.Values.All(g => g.Count == 0))
        {
            var locks = overrides.Where(kv => kv.Value.IsProtectedOverride == true)
                .ToDictionary(kv => kv.Key, kv => kv.Value with { TargetContainerId = null, PreferredTargetLinearSlot = null }, StringComparer.Ordinal);
            var proposal = new LayoutOptimizationService().GenerateLayout(state, metadata, decisions,
                new Dictionary<uint, UserItemOverride>(), settings, DateTimeOffset.UtcNow,
                stackOverrides: locks, gearsetLockedSlotKeys: gearsetLockedKeys);
            var eligible = containers.Select(c => c.ContainerId).ToHashSet(StringComparer.Ordinal);
            var proposed = proposal.Placements.Where(p => eligible.Contains(p.SourceContainerId) && eligible.Contains(p.TargetContainerId))
                .ToDictionary(PlannedSlotLayout.KeyOf, p => p.TargetContainerId, StringComparer.Ordinal);
            return new(proposed, [], stacks.Where(s => !proposed.ContainsKey(s.Key)).Select(s => s.Key).ToList());
        }

        var nowUtc = DateTimeOffset.UtcNow;
        var allMeta = stacks.Where(s => s.Meta is not null).Select(s => s.Meta!).ToList();
        var levels = CuratedArrangementRules.HighestLevels(allMeta);
        var itemCounts = stacks.GroupBy(s => s.Stack.ItemId).ToDictionary(g => g.Key, g => g.Count());
        var targetIds = targets.Select(t => t.ContainerId).ToHashSet(StringComparer.Ordinal);
        var curatedTargetsByTarget = Enum.GetValues<CuratedTarget>().ToDictionary(
            t => t,
            t => CuratedArrangementRules.ResolveContainers(t, state, settings).Where(targetIds.Contains).ToList());

        (string? RuleId, List<string>? Targets) ResolveCurated(ItemStack stack, string key, ItemMetadata? meta, DispositionDecision? decision)
        {
            if (goal == PlannerWizardGoal.ReviewTrash || meta is null) return (null, null);
            var ownedGlam = itemCounts.GetValueOrDefault(stack.ItemId) > 1
                || decision?.Classification.HasTag(ClassificationTags.AlreadyOwned) == true
                || decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
            var expired = CuratedArrangementRules.IsInvitationExpired(
                stack, meta, nowUtc, settings.Curated.IsExpired(state.CharacterContentId, key));
            var ruleId = CuratedArrangementRules.Match(meta, settings.Curated, levels.Food, levels.Medicine, ownedGlam, expired);
            if (ruleId is null) return (null, null);
            var resolved = new List<string>();
            foreach (var target in CuratedArrangementRules.Targets(ruleId, settings.Curated))
            {
                if (CuratedArrangementRules.IsReview(target))
                {
                    if (CuratedArrangementRules.CanSuggest(target, stack, meta, state, settings, decision: decision)) break;
                    continue;
                }
                resolved.AddRange(curatedTargetsByTarget[target]);
            }
            return (ruleId, resolved.Count > 0 ? resolved.Distinct(StringComparer.Ordinal).ToList() : null);
        }

        static bool IsImmediateNeedItem(DispositionDecision? decision, string? curatedRuleId, bool isImmediateSale)
        {
            if (isImmediateSale) return true;
            if (curatedRuleId is not null && ActiveCuratedRuleIds.Contains(curatedRuleId)) return true;
            if (decision is null) return false;
            if (decision.Action is ItemDisposition.KeepAccessible or ItemDisposition.OffLimits) return true;
            return decision.Classification.HasTag(ClassificationTags.ImmediatelyUseful)
                || decision.Classification.HasTag(ClassificationTags.ShortTermUseful)
                || decision.Classification.HasTag(ClassificationTags.ActiveGoal);
        }

        static int OffloadArchivePriority(
            DispositionDecision? decision,
            string? curatedRuleId,
            SpaceAllocationRank importanceRank,
            bool isImmediateSale,
            bool locked)
        {
            if (locked || IsImmediateNeedItem(decision, curatedRuleId, isImmediateSale))
                return 0;
            if (curatedRuleId is not null && ArchiveCuratedRuleIds.Contains(curatedRuleId))
                return 3;
            if (decision?.Classification.HasTag(ClassificationTags.LongTermStorage) == true
                || decision?.Action == ItemDisposition.MoveToPaidRetainer)
                return 2;
            if (importanceRank.IsLowImportance)
                return 1;
            return 0;
        }

        var playerScopeFixedUniqueIds = new HashSet<uint>();
        foreach (var c in state.Containers)
        {
            if (c.Snapshot.Type is ContainerType.Equipped or ContainerType.ArmouryChest)
            {
                foreach (var it in c.Snapshot.Items)
                {
                    if (metadata.GetItemMetadata(it.ItemId)?.IsUnique == true)
                    {
                        playerScopeFixedUniqueIds.Add(it.ItemId);
                    }
                }
            }
        }

        var enriched = stacks.Select(entry =>
        {
            var decision = decisions.GetValueOrDefault(entry.Key);
            var group = StorageGroupResolver.Resolve(entry.Stack.ItemId, entry.Meta?.Name, entry.Meta?.UiCategoryName,
                entry.Meta?.IsEquippable == true, settings.StorageGroups, entry.Meta?.SearchCategoryName,
                entry.Meta?.ExchangesForDyeableGear == true, entry.Meta?.IsNormalRaidNonDyeableExchange == true);
            var containerType = containerTypes.GetValueOrDefault(entry.Stack.ContainerId);
            var inArmouryChest = containerType == ContainerType.ArmouryChest;
            var blockedByPlayerUnique = entry.Meta?.IsUnique == true
                && containerType is not (ContainerType.PlayerInventory or ContainerType.ArmouryChest or ContainerType.Equipped)
                && playerScopeFixedUniqueIds.Contains(entry.Stack.ItemId);
            var locked = overrides.GetValueOrDefault(entry.Key)?.IsProtectedOverride == true
                || gearsetLockedKeys?.Contains(entry.Key) == true
                || inArmouryChest
                || blockedByPlayerUnique;
            var (curatedRuleId, curated) = locked ? (null, null) : ResolveCurated(entry.Stack, entry.Key, entry.Meta, decision);
            var cohesionKey = LayoutOptimizationService.GetCategoryCohesionKey(entry.Meta, group);
            var importanceRank = SpaceAllocationImportance.Evaluate(entry.Meta, settings.CurrentItemLevel, settings.StorageGroups);
            var isImmediateSale = PlayerInventoryPolicy.IsImmediateSaleDisposition(decision);
            var offloadPriority = OffloadArchivePriority(decision, curatedRuleId, importanceRank, isImmediateSale, locked);
            return new
            {
                entry.Stack,
                entry.Key,
                entry.Meta,
                Decision = decision,
                Group = group,
                Locked = locked,
                CuratedRuleId = curatedRuleId,
                Curated = curated,
                CohesionKey = cohesionKey,
                ImportanceRank = importanceRank,
                IsImmediateSale = isImmediateSale,
                OffloadPriority = offloadPriority,
            };
        }).ToList();

        // When Premium Saddlebag is configured as an offloading archive for items not needed in the near future,
        // proactively route archive/long-term/low-importance items into it before planning active storage.
        var preOffloadedKeys = new HashSet<string>(StringComparer.Ordinal);
        if (premiumOffloadContainer is not null)
        {
            var offloadId = premiumOffloadContainer.ContainerId;
            var offloadCandidates = enriched
                .Where(e => e.OffloadPriority > 0)
                .OrderByDescending(e => e.OffloadPriority)
                .ThenByDescending(e => string.Equals(e.Stack.ContainerId, offloadId, StringComparison.Ordinal))
                .ThenBy(e => e.ImportanceRank, SpaceAllocationImportance.DecisionLimboComparer)
                .ThenBy(e => e.Key, StringComparer.Ordinal)
                .ToList();

            foreach (var entry in offloadCandidates)
            {
                if (free[offloadId] <= 0) break;
                if (entry.Meta?.IsUnique == true && unique[offloadId].Contains(entry.Stack.ItemId)) continue;
                destinations[entry.Key] = offloadId;
                free[offloadId]--;
                if (entry.Meta?.IsUnique == true) unique[offloadId].Add(entry.Stack.ItemId);
                preOffloadedKeys.Add(entry.Key);
            }
        }

        var activeEnriched = preOffloadedKeys.Count == 0
            ? enriched
            : enriched.Where(e => !preOffloadedKeys.Contains(e.Key)).ToList();

        // Pre-plan whole-category home retainers so same-category items stay together when reducing or organizing retainers.
        var categoryHomeRetainers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var targetRetainers = targets.Where(c => c.Type == ContainerType.Retainer).ToList();
        if (goal != PlannerWizardGoal.ReviewTrash && targetRetainers.Count > 1)
        {
            static bool IsCraftingItem(ItemMetadata? m, StorageGroup g)
                => StorageGroupResolver.IsCraftingMaterialGroup(g) || m?.IsCraftingIngredient == true;
            static bool IsMarketable(DispositionDecision? d, StorageGroup g)
                => g == StorageGroup.MarketStaging
                    || d?.Action == ItemDisposition.PrepareForMarketBoard
                    || d?.Classification.HasTag(ClassificationTags.MarketableNow) == true
                    || d?.Classification.HasTag(ClassificationTags.TradableDuplicate) == true;

            var reservedFree = targetRetainers.ToDictionary(c => c.ContainerId, c => c.Capacity, StringComparer.Ordinal);
            var craftingCounts = targetRetainers.ToDictionary(c => c.ContainerId, _ => 0, StringComparer.Ordinal);
            var marketableCounts = targetRetainers.ToDictionary(c => c.ContainerId, _ => 0, StringComparer.Ordinal);

            foreach (var e in activeEnriched.Where(x => x.Locked && reservedFree.ContainsKey(x.Stack.ContainerId)))
            {
                reservedFree[e.Stack.ContainerId] = Math.Max(0, reservedFree[e.Stack.ContainerId] - 1);
                if (IsCraftingItem(e.Meta, e.Group)) craftingCounts[e.Stack.ContainerId]++;
                if (IsMarketable(e.Decision, e.Group)) marketableCounts[e.Stack.ContainerId]++;
            }
            foreach (var e in activeEnriched.Where(x => !x.Locked && !x.ImportanceRank.IsLowImportance && x.Curated is not null))
            {
                var firstCurated = e.Curated!.FirstOrDefault(id => reservedFree.TryGetValue(id, out var rem) && rem > 0);
                if (firstCurated is not null)
                {
                    reservedFree[firstCurated]--;
                    if (IsCraftingItem(e.Meta, e.Group)) craftingCounts[firstCurated]++;
                    if (IsMarketable(e.Decision, e.Group)) marketableCounts[firstCurated]++;
                }
            }

            var categoryGroups = activeEnriched
                .Where(x => !x.Locked && x.Curated is null && x.CohesionKey is not null)
                .GroupBy(x => x.CohesionKey!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Key = g.Key,
                    Items = g.ToList(),
                    Group = g.First().Group,
                    IsMateria = g.First().Group == StorageGroup.Materia,
                    IsCrafting = g.Any(i => IsCraftingItem(i.Meta, i.Group)),
                    MarketableCount = g.Count(i => IsMarketable(i.Decision, i.Group)),
                    AllLowImportance = g.All(i => i.ImportanceRank.IsLowImportance),
                    HasExplicitGroup = targetRetainers.Any(r => groups.GetValueOrDefault(r.ContainerId)?.Contains(g.First().Group) == true),
                })
                .OrderBy(g => g.AllLowImportance)
                .ThenByDescending(g => g.HasExplicitGroup)
                .ThenBy(g => g.IsMateria && !g.HasExplicitGroup)
                .ThenByDescending(g => g.Items.Count)
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var cg in categoryGroups)
            {
                List<ContainerSnapshot> ranked;
                if (cg.IsMateria)
                {
                    bool HasCraftingGroup(string cid) => groups.GetValueOrDefault(cid)?.Any(StorageGroupResolver.IsCraftingMaterialGroup) == true;
                    bool HasMarketGroup(string cid) => groups.GetValueOrDefault(cid)?.Contains(StorageGroup.MarketStaging) == true;
                    ranked = targetRetainers
                        .OrderByDescending(r => groups.GetValueOrDefault(r.ContainerId)?.Contains(cg.Group) == true)
                        .ThenByDescending(r => reservedFree[r.ContainerId] >= cg.Items.Count)
                        .ThenBy(r => HasCraftingGroup(r.ContainerId) || craftingCounts[r.ContainerId] > 0)
                        .ThenByDescending(r => HasMarketGroup(r.ContainerId))
                        .ThenByDescending(r => marketableCounts[r.ContainerId])
                        .ThenBy(r => craftingCounts[r.ContainerId])
                        .ThenByDescending(r => cg.Items.Count(i => string.Equals(i.Stack.ContainerId, r.ContainerId, StringComparison.Ordinal)))
                        .ThenByDescending(r => reservedFree[r.ContainerId] >= cg.Items.Count ? 0 : reservedFree[r.ContainerId])
                        .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                        .ToList();
                }
                else
                {
                    ranked = targetRetainers
                        .OrderByDescending(r => groups.GetValueOrDefault(r.ContainerId)?.Contains(cg.Group) == true)
                        .ThenByDescending(r => reservedFree[r.ContainerId] >= cg.Items.Count)
                        .ThenByDescending(r => cg.Items.Count(i => string.Equals(i.Stack.ContainerId, r.ContainerId, StringComparison.Ordinal)))
                        .ThenByDescending(r => reservedFree[r.ContainerId] >= cg.Items.Count ? 0 : reservedFree[r.ContainerId])
                        .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                        .ToList();
                }
                categoryHomeRetainers[cg.Key] = ranked.Select(r => r.ContainerId).ToList();

                var remaining = cg.Items.Count;
                var remainingMarketable = cg.MarketableCount;
                foreach (var r in ranked)
                {
                    if (remaining <= 0) break;
                    var take = Math.Min(remaining, reservedFree[r.ContainerId]);
                    reservedFree[r.ContainerId] -= take;
                    if (cg.IsCrafting) craftingCounts[r.ContainerId] += take;
                    if (remainingMarketable > 0)
                    {
                        var takeMarket = Math.Min(take, remainingMarketable);
                        marketableCounts[r.ContainerId] += takeMarket;
                        remainingMarketable -= takeMarket;
                    }
                    remaining -= take;
                }
            }
        }

        // Allocate space to locked items first, then normal/important items (with curated rules prioritized),
        // and finally low-importance items from least to most insignificant so the most insignificant items
        // are the first to overflow into the next unlockable retainer or Decision Limbo when space runs out.
        var orderedEntries = activeEnriched
            .OrderByDescending(e => e.Locked)
            .ThenBy(e => e.ImportanceRank.IsLowImportance)
            .ThenByDescending(e => e.Curated is not null)
            .ThenBy(e => e.ImportanceRank, SpaceAllocationImportance.AllocationPriorityComparer)
            .ToList();

        var importanceByKey = enriched.ToDictionary(e => e.Key, e => e.ImportanceRank, StringComparer.Ordinal);

        // Include trash review tags even for pre-offloaded items.
        foreach (var entry in enriched)
        {
            if (entry.IsImmediateSale || entry.Decision?.Classification.HasTag(ClassificationTags.NpcTrashCandidate) == true)
                trash.Add(entry.Key);
        }

        foreach (var entry in orderedEntries)
        {
            var (stack, key, meta, decision, group, locked, curated, cohesionKey, isImmediateSale) =
                (entry.Stack, entry.Key, entry.Meta, entry.Decision, entry.Group, entry.Locked, entry.Curated, entry.CohesionKey, entry.IsImmediateSale);
            var armourySubKey = SlotLinearMapper.ArmourySubKeyForItem(meta);
            var candidates = targets.Where(c =>
                (c.Type == ContainerType.ArmouryChest
                    ? armourySubKey is not null && armouryFree[c.ContainerId].GetValueOrDefault(armourySubKey) > 0
                    : c.Type == ContainerType.PlayerInventory
                        ? (isImmediateSale ? playerImmediateSaleFree.GetValueOrDefault(c.ContainerId) > 0 : free[c.ContainerId] > 0)
                        : free[c.ContainerId] > 0)
                && (meta?.IsUnique != true || !unique[c.ContainerId].Contains(stack.ItemId))
                && (!locked || c.ContainerId == stack.ContainerId)).ToList();

            ContainerSnapshot? target = null;
            if (isImmediateSale && !locked && goal != PlannerWizardGoal.ReviewTrash)
            {
                target = candidates.FirstOrDefault(c => c.Type == ContainerType.PlayerInventory);
            }
            if (target is null && curated is not null)
            {
                foreach (var curatedId in curated)
                {
                    target = candidates.FirstOrDefault(c => string.Equals(c.ContainerId, curatedId, StringComparison.Ordinal));
                    if (target is not null) break;
                }
            }

            if (target is null)
            {
                List<string>? homeOrder = null;
                if (cohesionKey is not null)
                {
                    categoryHomeRetainers.TryGetValue(cohesionKey, out homeOrder);
                }

                target = candidates
                    .OrderByDescending(c => goal != PlannerWizardGoal.ReviewTrash && groups.GetValueOrDefault(c.ContainerId)?.Contains(group) == true)
                    .ThenBy(c =>
                    {
                        if (goal == PlannerWizardGoal.ReviewTrash || homeOrder is null || c.Type != ContainerType.Retainer)
                            return int.MaxValue;
                        var idx = homeOrder.IndexOf(c.ContainerId);
                        return idx >= 0 ? idx : int.MaxValue;
                    })
                    .ThenByDescending(c => c.ContainerId == stack.ContainerId)
                    .ThenBy(c => c.Type == ContainerType.Retainer ? 0 : 1)
                    .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                    .FirstOrDefault();
            }

            // When active storage is full, overflow exceeding items sequentially into available dropped
            // retainers in oldest-to-newest registration order (starting with the next unlockable retainer
            // and bleeding into older available retainers as needed), then remaining space in the offload
            // Premium Saddlebag (if enabled), before sending to Decision Limbo.
            if (target is null && goal == PlannerWizardGoal.ReduceRetainers)
            {
                foreach (var offloadRetainer in offloadRetainers)
                {
                    if (free[offloadRetainer.ContainerId] > 0
                        && (meta?.IsUnique != true || !unique[offloadRetainer.ContainerId].Contains(stack.ItemId))
                        && (!locked || offloadRetainer.ContainerId == stack.ContainerId))
                    {
                        target = offloadRetainer;
                        break;
                    }
                }

                if (target is null
                    && premiumOffloadContainer is not null
                    && free[premiumOffloadContainer.ContainerId] > 0
                    && (meta?.IsUnique != true || !unique[premiumOffloadContainer.ContainerId].Contains(stack.ItemId))
                    && (!locked || premiumOffloadContainer.ContainerId == stack.ContainerId))
                {
                    target = premiumOffloadContainer;
                }
            }

            if (target is null)
            {
                unassigned.Add(key);
                continue;
            }
            destinations[key] = target.ContainerId;
            if (target.Type == ContainerType.ArmouryChest && armourySubKey is not null)
                armouryFree[target.ContainerId][armourySubKey]--;
            else if (target.Type == ContainerType.PlayerInventory && isImmediateSale)
                playerImmediateSaleFree[target.ContainerId]--;
            else
                free[target.ContainerId]--;
            if (meta?.IsUnique == true) unique[target.ContainerId].Add(stack.ItemId);
        }

        // Final refinement in PlannerWizard: consolidate crafting materials into the target retainer holding
        // the most crafting materials when space allows, and keep Duck Bones with Allagan Platinum.
        if (goal != PlannerWizardGoal.ReviewTrash)
        {
            static bool IsCraftingMat(ItemMetadata? m, StorageGroup g)
                => !StorageGroupResolver.IsChocoboFood(m)
                    && (StorageGroupResolver.IsCraftingMaterialGroup(g)
                        || m?.IsCraftingIngredient == true
                        || m?.UiCategoryName is "Stone" or "Metal" or "Lumber" or "Cloth" or "Leather" or "Bone" or "Reagent" or "Ingredient" or "Part" or "Parts" or "Catalyst");

            var targetRetainerIds = targetRetainers.Select(r => r.ContainerId).ToHashSet(StringComparer.Ordinal);
            var craftingCountsByRetainer = targetRetainers.ToDictionary(r => r.ContainerId, _ => 0, StringComparer.Ordinal);
            foreach (var e in activeEnriched)
            {
                if (!IsCraftingMat(e.Meta, e.Group)) continue;
                if (destinations.TryGetValue(e.Key, out var destId) && craftingCountsByRetainer.ContainsKey(destId))
                {
                    craftingCountsByRetainer[destId]++;
                }
            }

            var primaryMatId = targetRetainers
                .Where(r => craftingCountsByRetainer[r.ContainerId] > 0)
                .OrderByDescending(r => craftingCountsByRetainer[r.ContainerId])
                .ThenByDescending(r => free[r.ContainerId])
                .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                .Select(r => r.ContainerId)
                .FirstOrDefault();

            if (primaryMatId is not null)
            {
                var outsideCrafting = activeEnriched
                    .Where(e => !e.Locked && e.Curated is null && !e.IsImmediateSale
                        && IsCraftingMat(e.Meta, e.Group)
                        && destinations.TryGetValue(e.Key, out var destId)
                        && !string.Equals(destId, primaryMatId, StringComparison.Ordinal)
                        && targetRetainerIds.Contains(destId))
                    .ToList();

                foreach (var kindGroup in outsideCrafting
                    .GroupBy(e => e.CohesionKey ?? e.Meta?.UiCategoryName ?? "Crafting", StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count()))
                {
                    var members = kindGroup.ToList();
                    if (free[primaryMatId] < members.Count) continue;
                    if (members.Any(m => m.Meta?.IsUnique == true && unique[primaryMatId].Contains(m.Stack.ItemId))) continue;
                    foreach (var m in members)
                    {
                        var oldId = destinations[m.Key];
                        free[oldId]++;
                        if (m.Meta?.IsUnique == true) unique[oldId].Remove(m.Stack.ItemId);
                        destinations[m.Key] = primaryMatId;
                        free[primaryMatId]--;
                        if (m.Meta?.IsUnique == true) unique[primaryMatId].Add(m.Stack.ItemId);
                    }
                }
            }

            var allaganDest = enriched
                .Where(e => e.Meta?.Name.Contains("Allagan Platinum Piece", StringComparison.OrdinalIgnoreCase) == true
                    && destinations.ContainsKey(e.Key))
                .Select(e => destinations[e.Key])
                .FirstOrDefault()
                ?? enriched
                    .Where(e => StorageGroupResolver.IsAllaganGilPiece(e.Meta) && destinations.ContainsKey(e.Key))
                    .Select(e => destinations[e.Key])
                    .FirstOrDefault();

            if (allaganDest is not null && free.ContainsKey(allaganDest))
            {
                foreach (var e in enriched)
                {
                    if (e.Locked || e.Meta?.Name.Contains("Duck Bones", StringComparison.OrdinalIgnoreCase) != true) continue;
                    if (!destinations.TryGetValue(e.Key, out var oldId) || string.Equals(oldId, allaganDest, StringComparison.Ordinal)) continue;
                    if (free[allaganDest] <= 0) break;
                    if (e.Meta.IsUnique && unique[allaganDest].Contains(e.Stack.ItemId)) continue;
                    free[oldId]++;
                    if (e.Meta.IsUnique) unique[oldId].Remove(e.Stack.ItemId);
                    destinations[e.Key] = allaganDest;
                    free[allaganDest]--;
                    if (e.Meta.IsUnique) unique[allaganDest].Add(e.Stack.ItemId);
                }
            }

            // Ensure all BattleTotems assigned to active retainers stay together in a single retainer (swapping non-totems out if needed).
            var activeTotems = activeEnriched
                .Where(e => !e.Locked && e.Curated is null && e.Group == StorageGroup.BattleTotems
                    && destinations.TryGetValue(e.Key, out var dId) && targetRetainerIds.Contains(dId))
                .ToList();
            if (activeTotems.Count > 1
                && activeTotems.Select(e => destinations[e.Key]).Distinct(StringComparer.Ordinal).Count() > 1)
            {
                var totemsByRet = activeTotems
                    .GroupBy(e => destinations[e.Key], StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                var totemHome = targetRetainers
                    .OrderByDescending(r => r.Capacity >= activeTotems.Count)
                    .ThenByDescending(r => groups.GetValueOrDefault(r.ContainerId)?.Contains(StorageGroup.BattleTotems) == true)
                    .ThenByDescending(r => totemsByRet.GetValueOrDefault(r.ContainerId))
                    .ThenByDescending(r => free[r.ContainerId])
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .FirstOrDefault();

                if (totemHome is not null)
                {
                    var homeId = totemHome.ContainerId;
                    foreach (var totem in activeTotems.Where(e => !string.Equals(destinations[e.Key], homeId, StringComparison.Ordinal)))
                    {
                        if (totem.Meta?.IsUnique == true && unique[homeId].Contains(totem.Stack.ItemId)) continue;
                        var oldId = destinations[totem.Key];
                        if (free[homeId] <= 0)
                        {
                            // Swap with a non-totem, non-locked item in homeId
                            var swapCandidate = activeEnriched.FirstOrDefault(other =>
                                !other.Locked && other.Group != StorageGroup.BattleTotems
                                && destinations.TryGetValue(other.Key, out var od) && string.Equals(od, homeId, StringComparison.Ordinal)
                                && (other.Meta?.IsUnique != true || !unique[oldId].Contains(other.Stack.ItemId)));
                            if (swapCandidate is null) break;
                            if (swapCandidate.Meta?.IsUnique == true)
                            {
                                unique[homeId].Remove(swapCandidate.Stack.ItemId);
                                unique[oldId].Add(swapCandidate.Stack.ItemId);
                            }
                            if (totem.Meta?.IsUnique == true)
                            {
                                unique[oldId].Remove(totem.Stack.ItemId);
                                unique[homeId].Add(totem.Stack.ItemId);
                            }
                            destinations[swapCandidate.Key] = oldId;
                            destinations[totem.Key] = homeId;
                        }
                        else
                        {
                            free[oldId]++;
                            if (totem.Meta?.IsUnique == true) unique[oldId].Remove(totem.Stack.ItemId);
                            destinations[totem.Key] = homeId;
                            free[homeId]--;
                            if (totem.Meta?.IsUnique == true) unique[homeId].Add(totem.Stack.ItemId);
                        }
                    }
                }
            }

            // Consolidate all Cracked Clusters onto the emptiest between Market Staging retainer(s) and Materia retainer(s).
            var crackedSlots = activeEnriched
                .Where(e => !e.Locked && e.Curated is null && StorageGroupResolver.IsCrackedCluster(e.Meta)
                    && destinations.ContainsKey(e.Key))
                .ToList();
            if (crackedSlots.Count > 0)
            {
                var materiaRetIds = activeEnriched
                    .Where(e => StorageGroupResolver.IsMateriaItem(e.Meta) && destinations.TryGetValue(e.Key, out var did) && targetRetainerIds.Contains(did))
                    .Select(e => destinations[e.Key])
                    .ToHashSet(StringComparer.Ordinal);
                var marketRetIds = targetRetainers
                    .Where(r => groups.GetValueOrDefault(r.ContainerId)?.Contains(StorageGroup.MarketStaging) == true
                        || (settings.RetainerRoles.TryGetValue(r.ContainerId, out var role)
                            && (role.PreferredStorageGroups.Contains(StorageGroup.MarketStaging)
                                || role.SecondaryStorageGroups.Contains(StorageGroup.MarketStaging)
                                || role.PreferredDispositions.Contains(ItemDisposition.PrepareForMarketBoard)))
                        || string.Equals(settings.Curated.RetainerTargets.GetValueOrDefault(CuratedTarget.FutureMarketRetainer), r.ContainerId, StringComparison.Ordinal))
                    .Select(r => r.ContainerId)
                    .ToHashSet(StringComparer.Ordinal);

                var candidates = targetRetainers
                    .Where(r => marketRetIds.Contains(r.ContainerId) || materiaRetIds.Contains(r.ContainerId))
                    .ToList();
                if (candidates.Count == 0) candidates = targetRetainers;

                var crackedByRet = crackedSlots
                    .GroupBy(e => destinations[e.Key], StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count(), StringComparer.Ordinal);
                var elected = candidates
                    .OrderByDescending(r => (free[r.ContainerId] + crackedByRet.GetValueOrDefault(r.ContainerId)) >= crackedSlots.Count)
                    .ThenByDescending(r => free[r.ContainerId] + crackedByRet.GetValueOrDefault(r.ContainerId))
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .FirstOrDefault();

                if (elected is not null)
                {
                    var homeId = elected.ContainerId;
                    foreach (var c in crackedSlots)
                    {
                        var oldId = destinations[c.Key];
                        if (string.Equals(oldId, homeId, StringComparison.Ordinal)) continue;
                        if (free[homeId] <= 0) break;
                        if (c.Meta?.IsUnique == true && unique[homeId].Contains(c.Stack.ItemId)) continue;
                        free[oldId]++;
                        if (c.Meta?.IsUnique == true) unique[oldId].Remove(c.Stack.ItemId);
                        destinations[c.Key] = homeId;
                        free[homeId]--;
                        if (c.Meta?.IsUnique == true) unique[homeId].Add(c.Stack.ItemId);
                    }
                }
            }
        }

        var orderedUnassigned = unassigned
            .OrderBy(k => importanceByKey.GetValueOrDefault(k), SpaceAllocationImportance.DecisionLimboComparer)
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();
        return new(
            destinations,
            trash,
            orderedUnassigned,
            NextUnlockableRetainerId: nextUnlockableRetainer?.ContainerId,
            OffloadPremiumSaddlebagId: premiumOffloadContainer?.ContainerId,
            OffloadRetainerIds: offloadRetainers.Count > 0 ? offloadRetainers.Select(r => r.ContainerId).ToList() : null,
            NonMainContainerIds: nonMainContainerIds);
    }
}
