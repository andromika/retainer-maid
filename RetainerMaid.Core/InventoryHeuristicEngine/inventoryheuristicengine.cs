using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace RetainerMaid.Core.Heuristics;

/// <summary>
/// Dynamic, ID-free inventory classification, appraisal (R1-R5 / V1-V5),
/// and 2 > 3 > 4 > 8 > 9 > 10 retainer cascade assignment engine for Lumina + Universalis.
/// </summary>
public sealed class InventoryHeuristicEngine
{
    private const string DefaultRulesResourceName = "RetainerMaid.Core.InventoryHeuristicEngine.retainer_maid_rules.default.json";
    private static readonly int[] SupportedTiers = [2, 3, 4, 8, 9, 10];
    private readonly RulesetConfig _config;
    private readonly Dictionary<string, MacroCategoryConfig> _uiCategoryToMacro;

    public InventoryHeuristicEngine(RulesetConfig config)
    {
        _config = config ?? throw new ArgumentNullException(nameof(config));
        _uiCategoryToMacro = new Dictionary<string, MacroCategoryConfig>(StringComparer.OrdinalIgnoreCase);

        foreach (var macro in _config.MacroCategories)
        {
            foreach (var uiCat in macro.NativeUiCategories)
            {
                _uiCategoryToMacro[uiCat] = macro;
            }
        }
    }

