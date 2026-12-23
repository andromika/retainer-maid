using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Bottom-of-the-barrel insignificance tiers for space allocation and Decision Limbo ordering.
/// Higher values are MORE insignificant (allocated space last; pushed to Decision Limbo first).
/// </summary>
public enum SpaceInsignificanceTier
{
    Normal = 0,
    NonTimedGatherable = 1,
    NormalRaidNonDyeableDrop = 2,
    EurekanPotion = 3,
    GreyGear = 4,
    LowLevelPietyTenacityMateria = 5,
    UnrestrictedVendorHousing = 6,
    UnrestrictedVendorIngredient = 7,
    UnrestrictedVendorCraftingMaterial = 8,
    ConfettiMagickedPrism = 9,
}

public readonly record struct SpaceAllocationRank(
    SpaceInsignificanceTier Tier,
    byte GatherLevel = 0,
    string? Reason = null)
{
    public bool IsLowImportance => Tier != SpaceInsignificanceTier.Normal;
}

/// <summary>
/// Evaluates which items are the least important when allocating space (and first to go into
/// Decision Limbo when space runs out), ordered from least to most insignificant:
/// 1. Non-timed nodes gatherable materials (sorted by level; lower = more insignificant)
/// 2. Normal Raid exchange Miscellany drops (non-dyeable gear only; dyeable gear totems/books are not trash)
/// 3. Eurekan Potion
/// 4. Grey gear (IL > 1, common/non-green/non-blue)
/// 5. Piety and Tenacity materia below (CurrentItemLevel - 100)
/// 6. Unrestricted NPC vendor housing items
/// 7. Unrestricted NPC vendor ingredients
/// 8. Unrestricted NPC vendor crafting materials (stone/wood/metal/reagents/etc.)
/// 9. "Confetti" items (Magicked Prisms)
/// </summary>
public static class SpaceAllocationImportance
{
    public const uint EurekanPotionItemId = 22306;
    public const int MateriaItemLevelMargin = 100;

