using System.Collections.Concurrent;
using Dalamud.Plugin.Services;
using Lumina.Excel;
using Lumina.Excel.Sheets;
using RetainerMaid.Core.Metadata;

// Lumina currently exposes SubcategorySort only on its experimental Item sheet.
#pragma warning disable PendingExcelSchema

namespace RetainerMaid.Plugin.Services;

/// <summary>
/// Caches Lumina Item metadata, Cabinet eligibility, and Recipe ingredient/result lookups.
/// </summary>
public sealed class LuminaMetadataService : IMetadataService
{
    private readonly ExcelSheet<Item>? _itemSheet;
    private readonly ExcelSheet<Lumina.Excel.Sheets.Experimental.Item>? _experimentalItemSheet;
    private readonly ConcurrentDictionary<uint, ItemMetadata?> _cache = new();

    private readonly Lazy<LookupTables> _tables;

    public LuminaMetadataService(IDataManager dataManager)
    {
        ArgumentNullException.ThrowIfNull(dataManager);
        _itemSheet = dataManager.GetExcelSheet<Item>();
        _experimentalItemSheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Experimental.Item>();
        _tables = new Lazy<LookupTables>(() => BuildLookupTables(dataManager));
    }

    public IReadOnlyList<string> GetAllUiCategoryNames() => _tables.Value.UiCategoryNames;

    public ItemMetadata? GetItemMetadata(uint itemId)
    {
        if (itemId == 0)
        {
            return null;
        }

        return _cache.GetOrAdd(itemId, BuildMetadata);
    }

    public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
    {
        var result = new Dictionary<uint, ItemMetadata>();
        foreach (var id in itemIds)
        {
            if (id == 0 || result.ContainsKey(id))
            {
                continue;
            }

            var meta = GetItemMetadata(id);
            if (meta is not null)
            {
                result[id] = meta;
            }
        }

        return result;
    }

    private ItemMetadata? BuildMetadata(uint itemId)
    {
        if (_itemSheet is null || !_itemSheet.TryGetRow(itemId, out var row))
        {
            return null;
        }

        var tables = _tables.Value;
        var name = row.Name.ExtractText();
        if (string.IsNullOrWhiteSpace(name))
        {
            name = $"Item #{itemId}";
        }

        var uiCategoryId = row.ItemUICategory.RowId;
        var uiCategoryName = row.ItemUICategory.IsValid
            ? row.ItemUICategory.Value.Name.ExtractText()
            : string.Empty;

        var searchCategoryId = row.ItemSearchCategory.RowId;
        var searchCategoryName = row.ItemSearchCategory.IsValid
            ? row.ItemSearchCategory.Value.Name.ExtractText()
            : string.Empty;

        var classJobCategoryName = row.ClassJobCategory.IsValid
            ? row.ClassJobCategory.Value.Name.ExtractText()
            : string.Empty;

        uint itemActionType = 0;
        ushort itemActionData0 = 0;
        if (row.ItemAction.IsValid)
        {
            var actionRow = row.ItemAction.Value;
            itemActionType = actionRow.Action.RowId;
            if (actionRow.Data.Count > 0)
            {
                itemActionData0 = actionRow.Data[0];
            }
        }

        var hasCabinet = tables.CabinetByItemId.TryGetValue(itemId, out var cabinetRowId);

        return new ItemMetadata
        {
            ItemId = itemId,
            Name = name,
            IconId = row.Icon,
            UiCategoryId = uiCategoryId,
            UiCategoryName = uiCategoryName,
            SortCategoryId = row.ItemSortCategory.RowId,
            SubcategorySort = _experimentalItemSheet is not null && _experimentalItemSheet.TryGetRow(itemId, out var sortRow)
                ? (uint)sortRow.SubcategorySort
                : 0,
            SearchCategoryId = searchCategoryId,
            SearchCategoryName = searchCategoryName,
            StackSize = row.StackSize > 0 ? (int)row.StackSize : 1,
            VendorSellPrice = row.PriceLow,
            Rarity = row.Rarity,
            IsUnique = row.IsUnique,
            IsUntradable = row.IsUntradable,
            IsIndisposable = row.IsIndisposable,
            CanBeHq = row.CanBeHq,
            IsCollectable = row.IsCollectable || row.AlwaysCollectable,
            EquipLevel = row.LevelEquip,
            ItemLevel = row.LevelItem.RowId,
            ClassJobCategoryName = classJobCategoryName,
            ItemActionType = itemActionType,
            ItemActionData0 = itemActionData0,
            IsCraftingIngredient = tables.IngredientItemIds.Contains(itemId),
            IsCraftableResult = tables.CraftableResultItemIds.Contains(itemId),
            IsArmoireEligible = hasCabinet,
            CabinetRowId = hasCabinet ? cabinetRowId : null,
            IsEquippable = row.EquipSlotCategory.RowId > 0,
            DesynthLevel = row.Desynth,
            AetherialReduce = row.AetherialReduce,
        };
    }

    private static LookupTables BuildLookupTables(IDataManager dataManager)
    {
        var cabinetByItem = new Dictionary<uint, uint>();
        var cabinetSheet = dataManager.GetExcelSheet<Cabinet>();
        if (cabinetSheet is not null)
        {
            foreach (var row in cabinetSheet)
            {
                var itemId = row.Item.RowId;
                if (itemId != 0 && !cabinetByItem.ContainsKey(itemId))
                {
                    cabinetByItem[itemId] = row.RowId;
                }
            }
        }

        var ingredients = new HashSet<uint>();
        var results = new HashSet<uint>();
        var recipeSheet = dataManager.GetExcelSheet<Recipe>();
        if (recipeSheet is not null)
        {
            foreach (var recipe in recipeSheet)
            {
                if (recipe.ItemResult.RowId != 0)
                {
                    results.Add(recipe.ItemResult.RowId);
                }

                for (var i = 0; i < recipe.Ingredient.Count; i++)
                {
                    var ingId = recipe.Ingredient[i].RowId;
                    if (ingId != 0)
                    {
                        ingredients.Add(ingId);
                    }
                }
            }
        }

        var uiCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var uiCatSheet = dataManager.GetExcelSheet<ItemUICategory>();
        if (uiCatSheet is not null)
        {
            foreach (var row in uiCatSheet)
            {
                var catName = row.Name.ExtractText();
                if (!string.IsNullOrWhiteSpace(catName))
                {
                    uiCategories.Add(catName);
                }
            }
        }

        var orderedCategories = uiCategories.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        return new LookupTables(cabinetByItem, ingredients, results, orderedCategories);
    }

    private sealed record LookupTables(
        Dictionary<uint, uint> CabinetByItemId,
        HashSet<uint> IngredientItemIds,
        HashSet<uint> CraftableResultItemIds,
        IReadOnlyList<string> UiCategoryNames);
}