    public static InventoryHeuristicEngine FromJson(string json)
    {
        var options = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            Converters = { new JsonStringEnumConverter() }
        };
        var config = JsonSerializer.Deserialize<RulesetConfig>(json, options)
            ?? throw new InvalidOperationException("Failed to deserialize RulesetConfig.");
        return new InventoryHeuristicEngine(config);
    }

    public static InventoryHeuristicEngine CreateDefault()
    {
        using var stream = typeof(InventoryHeuristicEngine).Assembly.GetManifestResourceStream(DefaultRulesResourceName)
            ?? throw new InvalidOperationException($"Embedded heuristic rules '{DefaultRulesResourceName}' were not found.");
        using var reader = new System.IO.StreamReader(stream);
        return FromJson(reader.ReadToEnd());
    }

    public IReadOnlyList<RefinedHeuristicCategory> GetRefinedCategories() =>
        _config.SplitRules
            .OrderBy(rule => rule.Priority)
            // These rules remain in evaluation so the planner can keep their items safe,
            // but their dedicated inventories (and awkward-to-transfer maps) are not
            // bag or retainer assignment categories.
            .Where(rule => rule.Id is not "zero_slot_soul_crystal" and not "active_gearset_protected" and not "treasure_maps")
            .Select(rule => new RefinedHeuristicCategory(
                rule.Id,
                rule.MacroCategory,
                rule.SubCategory,
                rule.TargetStorage,
                rule.DefaultAction,
                rule.HardLock))
            .ToList();

    /// <summary>Dedicated inventory categories are not valid bag/retainer assignment targets.</summary>
    public static bool CanAssignToReceiver(string? ruleId) =>
        !string.IsNullOrWhiteSpace(ruleId)
        && ruleId is not "zero_slot_soul_crystal" and not "active_gearset_protected" and not "treasure_maps";

    /// <summary>Evaluates the plugin's normalized Lumina metadata in the same rules pipeline.</summary>
    public AssignmentResult Evaluate(
        RetainerMaid.Core.Metadata.ItemMetadata metadata,
        RetainerMaid.Core.Inventory.ItemStack stack,
        UniversalisMetrics? market,
        PlayerStorageProfile profile,
        bool isInPlayerGearset = false,
        bool isAlreadyOwned = false)
    {
        ArgumentNullException.ThrowIfNull(metadata);
        ArgumentNullException.ThrowIfNull(stack);
        var name = metadata.Name;
        var category = metadata.UiCategoryName;
        var isEquippable = metadata.IsEquippable;
        var effectiveEquipLevel = isEquippable ? metadata.EquipLevel : (byte)0;
        var heuristicMetadata = new ItemMetadata(
            name,
            category,
            metadata.Rarity,
            effectiveEquipLevel,
            metadata.ItemLevel,
            stack.IsHq,
            !RetainerMaid.Core.Inventory.ItemTradeability.CanSellOnMarket(stack, metadata),
            metadata.IsUnique,
            metadata.DesynthLevel > 0,
            isEquippable && metadata.EquipLevel == 1,
            metadata.IsArmoireEligible,
            isInPlayerGearset,
            isAlreadyOwned,
            metadata.IsCraftableResult,
            metadata.IsCraftingIngredient,
            null,
            null,
            null,
            null,
            0,
            IsCollectionUnlock(category),
            ContainsAny(name, "Timeworn", "Treasure Map"),
            ContainsAny(name, "Coffer", "Lockbox"),
            false,
            ContainsAny(name, "Relic", "Anima", "Resistance Weapon"),
            ContainsAny(name, "Manual", "Ticket", "Tincture", "Ethersand"),
            string.Equals(category, "Demimateria", StringComparison.OrdinalIgnoreCase)
                && name.Contains("Clear", StringComparison.OrdinalIgnoreCase),
            ParseMateriaTier(name, category),
            isEquippable);
        return Evaluate(heuristicMetadata, market, profile);
    }

    private static bool IsCollectionUnlock(string category) =>
        category is "Minion" or "Mount" or "Orchestrion Roll" or "Hairstyle" or "Emote";

    private static bool ContainsAny(string value, params string[] tokens) =>
        tokens.Any(token => value.Contains(token, StringComparison.OrdinalIgnoreCase));

    private static int? ParseMateriaTier(string name, string category)
    {
        if (!string.Equals(category, "Materia", StringComparison.OrdinalIgnoreCase)) return null;
        string[] roman = ["I", "II", "III", "IV", "V", "VI", "VII", "VIII", "IX", "X", "XI", "XII"];
        for (var i = roman.Length - 1; i >= 0; i--)
        {
            if (name.Contains($"Materia {roman[i]}", StringComparison.OrdinalIgnoreCase)) return i + 1;
        }
        return null;
    }

    /// <summary>
    /// Classifies an item from Lumina metadata + Universalis market metrics and assigns
    /// its exact destination container/retainer for the player's current subscription tier.
    /// </summary>
    public AssignmentResult Evaluate(
        ItemMetadata item,
        UniversalisMetrics? market,
        PlayerStorageProfile profile)
    {
        // 1. Resolve baseline macro-category from Lumina ItemUICategory (no hardcoded item IDs)
        _uiCategoryToMacro.TryGetValue(item.UiCategoryName, out var fallbackMacro);
        var macroId = fallbackMacro?.Id ?? "TokensCurrenciesProgression";
        var subCategory = item.UiCategoryName;
        var baseStorage = fallbackMacro?.DefaultStorage ?? StorageTarget.RetainerCoreVault;
        var baseRarity = MapLuminaRarity(item.LuminaRarity);
        var baseValue = 2;
        var hardLock = false;
        var defaultAction = AppraisalAction.KeepInRetainerOrSaddlebag;
        var matchedRuleId = "fallback_ui_category";

        // 2. Apply ordered attribute split rules (first match wins)
        foreach (var rule in _config.SplitRules.OrderBy(r => r.Priority))
        {
            if (!Matches(item, rule.Conditions))
                continue;

            macroId = rule.MacroCategory;
            subCategory = rule.SubCategory;
            baseStorage = rule.TargetStorage;
            baseRarity = rule.BaseRarity;
            baseValue = rule.BaseValue;
            hardLock = rule.HardLock;
            defaultAction = rule.DefaultAction;
            matchedRuleId = rule.Id;
            break;
        }

        // 3. Refine crafting material discipline tag for 4+ retainer tiers
        if (baseStorage is StorageTarget.RetainerRawMats or StorageTarget.RetainerRefinedMats)
        {
            baseStorage = ResolveCraftingDisciplineStorage(item.UiCategoryName, baseStorage);
        }

        // 4. Compute dynamic R1-R5 Rarity & V1-V5 Value/Liquidity Index using Universalis
        var rarityTier = (RarityTier)Math.Clamp(baseRarity, 1, 5);
        var (valueTier, computedAction) = ComputeValueAndAction(item, market, rarityTier, baseValue, hardLock, defaultAction);

        // 5. Route to exact container or Retainer # across the 2 > 3 > 4 > 8 > 9 > 10 cascade
        var effectiveTier = ResolveCascadeTier(profile.AvailableRetainers, profile.HasPremiumSaddlebag);
        var (resolvedStorage, assignedRetainerIndex, retainerRole) = ResolveDestination(
            baseStorage,
            computedAction,
            effectiveTier,
            profile);

        return new AssignmentResult(
            ItemName: item.Name,
            UiCategory: item.UiCategoryName,
            MacroCategory: macroId,
            SubCategory: subCategory,
            MatchedRuleId: matchedRuleId,
            Rarity: rarityTier,
            Value: valueTier,
            CompositeScore: (int)rarityTier + (int)valueTier,
            HardLocked: hardLock,
            RecommendedAction: computedAction,
            TargetStorage: resolvedStorage,
            AssignedRetainerIndex: assignedRetainerIndex,
            RetainerRole: retainerRole,
            CascadeTierUsed: effectiveTier)
        {
            ItemClass = DescribeItemClass(item, _config.AppraisalThresholds),
        };
    }

    private string DescribeItemClass(ItemMetadata item, AppraisalThresholds thresholds)
    {
        var isEquippable = ResolveIsEquippable(item);
        if (!isEquippable || item.LevelEquip == 0)
            return "Material / Other";

        // EquipLevel 1 on equippable items is cosmetic glamour; only equip-level 2+ counts as gear.
        if (item.LevelEquip == 1)
            return "True Glamour (Lv 1)";

        if (item.LevelItem >= thresholds.EndgameRaidGearMinItemLevel) return "Endgame Raid Gear";
        if (item.LevelItem >= thresholds.EndgameGearMinItemLevel) return "Endgame Gear";
        if (item.LevelItem >= thresholds.CurrentGearMinItemLevel) return "Current Gear";
        return "Gear";
    }

    private bool ResolveIsEquippable(ItemMetadata item)
    {
        if (item.IsEquippable.HasValue)
            return item.IsEquippable.Value;

        if (_uiCategoryToMacro.TryGetValue(item.UiCategoryName, out var macro))
            return macro.Id is "CombatGearWeapons" or "DoHDoLToolsGear";

        return false;
    }

    /// <summary>
    /// Pre-expiry safety sweep: identifies any high-rarity/priceless items currently sitting
    /// on paid retainers (index > 2) that should be pulled back into Retainers 1-2 before lapse.
    /// </summary>
    public IReadOnlyList<AssignmentResult> FindPreExpiryPullBacks(
        IEnumerable<(int CurrentRetainerIndex, ItemMetadata Item, UniversalisMetrics? Market)> paidRetainerItems,
        PlayerStorageProfile profile)
    {
        var minR = _config.EvictionPolicy.PreExpiryPullBackMinRarity;
        var minV = _config.EvictionPolicy.PreExpiryPullBackMinValue;
        var freeProfile = profile with { AvailableRetainers = 2, HasPremiumSaddlebag = false };
        var pullBacks = new List<AssignmentResult>();

        foreach (var (retainerIdx, item, market) in paidRetainerItems)
        {
            if (retainerIdx <= 2) continue;

            var eval = Evaluate(item, market, freeProfile);
            if (eval.HardLocked || (int)eval.Rarity >= minR || (int)eval.Value >= minV)
            {
                pullBacks.Add(eval);
            }
        }

        return pullBacks;
    }

    private (ValueTier Tier, AppraisalAction Action) ComputeValueAndAction(
        ItemMetadata item,
        UniversalisMetrics? market,
        RarityTier rarity,
        int baseValue,
        bool hardLock,
        AppraisalAction defaultAction)
    {
        if (hardLock)
            return (ValueTier.V5, AppraisalAction.HardLock);

        if (defaultAction is AppraisalAction.MoveToArmoire or AppraisalAction.MoveToGlamourDresser
            or AppraisalAction.UseOrUnlockImmediate or AppraisalAction.TradeForMgp)
        {
            // Owned duplicates of tradeable collectibles fall through to MB appraisal below
            if (!(defaultAction == AppraisalAction.UseOrUnlockImmediate && item.IsAlreadyOwnedByPlayer && !item.IsUntradable))
                return ((ValueTier)Math.Clamp(baseValue, 1, 5), defaultAction);
        }

        // Untradable items cannot use Universalis pricing
        if (item.IsUntradable)
        {
            if (defaultAction is AppraisalAction.ListMarketBoardFast or AppraisalAction.ListMarketBoardPatient)
                return (ValueTier.V2, AppraisalAction.KeepInRetainerOrSaddlebag);

            if (defaultAction == AppraisalAction.GcExpertDeliveryOrDesynth)
                return (ValueTier.V2, AppraisalAction.GcExpertDeliveryOrDesynth);

            return ((ValueTier)Math.Clamp(baseValue, 1, 5), defaultAction);
        }

        // Tradeable items appraised via live Universalis price + daily velocity
        var t = _config.AppraisalThresholds;
        if (market is null)
            return ((ValueTier)Math.Clamp(baseValue, 1, 5), defaultAction);

        var price = item.IsHq && market.MinPriceHq > 0 ? market.MinPriceHq : market.MinPriceNq;
        var velocity = market.RegularSaleVelocity;

        if (price >= t.V5UltraRareGil)
            return (ValueTier.V5, AppraisalAction.ListMarketBoardPatient);

        if (price >= t.V4MinGil)
            return (ValueTier.V4, AppraisalAction.ListMarketBoardPatient);

        if (price >= t.V3MinGil && velocity >= t.V3MinVelocityPerDay)
            return (ValueTier.V3, AppraisalAction.ListMarketBoardFast);

        if (price < t.V1MaxGil && velocity < t.V1MaxVelocityPerDay)
            return (ValueTier.V1, AppraisalAction.NpcAutoSell);

        if (item.IsVendorBuyable == true && item.VendorBuyPrice <= t.CheapVendorMaxPrice && price < t.V3MinGil)
            return (ValueTier.V1, AppraisalAction.NpcAutoSell);

        if (price <= t.V2MaxGil)
            return (ValueTier.V2, item.CanDesynth ? AppraisalAction.GcExpertDeliveryOrDesynth : AppraisalAction.NpcAutoSell);

        return (ValueTier.V3, AppraisalAction.ListMarketBoardPatient);
    }

    private (StorageTarget Storage, int? RetainerIndex, string? RetainerRole) ResolveDestination(
        StorageTarget preferred,
        AppraisalAction action,
        int cascadeTier,
        PlayerStorageProfile profile)
    {
        if (action is AppraisalAction.NpcAutoSell or AppraisalAction.DiscardSafe or AppraisalAction.TransmuteOrNpcSell)
            return (StorageTarget.DisposeImmediate, null, null);

        // Non-retainer containers stay directly routed
        if (preferred is StorageTarget.SystemCurrencyTab or StorageTarget.CrystalPouch or StorageTarget.SoulCrystalTab
            or StorageTarget.Armoire or StorageTarget.GlamourDresser or StorageTarget.ArmouryChest
            or StorageTarget.PersonalBagActive or StorageTarget.PersonalBagStaging
            or StorageTarget.HousingStoreroom or StorageTarget.FreeCompanyChest)
        {
            // Spillover to paid/core overflow retainers if Glamour Dresser or Housing Storeroom is full
            if (preferred == StorageTarget.GlamourDresser && profile.GlamourDresserOccupancy >= _config.EvictionPolicy.TriggerOccupancyRatio)
                preferred = StorageTarget.RetainerGlamGearOverflow;
            else if (preferred == StorageTarget.HousingStoreroom && profile.HousingStoreroomOccupancy >= _config.EvictionPolicy.TriggerOccupancyRatio)
                preferred = StorageTarget.RetainerHousingOverflow;
            else if (preferred == StorageTarget.PersonalBagActive && profile.HasPremiumSaddlebag && action == AppraisalAction.KeepInRetainerOrSaddlebag)
                return (StorageTarget.SaddlebagPremium, null, "Premium Saddlebag Backup");
            else
                return (preferred, null, null);
        }

        if (preferred is StorageTarget.SaddlebagFree or StorageTarget.SaddlebagPremium)
        {
            if (preferred == StorageTarget.SaddlebagPremium && !profile.HasPremiumSaddlebag)
                return (StorageTarget.SaddlebagFree, null, "Free Saddlebag");
            return (preferred, null, preferred == StorageTarget.SaddlebagPremium ? "Premium Saddlebag" : "Free Saddlebag");
        }

        // Retainer cascade lookup
        var tierPlan = _config.RetainerCascade[cascadeTier.ToString()];
        var tag = preferred.ToString();

        var targetRetainer = tierPlan.Retainers.FirstOrDefault(r =>
            r.AcceptedTags.Contains(tag, StringComparer.OrdinalIgnoreCase) &&
            profile.GetRetainerOccupancy(r.Index) < _config.EvictionPolicy.TriggerOccupancyRatio);

        // If preferred retainer is >= 85% full, spill downward to higher-index retainers (never upward into R1 vault)
        targetRetainer ??= tierPlan.Retainers
            .Where(r => r.Index > 1 && profile.GetRetainerOccupancy(r.Index) < 0.98)
            .OrderByDescending(r => r.Index)
            .FirstOrDefault()
            ?? tierPlan.Retainers.First();

        return (preferred, targetRetainer.Index, targetRetainer.Role);
    }

    private static int ResolveCascadeTier(int availableRetainers, bool hasPremiumSaddlebag)
    {
        if (availableRetainers >= 10 && hasPremiumSaddlebag) return 10;
        if (availableRetainers >= 9) return 9;

        // Floor to highest supported cascade bracket in 2 > 3 > 4 > 8 > 9 > 10
        int best = 2;
        foreach (var tier in SupportedTiers)
        {
            if (tier <= availableRetainers && tier <= 9)
                best = tier;
        }
        return best;
    }

    private static StorageTarget ResolveCraftingDisciplineStorage(string uiCategory, StorageTarget fallback) =>
        uiCategory switch
        {
            "Stone" or "Metal" or "Part" => StorageTarget.RetainerDisciplineHard,
            "Lumber" or "Cloth" or "Leather" or "Bone" => StorageTarget.RetainerDisciplineSoft,
            "Ingredient" or "Seafood" or "Reagent" => StorageTarget.RetainerDisciplineCulAlcFsh,
            _ => fallback
        };

    private static int MapLuminaRarity(byte luminaRarity) => luminaRarity switch
    {
        1 => 1,
        2 => 2,
        3 => 3,
        4 => 5,
        _ => 2
    };

    private bool Matches(ItemMetadata item, RuleConditions c)
    {
        if (c.UiCategories is { Count: > 0 } && !c.UiCategories.Contains(item.UiCategoryName, StringComparer.OrdinalIgnoreCase))
            return false;
        if (c.IsEquippable.HasValue && ResolveIsEquippable(item) != c.IsEquippable.Value) return false;
        if (c.IsUntradable.HasValue && item.IsUntradable != c.IsUntradable.Value) return false;
        if (c.IsUnique.HasValue && item.IsUnique != c.IsUnique.Value) return false;
        if (c.IsInArmoireCabinet.HasValue && item.IsInArmoireCabinet != c.IsInArmoireCabinet.Value) return false;
        if (c.IsInPlayerGearset.HasValue && item.IsInPlayerGearset != c.IsInPlayerGearset.Value) return false;
        if (c.LevelEquipEquals.HasValue && item.LevelEquip != c.LevelEquipEquals.Value) return false;
        if (c.LevelEquipGreaterThan.HasValue && item.LevelEquip <= c.LevelEquipGreaterThan.Value) return false;
        if (c.HasZeroCombatStats.HasValue && item.HasZeroCombatStats != c.HasZeroCombatStats.Value) return false;
        if (c.LuminaRarityIn is { Count: > 0 } && !c.LuminaRarityIn.Contains(item.LuminaRarity)) return false;
        if (c.HasRecipe.HasValue && item.HasRecipe != c.HasRecipe.Value) return false;
        if (c.IsUsedInAnyRecipe.HasValue && item.IsUsedInAnyRecipe != c.IsUsedInAnyRecipe.Value) return false;
        if (c.IsGatherable.HasValue && item.IsGatherable != c.IsGatherable.Value) return false;
        if (c.IsTimedOrFolkloreNode.HasValue && item.IsTimedOrFolkloreNode != c.IsTimedOrFolkloreNode.Value) return false;
        if (c.IsMobDrop.HasValue && item.IsMobDrop != c.IsMobDrop.Value) return false;
        if (c.IsVendorBuyable.HasValue && item.IsVendorBuyable != c.IsVendorBuyable.Value) return false;
        if (c.IsUnlockableCollection.HasValue && item.IsUnlockableCollection != c.IsUnlockableCollection.Value) return false;
        if (c.IsTreasureMap.HasValue && item.IsTreasureMap != c.IsTreasureMap.Value) return false;
        if (c.IsCofferOrLockbox.HasValue && item.IsCofferOrLockbox != c.IsCofferOrLockbox.Value) return false;
        if (c.IsSpecialShopToken.HasValue && item.IsSpecialShopToken != c.IsSpecialShopToken.Value) return false;
        if (c.IsRelicOrQuestMat.HasValue && item.IsRelicOrQuestMat != c.IsRelicOrQuestMat.Value) return false;
        if (c.IsBuffOrManualOrTicket.HasValue && item.IsBuffOrManualOrTicket != c.IsBuffOrManualOrTicket.Value) return false;
        if (c.IsClearDemimateria.HasValue && item.IsClearDemimateria != c.IsClearDemimateria.Value) return false;
        if (c.MinMateriaTier.HasValue && (!item.MateriaTier.HasValue || item.MateriaTier.Value < c.MinMateriaTier.Value)) return false;
        if (c.MaxMateriaTier.HasValue && (!item.MateriaTier.HasValue || item.MateriaTier.Value > c.MaxMateriaTier.Value)) return false;

        return true;
    }
}

