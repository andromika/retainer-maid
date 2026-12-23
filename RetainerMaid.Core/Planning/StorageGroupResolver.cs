using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Planning;

public enum HousingSubCluster
{
    None = 0,
    Indoor = 1,
    Outdoor = 2,
    Tabletop = 3,
    WallMounted = 4,
    Fixtures = 5,
}

public enum FieldOperationFamily
{
    None = 0,
    Eureka = 1,
    Bozja = 2,
    OccultCrescent = 3,
}

public enum StorageGroup
{
    Miscellaneous = 0,
    BattleTotems = 1,
    Materia = 2,
    CraftingMetals = 3,
    Lumber = 4,
    ClothAndLeather = 5,
    Reagents = 6,
    Ingredients = 7,
    Housing = 8,
    GearAndGlamour = 9,
    RelicMaterials = 10,
    FieldOperations = 11,
    Seasonal = 12,
    MarketStaging = 13,
    Consumables = 14,
}

public sealed class StorageGroupSettings
{
    /// <summary>Item-specific overrides. Always resolved first.</summary>
    public Dictionary<uint, StorageGroup> ItemOverrides { get; init; } = [];

    /// <summary>Lumina UI category names mapped by the user after built-in catalog resolution.</summary>
    public Dictionary<string, StorageGroup> UiCategoryMappings { get; init; } = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Lumina search category names mapped by the user after built-in catalog resolution.</summary>
    public Dictionary<string, StorageGroup> SearchCategoryMappings { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Single authoritative resolver from an item to its semantic storage group. Used by
/// classification, layout optimization, role matching, the Advisor and Organizer filters.
/// Resolution order: item-ID override → built-in catalog → Lumina UI/search categories →
/// Miscellaneous.
/// </summary>
public static class StorageGroupResolver
{
    private static readonly HashSet<string> HousingFixtureCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Interior Wall", "Flooring", "Ceiling Light", "Exterior Wall", "Roof", "Fence",
        "Placard", "Exterior Wall Decoration", "Window", "Roof Decoration", "Door",
        "Construction Permit", "Mansion Permit", "House Permit", "Cottage Permit",
    };

    private static readonly HashSet<string> HousingWallMountedCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Wall-mounted", "Painting",
    };

