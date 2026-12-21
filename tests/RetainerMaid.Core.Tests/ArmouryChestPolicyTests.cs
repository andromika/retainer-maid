using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class ArmouryChestPolicyTests
{
    private readonly DispositionService _dispositionService = new(new ClassificationService());

    [Fact]
    public void DispositionService_ArmouryChest_OnlyRoutesOutForArmoireGlamourOrGrayNonGlamDisposal()
    {
        var now = DateTimeOffset.UtcNow;
        const string armouryId = "player:armoury";

        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            // Normal green leveling/raid gear -> keep in Armoury Chest
            [1] = new() { ItemId = 1, Name = "Dungeon Fending Cuirass", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 90, ItemLevel = 660, Rarity = 2, VendorSellPrice = 400, DesynthLevel = 660, IsUntradable = true },
            // Armoire-eligible gear -> Armoire
            [2] = new() { ItemId = 2, Name = "Seasonal Event Coat", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1, ItemLevel = 1, Rarity = 1, IsArmoireEligible = true, IsUntradable = true },
            // Lv 1 cosmetic glamour -> Glamour Dresser
            [3] = new() { ItemId = 3, Name = "Casual Street Jacket", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1, ItemLevel = 1, Rarity = 1, VendorSellPrice = 10, DesynthLevel = 1 },
            // Gray non-glam (IL > 1) untradable/unpriced -> AdvisoryOnly for Desynthesis / NPC Vendor
            [4] = new() { ItemId = 4, Name = "Iron Haubergeon", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 30, ItemLevel = 30, Rarity = 1, VendorSellPrice = 150, DesynthLevel = 30, IsUntradable = true },
            // Gray non-glam (IL > 1) verified low-value tradable -> PrepareForNpcSale
            [5] = new() { ItemId = 5, Name = "Steel Cuirass", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 40, ItemLevel = 40, Rarity = 1, VendorSellPrice = 200, DesynthLevel = 40, IsUntradable = false },
            // Gray non-glam (IL > 1) in a gearset -> OffLimits (protected)
            [6] = new() { ItemId = 6, Name = "Equipped Crafting Vest", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 50, ItemLevel = 50, Rarity = 1, VendorSellPrice = 200, DesynthLevel = 50, IsUntradable = false },
            // Gray non-glam (IL > 1) with melded materia -> OffLimits (protected)
            [7] = new() { ItemId = 7, Name = "Melded Crafting Vest", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 50, ItemLevel = 50, Rarity = 1, VendorSellPrice = 200, DesynthLevel = 50, IsUntradable = false },
        });

        var stacks = new List<ItemStack>
        {
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 0, 1, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 1, 2, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 2, 3, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 3, 4, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 4, 5, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 5, 6, now),
            new ItemStack
            {
                ContainerId = armouryId,
                SubContainerKey = SlotLinearMapper.ArmouryBodyKey,
                SlotIndex = 6,
                ItemId = 7,
                Quantity = 1,
                MateriaIds = [41771],
                MateriaGrades = [11],
                CapturedAtUtc = now,
                IdentityKey = "gear:7:6",
            },
        };

        var state = MakeState(now, [
            MakeContainer(armouryId, "Armoury Chest", ContainerType.ArmouryChest, SlotLinearMapper.ArmouryTotalSlots, now, stacks),
        ]);

        var gearsetKey = OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 5);
        var ownership = new OwnershipAnalysisResult
        {
            GearsetsLoaded = true,
            AssessmentsBySlotKey = new Dictionary<string, OwnershipAssessment>
            {
                [gearsetKey] = new()
                {
                    ItemId = 6,
                    IdentityKey = "gear:6:5",
                    OverallStatus = OwnershipStatus.Owned,
                    HighestConfidence = OwnershipConfidence.Verified,
                    Flags = OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned,
                    Evidences = [new OwnershipEvidence(OwnershipSource.Gearset, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Member of gearset.")],
                },
            },
        };

        var prices = new Dictionary<uint, MarketPriceEvaluation>
        {
            [5] = new()
            {
                ItemId = 5,
                Reliability = MarketDataReliability.Fresh,
                Scope = MarketScope.HomeWorld,
                ScopeName = "Test",
                Record = new MarketPriceRecord { ItemId = 5, Scope = MarketScope.HomeWorld, ScopeName = "Test", MinPriceNq = 50, RegularSaleVelocity = 0.2, FetchedAtUtc = now },
            },
        };

        var decisions = _dispositionService.EvaluateInventory(
            state, metadata, prices, ownership, new Dictionary<uint, UserItemOverride>(), new RuleSettings());

        var d1 = decisions[OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 0)];
        Assert.Equal(ItemDisposition.Keep, d1.Action);
        Assert.Equal("Armoury Chest", d1.SuggestedDestination);

        var d2 = decisions[OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 1)];
        Assert.Equal(ItemDisposition.AdvisoryOnly, d2.Action);
        Assert.Equal("Armoire", d2.SuggestedDestination);

        var d3 = decisions[OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 2)];
        Assert.Equal(ItemDisposition.AdvisoryOnly, d3.Action);
        Assert.Equal("Glamour Dresser", d3.SuggestedDestination);

        var d4 = decisions[OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 3)];
        Assert.Equal(ItemDisposition.AdvisoryOnly, d4.Action);
        Assert.Equal("Desynthesis / NPC Vendor", d4.SuggestedDestination);

        var d5 = decisions[OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 4)];
        Assert.Equal(ItemDisposition.PrepareForNpcSale, d5.Action);
        Assert.Equal("Desynthesis / NPC Vendor", d5.SuggestedDestination);

        var d6 = decisions[OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 5)];
        Assert.Equal(ItemDisposition.OffLimits, d6.Action);

        var d7 = decisions[OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 6)];
        Assert.Equal(ItemDisposition.OffLimits, d7.Action);
    }

    [Fact]
    public void AdvisoryService_ArmouryChest_AdvisesArmoireGlamourDresserAndGrayNonGlamDesynthOrNpcSale()
    {
        var now = DateTimeOffset.UtcNow;
        const string armouryId = "player:armoury";

        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Dungeon Coat", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 90, ItemLevel = 660, Rarity = 2, VendorSellPrice = 400, DesynthLevel = 660, IsUntradable = true },
            [2] = new() { ItemId = 2, Name = "Event Coat", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1, ItemLevel = 1, Rarity = 1, IsArmoireEligible = true, IsUntradable = true },
            [3] = new() { ItemId = 3, Name = "Glamour Coat", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1, ItemLevel = 1, Rarity = 1, VendorSellPrice = 10, DesynthLevel = 1 },
            [4] = new() { ItemId = 4, Name = "Iron Haubergeon", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 30, ItemLevel = 30, Rarity = 1, VendorSellPrice = 150, DesynthLevel = 30, IsUntradable = true },
            [5] = new() { ItemId = 5, Name = "Vendor-Only Tunic", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 20, ItemLevel = 20, Rarity = 1, VendorSellPrice = 80, DesynthLevel = 0, IsUntradable = true },
        });

        var stacks = new List<ItemStack>
        {
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 0, 1, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 1, 2, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 2, 3, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 3, 4, now),
            MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 4, 5, now),
        };

        var state = MakeState(now, [
            MakeContainer(armouryId, "Armoury Chest", ContainerType.ArmouryChest, SlotLinearMapper.ArmouryTotalSlots, now, stacks),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [], retainerId: 1),
        ]);

        var rules = new RuleSettings();
        var decisions = _dispositionService.EvaluateInventory(
            state, metadata, new Dictionary<uint, MarketPriceEvaluation>(), null, new Dictionary<uint, UserItemOverride>(), rules);
        var layout = new LayoutOptimizationService().GenerateLayout(
            state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);
        var plan = new ReorganizationPlan { Layout = layout, MoveGraph = new MoveGraph(), Validation = new PlanValidationResult() };

        var advisories = new AdvisoryService().GenerateAdvisories(
            state, metadata, new Dictionary<uint, MarketPriceEvaluation>(), decisions, null,
            new AdvisoryContext { Plan = plan, PlanningSettings = new PlanningSettings(), Rules = rules });

        // Never suggest relocating Armoury Chest items to retainers or bags.
        Assert.DoesNotContain(advisories, a => a.Category == AdvisoryCategory.Relocation && a.ContainerId == armouryId);

        // Armoire-eligible -> Armoire
        Assert.Contains(advisories, a => a.ItemId == 2 && a.Category == AdvisoryCategory.Armoire && a.DestinationContainerName == "Armoire");

        // Lv 1 cosmetic glamour -> Glamour Dresser
        Assert.Contains(advisories, a => a.ItemId == 3 && a.Category == AdvisoryCategory.GlamourDresser && a.DestinationContainerName == "Glamour Dresser");

        // Gray non-glam (IL > 1) with desynth -> Desynthesis ("Desynth or Sell"), NOT Glamour Dresser
        Assert.Contains(advisories, a => a.ItemId == 4 && a.Category == AdvisoryCategory.Desynthesis && a.SuggestedAction == "Desynth or Sell");
        Assert.DoesNotContain(advisories, a => a.ItemId == 4 && a.Category == AdvisoryCategory.GlamourDresser);

        // Gray non-glam (IL > 1) without desynth -> NPC Sale ("Sell"), NOT Glamour Dresser
        Assert.Contains(advisories, a => a.ItemId == 5 && a.Category == AdvisoryCategory.NpcSale && a.SuggestedAction == "Sell");
        Assert.DoesNotContain(advisories, a => a.ItemId == 5 && a.Category == AdvisoryCategory.GlamourDresser);

        // Normal green gear -> no desynth or NPC sale advisory
        Assert.DoesNotContain(advisories, a => a.ItemId == 1 && a.Category is AdvisoryCategory.Desynthesis or AdvisoryCategory.NpcSale or AdvisoryCategory.GlamourDresser);
    }

    [Fact]
    public void PlannerWizard_NeverMovesUnlockedArmouryChestItemsToRetainersOrBags()
    {
        var now = DateTimeOffset.UtcNow;
        const string armouryId = "player:armoury";

        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Leveling Sword", UiCategoryName = "Gladiator's Arm", IsEquippable = true, EquipLevel = 70, ItemLevel = 390, Rarity = 2 },
            [11] = new() { ItemId = 11, Name = "Glamour Top", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1, ItemLevel = 1, Rarity = 1 },
            [12] = new() { ItemId = 12, Name = "Glamour Top", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1, ItemLevel = 1, Rarity = 1 },
            [13] = new() { ItemId = 13, Name = "Retainer Spare Helm", UiCategoryName = "Head", IsEquippable = true, EquipLevel = 80, ItemLevel = 500, Rarity = 2 },
        });

        var swordKey = OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryMainHandKey, 0);
        var glamKey = OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryBodyKey, 0);

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, [
                new ItemStack { ContainerId = "player:inventory", SubContainerKey = "Inventory1", SlotIndex = 0, ItemId = 12, Quantity = 1, CapturedAtUtc = now, IdentityKey = "gear:12:0" },
            ]),
            MakeContainer(armouryId, "Armoury Chest", ContainerType.ArmouryChest, SlotLinearMapper.ArmouryTotalSlots, now, [
                MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryMainHandKey, 0, 10, now),
                MakeArmouryStack(armouryId, SlotLinearMapper.ArmouryBodyKey, 0, 11, now),
            ]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, now, [], retainerId: 2),
            MakeContainer("retainer:3", "Retainer 3", ContainerType.Retainer, 175, now, [
                new ItemStack { ContainerId = "retainer:3", SubContainerKey = "RetainerPage1", SlotIndex = 0, ItemId = 13, Quantity = 1, CapturedAtUtc = now, IdentityKey = "gear:13:0" },
            ], retainerId: 3),
        ]);

        var groups = new Dictionary<string, HashSet<StorageGroup>>(StringComparer.Ordinal)
        {
            ["retainer:1"] = [StorageGroup.GearAndGlamour],
        };

        var organize = PlannerWizard.Suggest(
            state, metadata, new PlanningSettings(), new Dictionary<string, DispositionDecision>(),
            new Dictionary<string, StackLayoutOverride>(), PlannerWizardGoal.Organize, groups);
        Assert.Equal(armouryId, organize.Destinations[swordKey]);
        Assert.Equal(armouryId, organize.Destinations[glamKey]);

        var reduce = PlannerWizard.Suggest(
            state, metadata, new PlanningSettings(), new Dictionary<string, DispositionDecision>(),
            new Dictionary<string, StackLayoutOverride>(), PlannerWizardGoal.ReduceRetainers, groups,
            reduceOptions: new ReduceRetainersOptions(RetainersToKeep: 2));
        Assert.Equal(armouryId, reduce.Destinations[swordKey]);
        Assert.Equal(armouryId, reduce.Destinations[glamKey]);
    }

    private static CharacterInventoryState MakeState(DateTimeOffset now, List<ContainerStateEntry> containers) => new()
    {
        CharacterContentId = 1,
        CharacterName = "WoL",
        HomeWorld = "Test",
        EvaluatedAtUtc = now,
        Containers = containers,
    };

    private static ContainerStateEntry MakeContainer(
        string id,
        string name,
        ContainerType type,
        int capacity,
        DateTimeOffset now,
        List<ItemStack> items,
        ulong? retainerId = null) => new()
    {
        Freshness = SnapshotFreshness.Fresh,
        Snapshot = new ContainerSnapshot
        {
            ContainerId = id,
            DisplayName = name,
            Type = type,
            Capacity = capacity,
            IsAvailable = true,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive,
            RetainerId = retainerId,
            CapturedAtUtc = now,
            IsLiveCapture = true,
            Items = items,
        },
    };

    private static ItemStack MakeArmouryStack(string armouryId, string subKey, int slot, uint itemId, DateTimeOffset now) => new()
    {
        ContainerId = armouryId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = 1,
        CapturedAtUtc = now,
        IdentityKey = $"gear:{itemId}:{slot}",
    };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