#region Domain Records & Enums

public enum RarityTier { R1 = 1, R2 = 2, R3 = 3, R4 = 4, R5 = 5 }
public enum ValueTier { V1 = 1, V2 = 2, V3 = 3, V4 = 4, V5 = 5 }

public enum StorageTarget
{
    SystemCurrencyTab,
    CrystalPouch,
    SoulCrystalTab,
    Armoire,
    GlamourDresser,
    ArmouryChest,
    PersonalBagActive,
    PersonalBagStaging,
    SaddlebagFree,
    SaddlebagPremium,
    HousingStoreroom,
    FreeCompanyChest,
    RetainerCoreVault,
    RetainerEndgameMats,
    RetainerRawMats,
    RetainerRefinedMats,
    RetainerDisciplineHard,
    RetainerDisciplineSoft,
    RetainerDisciplineCulAlcFsh,
    RetainerMateriaDyeCollectibles,
    RetainerGlamGearOverflow,
    RetainerHousingOverflow,
    RetainerLegacyMarketArchive,
    RetainerVentureDump,
    DisposeImmediate
}

public enum AppraisalAction
{
    HardLock,
    UseOrUnlockImmediate,
    MoveToArmoire,
    MoveToGlamourDresser,
    KeepActiveInBagOrArmoury,
    KeepInRetainerOrSaddlebag,
    ListMarketBoardFast,
    ListMarketBoardPatient,
    GcExpertDeliveryOrDesynth,
    TradeForMgp,
    TransmuteOrNpcSell,
    NpcAutoSell,
    DiscardSafe
}

