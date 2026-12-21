using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class SpaceAllocationImportanceTests
{
    private sealed class DictMetadataService(Dictionary<uint, ItemMetadata> map) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => map.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(map.ContainsKey).ToDictionary(id => id, id => map[id]);
    }

    [Fact]
    public void Evaluate_OrdersAllNineTiersFromLeastToMostInsignificant()
    {
        const int currentIl = 770;

        var itemsInExpectedAllocationOrder = new ItemMetadata[]
        {
            // 0. Normal important item (e.g., Savage book exchanging for dyeable gear)
            new() { ItemId = 100, Name = "AAC Light-heavyweight Mythos I", UiCategoryName = "Miscellany", IsUntradable = true, ExchangesForDyeableGear = true },
            // 1a. Non-timed gatherable high level (Lv 90) - less insignificant than Lv 20
            new() { ItemId = 101, Name = "Bismuth Ore", UiCategoryName = "Stone", IsNonTimedGatherable = true, GatheringLevel = 90 },
            // 1b. Non-timed gatherable low level (Lv 20) - more insignificant than Lv 90
            new() { ItemId = 102, Name = "Silver Ore", UiCategoryName = "Stone", IsNonTimedGatherable = true, GatheringLevel = 20 },
            // 2. Normal Raid exchange Miscellany drop (non-dyeable gear)
            new() { ItemId = 103, Name = "Holoarmor", UiCategoryName = "Miscellany", IsUntradable = true, IsNormalRaidNonDyeableExchange = true },
            // 3. Eurekan Potion
            new() { ItemId = 22306, Name = "Eurekan Potion", UiCategoryName = "Medicine" },
            // 4. Grey gear (IL > 1, common Rarity 1)
            new() { ItemId = 104, Name = "High Mythrite Cuirass", UiCategoryName = "Body", IsEquippable = true, ItemLevel = 220, Rarity = 1 },
            // 5. Piety / Tenacity materia below (CurrentIL - 100 = 670)
            new() { ItemId = 105, Name = "Battledance Materia X", UiCategoryName = "Materia", ItemLevel = 560, MateriaStatName = "Tenacity" },
            // 6. Unrestricted NPC vendor housing item
            new() { ItemId = 106, Name = "Oasis Chair", UiCategoryName = "Furnishing", IsUnrestrictedNpcVendorItem = true },
            // 7. Unrestricted NPC vendor ingredient
            new() { ItemId = 107, Name = "Table Salt", UiCategoryName = "Ingredient", IsUnrestrictedNpcVendorItem = true },
            // 8. Unrestricted NPC vendor crafting material
            new() { ItemId = 108, Name = "Copper Ore", UiCategoryName = "Stone", IsUnrestrictedNpcVendorItem = true },
            // 9. "Confetti" item (Magicked Prism)
            new() { ItemId = 109, Name = "Magicked Prism (Indigo Star)", UiCategoryName = "Miscellany" },
        };

        var ranks = itemsInExpectedAllocationOrder
            .Select(m => SpaceAllocationImportance.Evaluate(m, currentIl))
            .ToList();

        Assert.Equal(SpaceInsignificanceTier.Normal, ranks[0].Tier);
        Assert.Equal(SpaceInsignificanceTier.NonTimedGatherable, ranks[1].Tier);
        Assert.Equal(SpaceInsignificanceTier.NonTimedGatherable, ranks[2].Tier);
        Assert.Equal(SpaceInsignificanceTier.NormalRaidNonDyeableDrop, ranks[3].Tier);
        Assert.Equal(SpaceInsignificanceTier.EurekanPotion, ranks[4].Tier);
        Assert.Equal(SpaceInsignificanceTier.GreyGear, ranks[5].Tier);
        Assert.Equal(SpaceInsignificanceTier.LowLevelPietyTenacityMateria, ranks[6].Tier);
        Assert.Equal(SpaceInsignificanceTier.UnrestrictedVendorHousing, ranks[7].Tier);
        Assert.Equal(SpaceInsignificanceTier.UnrestrictedVendorIngredient, ranks[8].Tier);
        Assert.Equal(SpaceInsignificanceTier.UnrestrictedVendorCraftingMaterial, ranks[9].Tier);
        Assert.Equal(SpaceInsignificanceTier.ConfettiMagickedPrism, ranks[10].Tier);

        for (var i = 0; i < ranks.Count - 1; i++)
        {
            Assert.True(
                SpaceAllocationImportance.AllocationPriorityComparer.Compare(ranks[i], ranks[i + 1]) < 0,
                $"Expected item {i} ({itemsInExpectedAllocationOrder[i].Name}) to have higher allocation priority than item {i + 1} ({itemsInExpectedAllocationOrder[i + 1].Name}).");
            Assert.True(
                SpaceAllocationImportance.DecisionLimboComparer.Compare(ranks[i + 1], ranks[i]) < 0,
                $"Expected item {i + 1} ({itemsInExpectedAllocationOrder[i + 1].Name}) to appear earlier in Decision Limbo than item {i} ({itemsInExpectedAllocationOrder[i].Name}).");
        }
    }

    [Fact]
    public void DyeableRaidExchangeTokens_AreNotTrash_AndResolveAsBattleTotems()
    {
        var savageBook = new ItemMetadata
        {
            ItemId = 200,
            Name = "Asphodelos Mythos IV",
            UiCategoryName = "Miscellany",
            IsUntradable = true,
            ExchangesForDyeableGear = true,
            IsNormalRaidNonDyeableExchange = false,
        };

        var rank = SpaceAllocationImportance.Evaluate(savageBook, currentItemLevel: 770);
        Assert.Equal(SpaceInsignificanceTier.Normal, rank.Tier);
        Assert.False(rank.IsLowImportance);

        var group = StorageGroupResolver.Resolve(
            savageBook.ItemId,
            savageBook.Name,
            savageBook.UiCategoryName,
            savageBook.IsEquippable,
            exchangesForDyeableGear: savageBook.ExchangesForDyeableGear);
        Assert.Equal(StorageGroup.BattleTotems, group);
    }

    [Fact]
    public void MateriaThreshold_UsesCurrentItemLevelMinus100_AndOnlyTargetsPietyAndTenacity()
    {
        const int currentIl = 770; // cutoff = 670

        var oldPiety = new ItemMetadata { ItemId = 301, Name = "Piety Materia X", UiCategoryName = "Materia", ItemLevel = 560, MateriaStatName = "Piety" };
        var currentPiety = new ItemMetadata { ItemId = 302, Name = "Piety Materia XII", UiCategoryName = "Materia", ItemLevel = 690, MateriaStatName = "Piety" };
        var oldTenacityByName = new ItemMetadata { ItemId = 303, Name = "Battledance Materia IX", UiCategoryName = "Materia", ItemLevel = 560 };
        var oldCrit = new ItemMetadata { ItemId = 304, Name = "Savage Aim Materia IX", UiCategoryName = "Materia", ItemLevel = 560, MateriaStatName = "Critical Hit" };

        Assert.Equal(SpaceInsignificanceTier.LowLevelPietyTenacityMateria, SpaceAllocationImportance.Evaluate(oldPiety, currentIl).Tier);
        Assert.Equal(SpaceInsignificanceTier.Normal, SpaceAllocationImportance.Evaluate(currentPiety, currentIl).Tier);
        Assert.Equal(SpaceInsignificanceTier.LowLevelPietyTenacityMateria, SpaceAllocationImportance.Evaluate(oldTenacityByName, currentIl).Tier);
        Assert.Equal(SpaceInsignificanceTier.Normal, SpaceAllocationImportance.Evaluate(oldCrit, currentIl).Tier);

        // Raising CurrentItemLevel to 800 moves cutoff to 700, so iLvl 690 Piety materia now qualifies.
        Assert.Equal(SpaceInsignificanceTier.LowLevelPietyTenacityMateria, SpaceAllocationImportance.Evaluate(currentPiety, currentItemLevel: 800).Tier);
    }

    [Fact]
    public void GreyGear_ExcludesGlamourGreenBlueAndSoulCrystals()
    {
        var greyGear = new ItemMetadata { ItemId = 401, Name = "Mythril Cuirass", UiCategoryName = "Body", IsEquippable = true, ItemLevel = 40, Rarity = 1 };
        var lvl1Glam = new ItemMetadata { ItemId = 402, Name = "Casual Jacket", UiCategoryName = "Body", IsEquippable = true, ItemLevel = 1, Rarity = 1 };
        var greenGear = new ItemMetadata { ItemId = 403, Name = "Dungeon Cuirass", UiCategoryName = "Body", IsEquippable = true, ItemLevel = 660, Rarity = 2 };
        var blueGear = new ItemMetadata { ItemId = 404, Name = "Tome Cuirass", UiCategoryName = "Body", IsEquippable = true, ItemLevel = 720, Rarity = 3 };
        var soulCrystal = new ItemMetadata { ItemId = 405, Name = "Soul of the Paladin", UiCategoryName = "Soul Crystal", IsEquippable = true, ItemLevel = 30, Rarity = 1 };

        Assert.Equal(SpaceInsignificanceTier.GreyGear, SpaceAllocationImportance.Evaluate(greyGear, 770).Tier);
        Assert.Equal(SpaceInsignificanceTier.Normal, SpaceAllocationImportance.Evaluate(lvl1Glam, 770).Tier);
        Assert.Equal(SpaceInsignificanceTier.Normal, SpaceAllocationImportance.Evaluate(greenGear, 770).Tier);
        Assert.Equal(SpaceInsignificanceTier.Normal, SpaceAllocationImportance.Evaluate(blueGear, 770).Tier);
        Assert.Equal(SpaceInsignificanceTier.Normal, SpaceAllocationImportance.Evaluate(soulCrystal, 770).Tier);
    }

    [Fact]
    public void OverlappingGatherableAndUnrestrictedVendorMat_TakesMoreInsignificantTier()
    {
        // Iron Ore is both a non-timed gatherable (Lv 15) and an unrestricted NPC vendor crafting material.
        var ironOre = new ItemMetadata
        {
            ItemId = 501,
            Name = "Iron Ore",
            UiCategoryName = "Stone",
            IsNonTimedGatherable = true,
            GatheringLevel = 15,
            IsUnrestrictedNpcVendorItem = true,
        };

        var rank = SpaceAllocationImportance.Evaluate(ironOre, currentItemLevel: 770);
        Assert.Equal(SpaceInsignificanceTier.UnrestrictedVendorCraftingMaterial, rank.Tier);
    }

    [Fact]
    public void RestrictedVendorItem_DoesNotCountAsUnrestrictedVendorTrash()
    {
        var restrictedHousing = new ItemMetadata
        {
            ItemId = 502,
            Name = "Tribal Banner",
            UiCategoryName = "Furnishing",
            IsUnrestrictedNpcVendorItem = false,
        };

        Assert.Equal(SpaceInsignificanceTier.Normal, SpaceAllocationImportance.Evaluate(restrictedHousing, 770).Tier);
    }

    [Fact]
    public void PlannerWizard_ReduceRetainers_PushesMostInsignificantItemsToDecisionLimboFirst()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Magicked Prism (Wings)", UiCategoryName = "Miscellany" },
            [2] = new() { ItemId = 2, Name = "Copper Ore", UiCategoryName = "Stone", IsUnrestrictedNpcVendorItem = true },
            [3] = new() { ItemId = 3, Name = "Silver Ore", UiCategoryName = "Stone", IsNonTimedGatherable = true, GatheringLevel = 20 },
            [4] = new() { ItemId = 4, Name = "Bismuth Ore", UiCategoryName = "Stone", IsNonTimedGatherable = true, GatheringLevel = 90 },
            [5] = new() { ItemId = 5, Name = "AAC Light-heavyweight Mythos I", UiCategoryName = "Miscellany", IsUntradable = true, ExchangesForDyeableGear = true },
        });

        // Kept retainers have 3 total slots; 5 items exist, so the 2 most insignificant (Magicked Prism, Copper Ore)
        // must go to Decision Limbo while the Savage book and higher-priority gatherables keep the 3 slots.
        var r1 = new ContainerSnapshot
        {
            ContainerId = "retainer:1",
            DisplayName = "Retainer 1",
            Type = ContainerType.Retainer,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.MoveIn | ContainerCapabilities.MoveOut,
            RetainerId = 1,
            IsAvailable = true,
            CapturedAtUtc = now,
            Capacity = 2,
            Items =
            [
                new() { ContainerId = "retainer:1", SubContainerKey = "page0", SlotIndex = 0, ItemId = 1, Quantity = 10, IdentityKey = "stack:1:0" },
                new() { ContainerId = "retainer:1", SubContainerKey = "page0", SlotIndex = 1, ItemId = 2, Quantity = 10, IdentityKey = "stack:2:0" },
            ],
        };
        var r2 = new ContainerSnapshot
        {
            ContainerId = "retainer:2",
            DisplayName = "Retainer 2",
            Type = ContainerType.Retainer,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.MoveIn | ContainerCapabilities.MoveOut,
            RetainerId = 2,
            IsAvailable = true,
            CapturedAtUtc = now,
            Capacity = 1,
            Items =
            [
                new() { ContainerId = "retainer:2", SubContainerKey = "page0", SlotIndex = 0, ItemId = 3, Quantity = 10, IdentityKey = "stack:3:0" },
            ],
        };
        var r3 = new ContainerSnapshot
        {
            ContainerId = "retainer:3",
            DisplayName = "Retainer 3",
            Type = ContainerType.Retainer,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.MoveIn | ContainerCapabilities.MoveOut,
            RetainerId = 3,
            IsAvailable = true,
            CapturedAtUtc = now,
            Capacity = 2,
            Items =
            [
                new() { ContainerId = "retainer:3", SubContainerKey = "page0", SlotIndex = 0, ItemId = 4, Quantity = 10, IdentityKey = "stack:4:0" },
                new() { ContainerId = "retainer:3", SubContainerKey = "page0", SlotIndex = 1, ItemId = 5, Quantity = 4, IdentityKey = "stack:5:0" },
            ],
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 1,
            CharacterName = "Tester",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                new() { Snapshot = r1, Freshness = SnapshotFreshness.Fresh },
                new() { Snapshot = r2, Freshness = SnapshotFreshness.Fresh },
                new() { Snapshot = r3, Freshness = SnapshotFreshness.Fresh },
            ],
        };

        var settings = new PlanningSettings { CurrentItemLevel = 770 };
        var suggestion = PlannerWizard.Suggest(
            state,
            metadata,
            settings,
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<string, StackLayoutOverride>(),
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            reduceOptions: new ReduceRetainersOptions(RetainersToKeep: 2, KeepExceedingInNextUnlockableRetainer: false));

        var prismKey = OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 0);
        var copperKey = OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 1);
        var silverKey = OwnershipAssessment.MakeSlotKey("retainer:2", "page0", 0);
        var bismuthKey = OwnershipAssessment.MakeSlotKey("retainer:3", "page0", 0);
        var bookKey = OwnershipAssessment.MakeSlotKey("retainer:3", "page0", 1);

        Assert.Equal(3, suggestion.Destinations.Count);
        Assert.Contains(bookKey, suggestion.Destinations.Keys);
        Assert.Contains(bismuthKey, suggestion.Destinations.Keys);
        Assert.Contains(silverKey, suggestion.Destinations.Keys);

        // Most insignificant first in UnassignedKeys (Decision Limbo)
        Assert.Equal([prismKey, copperKey], suggestion.UnassignedKeys);

        // Applying assignments preserves Decision Limbo ordering (most insignificant first)
        var service = new DesiredLayoutService();
        service.SynchronizeState(
            state,
            metadata,
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<uint, UserItemOverride>(),
            settings,
            now);
        var applied = service.ApplyPlannerAssignments(suggestion.Destinations, now, limboSlotKeys: suggestion.UnassignedKeys);
        Assert.True(applied.Accepted);
        Assert.Equal([prismKey, copperKey], applied.UpdatedPlan!.DecisionLimboSlotKeys);
    }
}