    private static readonly HashSet<string> CraftingMaterialCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Stone",
        "Metal",
        "Lumber",
        "Cloth",
        "Leather",
        "Bone",
        "Reagent",
        "Part",
        "Catalyst",
    };

    private static readonly HashSet<string> IngredientCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Ingredient",
        "Seafood",
    };

    /// <summary>
    /// Orders items for space allocation: normal/important items first, then least insignificant
    /// to most insignificant (so the most insignificant items run out of space first).
    /// </summary>
    public static IComparer<SpaceAllocationRank> AllocationPriorityComparer { get; } =
        Comparer<SpaceAllocationRank>.Create(CompareForAllocation);

    /// <summary>
    /// Orders items for Decision Limbo display: most insignificant items first, down to least
    /// insignificant and finally normal items.
    /// </summary>
    public static IComparer<SpaceAllocationRank> DecisionLimboComparer { get; } =
        Comparer<SpaceAllocationRank>.Create((a, b) => CompareForAllocation(b, a));

    public static int CompareForAllocation(SpaceAllocationRank a, SpaceAllocationRank b)
    {
        // Lower tier = more important (Normal = 0 first, ConfettiMagickedPrism = 9 last).
        var tierCompare = ((int)a.Tier).CompareTo((int)b.Tier);
        if (tierCompare != 0)
        {
            return tierCompare;
        }

        // Within non-timed gatherables, lower level = more insignificant (higher level allocated first).
        if (a.Tier == SpaceInsignificanceTier.NonTimedGatherable)
        {
            return b.GatherLevel.CompareTo(a.GatherLevel);
        }

        return 0;
    }

    public static SpaceAllocationRank Evaluate(
        ItemMetadata? meta,
        int currentItemLevel,
        StorageGroupSettings? storageGroups = null)
    {
        if (meta is null)
        {
            return new SpaceAllocationRank(SpaceInsignificanceTier.Normal);
        }

        // Check from most insignificant (Tier 9) down to least insignificant (Tier 1)
        // so overlapping items (e.g., a low-level gatherable ore that is also sold by an
        // unrestricted NPC vendor) receive their true most-insignificant rank.

        // 9. "Confetti" items (Magicked Prisms)
        if (IsMagickedPrism(meta))
        {
            return new SpaceAllocationRank(
                SpaceInsignificanceTier.ConfettiMagickedPrism,
                Reason: "Confetti item (Magicked Prism).");
        }

        // 6, 7, 8. Unrestricted NPC vendor items
        if (meta.IsUnrestrictedNpcVendorItem)
        {
            var group = StorageGroupResolver.Resolve(
                meta.ItemId,
                meta.Name,
                meta.UiCategoryName,
                meta.IsEquippable,
                storageGroups,
                meta.SearchCategoryName,
                meta.ExchangesForDyeableGear);

            // 8. Unrestricted NPC vendor crafting materials (stone/wood/metal/reagents/etc.)
            if (IsCraftingMaterial(meta, group))
            {
                return new SpaceAllocationRank(
                    SpaceInsignificanceTier.UnrestrictedVendorCraftingMaterial,
                    Reason: "Unrestricted NPC vendor crafting material.");
            }

            // 7. Unrestricted NPC vendor ingredients
            if (IsIngredient(meta, group))
            {
                return new SpaceAllocationRank(
                    SpaceInsignificanceTier.UnrestrictedVendorIngredient,
                    Reason: "Unrestricted NPC vendor ingredient.");
            }

            // 6. Unrestricted NPC vendor housing items
            if (group == StorageGroup.Housing)
            {
                return new SpaceAllocationRank(
                    SpaceInsignificanceTier.UnrestrictedVendorHousing,
                    Reason: "Unrestricted NPC vendor housing item.");
            }
        }

        // 5. Piety and Tenacity materia below (CurrentItemLevel - 100)
        if (IsLowLevelPietyOrTenacityMateria(meta, currentItemLevel))
        {
            var cutoff = Math.Max(0, currentItemLevel - MateriaItemLevelMargin);
            return new SpaceAllocationRank(
                SpaceInsignificanceTier.LowLevelPietyTenacityMateria,
                Reason: $"Piety/Tenacity materia below iLvl {cutoff}.");
        }

        // 4. Grey gear (gear with IL > 1, not green/blue/purple/pink)
        if (IsGreyGear(meta))
        {
            return new SpaceAllocationRank(
                SpaceInsignificanceTier.GreyGear,
                Reason: $"Grey gear (iLvl {meta.ItemLevel}).");
        }

        // 3. Eurekan Potion
        if (IsEurekanPotion(meta))
        {
            return new SpaceAllocationRank(
                SpaceInsignificanceTier.EurekanPotion,
                Reason: "Eurekan Potion.");
        }

        // 2. Normal Raid exchange Miscellany drops (non-dyeable gear only; dyeable gear tokens/books count as totems)
        if (meta.IsNormalRaidNonDyeableExchange && !meta.ExchangesForDyeableGear)
        {
            return new SpaceAllocationRank(
                SpaceInsignificanceTier.NormalRaidNonDyeableDrop,
                Reason: "Normal Raid non-dyeable gear exchange drop.");
        }

        // 1. Non-timed nodes gatherable materials (sorted by level, lower = more insignificant)
        if (meta.IsNonTimedGatherable)
        {
            return new SpaceAllocationRank(
                SpaceInsignificanceTier.NonTimedGatherable,
                GatherLevel: meta.GatheringLevel,
                Reason: meta.GatheringLevel > 0
                    ? $"Non-timed gatherable material (Lv {meta.GatheringLevel})."
                    : "Non-timed gatherable material.");
        }

        return new SpaceAllocationRank(SpaceInsignificanceTier.Normal);
    }

    private static bool IsMagickedPrism(ItemMetadata meta)
        => meta.Name.Contains("Magicked Prism", StringComparison.OrdinalIgnoreCase);

    private static bool IsEurekanPotion(ItemMetadata meta)
        => meta.ItemId == EurekanPotionItemId
           || string.Equals(meta.Name, "Eurekan Potion", StringComparison.OrdinalIgnoreCase);

    private static bool IsGreyGear(ItemMetadata meta)
        => meta.IsEquippable
           && meta.ItemLevel > 1
           && meta.Rarity == 1
           && !string.Equals(meta.UiCategoryName, "Soul Crystal", StringComparison.OrdinalIgnoreCase);

    private static bool IsLowLevelPietyOrTenacityMateria(ItemMetadata meta, int currentItemLevel)
    {
        if (!string.Equals(meta.UiCategoryName, "Materia", StringComparison.OrdinalIgnoreCase)
            && !meta.Name.Contains("Materia", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var isPietyOrTenacity = string.Equals(meta.MateriaStatName, "Piety", StringComparison.OrdinalIgnoreCase)
            || string.Equals(meta.MateriaStatName, "Tenacity", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Piety", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Tenacity", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Battledance", StringComparison.OrdinalIgnoreCase);
        if (!isPietyOrTenacity)
        {
            return false;
        }

        var cutoff = Math.Max(0, currentItemLevel - MateriaItemLevelMargin);
        return meta.ItemLevel > 0 && meta.ItemLevel < cutoff;
    }

    private static bool IsIngredient(ItemMetadata meta, StorageGroup group)
        => IngredientCategories.Contains(meta.UiCategoryName) || group == StorageGroup.Ingredients;

    private static bool IsCraftingMaterial(ItemMetadata meta, StorageGroup group)
        => CraftingMaterialCategories.Contains(meta.UiCategoryName)
           || group is StorageGroup.CraftingMetals
               or StorageGroup.Lumber
               or StorageGroup.ClothAndLeather
               or StorageGroup.Reagents;
}