/// <summary>
/// Runtime metadata hydrated dynamically from Lumina Excel sheets (Item, ItemUICategory, Cabinet, Recipe, GatheringItem, ItemAction).
/// </summary>
public sealed record ItemMetadata(
    string Name,
    string UiCategoryName,
    byte LuminaRarity,
    byte LevelEquip,
    uint LevelItem,
    bool IsHq,
    bool IsUntradable,
    bool IsUnique,
    bool CanDesynth,
    bool HasZeroCombatStats,
    bool IsInArmoireCabinet,
    bool IsInPlayerGearset,
    bool IsAlreadyOwnedByPlayer,
    bool HasRecipe,
    bool IsUsedInAnyRecipe,
    bool? IsGatherable,
    bool? IsTimedOrFolkloreNode,
    bool? IsMobDrop,
    bool? IsVendorBuyable,
    uint VendorBuyPrice,
    bool IsUnlockableCollection,
    bool IsTreasureMap,
    bool IsCofferOrLockbox,
    bool IsSpecialShopToken,
    bool IsRelicOrQuestMat,
    bool IsBuffOrManualOrTicket,
    bool IsClearDemimateria,
    int? MateriaTier,
    bool? IsEquippable = null);

public sealed record UniversalisMetrics(
    uint MinPriceNq,
    uint MinPriceHq,
    double RegularSaleVelocity);