    private static readonly HashSet<string> HousingCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tabletop", "Furnishing", "Outdoor Furnishing", "Wall-mounted", "Painting", "Table",
        "Gardening", "Exterior Wall", "Interior Wall", "Flooring", "Ceiling Light", "Rug",
        "Construction Permit", "Mansion Permit", "House Permit", "Cottage Permit",
        "Roof", "Fence", "Placard", "Exterior Wall Decoration",
        "Window", "Roof Decoration", "Door",
    };

    public static HousingSubCluster ResolveHousingSubCluster(ItemMetadata? metadata)
    {
        if (metadata is null)
        {
            return HousingSubCluster.None;
        }

        var ui = metadata.UiCategoryName ?? string.Empty;
        var search = metadata.SearchCategoryName ?? string.Empty;
        var name = metadata.Name ?? string.Empty;

        if (HousingFixtureCategories.Contains(ui) || HousingFixtureCategories.Contains(search))
        {
            return HousingSubCluster.Fixtures;
        }

        if (string.Equals(ui, "Outdoor Furnishing", StringComparison.OrdinalIgnoreCase)
            || string.Equals(search, "Outdoor Furnishing", StringComparison.OrdinalIgnoreCase))
        {
            return HousingSubCluster.Outdoor;
        }

        if (string.Equals(ui, "Tabletop", StringComparison.OrdinalIgnoreCase)
            || string.Equals(search, "Tabletop", StringComparison.OrdinalIgnoreCase))
        {
            return HousingSubCluster.Tabletop;
        }

        if (HousingWallMountedCategories.Contains(ui) || HousingWallMountedCategories.Contains(search))
        {
            return HousingSubCluster.WallMounted;
        }

        if (HousingCategories.Contains(ui)
            || ContainsAnyIn(ui, search, "Housing", "Furnishing")
            || ContainsAny(name, "Furnishing"))
        {
            return HousingSubCluster.Indoor;
        }

        return HousingSubCluster.None;
    }

    public static FieldOperationFamily ResolveFieldOperationFamily(ItemMetadata? metadata)
        => metadata is null
            ? FieldOperationFamily.None
            : ResolveFieldOperationFamily(metadata.Name, metadata.UiCategoryName, metadata.SearchCategoryName);

    public static FieldOperationFamily ResolveFieldOperationFamily(string? itemName, string? uiCategoryName, string? searchCategoryName)
    {
        var name = itemName ?? string.Empty;
        var ui = uiCategoryName ?? string.Empty;
        var search = searchCategoryName ?? string.Empty;

        if (ContainsAny(name,
                "Protean Crystal", "Anemos Crystal", "Pazuzu's Feather", "Pagos Crystal",
                "Pyros Crystal", "Hydatos Crystal", "Eureka Fragment", "Louhi's Ice",
                "Penthesilea's Flame", "Logogram", "Elemental ", "Eureka",
                "Demiatma", "Atma of ")
            || string.Equals(name, "Atma", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(" Atma", StringComparison.OrdinalIgnoreCase)
            || ContainsAnyIn(ui, search, "Eureka"))
        {
            return FieldOperationFamily.Eureka;
        }

        if (ContainsAny(name,
                "Bozjan ", "Bozja", "Law's Order", "Loathsome Memory", "Tortured Memory",
                "Sorrowful Memory", "Harrowing Memory", "Bitter Memory", "Haunting Memory",
                "Vexatious Memory", "Timeworn Artifact", "Raw Emotion", "Forgotten Fragment")
            || ContainsAnyIn(ui, search, "Bozja"))
        {
            return FieldOperationFamily.Bozja;
        }

        if (ContainsAny(name,
                "Occult Crescent", "Occult Crystal", "Sanguinite", "Prismatic Ingot",
                "Luminous Crystal", "Soul of the Phantom", "Phantom Job")
            || (ContainsAny(name, "Occult", "Phantom") && ContainsAny(name, "Crystal", "Cluster", "Prism", "Seal", "Sanguinite", "Soul", "Piece"))
            || ContainsAnyIn(ui, search, "Occult"))
        {
            return FieldOperationFamily.OccultCrescent;
        }

        return FieldOperationFamily.None;
    }

    public static bool IsAllaganGilPiece(ItemMetadata? metadata)
    {
        if (metadata is null)
        {
            return false;
        }

        var name = metadata.Name;
        return name.StartsWith("Allagan ", StringComparison.OrdinalIgnoreCase)
            && name.EndsWith(" Piece", StringComparison.OrdinalIgnoreCase)
            && ContainsAny(name, "Tin", "Bronze", "Silver", "Gold", "Platinum");
    }

    public static bool IsTripleTriadCard(ItemMetadata? metadata)
        => metadata is not null
            && (string.Equals(metadata.UiCategoryName, "Triple Triad Card", StringComparison.OrdinalIgnoreCase)
                || ContainsAnyIn(metadata.UiCategoryName ?? string.Empty, metadata.SearchCategoryName ?? string.Empty, "Triple Triad"));

    public static bool IsBicolorGemstoneVoucher(ItemMetadata? metadata)
        => metadata is not null
            && metadata.Name.Contains("Bicolor Gemstone Voucher", StringComparison.OrdinalIgnoreCase);

    public static bool IsChocoboFood(ItemMetadata? metadata)
        => metadata is not null
            && ContainsAny(metadata.Name,
                "Gysahl Greens", "Krakka Root", "Curiel Root", "Sylkis Bud",
                "Mimett Gourd", "Tantalplant", "Pahsana Fruit", "Thavnairian Onion",
                "Han Lemon", "Xelphatol Apple", "Doman Plum", "Mamook Pear",
                "Valfruit", "O'Ghomoro Berries", "Cieldalaes Pineapple");

    public static bool IsMateriaItem(ItemMetadata? metadata)
        => metadata is not null
            && (ContainsAny(metadata.UiCategoryName ?? string.Empty, "Materia")
                || ContainsAny(metadata.SearchCategoryName ?? string.Empty, "Materia")
                || ContainsAny(metadata.Name ?? string.Empty, "Materia"));

    public static bool IsCrackedCluster(ItemMetadata? metadata)
        => metadata is not null
            && metadata.Name.Contains("Cracked ", StringComparison.OrdinalIgnoreCase)
            && (metadata.Name.Contains("Cluster", StringComparison.OrdinalIgnoreCase)
                || metadata.Name.Contains("Crystal", StringComparison.OrdinalIgnoreCase));

    public static bool IsMagickedPrism(ItemMetadata? metadata)
        => metadata is not null
            && metadata.Name.Contains("Magicked Prism", StringComparison.OrdinalIgnoreCase);

    public static bool IsRelicItem(ItemStack stack, ItemMetadata? metadata)
        => stack.Flags.HasFlag(ItemFlags.Relic)
            || metadata?.Rarity == 4;

    public static bool IsBlueNonGlamGear(ItemMetadata? metadata)
        => metadata is not null
            && metadata.IsEquippable
            && metadata.Rarity == 3
            && metadata.EquipLevel > 1;

    public static bool IsUntradableGlam(ItemMetadata? metadata)
        => metadata is not null
            && metadata.IsEquippable
            && metadata.EquipLevel == 1
            && metadata.IsUntradable;

    public static bool IsMarketPriorityCurrencyItem(ItemMetadata? metadata)
    {
        if (metadata is null)
        {
            return false;
        }

        return IsAllaganGilPiece(metadata)
            || metadata.Name.Contains("Duck Bones", StringComparison.OrdinalIgnoreCase)
            || IsBicolorGemstoneVoucher(metadata)
            || IsTripleTriadCard(metadata);
    }

    public static bool IsRaidOrTotemItem(
        string? itemName,
        string? uiCategoryName,
        bool exchangesForDyeableGear = false,
        bool isNormalRaidNonDyeableExchange = false)
    {
        var name = itemName ?? string.Empty;
        var ui = uiCategoryName ?? string.Empty;

        if (exchangesForDyeableGear || isNormalRaidNonDyeableExchange)
        {
            return true;
        }

        if (ContainsAny(name, "Totem"))
        {
            return true;
        }

        // Weapon and gear coffers (never Venture Coffer, which groups with RNG redeemables)
        if (!ContainsAny(name, "Venture Coffer")
            && (ContainsAny(name,
                    "Weapon Coffer", "Arm Coffer", "Gear Coffer", "Armor Coffer", "Shield Coffer",
                    "Accessory Coffer", "Earring Coffer", "Necklace Coffer", "Bracelet Coffer", "Ring Coffer")
                || (ContainsAny(name, "Coffer") && ContainsAny(name, "(IL "))))
        {
            return true;
        }

        // Savage raid books & normal raid exchange tokens (fallback when Lumina shop flags are not populated)
        if (ContainsAny(name, "Manifesto", "Datalog", "Mythos", "Book of "))
        {
            return true;
        }

        var isMisc = string.IsNullOrEmpty(ui) || ContainsAny(ui, "Miscellany", "Other");
        if (isMisc && (ContainsAny(name, "Edition I", "Edition II", "Edition III", "Edition IV", "Unsung ")
            || name.StartsWith("Holo", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        return false;
    }

    public static StorageGroup Resolve(
        uint itemId,
        string? itemName,
        string? uiCategoryName,
        bool isEquippable,
        StorageGroupSettings? settings = null,
        string? searchCategoryName = null,
        bool exchangesForDyeableGear = false,
        bool isNormalRaidNonDyeableExchange = false)
    {
        // 1. Explicit per-item user override.
        if (settings is not null
            && settings.ItemOverrides.TryGetValue(itemId, out var overrideGroup))
        {
            return overrideGroup;
        }

        var name = itemName ?? string.Empty;
        var ui = uiCategoryName ?? string.Empty;
        var search = searchCategoryName ?? string.Empty;

        // 2. Built-in catalog. These rules use verified metadata/name families and take
        // precedence over generic Lumina category mappings.
        if (ResolveFieldOperationFamily(name, ui, search) != FieldOperationFamily.None)
        {
            return StorageGroup.FieldOperations;
        }

        if (ContainsAny(ui, "Materia") || ContainsAny(search, "Materia") || ContainsAny(name, "Materia"))
        {
            return StorageGroup.Materia;
        }

        if (HousingCategories.Contains(ui) || ContainsAnyIn(ui, search, "Housing", "Furnishing") || ContainsAny(name, "Furnishing"))
        {
            return StorageGroup.Housing;
        }

        if (IsRaidOrTotemItem(name, ui, exchangesForDyeableGear, isNormalRaidNonDyeableExchange))
        {
            return StorageGroup.BattleTotems;
        }

        if (ContainsAnyIn(ui, search, "Meal", "Medicine") || ContainsAny(name, "Aetheryte Ticket"))
        {
            return StorageGroup.Consumables;
        }

        if (ContainsAny(name, "Starlight", "Valentione", "Hatching-tide", "Moonfire", "All Saints", "Little Ladies", "Make It Rain"))
        {
            return StorageGroup.Seasonal;
        }

        if (ContainsAny(name, "Relic", "Anima ", "Resistance Weapon") || ContainsAnyIn(ui, search, "Relic"))
        {
            return StorageGroup.RelicMaterials;
        }

        if (isEquippable || ContainsAnyIn(ui, search, "Armor", "Weapon", "Shield", "Head", "Body", "Hands", "Legs", "Feet", "Earrings", "Necklace", "Bracelets", "Rings", "Glamour"))
        {
            return StorageGroup.GearAndGlamour;
        }

        if (ContainsAnyIn(ui, search, "Metal", "Ore", "Ingot"))
        {
            return StorageGroup.CraftingMetals;
        }

        if (ContainsAnyIn(ui, search, "Lumber", "Log", "Timber"))
        {
            return StorageGroup.Lumber;
        }

        if (ContainsAnyIn(ui, search, "Cloth", "Leather", "Fiber", "Hide"))
        {
            return StorageGroup.ClothAndLeather;
        }

        if (ContainsAnyIn(ui, search, "Reagent", "Catalyst", "Alchemy"))
        {
            return StorageGroup.Reagents;
        }

        if (ContainsAnyIn(ui, search, "Ingredient"))
        {
            return StorageGroup.Ingredients;
        }

        if (ContainsAny(ui, "Miscellany") && ContainsAny(name, "Token", "Ticket"))
        {
            return StorageGroup.Consumables;
        }

        // 3. Lumina category mappings. These only apply to categories not claimed by the catalog.
        if (settings is not null)
        {
            if (!string.IsNullOrWhiteSpace(ui) && settings.UiCategoryMappings.TryGetValue(ui, out var mappedUi))
            {
                return mappedUi;
            }

            if (!string.IsNullOrWhiteSpace(search) && settings.SearchCategoryMappings.TryGetValue(search, out var mappedSearch))
            {
                return mappedSearch;
            }
        }

        // 4. Unknown items stay visible, but are not guessed into a semantic group.
        return StorageGroup.Miscellaneous;
    }

    public static bool IsCraftingMaterialGroup(StorageGroup group)
        => group is StorageGroup.CraftingMetals
            or StorageGroup.Lumber
            or StorageGroup.ClothAndLeather
            or StorageGroup.Reagents
            or StorageGroup.Ingredients;

    public static string DisplayName(StorageGroup group) => group switch
    {
        StorageGroup.BattleTotems => "Battle Totems",
        StorageGroup.Materia => "Materia",
        StorageGroup.CraftingMetals => "Crafting Metals",
        StorageGroup.Lumber => "Lumber",
        StorageGroup.ClothAndLeather => "Cloth & Leather",
        StorageGroup.Reagents => "Reagents",
        StorageGroup.Ingredients => "Ingredients",
        StorageGroup.Housing => "Housing & Furniture",
        StorageGroup.GearAndGlamour => "Gear & Glamour",
        StorageGroup.RelicMaterials => "Relic Materials",
        StorageGroup.FieldOperations => "Field Operation Materials",
        StorageGroup.Seasonal => "Seasonal Items",
        StorageGroup.MarketStaging => "Market Staging",
        StorageGroup.Consumables => "Consumables",
        _ => "Miscellaneous",
    };

    private static bool ContainsAny(string value, params string[] tokens)
        => tokens.Any(t => value.Contains(t, StringComparison.OrdinalIgnoreCase));

    private static bool ContainsAnyIn(string first, string second, params string[] tokens)
        => tokens.Any(t => first.Contains(t, StringComparison.OrdinalIgnoreCase)
            || second.Contains(t, StringComparison.OrdinalIgnoreCase));
}
