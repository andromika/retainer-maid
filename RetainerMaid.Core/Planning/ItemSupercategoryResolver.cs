using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Broad, non-UI-category supercategories spanning multiple FFXIV UI categories
/// (e.g., Relic, Furniture &amp; Housing, Crafting Materials, Gear &amp; Weapons).
/// Items whose natural grouping is already a single UI category (such as Materia or Dye)
/// or generic miscellany resolve to <see cref="None"/>.
/// </summary>
public enum ItemSupercategory
{
    None = 0,
    Relic = 1,
    FieldOperations = 2,
    GearCoffers = 3,
    BattleTotems = 4,
    Seasonal = 5,
    Furniture = 6,
    CraftingMaterials = 7,
    Consumables = 8,
    Collectibles = 9,
    FcWorkshop = 10,
    DoHDoLTools = 11,
    Glamour = 12,
    GearAndWeapons = 13,
}

public static class ItemSupercategoryResolver
{
    private static readonly HashSet<string> ExtraCraftingMaterialUiCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Stone", "Bone", "Seafood", "Catalyst", "Part",
    };

    private static readonly HashSet<string> CollectibleUiCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Minion", "Mount", "Orchestrion Roll", "Hairstyle", "Emote",
        "Triple Triad Card", "Barding", "Fashion Accessories", "Facewear",
    };

    public static ItemSupercategory Resolve(
        ItemStack? stack,
        ItemMetadata? meta,
        StorageGroupSettings? storageGroups = null)
    {
        if (meta is null)
        {
            return ItemSupercategory.None;
        }

        var ui = meta.UiCategoryName?.Trim() ?? string.Empty;

        // Soul Crystals are not a multi-UI-category supercategory.
        if (string.Equals(ui, "Soul Crystal", StringComparison.OrdinalIgnoreCase))
        {
            return ItemSupercategory.None;
        }

        var group = StorageGroupResolver.Resolve(
            meta.ItemId,
            meta.Name,
            meta.UiCategoryName,
            meta.IsEquippable,
            storageGroups,
            meta.SearchCategoryName,
            meta.ExchangesForDyeableGear,
            meta.IsNormalRaidNonDyeableExchange);

        if ((stack is not null && StorageGroupResolver.IsRelicItem(stack, meta))
            || group == StorageGroup.RelicMaterials)
        {
            return ItemSupercategory.Relic;
        }

        if (group == StorageGroup.FieldOperations)
        {
            return ItemSupercategory.FieldOperations;
        }

        if (IsGearCoffer(meta))
        {
            return ItemSupercategory.GearCoffers;
        }

        if (group == StorageGroup.BattleTotems)
        {
            return ItemSupercategory.BattleTotems;
        }

        if (group == StorageGroup.Seasonal)
        {
            return ItemSupercategory.Seasonal;
        }

        if (group == StorageGroup.Housing)
        {
            return ItemSupercategory.Furniture;
        }

        if (StorageGroupResolver.IsCraftingMaterialGroup(group)
            || ExtraCraftingMaterialUiCategories.Contains(ui))
        {
            return ItemSupercategory.CraftingMaterials;
        }

        if (group == StorageGroup.Consumables)
        {
            return ItemSupercategory.Consumables;
        }

        if (CollectibleUiCategories.Contains(ui))
        {
            return ItemSupercategory.Collectibles;
        }

        if (ui.StartsWith("Submersible ", StringComparison.OrdinalIgnoreCase)
            || ui.StartsWith("Airship ", StringComparison.OrdinalIgnoreCase))
        {
            return ItemSupercategory.FcWorkshop;
        }

        if (ui.EndsWith("Primary Tool", StringComparison.OrdinalIgnoreCase)
            || ui.EndsWith("Secondary Tool", StringComparison.OrdinalIgnoreCase))
        {
            return ItemSupercategory.DoHDoLTools;
        }

        if ((meta.IsEquippable && meta.EquipLevel == 1)
            || string.Equals(ui, "Outfits", StringComparison.OrdinalIgnoreCase))
        {
            return ItemSupercategory.Glamour;
        }

        if (meta.IsEquippable)
        {
            return ItemSupercategory.GearAndWeapons;
        }

        return ItemSupercategory.None;
    }

    public static string DisplayName(ItemSupercategory supercategory) => supercategory switch
    {
        ItemSupercategory.Relic => "Relic",
        ItemSupercategory.FieldOperations => "Field Operations",
        ItemSupercategory.GearCoffers => "Gear Coffers",
        ItemSupercategory.BattleTotems => "Battle Totems",
        ItemSupercategory.Seasonal => "Seasonal",
        ItemSupercategory.Furniture => "Furniture & Housing",
        ItemSupercategory.CraftingMaterials => "Crafting Materials",
        ItemSupercategory.Consumables => "Consumables",
        ItemSupercategory.Collectibles => "Collectibles",
        ItemSupercategory.FcWorkshop => "FC Workshop",
        ItemSupercategory.DoHDoLTools => "DoH/DoL Tools",
        ItemSupercategory.Glamour => "Glamour",
        ItemSupercategory.GearAndWeapons => "Gear & Weapons",
        _ => string.Empty,
    };

    /// <summary>True when the item is equippable gear, glamour, or a weapon/tool that can be tried on.</summary>
    public static bool CanTryOn(ItemMetadata? meta)
        => meta is { IsEquippable: true }
            && !string.Equals(meta.UiCategoryName, "Soul Crystal", StringComparison.OrdinalIgnoreCase);

    public static bool IsGearCoffer(ItemMetadata meta)
    {
        var name = meta.Name ?? string.Empty;
        if (!name.Contains("Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Venture Coffer", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return name.Contains("(IL ", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Weapon Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Arm Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Gear Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Armor Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Shield Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Accessory Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Earring Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Necklace Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Bracelet Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Ring Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Attire Coffer", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Outfit Coffer", StringComparison.OrdinalIgnoreCase)
            || meta.ExchangesForDyeableGear
            || meta.IsNormalRaidNonDyeableExchange;
    }
}