public sealed record PlayerStorageProfile(
    int AvailableRetainers,
    bool HasPremiumSaddlebag,
    double GlamourDresserOccupancy,
    double HousingStoreroomOccupancy,
    IReadOnlyDictionary<int, double> RetainerOccupancies)
{
    public double GetRetainerOccupancy(int index) =>
        RetainerOccupancies.TryGetValue(index, out var occ) ? occ : 0.0;
}

public sealed record AssignmentResult(
    string ItemName,
    string UiCategory,
    string MacroCategory,
    string SubCategory,
    string MatchedRuleId,
    RarityTier Rarity,
    ValueTier Value,
    int CompositeScore,
    bool HardLocked,
    AppraisalAction RecommendedAction,
    StorageTarget TargetStorage,
    int? AssignedRetainerIndex,
    string? RetainerRole,
    int CascadeTierUsed)
{
    /// <summary>Gear/glamour distinction and rolling item-level band for appraisal display.</summary>
    public string ItemClass { get; init; } = "Other";
}

public sealed record RefinedHeuristicCategory(
    string RuleId,
    string MacroCategory,
    string SubCategory,
    StorageTarget TargetStorage,
    AppraisalAction DefaultAction,
    bool HardLocked);

#endregion

#region JSON Config Models

public sealed class RulesetConfig
{
    public string Version { get; set; } = "1.0.0";
    public List<MacroCategoryConfig> MacroCategories { get; set; } = [];
    public AppraisalThresholds AppraisalThresholds { get; set; } = new();
    public List<SplitRuleConfig> SplitRules { get; set; } = [];
    public Dictionary<string, RetainerTierPlan> RetainerCascade { get; set; } = new();
    public EvictionPolicyConfig EvictionPolicy { get; set; } = new();
}

