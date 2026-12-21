using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Planning;

public enum PlannerWizardGoal { Organize, ReduceRetainers, ReviewTrash }

public sealed record PlannerWizardSuggestion(
    IReadOnlyDictionary<string, string> Destinations,
    IReadOnlyList<string> TrashReviewKeys,
    IReadOnlyList<string> UnassignedKeys);

public static class PlannerWizard
{
    public static PlannerWizardSuggestion Suggest(
        CharacterInventoryState state, IMetadataService metadata, PlanningSettings settings,
        IReadOnlyDictionary<string, DispositionDecision> decisions, IReadOnlyDictionary<string, StackLayoutOverride> overrides,
        PlannerWizardGoal goal, IReadOnlyDictionary<string, HashSet<StorageGroup>> groups,
        IReadOnlySet<string>? retainedRetainers = null,
        IReadOnlySet<string>? gearsetLockedKeys = null)
    {
        var containers = state.Containers.Select(c => c.Snapshot)
            .Where(c => DesiredLayoutService.IsPlannerInventory(c, settings)).ToList();
        var targets = containers.Where(c => goal != PlannerWizardGoal.ReduceRetainers
            || c.Type != ContainerType.Retainer || retainedRetainers?.Contains(c.ContainerId) == true).ToList();
        var free = targets.ToDictionary(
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
        var unique = targets.ToDictionary(c => c.ContainerId, _ => new HashSet<uint>(), StringComparer.Ordinal);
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

        List<string>? ResolveCurated(ItemStack stack, string key, ItemMetadata? meta, DispositionDecision? decision)
        {
            if (goal == PlannerWizardGoal.ReviewTrash || meta is null) return null;
            var ownedGlam = itemCounts.GetValueOrDefault(stack.ItemId) > 1
                || decision?.Classification.HasTag(ClassificationTags.AlreadyOwned) == true
                || decision?.Classification.HasTag(ClassificationTags.GlamourDresserDuplicate) == true;
            var expired = CuratedArrangementRules.IsInvitationExpired(
                stack, meta, nowUtc, settings.Curated.IsExpired(state.CharacterContentId, key));
            var ruleId = CuratedArrangementRules.Match(meta, settings.Curated, levels.Food, levels.Medicine, ownedGlam, expired);
            if (ruleId is null) return null;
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
            return resolved.Count > 0 ? resolved.Distinct(StringComparer.Ordinal).ToList() : null;
        }

        var enriched = stacks.Select(entry =>
        {
            var decision = decisions.GetValueOrDefault(entry.Key);
            var group = StorageGroupResolver.Resolve(entry.Stack.ItemId, entry.Meta?.Name, entry.Meta?.UiCategoryName,
                entry.Meta?.IsEquippable == true, settings.StorageGroups, entry.Meta?.SearchCategoryName,
                entry.Meta?.ExchangesForDyeableGear == true);
            var inArmouryChest = containerTypes.GetValueOrDefault(entry.Stack.ContainerId) == ContainerType.ArmouryChest;
            var locked = overrides.GetValueOrDefault(entry.Key)?.IsProtectedOverride == true
                || gearsetLockedKeys?.Contains(entry.Key) == true
                || inArmouryChest;
            var curated = locked ? null : ResolveCurated(entry.Stack, entry.Key, entry.Meta, decision);
            var cohesionKey = LayoutOptimizationService.GetCategoryCohesionKey(entry.Meta, group);
            var importanceRank = SpaceAllocationImportance.Evaluate(entry.Meta, settings.CurrentItemLevel, settings.StorageGroups);
            return new { entry.Stack, entry.Key, entry.Meta, Decision = decision, Group = group, Locked = locked, Curated = curated, CohesionKey = cohesionKey, ImportanceRank = importanceRank };
        }).ToList();

        // Pre-plan whole-category home retainers so same-category items stay together when reducing or organizing retainers.
        var categoryHomeRetainers = new Dictionary<string, List<string>>(StringComparer.OrdinalIgnoreCase);
        var targetRetainers = targets.Where(c => c.Type == ContainerType.Retainer).ToList();
        if (goal != PlannerWizardGoal.ReviewTrash && targetRetainers.Count > 1)
        {
            var reservedFree = targetRetainers.ToDictionary(c => c.ContainerId, c => c.Capacity, StringComparer.Ordinal);
            foreach (var e in enriched.Where(x => x.Locked && reservedFree.ContainsKey(x.Stack.ContainerId)))
            {
                reservedFree[e.Stack.ContainerId] = Math.Max(0, reservedFree[e.Stack.ContainerId] - 1);
            }
            foreach (var e in enriched.Where(x => !x.Locked && !x.ImportanceRank.IsLowImportance && x.Curated is not null))
            {
                var firstCurated = e.Curated!.FirstOrDefault(id => reservedFree.TryGetValue(id, out var rem) && rem > 0);
                if (firstCurated is not null)
                {
                    reservedFree[firstCurated]--;
                }
            }

            var categoryGroups = enriched
                .Where(x => !x.Locked && !x.ImportanceRank.IsLowImportance && x.Curated is null && x.CohesionKey is not null)
                .GroupBy(x => x.CohesionKey!, StringComparer.OrdinalIgnoreCase)
                .Select(g => new
                {
                    Key = g.Key,
                    Items = g.ToList(),
                    Group = g.First().Group,
                    HasExplicitGroup = targetRetainers.Any(r => groups.GetValueOrDefault(r.ContainerId)?.Contains(g.First().Group) == true),
                })
                .OrderByDescending(g => g.HasExplicitGroup)
                .ThenByDescending(g => g.Items.Count)
                .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

            foreach (var cg in categoryGroups)
            {
                var ranked = targetRetainers
                    .OrderByDescending(r => groups.GetValueOrDefault(r.ContainerId)?.Contains(cg.Group) == true)
                    .ThenByDescending(r => reservedFree[r.ContainerId] >= cg.Items.Count)
                    .ThenByDescending(r => cg.Items.Count(i => string.Equals(i.Stack.ContainerId, r.ContainerId, StringComparison.Ordinal)))
                    .ThenByDescending(r => reservedFree[r.ContainerId] >= cg.Items.Count ? 0 : reservedFree[r.ContainerId])
                    .ThenBy(r => r.ContainerId, StringComparer.Ordinal)
                    .ToList();
                categoryHomeRetainers[cg.Key] = ranked.Select(r => r.ContainerId).ToList();

                var remaining = cg.Items.Count;
                foreach (var r in ranked)
                {
                    if (remaining <= 0) break;
                    var take = Math.Min(remaining, reservedFree[r.ContainerId]);
                    reservedFree[r.ContainerId] -= take;
                    remaining -= take;
                }
            }
        }

        // Allocate space to locked items first, then normal/important items (with curated rules prioritized),
        // and finally low-importance items from least to most insignificant so the most insignificant items
        // are the first to overflow into Decision Limbo when space runs out.
        var orderedEntries = enriched
            .OrderByDescending(e => e.Locked)
            .ThenBy(e => e.ImportanceRank.IsLowImportance)
            .ThenByDescending(e => e.Curated is not null)
            .ThenBy(e => e.ImportanceRank, SpaceAllocationImportance.AllocationPriorityComparer)
            .ToList();

        var importanceByKey = enriched.ToDictionary(e => e.Key, e => e.ImportanceRank, StringComparer.Ordinal);

        foreach (var entry in orderedEntries)
        {
            var (stack, key, meta, decision, group, locked, curated, cohesionKey) =
                (entry.Stack, entry.Key, entry.Meta, entry.Decision, entry.Group, entry.Locked, entry.Curated, entry.CohesionKey);
            var isImmediateSale = PlayerInventoryPolicy.IsImmediateSaleDisposition(decision);
            if (isImmediateSale || decision?.Classification.HasTag(ClassificationTags.NpcTrashCandidate) == true)
                trash.Add(key);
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
        var orderedUnassigned = unassigned
            .OrderBy(k => importanceByKey.GetValueOrDefault(k), SpaceAllocationImportance.DecisionLimboComparer)
            .ThenBy(k => k, StringComparer.Ordinal)
            .ToList();
        return new(destinations, trash, orderedUnassigned);
    }
}
