using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Core.Planning;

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
    private static readonly HashSet<string> HousingCategories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Tabletop", "Furnishing", "Outdoor Furnishing", "Wall-mounted", "Painting", "Table",
        "Gardening", "Exterior Wall", "Interior Wall", "Flooring", "Ceiling Light", "Rug",
        "Construction Permit", "Roof", "Fence", "Placard", "Exterior Wall Decoration",
        "Window", "Roof Decoration", "Door",
    };

    public static StorageGroup Resolve(
        uint itemId,
        string? itemName,
        string? uiCategoryName,
        bool isEquippable,
        StorageGroupSettings? settings = null,
        string? searchCategoryName = null,
        bool exchangesForDyeableGear = false)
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
        if (isEquippable && (ContainsAny(name, "Eureka", "Elemental ", "Bozjan", "Law's Order", "Occult Crescent")
            || ContainsAnyIn(ui, search, "Eureka", "Bozjan", "Occult")))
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

        if (ContainsAny(name, "Totem") || exchangesForDyeableGear)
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
