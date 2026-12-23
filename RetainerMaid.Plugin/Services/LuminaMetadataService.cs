using System.Collections.Concurrent;
using Dalamud.Game;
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
    private readonly ExcelSheet<ItemUICategory>? _uiCategorySheetEn;
    private readonly ExcelSheet<ItemSearchCategory>? _searchCategorySheetEn;
    private readonly ExcelSheet<ClassJobCategory>? _classJobCategorySheetEn;
    private readonly ConcurrentDictionary<uint, ItemMetadata?> _cache = new();

    private readonly Lazy<LookupTables> _tables;

    public LuminaMetadataService(IDataManager dataManager)
    {
        ArgumentNullException.ThrowIfNull(dataManager);
        _itemSheet = dataManager.GetExcelSheet<Item>();
        _experimentalItemSheet = dataManager.GetExcelSheet<Lumina.Excel.Sheets.Experimental.Item>();
        // Load canonical English category sheets so rule matching and category filters work on non-English clients.
        _uiCategorySheetEn = dataManager.GetExcelSheet<ItemUICategory>(ClientLanguage.English) ?? dataManager.GetExcelSheet<ItemUICategory>();
        _searchCategorySheetEn = dataManager.GetExcelSheet<ItemSearchCategory>(ClientLanguage.English) ?? dataManager.GetExcelSheet<ItemSearchCategory>();
        _classJobCategorySheetEn = dataManager.GetExcelSheet<ClassJobCategory>(ClientLanguage.English) ?? dataManager.GetExcelSheet<ClassJobCategory>();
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
        var uiCategoryName = _uiCategorySheetEn is not null && _uiCategorySheetEn.TryGetRow(uiCategoryId, out var uiCatEn)
            ? uiCatEn.Name.ExtractText()
            : (row.ItemUICategory.IsValid ? row.ItemUICategory.Value.Name.ExtractText() : string.Empty);

        var searchCategoryId = row.ItemSearchCategory.RowId;
        var searchCategoryName = _searchCategorySheetEn is not null && _searchCategorySheetEn.TryGetRow(searchCategoryId, out var searchCatEn)
            ? searchCatEn.Name.ExtractText()
            : (row.ItemSearchCategory.IsValid ? row.ItemSearchCategory.Value.Name.ExtractText() : string.Empty);

        var classJobCategoryId = row.ClassJobCategory.RowId;
        var classJobCategoryName = _classJobCategorySheetEn is not null && _classJobCategorySheetEn.TryGetRow(classJobCategoryId, out var cjcEn)
            ? cjcEn.Name.ExtractText()
            : (row.ClassJobCategory.IsValid ? row.ClassJobCategory.Value.Name.ExtractText() : string.Empty);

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
        var hasGatherLevel = tables.NonTimedGatherableLevels.TryGetValue(itemId, out var gatherLevel);
        tables.MateriaStatByItemId.TryGetValue(itemId, out var materiaStatName);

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
            IsMarketProhibited = searchCategoryId == 0,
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
            DyeCount = row.DyeCount,
            IsUnrestrictedNpcVendorItem = tables.UnrestrictedVendorItemIds.Contains(itemId),
            IsNonTimedGatherable = hasGatherLevel,
            GatheringLevel = hasGatherLevel ? gatherLevel : (byte)0,
            IsNormalRaidNonDyeableExchange = tables.NormalRaidNonDyeableExchangeIds.Contains(itemId),
            ExchangesForDyeableGear = tables.DyeableGearExchangeIds.Contains(itemId),
            MateriaStatName = materiaStatName ?? string.Empty,
        };
    }

    private static LookupTables BuildLookupTables(IDataManager dataManager)
    {
        var itemSheet = dataManager.GetExcelSheet<Item>();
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
        var uiCatSheet = dataManager.GetExcelSheet<ItemUICategory>(ClientLanguage.English)
            ?? dataManager.GetExcelSheet<ItemUICategory>();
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

        var unrestrictedVendorItems = BuildUnrestrictedVendorItems(dataManager);
        var nonTimedGatherableLevels = BuildNonTimedGatherableLevels(dataManager, itemSheet);
        var itemSheetEn = dataManager.GetExcelSheet<Item>(ClientLanguage.English) ?? itemSheet;
        var (normalRaidNonDyeable, dyeableGearExchanges) = BuildRaidExchangeLookups(dataManager, itemSheetEn);
        var materiaStats = BuildMateriaStatLookup(dataManager);

        var orderedCategories = uiCategories.OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToList();
        return new LookupTables(
            cabinetByItem,
            ingredients,
            results,
            orderedCategories,
            unrestrictedVendorItems,
            nonTimedGatherableLevels,
            normalRaidNonDyeable,
            dyeableGearExchanges,
            materiaStats);
    }

    private static HashSet<uint> BuildUnrestrictedVendorItems(IDataManager dataManager)
    {
        var unrestricted = new HashSet<uint>();
        var gilShopSheet = dataManager.GetExcelSheet<GilShop>();
        var gilShopItemSheet = dataManager.GetSubrowExcelSheet<GilShopItem>();
        if (gilShopSheet is null || gilShopItemSheet is null)
        {
            return unrestricted;
        }

        foreach (var subrowCollection in gilShopItemSheet)
        {
            var shopId = subrowCollection.RowId;
            if (!gilShopSheet.TryGetRow(shopId, out var shop))
            {
                continue;
            }

            if (shop.Quest.RowId != 0 || shop.FestivalId != 0)
            {
                continue;
            }

            foreach (var entry in subrowCollection)
            {
                var itemId = entry.Item.RowId;
                if (itemId == 0)
                {
                    continue;
                }

                if (entry.AchievementRequired.RowId != 0 || entry.StateRequired != 0)
                {
                    continue;
                }

                var hasQuestGate = false;
                for (var i = 0; i < entry.QuestRequired.Count; i++)
                {
                    if (entry.QuestRequired[i].RowId != 0)
                    {
                        hasQuestGate = true;
                        break;
                    }
                }

                if (hasQuestGate)
                {
                    continue;
                }

                if (entry.Item.IsValid && entry.Item.Value.PriceMid > 0)
                {
                    unrestricted.Add(itemId);
                }
            }
        }

        return unrestricted;
    }

    private static Dictionary<uint, byte> BuildNonTimedGatherableLevels(
        IDataManager dataManager,
        ExcelSheet<Item>? itemSheet)
    {
        var levelsByItem = new Dictionary<uint, byte>();
        var pointSheet = dataManager.GetExcelSheet<GatheringPoint>();
        var transientSheet = dataManager.GetExcelSheet<GatheringPointTransient>();
        var gatheringItemSheet = dataManager.GetExcelSheet<GatheringItem>();
        if (pointSheet is null || gatheringItemSheet is null)
        {
            return levelsByItem;
        }

        foreach (var point in pointSheet)
        {
            if (!point.GatheringPointBase.IsValid)
            {
                continue;
            }

            var pointBase = point.GatheringPointBase.Value;
            // Standard Mining (0), Quarrying (1), Logging (2), Harvesting (3).
            if (pointBase.GatheringType.RowId > 3)
            {
                continue;
            }

            if (transientSheet is not null && transientSheet.TryGetRow(point.RowId, out var transient))
            {
                if (transient.GatheringRarePopTimeTable.RowId != 0)
                {
                    continue;
                }

                var isEphemeral = transient.EphemeralStartTime != ushort.MaxValue
                    && transient.EphemeralEndTime != ushort.MaxValue
                    && transient.EphemeralStartTime != transient.EphemeralEndTime;
                if (isEphemeral)
                {
                    continue;
                }
            }

            for (var i = 0; i < pointBase.Item.Count; i++)
            {
                var gatheringItemRowId = pointBase.Item[i].RowId;
                if (gatheringItemRowId == 0 || !gatheringItemSheet.TryGetRow(gatheringItemRowId, out var gatheringItem))
                {
                    continue;
                }

                var itemId = gatheringItem.Item.RowId;
                if (itemId == 0)
                {
                    continue;
                }

                if (itemSheet is not null && itemSheet.TryGetRow(itemId, out var itemRow))
                {
                    var itemName = itemRow.Name.ExtractText();
                    if (itemName.Contains("Timeworn", StringComparison.OrdinalIgnoreCase)
                        || itemName.Contains("Treasure Map", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }
                }

                var level = gatheringItem.GatheringItemLevel.IsValid
                    ? gatheringItem.GatheringItemLevel.Value.GatheringItemLevel
                    : pointBase.GatheringLevel;
                if (level == 0)
                {
                    level = pointBase.GatheringLevel;
                }

                if (!levelsByItem.TryGetValue(itemId, out var existing) || (level > 0 && level < existing))
                {
                    levelsByItem[itemId] = level;
                }
            }
        }

        return levelsByItem;
    }

    private static (HashSet<uint> NormalRaidNonDyeable, HashSet<uint> DyeableGearExchanges) BuildRaidExchangeLookups(
        IDataManager dataManager,
        ExcelSheet<Item>? itemSheet)
    {
        var normalRaidNonDyeable = new HashSet<uint>();
        var dyeableGearExchanges = new HashSet<uint>();
        var specialShopSheet = dataManager.GetExcelSheet<SpecialShop>();
        if (specialShopSheet is null || itemSheet is null)
        {
            return (normalRaidNonDyeable, dyeableGearExchanges);
        }

        // Track what each Miscellany cost item exchanges for across all SpecialShops.
        var exchangesForGear = new HashSet<uint>();
        var exchangesForDyeable = new HashSet<uint>();
        var exchangesForCollectible = new HashSet<uint>();

        foreach (var shop in specialShopSheet)
        {
            for (var i = 0; i < shop.Item.Count; i++)
            {
                var entry = shop.Item[i];
                var receivesGear = false;
                var receivesDyeableGear = false;
                var receivesCollectible = false;

                for (var r = 0; r < entry.ReceiveItems.Count; r++)
                {
                    var recRef = entry.ReceiveItems[r].Item;
                    if (recRef.RowId == 0 || !itemSheet.TryGetRow(recRef.RowId, out var recItem))
                    {
                        continue;
                    }

                    if (recItem.EquipSlotCategory.RowId > 0 && recItem.LevelItem.RowId > 1)
                    {
                        receivesGear = true;
                        if (recItem.DyeCount > 0)
                        {
                            receivesDyeableGear = true;
                        }
                    }
                    else if (recItem.ItemUICategory.IsValid)
                    {
                        var recCat = recItem.ItemUICategory.Value.Name.ExtractText();
                        if (recCat is "Minion" or "Mount" or "Orchestrion Roll" or "Hairstyle" or "Emote")
                        {
                            receivesCollectible = true;
                        }
                    }
                }

                if (!receivesGear && !receivesCollectible)
                {
                    continue;
                }

                for (var c = 0; c < entry.ItemCosts.Count; c++)
                {
                    var costId = entry.ItemCosts[c].ItemCost.RowId;
                    if (costId == 0 || !itemSheet.TryGetRow(costId, out var costItem))
                    {
                        continue;
                    }

                    var costCat = costItem.ItemUICategory.IsValid
                        ? costItem.ItemUICategory.Value.Name.ExtractText()
                        : string.Empty;
                    if (!string.Equals(costCat, "Miscellany", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if (receivesGear)
                    {
                        exchangesForGear.Add(costId);
                    }

                    if (receivesDyeableGear)
                    {
                        exchangesForDyeable.Add(costId);
                    }

                    if (receivesCollectible)
                    {
                        exchangesForCollectible.Add(costId);
                    }
                }
            }
        }

        foreach (var costId in exchangesForGear)
        {
            if (exchangesForDyeable.Contains(costId))
            {
                dyeableGearExchanges.Add(costId);
                continue;
            }

            if (exchangesForCollectible.Contains(costId))
            {
                continue;
            }

            if (itemSheet.TryGetRow(costId, out var costItem)
                && costItem.IsUntradable
                && !costItem.Name.ExtractText().Contains("Totem", StringComparison.OrdinalIgnoreCase))
            {
                normalRaidNonDyeable.Add(costId);
            }
        }

        return (normalRaidNonDyeable, dyeableGearExchanges);
    }

    private static Dictionary<uint, string> BuildMateriaStatLookup(IDataManager dataManager)
    {
        var statByItem = new Dictionary<uint, string>();
        var materiaSheet = dataManager.GetExcelSheet<Materia>();
        var baseParamSheetEn = dataManager.GetExcelSheet<BaseParam>(ClientLanguage.English)
            ?? dataManager.GetExcelSheet<BaseParam>();
        if (materiaSheet is null)
        {
            return statByItem;
        }

        foreach (var row in materiaSheet)
        {
            if (!row.BaseParam.IsValid)
            {
                continue;
            }

            var statName = baseParamSheetEn is not null && baseParamSheetEn.TryGetRow(row.BaseParam.RowId, out var bpEn)
                ? bpEn.Name.ExtractText()
                : row.BaseParam.Value.Name.ExtractText();
            if (string.IsNullOrWhiteSpace(statName))
            {
                continue;
            }

            for (var i = 0; i < row.Item.Count; i++)
            {
                var itemId = row.Item[i].RowId;
                if (itemId != 0)
                {
                    statByItem[itemId] = statName;
                }
            }
        }

        return statByItem;
    }

    private sealed record LookupTables(
        Dictionary<uint, uint> CabinetByItemId,
        HashSet<uint> IngredientItemIds,
        HashSet<uint> CraftableResultItemIds,
        IReadOnlyList<string> UiCategoryNames,
        HashSet<uint> UnrestrictedVendorItemIds,
        Dictionary<uint, byte> NonTimedGatherableLevels,
        HashSet<uint> NormalRaidNonDyeableExchangeIds,
        HashSet<uint> DyeableGearExchangeIds,
        Dictionary<uint, string> MateriaStatByItemId);
}
