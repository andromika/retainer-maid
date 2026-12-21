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
        IReadOnlySet<string>? retainedRetainers = null)
    {
        var containers = state.Containers.Select(c => c.Snapshot)
            .Where(c => DesiredLayoutService.IsPlannerInventory(c, settings)).ToList();
        var targets = containers.Where(c => goal != PlannerWizardGoal.ReduceRetainers
            || c.Type != ContainerType.Retainer || retainedRetainers?.Contains(c.ContainerId) == true).ToList();
        var free = targets.ToDictionary(c => c.ContainerId, c => c.Capacity, StringComparer.Ordinal);
        var unique = targets.ToDictionary(c => c.ContainerId, _ => new HashSet<uint>(), StringComparer.Ordinal);
        var destinations = new Dictionary<string, string>(StringComparer.Ordinal);
        var trash = new List<string>();
        var unassigned = new List<string>();
        var stacks = containers.SelectMany(c => c.Items).Select(s => new
        {
            Stack = s, Key = OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
            Meta = metadata.GetItemMetadata(s.ItemId),
        }).OrderByDescending(s => overrides.GetValueOrDefault(s.Key)?.IsProtectedOverride == true).ToList();

        if (goal == PlannerWizardGoal.Organize && groups.Values.All(g => g.Count == 0))
        {
            var locks = overrides.Where(kv => kv.Value.IsProtectedOverride == true)
                .ToDictionary(kv => kv.Key, kv => kv.Value with { TargetContainerId = null, PreferredTargetLinearSlot = null }, StringComparer.Ordinal);
            var proposal = new LayoutOptimizationService().GenerateLayout(state, metadata, decisions,
                new Dictionary<uint, UserItemOverride>(), settings, DateTimeOffset.UtcNow, stackOverrides: locks);
            var eligible = containers.Select(c => c.ContainerId).ToHashSet(StringComparer.Ordinal);
            var proposed = proposal.Placements.Where(p => eligible.Contains(p.SourceContainerId) && eligible.Contains(p.TargetContainerId))
                .ToDictionary(PlannedSlotLayout.KeyOf, p => p.TargetContainerId, StringComparer.Ordinal);
            return new(proposed, [], stacks.Where(s => !proposed.ContainsKey(s.Key)).Select(s => s.Key).ToList());
        }

        foreach (var entry in stacks)
        {
            var (stack, key, meta) = (entry.Stack, entry.Key, entry.Meta);
            var decision = decisions.GetValueOrDefault(key);
            if (decision?.Action == ItemDisposition.PrepareForNpcSale || decision?.Classification.HasTag(ClassificationTags.NpcTrashCandidate) == true)
                trash.Add(key);
            var group = StorageGroupResolver.Resolve(stack.ItemId, meta?.Name, meta?.UiCategoryName,
                meta?.IsEquippable == true, settings.StorageGroups, meta?.SearchCategoryName);
            var locked = overrides.GetValueOrDefault(key)?.IsProtectedOverride == true;
            var candidates = targets.Where(c => free[c.ContainerId] > 0
                && (meta?.IsUnique != true || !unique[c.ContainerId].Contains(stack.ItemId))
                && (!locked || c.ContainerId == stack.ContainerId));
            var target = candidates
                .OrderByDescending(c => goal != PlannerWizardGoal.ReviewTrash && groups.GetValueOrDefault(c.ContainerId)?.Contains(group) == true)
                .ThenByDescending(c => c.ContainerId == stack.ContainerId)
                .ThenBy(c => c.Type == ContainerType.Retainer ? 0 : 1)
                .ThenBy(c => c.ContainerId, StringComparer.Ordinal)
                .FirstOrDefault();
            if (target is null)
            {
                unassigned.Add(key);
                continue;
            }
            destinations[key] = target.ContainerId;
            free[target.ContainerId]--;
            if (meta?.IsUnique == true) unique[target.ContainerId].Add(stack.ItemId);
        }
        return new(destinations, trash, unassigned);
    }
}
