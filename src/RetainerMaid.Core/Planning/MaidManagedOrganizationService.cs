using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Optional plugin-managed retainer organization. It only runs when the user selects
/// <see cref="OrganizationMode.MaidManaged"/> and only fills roles that have no explicit
/// preferred groups or categories. User-defined assignments are never overwritten.
/// </summary>
public sealed class MaidManagedOrganizationService
{
    private static readonly StorageGroup[] DefaultGroupOrder =
    [
        StorageGroup.BattleTotems,
        StorageGroup.Materia,
        StorageGroup.GearAndGlamour,
        StorageGroup.CraftingMetals,
        StorageGroup.Lumber,
        StorageGroup.ClothAndLeather,
        StorageGroup.Reagents,
        StorageGroup.Ingredients,
        StorageGroup.Housing,
        StorageGroup.RelicMaterials,
        StorageGroup.FieldOperations,
        StorageGroup.Seasonal,
        StorageGroup.MarketStaging,
        StorageGroup.Consumables,
    ];

    public int ApplyManagedDefaults(CharacterInventoryState state, PlanningSettings settings)
    {
        ArgumentNullException.ThrowIfNull(state);
        ArgumentNullException.ThrowIfNull(settings);

        if (settings.OrganizationMode != OrganizationMode.MaidManaged)
        {
            return 0;
        }

        var retainers = ContainerOrdering.OrderRetainersOldestFirst(
                state.Containers
                    .Select(c => c.Snapshot)
                    .Where(s => s.Type == ContainerType.Retainer && s.IsAvailable))
            .OrderBy(s => settings.RetainerRoles.TryGetValue(s.ContainerId, out var r) ? r.Priority : 100)
            .ToList();

        var changed = 0;
        for (var i = 0; i < retainers.Count; i++)
        {
            var retainer = retainers[i];
            if (!settings.RetainerRoles.TryGetValue(retainer.ContainerId, out var role))
            {
                role = new RetainerRoleConfig
                {
                    ContainerId = retainer.ContainerId,
                    RoleName = retainer.DisplayName,
                    Tier = retainer.IsPaidRetainer == true ? StorageTier.Tier2_PaidRetainer : StorageTier.Tier1_FreeRetainer,
                    Priority = 100 + i,
                };
                settings.RetainerRoles[retainer.ContainerId] = role;
            }

            if (role.ExcludedFromPlanning)
            {
                continue;
            }

            // Never overwrite explicit user-defined organization.
            if (role.PreferredStorageGroups.Count > 0
                || role.SecondaryStorageGroups.Count > 0
                || role.PreferredUiCategories.Count > 0
                || role.SecondaryCategories.Count > 0)
            {
                continue;
            }

            role.PreferredStorageGroups.Add(DefaultGroupOrder[i % DefaultGroupOrder.Length]);
            if (string.IsNullOrWhiteSpace(role.RoleName) || string.Equals(role.RoleName, retainer.DisplayName, StringComparison.Ordinal))
            {
                role.RoleName = StorageGroupResolver.DisplayName(DefaultGroupOrder[i % DefaultGroupOrder.Length]);
            }
            changed++;
        }

        return changed;
    }
}