public sealed class MacroCategoryConfig
{
    public string Id { get; set; } = "";
    public string DisplayName { get; set; } = "";
    public List<string> NativeUiCategories { get; set; } = [];
    public bool ZeroSlot { get; set; }
    public StorageTarget DefaultStorage { get; set; }
}

public sealed class AppraisalThresholds
{
    public int V1MaxGil { get; set; } = 500;
    public double V1MaxVelocityPerDay { get; set; } = 5.0;
    public int V2MaxGil { get; set; } = 1000;
    public int V3MinGil { get; set; } = 1000;
    public double V3MinVelocityPerDay { get; set; } = 10.0;
    public int V4MinGil { get; set; } = 25000;
    public int V5UltraRareGil { get; set; } = 1000000;
    public int CheapVendorMaxPrice { get; set; } = 500;
    // Update these values each expansion/major gear cycle; they are the live gear bands shown in appraisal.
    public int CurrentGearMinItemLevel { get; set; } = 770;
    public int EndgameGearMinItemLevel { get; set; } = 780;
    public int EndgameRaidGearMinItemLevel { get; set; } = 790;
}

public sealed class SplitRuleConfig
{
    public string Id { get; set; } = "";
    public int Priority { get; set; }
    public string MacroCategory { get; set; } = "";
    public string SubCategory { get; set; } = "";
    public RuleConditions Conditions { get; set; } = new();
    public int BaseRarity { get; set; }
    public int BaseValue { get; set; }
    public bool HardLock { get; set; }
    public StorageTarget TargetStorage { get; set; }
    public AppraisalAction DefaultAction { get; set; }
}

