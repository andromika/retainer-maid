using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Derives a concise, human-readable descriptor for a retainer from its explicit designations
/// (curated retainer targets, configured role groups) and the dominant item categories stored inside it.
/// Used to replace generic placeholders such as "General Materials".
/// </summary>
public static class RetainerDescriptorService
{
    public static bool IsGenericPlaceholderRoleName(string? roleName, string? containerDisplayName)
        => string.IsNullOrWhiteSpace(roleName)
           || (!string.IsNullOrWhiteSpace(containerDisplayName)
               && string.Equals(roleName.Trim(), containerDisplayName.Trim(), StringComparison.OrdinalIgnoreCase))
           || string.Equals(roleName.Trim(), "General Materials", StringComparison.OrdinalIgnoreCase);

    public static string ComputeDescriptor(
        string containerId,
        IEnumerable<ItemMetadata?> items,
        RetainerRoleConfig? role,
        PlanningSettings settings)
    {
        var labels = new List<string>();
        void AddUnique(string label)
        {
            if (!string.IsNullOrWhiteSpace(label) && !labels.Contains(label, StringComparer.OrdinalIgnoreCase))
            {
                labels.Add(label);
            }
        }

        // 1. Explicit curated retainer designations.
        if (string.Equals(settings.Curated.RetainerTargets.GetValueOrDefault(CuratedTarget.FieldOperationsRetainer), containerId, StringComparison.Ordinal))
        {
            AddUnique("Field Operations");
        }
        if (string.Equals(settings.Curated.RetainerTargets.GetValueOrDefault(CuratedTarget.FutureMarketRetainer), containerId, StringComparison.Ordinal))
        {
            AddUnique("Market Staging");
        }
        if (string.Equals(settings.Curated.RetainerTargets.GetValueOrDefault(CuratedTarget.OldContentRetainer), containerId, StringComparison.Ordinal))
        {
            AddUnique("Old Content & Memorabilia");
        }

        // 2. Explicit configured role preferences.
        if (role is not null)
        {
            var hasMarketRole = role.PreferredStorageGroups.Contains(StorageGroup.MarketStaging)
                || role.PreferredDispositions.Contains(ItemDisposition.PrepareForMarketBoard);
            if (hasMarketRole)
            {
                AddUnique("Market Staging");
            }

            if (role.PreferredStorageGroups.Any(StorageGroupResolver.IsCraftingMaterialGroup))
            {
                AddUnique("Crafting Materials");
            }

            foreach (var grp in role.PreferredStorageGroups)
            {
                if (StorageGroupResolver.IsCraftingMaterialGroup(grp) || grp == StorageGroup.MarketStaging)
                {
                    continue;
                }
                AddUnique(ThemeLabelForGroup(grp));
            }
        }

        // 3. Dominant item contents inside the retainer.
        var themeCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var totalItems = 0;
        var housingTotal = 0;
        var housingFixtures = 0;
        var eurekaCount = 0;
        var bozjaCount = 0;
        var occultCount = 0;

        foreach (var meta in items)
        {
            if (meta is null) continue;
            totalItems++;

            if (StorageGroupResolver.IsMarketPriorityCurrencyItem(meta))
            {
                themeCounts["Market Staging"] = themeCounts.GetValueOrDefault("Market Staging") + 1;
                continue;
            }

            var group = StorageGroupResolver.Resolve(
                meta.ItemId,
                meta.Name,
                meta.UiCategoryName,
                meta.IsEquippable,
                settings.StorageGroups,
                meta.SearchCategoryName,
                meta.ExchangesForDyeableGear,
                meta.IsNormalRaidNonDyeableExchange);

            if (group == StorageGroup.Housing)
            {
                housingTotal++;
                if (StorageGroupResolver.ResolveHousingSubCluster(meta) == HousingSubCluster.Fixtures)
                {
                    housingFixtures++;
                }
                themeCounts["Housing"] = themeCounts.GetValueOrDefault("Housing") + 1;
                continue;
            }

            if (group == StorageGroup.FieldOperations)
            {
                var fam = StorageGroupResolver.ResolveFieldOperationFamily(meta);
                if (fam == FieldOperationFamily.Eureka) eurekaCount++;
                else if (fam == FieldOperationFamily.Bozja) bozjaCount++;
                else if (fam == FieldOperationFamily.OccultCrescent) occultCount++;
                themeCounts["Field Operations"] = themeCounts.GetValueOrDefault("Field Operations") + 1;
                continue;
            }

            if (StorageGroupResolver.IsCraftingMaterialGroup(group) || (meta.IsCraftingIngredient && !StorageGroupResolver.IsChocoboFood(meta)))
            {
                themeCounts["Crafting Materials"] = themeCounts.GetValueOrDefault("Crafting Materials") + 1;
                continue;
            }

            if (group != StorageGroup.Miscellaneous)
            {
                var label = ThemeLabelForGroup(group);
                themeCounts[label] = themeCounts.GetValueOrDefault(label) + 1;
            }
        }

        // Refine Housing & Field Operations labels based on specific sub-contents.
        if (themeCounts.Remove("Housing", out var hCount))
        {
            var housingLabel = housingTotal > 0 && housingFixtures == housingTotal
                ? "Housing Fixtures"
                : "Housing & Furniture";
            themeCounts[housingLabel] = hCount;
        }

        if (themeCounts.Remove("Field Operations", out var fCount))
        {
            var fieldLabel = bozjaCount > 0 && eurekaCount == 0 && occultCount == 0
                ? "Bozja"
                : (eurekaCount > 0 && occultCount > 0 && bozjaCount == 0)
                    ? "Eureka & Occult"
                    : "Field Operations";
            themeCounts[fieldLabel] = fCount;
        }

        foreach (var kvp in themeCounts
            .OrderByDescending(k => k.Value)
            .ThenBy(k => k.Key, StringComparer.OrdinalIgnoreCase))
        {
            if (labels.Count >= 2) break;
            if (totalItems > 0 && kvp.Value * 5 < totalItems && labels.Count > 0) break;
            AddUnique(kvp.Key);
        }

        if (labels.Count == 0)
        {
            return totalItems == 0 ? "Available Storage" : "General Storage";
        }

        return string.Join(" & ", labels.Take(2));
    }

    private static string ThemeLabelForGroup(StorageGroup group) => group switch
    {
        StorageGroup.BattleTotems => "Totems, Books & Coffers",
        StorageGroup.Materia => "Materia",
        StorageGroup.CraftingMetals or StorageGroup.Lumber or StorageGroup.ClothAndLeather or StorageGroup.Reagents or StorageGroup.Ingredients => "Crafting Materials",
        StorageGroup.Housing => "Housing & Furniture",
        StorageGroup.GearAndGlamour => "Gear & Glamour",
        StorageGroup.RelicMaterials => "Relic Materials",
        StorageGroup.FieldOperations => "Field Operations",
        StorageGroup.Seasonal => "Seasonal Items",
        StorageGroup.MarketStaging => "Market Staging",
        StorageGroup.Consumables => "Consumables",
        _ => "General Storage",
    };
}
