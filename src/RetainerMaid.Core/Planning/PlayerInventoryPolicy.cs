using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Player inventory (the normal bag) is a quick-access pocket, not general storage.
/// At least 2 full inventories (70 slots) must remain vacant in a finished plan,
/// reserved exclusively for move staging and items marked for immediate sale.
/// Priority order: mandatory protection, explicit user settings, category suitability,
/// usage frequency (only after suitability passes), then the normal storage policy.
/// </summary>
public static class PlayerInventoryPolicy
{
    public const int BagSlotCount = 35;
    public const int MinimumVacantBags = 2;
    public const int MinimumVacantSlots = BagSlotCount * MinimumVacantBags;

    /// <summary>
    /// Number of player inventory slots reserved exclusively for staging and immediate-sale items.
    /// Full player inventories (>= 70 slots) always reserve at least 2 full bags (70 slots).
    /// </summary>
    public static int RequiredVacantSlots(int capacity, int configuredReserve)
    {
        if (capacity <= 0)
        {
            return 0;
        }

        var reserve = Math.Max(0, configuredReserve);
        if (capacity >= MinimumVacantSlots)
        {
            return Math.Min(capacity, Math.Max(MinimumVacantSlots, reserve));
        }

        return reserve >= capacity ? capacity / 2 : reserve;
    }

    /// <summary>
    /// Maximum number of player inventory slots available for regular (non-immediate-sale) items.
    /// </summary>
    public static int EffectiveRegularCapacity(int capacity, int configuredReserve)
        => Math.Max(0, capacity - RequiredVacantSlots(capacity, configuredReserve));

    public static bool IsImmediateSalePlacement(PlannedItemPlacement placement)
        => placement.ChangeKind == PlannedChangeKind.PlannedNpcSale
           || placement.Disposition == ItemDisposition.PrepareForNpcSale
           || placement.StageInInventory3Plus;

    public static bool IsImmediateSaleDisposition(DispositionDecision? decision)
        => decision?.Action == ItemDisposition.PrepareForNpcSale;

    public static bool IsQuickAccessSuitable(
        ItemMetadata? meta,
        StorageGroup group,
        RuleSettings? settings,
        StorageGroupSettings? groupSettings = null)
    {
        if (meta is null)
        {
            return false;
        }

        if (settings?.EssentialItemIds.Contains(meta.ItemId) == true
            || settings?.ImmediatelyUsefulItemIds.Contains(meta.ItemId) == true)
        {
            return true;
        }

        return IsCategoryQuickAccessSuitable(meta, group);
    }

    public static bool IsQuickAccessSuitable(
        ItemMetadata? meta,
        StorageGroup group,
        IReadOnlySet<uint>? essentialItemIds)
    {
        if (meta is null)
        {
            return false;
        }

        if (essentialItemIds is not null && essentialItemIds.Contains(meta.ItemId))
        {
            return true;
        }

        return IsCategoryQuickAccessSuitable(meta, group);
    }

    /// <summary>
    /// Category-only suitability. Used to gate usage-frequency promotion so gear,
    /// materia and crafting materials never become pocket items through frequency alone.
    /// </summary>
    public static bool IsCategoryQuickAccessSuitable(ItemMetadata? meta, StorageGroup group)
    {
        if (meta is null)
        {
            return false;
        }

        if (group is StorageGroup.Consumables)
        {
            return true;
        }

        if (group != StorageGroup.Miscellaneous)
        {
            return false;
        }

        if (meta.UiCategoryName is "Medicine" or "Meal")
        {
            return true;
        }

        return meta.Name.Contains("Aetheryte Ticket", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Token", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Ticket", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Potion", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Tincture", StringComparison.OrdinalIgnoreCase)
            || meta.Name.Contains("Food", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsExplicitlyEssential(uint itemId, RuleSettings? settings)
        => settings?.EssentialItemIds.Contains(itemId) == true
           || settings?.ImmediatelyUsefulItemIds.Contains(itemId) == true;
}