public sealed class RuleConditions
{
    public List<string>? UiCategories { get; set; }
    public bool? IsEquippable { get; set; }
    public bool? IsUntradable { get; set; }
    public bool? IsUnique { get; set; }
    public bool? IsInArmoireCabinet { get; set; }
    public bool? IsInPlayerGearset { get; set; }
    public int? LevelEquipEquals { get; set; }
    public int? LevelEquipGreaterThan { get; set; }
    public bool? HasZeroCombatStats { get; set; }
    public List<int>? LuminaRarityIn { get; set; }
    public bool? HasRecipe { get; set; }
    public bool? IsUsedInAnyRecipe { get; set; }
    public bool? IsGatherable { get; set; }
    public bool? IsTimedOrFolkloreNode { get; set; }
    public bool? IsMobDrop { get; set; }
    public bool? IsVendorBuyable { get; set; }
    public bool? IsUnlockableCollection { get; set; }
    public bool? IsTreasureMap { get; set; }
    public bool? IsCofferOrLockbox { get; set; }
    public bool? IsSpecialShopToken { get; set; }
    public bool? IsRelicOrQuestMat { get; set; }
    public bool? IsBuffOrManualOrTicket { get; set; }
    public bool? IsClearDemimateria { get; set; }
    public int? MinMateriaTier { get; set; }
    public int? MaxMateriaTier { get; set; }
}

public sealed class RetainerTierPlan
{
    public string Label { get; set; } = "";
    public int RetainerCount { get; set; }
    public bool HasPremiumSaddlebag { get; set; }
    public List<RetainerSlotConfig> Retainers { get; set; } = [];
}

public sealed class RetainerSlotConfig
{
    public int Index { get; set; }
    public string Role { get; set; } = "";
    public bool IsFreeCore { get; set; }
    public List<string> AcceptedTags { get; set; } = [];
    public string MbStrategy { get; set; } = "FastV3";
}

public sealed class EvictionPolicyConfig
{
    public double TriggerOccupancyRatio { get; set; } = 0.85;
    public bool ProtectFreeCoreVault { get; set; } = true;
    public int PreExpiryPullBackMinRarity { get; set; } = 4;
    public int PreExpiryPullBackMinValue { get; set; } = 5;
    public List<string> Steps { get; set; } = [];
}

#endregion
