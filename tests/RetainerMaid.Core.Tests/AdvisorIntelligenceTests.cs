using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class AdvisorIntelligenceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public AdvisorIntelligenceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-advisor-{Guid.NewGuid():N}.db");
        _repository = new SqliteSnapshotRepository(_dbPath);
        _repository.Initialize();
    }

    public void Dispose()
    {
        _repository.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _dbPath + suffix;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void StorageGroupResolver_MapsSemanticGroupsAndHonoursOverrides()
    {
        Assert.Equal(StorageGroup.Materia, StorageGroupResolver.Resolve(1, "Savage Aim Materia", "Materia", false));
        Assert.Equal(StorageGroup.BattleTotems, StorageGroupResolver.Resolve(2, "Raid Totem", "Miscellany", false));
        Assert.Equal(StorageGroup.GearAndGlamour, StorageGroupResolver.Resolve(3, "Iron Helm", "Head", true));
        Assert.Equal(StorageGroup.FieldOperations, StorageGroupResolver.Resolve(4, "Elemental Helm of Fending", "Head", true));
        Assert.Equal(StorageGroup.Housing, StorageGroupResolver.Resolve(5, "Wooden Chair", "Housing", false));
        Assert.Equal(StorageGroup.Consumables, StorageGroupResolver.Resolve(6, "Raid Potion", "Medicine", false));

        var settings = new StorageGroupSettings
        {
            ItemOverrides = { [99] = StorageGroup.RelicMaterials },
        };
        Assert.Equal(StorageGroup.RelicMaterials, StorageGroupResolver.Resolve(99, "Unknown Thing", "Miscellany", false, settings));

        Assert.Equal("Battle Totems", StorageGroupResolver.DisplayName(StorageGroup.BattleTotems));
        Assert.Equal("Materia", StorageGroupResolver.DisplayName(StorageGroup.Materia));
        Assert.Equal("Crafting Metals", StorageGroupResolver.DisplayName(StorageGroup.CraftingMetals));
        Assert.Equal("Lumber", StorageGroupResolver.DisplayName(StorageGroup.Lumber));
        Assert.Equal("Cloth & Leather", StorageGroupResolver.DisplayName(StorageGroup.ClothAndLeather));
        Assert.Equal("Reagents", StorageGroupResolver.DisplayName(StorageGroup.Reagents));
        Assert.Equal("Ingredients", StorageGroupResolver.DisplayName(StorageGroup.Ingredients));
        Assert.Equal("Housing & Furniture", StorageGroupResolver.DisplayName(StorageGroup.Housing));
        Assert.Equal("Gear & Glamour", StorageGroupResolver.DisplayName(StorageGroup.GearAndGlamour));
        Assert.Equal("Relic Materials", StorageGroupResolver.DisplayName(StorageGroup.RelicMaterials));
        Assert.Equal("Field Operation Materials", StorageGroupResolver.DisplayName(StorageGroup.FieldOperations));
        Assert.Equal("Seasonal Items", StorageGroupResolver.DisplayName(StorageGroup.Seasonal));
        Assert.Equal("Market Staging", StorageGroupResolver.DisplayName(StorageGroup.MarketStaging));
        Assert.Equal("Consumables", StorageGroupResolver.DisplayName(StorageGroup.Consumables));
        Assert.Equal("Miscellaneous", StorageGroupResolver.DisplayName(StorageGroup.Miscellaneous));
    }

    [Fact]
    public void StorageGroupResolver_BuiltInCatalogPrecedesLuminaCategoryMappings()
    {
        var settings = new StorageGroupSettings
        {
            ItemOverrides = { [300] = StorageGroup.Consumables },
            UiCategoryMappings =
            {
                ["Materia"] = StorageGroup.CraftingMetals,
                ["Fishing"] = StorageGroup.Ingredients,
            },
            SearchCategoryMappings =
            {
                ["Furnishing"] = StorageGroup.Materia,
                ["Special"] = StorageGroup.Seasonal,
            },
        };

        // Explicit ItemId override always wins.
        Assert.Equal(
            StorageGroup.Consumables,
            StorageGroupResolver.Resolve(300, "Savage Aim Materia", "Materia", false, settings, "Materia"));

        // Verified built-in rules win over user Lumina mappings.
        Assert.Equal(
            StorageGroup.Materia,
            StorageGroupResolver.Resolve(301, "Savage Aim Materia", "Materia", false, settings, "Materia"));
        Assert.Equal(
            StorageGroup.Housing,
            StorageGroupResolver.Resolve(302, "Wooden Chair", "Furnishing", false, settings, "Furnishing"));

        // Lumina UI/search mappings apply only after the built-in catalog.
        Assert.Equal(
            StorageGroup.Ingredients,
            StorageGroupResolver.Resolve(303, "Raw Fish", "Fishing", false, settings, "Fishing"));
        Assert.Equal(
            StorageGroup.Seasonal,
            StorageGroupResolver.Resolve(304, "Mystery Item", "Miscellany", false, settings, "Special"));
        Assert.Equal(
            StorageGroup.Miscellaneous,
            StorageGroupResolver.Resolve(305, "Mystery Item", "Miscellany", false, settings, "Unmapped"));
    }

    [Fact]
    public void ProtectionCatalog_ProtectsSpecialAccessoriesAndFieldOperationGear_WithoutInventingIds()
    {
        var settings = new ProtectedItemSettings();
        var cassie = new ItemMetadata { ItemId = 10, Name = "Cassie's Earrings", IsEquippable = true };
        var ring = new ItemMetadata { ItemId = 11, Name = "Neophyte Ring", IsEquippable = true };
        var bozjan = new ItemMetadata { ItemId = 12, Name = "Augmented Law's Order Helm", IsEquippable = true };
        var normal = new ItemMetadata { ItemId = 13, Name = "Iron Earrings", IsEquippable = true };
        var preOrder = new ItemMetadata { ItemId = 14, Name = "Menphina's Earrings", IsEquippable = true };
        var occult = new ItemMetadata { ItemId = 15, Name = "Occult Crescent Coat", IsEquippable = true };

        Assert.Equal(ProtectionKind.SpecialAccessory, ProtectionCatalog.Evaluate(10, cassie, settings));
        Assert.Equal(ProtectionKind.SpecialAccessory, ProtectionCatalog.Evaluate(11, ring, settings));
        Assert.Equal(ProtectionKind.FieldOperationEquipment, ProtectionCatalog.Evaluate(12, bozjan, settings));
        Assert.Equal(ProtectionKind.None, ProtectionCatalog.Evaluate(13, normal, settings));
        Assert.Equal(ProtectionKind.SpecialAccessory, ProtectionCatalog.Evaluate(14, preOrder, settings));
        Assert.Equal(ProtectionKind.FieldOperationEquipment, ProtectionCatalog.Evaluate(15, occult, settings));

        var user = new ProtectedItemSettings { UserProtectedItemIds = { 13 } };
        Assert.Equal(ProtectionKind.UserProtected, ProtectionCatalog.Evaluate(13, normal, user));
    }

    [Fact]
    public void DestructionSafety_UnknownOwnershipDoesNotLock_AllowsStoredCopy_AndKeepsHardReacquisitionRules()
    {
        var safety = new DestructiveActionSafetyService();
        var rules = new RuleSettings();
        var container = MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, DateTimeOffset.UtcNow, []).Snapshot;
        var item = MakeStack("player:inventory", "Inventory1", 0, 50, 1, DateTimeOffset.UtcNow);
        var meta = new ItemMetadata { ItemId = 50, Name = "Old Earrings", IsEquippable = true, EquipLevel = 90, IsArmoireEligible = true, VendorSellPrice = 10 };

        // Missing ownership evidence does not prevent review of an Armoire-eligible item.
        var unknown = safety.Evaluate(DestructiveActionKind.NpcSale, item, container, meta, null, null, null, rules);
        Assert.True(unknown.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.SafeCandidateForReview, unknown.Status);

        // Confirmed stored copy in Glamour Dresser -> allowed for further review.
        var storedOwnership = new OwnershipAssessment
        {
            ItemId = 50,
            IdentityKey = "stack:50:0",
            OverallStatus = OwnershipStatus.Owned,
            HighestConfidence = OwnershipConfidence.Verified,
            Flags = OwnershipFlags.AlreadyOwned,
            Evidences = [new OwnershipEvidence(OwnershipSource.Armoire, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Stored.")],
        };
        var stored = safety.Evaluate(DestructiveActionKind.NpcSale, item, container, meta, storedOwnership, null, null, rules);
        Assert.True(stored.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.StoredCopyConfirmed, stored.Status);

        // Confirmed not stored, unknown reacquisition stays available for review.
        var notStoredOwnership = new OwnershipAssessment
        {
            ItemId = 50,
            IdentityKey = "stack:50:0",
            OverallStatus = OwnershipStatus.NotOwned,
            HighestConfidence = OwnershipConfidence.Verified,
            Flags = OwnershipFlags.None,
            Evidences = [new OwnershipEvidence(OwnershipSource.Armoire, OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Not stored.")],
        };
        var notEasy = safety.Evaluate(DestructiveActionKind.NpcSale, item, container, meta, notStoredOwnership, null, null, rules);
        Assert.True(notEasy.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.SafeCandidateForReview, notEasy.Status);

        // Verified repeatable vendor acquisition -> allowed.
        rules.Reacquisition.VerifiedEasyItemIds.Add(50);
        var easy = safety.Evaluate(DestructiveActionKind.NpcSale, item, container, meta, notStoredOwnership, null, null, rules);
        Assert.True(easy.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.ReacquisitionVerified, easy.Status);

        // Dungeon drop family is never treated as easy.
        var dungeonMeta = new ItemMetadata { ItemId = 51, Name = "Dungeon Raid Earrings", IsEquippable = true, VendorSellPrice = 10 };
        rules.Reacquisition.NotEasyItemIds.Add(51);
        var dungeonItem = MakeStack("player:inventory", "Inventory1", 1, 51, 1, DateTimeOffset.UtcNow);
        var dungeon = safety.Evaluate(DestructiveActionKind.NpcSale, dungeonItem, container, dungeonMeta, notStoredOwnership, null, null, rules);
        Assert.False(dungeon.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.RequiresManualReview, dungeon.Status);
    }

    [Fact]
    public void DestructionSafety_CachedOrUnknownOwnershipDoesNotLock()
    {
        var safety = new DestructiveActionSafetyService();
        var rules = new RuleSettings();
        var container = MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, DateTimeOffset.UtcNow, []).Snapshot;
        var item = MakeStack("player:inventory", "Inventory1", 0, 55, 1, DateTimeOffset.UtcNow);
        var meta = new ItemMetadata { ItemId = 55, Name = "Old Helm", IsEquippable = true, EquipLevel = 90, IsArmoireEligible = true, VendorSellPrice = 10 };

        var cached = new OwnershipAssessment
        {
            ItemId = 55,
            IdentityKey = "stack:55:0",
            OverallStatus = OwnershipStatus.NotOwned,
            HighestConfidence = OwnershipConfidence.Cached,
            Flags = OwnershipFlags.None,
            Evidences = [new OwnershipEvidence(OwnershipSource.Armoire, OwnershipStatus.NotOwned, OwnershipConfidence.Cached, "Cached scan.")],
        };
        var stale = safety.Evaluate(DestructiveActionKind.NpcSale, item, container, meta, cached, null, null, rules);
        Assert.True(stale.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.SafeCandidateForReview, stale.Status);

        var cachedStored = new OwnershipAssessment
        {
            ItemId = 55,
            IdentityKey = "stack:55:0",
            OverallStatus = OwnershipStatus.Owned,
            HighestConfidence = OwnershipConfidence.Verified,
            Flags = OwnershipFlags.AlreadyOwned,
            Evidences = [new OwnershipEvidence(OwnershipSource.Armoire, OwnershipStatus.Owned, OwnershipConfidence.Cached, "Cached stored copy.")],
        };
        var unverifiedCopy = safety.Evaluate(DestructiveActionKind.NpcSale, item, container, meta, cachedStored, null, null, rules);
        Assert.True(unverifiedCopy.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.StoredCopyConfirmed, unverifiedCopy.Status);
    }

    [Fact]
    public void DestructionSafety_GlamourDresserEvidenceIsAdvisoryOnly()
    {
        var safety = new DestructiveActionSafetyService();
        var rules = new RuleSettings();
        rules.Reacquisition.VerifiedEasyItemIds.Add(56);
        var container = MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, DateTimeOffset.UtcNow, []).Snapshot;
        var item = MakeStack("player:inventory", "Inventory1", 0, 56, 1, DateTimeOffset.UtcNow);
        var meta = new ItemMetadata { ItemId = 56, Name = "Level 90 Coat", IsEquippable = true, EquipLevel = 90, VendorSellPrice = 10 };
        var ownership = new OwnershipAssessment
        {
            ItemId = 56,
            IdentityKey = "stack:56:0",
            OverallStatus = OwnershipStatus.Unknown,
            HighestConfidence = OwnershipConfidence.Unverified,
            Flags = OwnershipFlags.None,
            Evidences = [new OwnershipEvidence(OwnershipSource.GlamourDresser, OwnershipStatus.Unknown, OwnershipConfidence.Unverified, "Dresser scan unavailable.")],
        };

        var result = safety.Evaluate(DestructiveActionKind.NpcSale, item, container, meta, ownership, null, null, rules);

        Assert.True(result.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.ReacquisitionVerified, result.Status);
    }

    [Fact]
    public void DestructionSafety_ProtectsGearsetSpecialAccessoryFieldOperation_AndDefersGcAndDesynth()
    {
        var safety = new DestructiveActionSafetyService();
        var rules = new RuleSettings();
        var container = MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, DateTimeOffset.UtcNow, []).Snapshot;
        var item = MakeStack("player:inventory", "Inventory1", 0, 60, 1, DateTimeOffset.UtcNow);

        var gearsetOwned = new OwnershipAssessment
        {
            ItemId = 60,
            IdentityKey = "stack:60:0",
            OverallStatus = OwnershipStatus.Owned,
            HighestConfidence = OwnershipConfidence.Verified,
            Flags = OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned,
            Evidences = [new OwnershipEvidence(OwnershipSource.Gearset, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Gearset.")],
        };
        var gearset = safety.Evaluate(
            DestructiveActionKind.NpcSale, item, container,
            new ItemMetadata { ItemId = 60, Name = "Iron Helm", IsEquippable = true, VendorSellPrice = 10 },
            gearsetOwned, null, null, rules);
        Assert.False(gearset.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.Protected, gearset.Status);

        var special = safety.Evaluate(
            DestructiveActionKind.NpcSale, item, container,
            new ItemMetadata { ItemId = 60, Name = "Cassie's Earrings", IsEquippable = true, VendorSellPrice = 10 },
            null, null, null, rules);
        Assert.False(special.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.Protected, special.Status);

        var fieldOp = safety.Evaluate(
            DestructiveActionKind.NpcSale, item, container,
            new ItemMetadata { ItemId = 60, Name = "Bozjan Earring", IsEquippable = true, VendorSellPrice = 10 },
            null, null, null, rules);
        Assert.False(fieldOp.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.Protected, fieldOp.Status);

        var gc = safety.Evaluate(
            DestructiveActionKind.GrandCompanyExpertDelivery, item, container,
            new ItemMetadata { ItemId = 60, Name = "Iron Helm", IsEquippable = true, VendorSellPrice = 10, Rarity = 3 },
            null, null, null, rules);
        Assert.False(gc.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.UnsupportedAction, gc.Status);

        var desynth = safety.Evaluate(
            DestructiveActionKind.Desynthesis, item, container,
            new ItemMetadata { ItemId = 60, Name = "Iron Helm", IsEquippable = true, DesynthLevel = 500 },
            null, null, null, rules);
        Assert.False(desynth.IsAllowed);
        Assert.Equal(DestructiveSafetyStatus.UnsupportedAction, desynth.Status);
    }

    [Fact]
    public void AdvisoryAggregation_GroupsRelocationsByDestinationAndStorageGroup_WithAccurateCountsAndSlots()
    {
        var now = DateTimeOffset.UtcNow;
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Savage Aim Materia", UiCategoryName = "Materia", StackSize = 999 },
            [11] = new() { ItemId = 11, Name = "Heavens' Eye Materia", UiCategoryName = "Materia", StackSize = 999 },
            [12] = new() { ItemId = 12, Name = "Oak Log", UiCategoryName = "Lumber", StackSize = 999 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 10, 20, now),
                MakeStack("player:inventory", "Inventory1", 1, 11, 30, now),
                MakeStack("player:inventory", "Inventory1", 2, 12, 40, now),
            ]),
            MakeContainer("retainer:1", "Retainer 03", ContainerType.Retainer, 175, true, now, [], retainerId: 1),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(10, ItemDisposition.MoveToFreeRetainer),
            ["player:inventory|Inventory1|1"] = MakeDecision(11, ItemDisposition.MoveToFreeRetainer),
            ["player:inventory|Inventory1|2"] = MakeDecision(12, ItemDisposition.MoveToFreeRetainer),
        };
        var settings = new PlanningSettings();
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Materia",
            Tier = StorageTier.Tier1_FreeRetainer,
            Priority = 10,
            MaxUtilization = 1.0,
            MaxCategoryShare = 1.0,
            PreferredStorageGroups = [StorageGroup.Materia],
        };

        var layout = new LayoutOptimizationService().GenerateLayout(
            state, meta, dispositions, new Dictionary<uint, UserItemOverride>(), settings, now);
        var plan = new ReorganizationPlan
        {
            Layout = layout,
            MoveGraph = new MoveGraph(),
            Validation = new PlanValidationResult(),
        };

        var advisories = new AdvisoryService().GenerateAdvisories(
            state, meta, new Dictionary<uint, MarketPriceEvaluation>(), dispositions, ownership: null,
            new AdvisoryContext { Plan = plan, PlanningSettings = settings, StorageGroups = settings.StorageGroups });

        var relocations = advisories.Where(a => a.Category == AdvisoryCategory.Relocation).ToList();
        Assert.Equal(3, relocations.Count);
        Assert.All(relocations, r => Assert.Equal("retainer:1", r.DestinationContainerId));
        Assert.All(relocations, r => Assert.Equal("Relocate", r.SuggestedAction));

        var groups = new AdvisoryAggregationService().Aggregate(advisories);
        var materia = groups.Single(g => g.Category == AdvisoryCategory.Relocation && g.StorageGroup == StorageGroup.Materia);
        var lumber = groups.Single(g => g.Category == AdvisoryCategory.Relocation && g.StorageGroup == StorageGroup.Lumber);

        // Unrelated storage groups are never combined.
        Assert.Equal(2, materia.StackCount);
        Assert.Equal(50, materia.TotalQuantity);
        Assert.Equal(2, materia.PlayerInventorySlotsFreed);
        Assert.Equal(2, materia.SlotsConsumedAtDestination);
        Assert.Equal(1, lumber.StackCount);
        Assert.Equal(40, lumber.TotalQuantity);
        Assert.Contains("Materia", materia.SuggestedDestination);

        // Card-facing data keeps the horizontal item/source/destination references exact.
        Assert.Equal(2, materia.AffectedStacks.Count);
        Assert.All(materia.AffectedStacks, stack =>
        {
            Assert.False(string.IsNullOrWhiteSpace(stack.ItemName));
            Assert.False(string.IsNullOrWhiteSpace(stack.SourceContainerName));
            Assert.False(string.IsNullOrWhiteSpace(stack.DestinationContainerName));
            Assert.True(SlotKeyReference.TryParse(stack.SlotKey, out _));
        });
        Assert.Equal(
            new[] { "player:inventory|Inventory1|0", "player:inventory|Inventory1|1" },
            materia.AffectedStacks.Select(s => s.SlotKey).OrderBy(k => k, StringComparer.Ordinal).ToArray());
    }

    [Fact]
    public void AdvisoryAggregation_ConsolidationCountsEveryStackAndRealSlotsFreed()
    {
        var now = DateTimeOffset.UtcNow;
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [20] = new() { ItemId = 20, Name = "Battle Totem", UiCategoryName = "Miscellany", StackSize = 99 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 20, 30, now, "stack:20:0"),
                MakeStack("player:inventory", "Inventory1", 1, 20, 30, now, "stack:20:0"),
            ]),
            MakeContainer("retainer:1", "Retainer 01", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 20, 30, now, "stack:20:0"),
            ], retainerId: 1),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(20, ItemDisposition.Consolidate),
            ["player:inventory|Inventory1|1"] = MakeDecision(20, ItemDisposition.Consolidate),
            ["retainer:1|RetainerPage1|0"] = MakeDecision(20, ItemDisposition.MoveToFreeRetainer),
        };
        var settings = new PlanningSettings();
        var layout = new LayoutOptimizationService().GenerateLayout(
            state, meta, dispositions, new Dictionary<uint, UserItemOverride>(), settings, now);
        var plan = new ReorganizationPlan
        {
            Layout = layout,
            MoveGraph = new MoveGraph(),
            Validation = new PlanValidationResult(),
        };

        var advisories = new AdvisoryService().GenerateAdvisories(
            state, meta, new Dictionary<uint, MarketPriceEvaluation>(), dispositions, ownership: null,
            new AdvisoryContext { Plan = plan, PlanningSettings = settings, StorageGroups = settings.StorageGroups });

        var consolidation = advisories.Single(a => a.Category == AdvisoryCategory.Consolidation);
        // 3 stacks x 30 = 90 total, max stack 99 -> 1 slot remains, 2 slots freed, every stack listed.
        Assert.Equal(90, consolidation.Quantity);
        Assert.Equal(2, consolidation.SlotsFreed);
        Assert.Equal(3, consolidation.AffectedStacks.Count);
        Assert.Equal("Consolidate", consolidation.SuggestedAction);

        var group = new AdvisoryAggregationService().Aggregate(advisories)
            .Single(g => g.Category == AdvisoryCategory.Consolidation);
        Assert.Equal(90, group.TotalQuantity);
        Assert.Equal(3, group.StackCount);
        Assert.Equal(2, group.SlotsFreed);
    }

    [Fact]
    public void LayoutOptimizer_IsCategoryAware_AndKeepsMateriaOutOfPlayerBag()
    {
        var now = DateTimeOffset.UtcNow;
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [30] = new() { ItemId = 30, Name = "Savage Aim Materia", UiCategoryName = "Materia", StackSize = 999 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 30, 10, now),
            ]),
            MakeContainer("retainer:1", "Retainer 01", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 30, 5, now),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 02", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(30, ItemDisposition.KeepAccessible),
            ["retainer:1|RetainerPage1|0"] = MakeDecision(30, ItemDisposition.MoveToFreeRetainer),
        };
        var settings = new PlanningSettings
        {
            DefaultMaxUtilization = 1.0,
            PlayerInventoryFreeSlotReserve = 0,
        };
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Weapons",
            Tier = StorageTier.Tier1_FreeRetainer,
            Priority = 10,
            MaxUtilization = 1.0,
            MaxCategoryShare = 1.0,
            PreferredStorageGroups = [StorageGroup.GearAndGlamour],
        };
        settings.RetainerRoles["retainer:2"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:2",
            RoleName = "Materia",
            Tier = StorageTier.Tier1_FreeRetainer,
            Priority = 20,
            MaxUtilization = 1.0,
            MaxCategoryShare = 1.0,
            PreferredStorageGroups = [StorageGroup.Materia],
        };

        var layout = new LayoutOptimizationService().GenerateLayout(
            state, meta, dispositions, new Dictionary<uint, UserItemOverride>(), settings, now);

        // Player bag is not allowed for materia; both stacks go to the Materia retainer.
        Assert.All(
            layout.Placements.Where(p => p.OriginalStack.ItemId == 30),
            p => Assert.Equal("retainer:2", p.TargetContainerId));

        // Item already in the wrong-role retainer (same tier) must move to the matching role.
        var fromWrongRole = layout.Placements.Single(p => p.SourceContainerId == "retainer:1");
        Assert.Contains(fromWrongRole.ChangeKind, new[] { PlannedChangeKind.Moved, PlannedChangeKind.Consolidated });
        Assert.Equal("retainer:2", fromWrongRole.TargetContainerId);
    }

    [Fact]
    public void DispositionService_KeepsBagClean_ForFoodAndConsumablesOnly()
    {
        var now = DateTimeOffset.UtcNow;
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [70] = new() { ItemId = 70, Name = "Raid Potion", UiCategoryName = "Medicine", StackSize = 999 },
            [71] = new() { ItemId = 71, Name = "Aetheryte Ticket", UiCategoryName = "Miscellany", StackSize = 999 },
            [72] = new() { ItemId = 72, Name = "Savage Aim Materia", UiCategoryName = "Materia", StackSize = 999 },
            [73] = new() { ItemId = 73, Name = "Unused Iron Helm", UiCategoryName = "Head", IsEquippable = true, StackSize = 1 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 70, 10, now),
                MakeStack("player:inventory", "Inventory1", 1, 71, 5, now),
                MakeStack("player:inventory", "Inventory1", 2, 72, 10, now),
                MakeStack("player:inventory", "Inventory1", 3, 73, 1, now, "inst:73:0"),
            ]),
        ]);

        var dispositions = new DispositionService(new ClassificationService()).EvaluateInventory(
            state, meta, new Dictionary<uint, MarketPriceEvaluation>(), ownership: null,
            new Dictionary<uint, UserItemOverride>(), new RuleSettings());

        Assert.Equal(ItemDisposition.KeepAccessible, dispositions["player:inventory|Inventory1|0"].Action);
        Assert.Equal(ItemDisposition.KeepAccessible, dispositions["player:inventory|Inventory1|1"].Action);
        Assert.NotEqual(ItemDisposition.KeepAccessible, dispositions["player:inventory|Inventory1|2"].Action);
        Assert.Contains(dispositions["player:inventory|Inventory1|2"].Action,
            new[] { ItemDisposition.MoveToFreeRetainer, ItemDisposition.MoveToPaidRetainer });
        Assert.Equal(ItemDisposition.MoveToFreeRetainer, dispositions["player:inventory|Inventory1|3"].Action);
    }

    [Fact]
    public void MaidManagedOrganization_OnlyFillsEmptyRoles_AndNeverOverwritesUserAssignments()
    {
        var now = DateTimeOffset.UtcNow;
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
        ]);

        var settings = new PlanningSettings { OrganizationMode = OrganizationMode.UserDefined };
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "My Materials",
            Tier = StorageTier.Tier1_FreeRetainer,
            Priority = 10,
            PreferredStorageGroups = [StorageGroup.CraftingMetals],
        };
        settings.RetainerRoles["retainer:2"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:2",
            RoleName = "Retainer 2",
            Tier = StorageTier.Tier1_FreeRetainer,
            Priority = 20,
        };

        var service = new MaidManagedOrganizationService();
        Assert.Equal(0, service.ApplyManagedDefaults(state, settings));

        settings.OrganizationMode = OrganizationMode.MaidManaged;
        var changed = service.ApplyManagedDefaults(state, settings);
        Assert.Equal(1, changed);
        Assert.Equal([StorageGroup.CraftingMetals], settings.RetainerRoles["retainer:1"].PreferredStorageGroups);
        Assert.Single(settings.RetainerRoles["retainer:2"].PreferredStorageGroups);
        Assert.NotEmpty(settings.RetainerRoles["retainer:2"].RoleName);
    }

    [Fact]
    public void SlotKeyReference_ParsesExactLocationAndRejectsItemNames()
    {
        Assert.True(SlotKeyReference.TryParse("player:inventory|Inventory1|7", out var target));
        Assert.Equal("player:inventory", target.ContainerId);
        Assert.Equal("Inventory1", target.SubContainerKey);
        Assert.Equal(7, target.SlotIndex);
        Assert.Equal("player:inventory|Inventory1|7", target.ToSlotKey());

        Assert.False(SlotKeyReference.TryParse("Savage Aim Materia", out _));
        Assert.False(SlotKeyReference.TryParse("player:inventory|Inventory1", out _));
        Assert.False(SlotKeyReference.TryParse("player:inventory|Inventory1|not-a-slot", out _));
    }

    [Fact]
    public void PlayerInventoryPolicy_AllowsEssentialsAndCategorySuitableItemsOnly()
    {
        var rules = new RuleSettings();
        var potion = new ItemMetadata { ItemId = 80, Name = "Raid Potion", UiCategoryName = "Medicine" };
        var materia = new ItemMetadata { ItemId = 81, Name = "Savage Aim Materia", UiCategoryName = "Materia" };
        var gear = new ItemMetadata { ItemId = 82, Name = "Unused Helm", UiCategoryName = "Head", IsEquippable = true };

        Assert.True(PlayerInventoryPolicy.IsQuickAccessSuitable(potion, StorageGroup.Consumables, rules));
        Assert.False(PlayerInventoryPolicy.IsQuickAccessSuitable(materia, StorageGroup.Materia, rules));
        Assert.False(PlayerInventoryPolicy.IsQuickAccessSuitable(gear, StorageGroup.GearAndGlamour, rules));

        // An explicit essential override is allowed, but usage frequency alone never is.
        rules.EssentialItemIds.Add(82);
        Assert.True(PlayerInventoryPolicy.IsQuickAccessSuitable(gear, StorageGroup.GearAndGlamour, rules));
        Assert.False(PlayerInventoryPolicy.IsCategoryQuickAccessSuitable(gear, StorageGroup.GearAndGlamour));
    }

    [Fact]
    public void RetainerRoles_PersistPreferredStorageGroupsInSqlite()
    {
        var now = DateTimeOffset.UtcNow;
        var roles = new Dictionary<string, RetainerRoleConfig>(StringComparer.Ordinal)
        {
            ["retainer:1"] = new()
            {
                ContainerId = "retainer:1",
                RoleName = "Materia",
                Tier = StorageTier.Tier1_FreeRetainer,
                Priority = 10,
                PreferredStorageGroups = [StorageGroup.Materia],
                SecondaryStorageGroups = [StorageGroup.Consumables],
            },
        };

        _repository.SaveRetainerRoles(900, roles, now);
        var loaded = _repository.LoadRetainerRoles(900);

        Assert.Equal([StorageGroup.Materia], loaded["retainer:1"].PreferredStorageGroups);
        Assert.Equal([StorageGroup.Consumables], loaded["retainer:1"].SecondaryStorageGroups);
    }

    private static CharacterInventoryState MakeState(DateTimeOffset now, List<ContainerStateEntry> containers) => new()
    {
        CharacterContentId = 42,
        CharacterName = "WoL",
        HomeWorld = "Gilgamesh",
        EvaluatedAtUtc = now,
        Containers = containers,
    };

    private static ContainerStateEntry MakeContainer(
        string id,
        string name,
        ContainerType type,
        int capacity,
        bool available,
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
            IsAvailable = available,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive,
            RetainerId = retainerId,
            CapturedAtUtc = now,
            IsLiveCapture = true,
            Items = items,
        },
    };

    private static ItemStack MakeStack(
        string containerId,
        string subKey,
        int slot,
        uint itemId,
        int qty,
        DateTimeOffset now,
        string? identityKey = null) => new()
    {
        ContainerId = containerId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        CapturedAtUtc = now,
        IdentityKey = identityKey ?? $"stack:{itemId}:0",
    };

    private static DispositionDecision MakeDecision(uint itemId, ItemDisposition action) => new()
    {
        ItemId = itemId,
        IdentityKey = $"stack:{itemId}:0",
        Action = action,
        Reason = "Test",
        Confidence = 1.0f,
        Classification = new ClassificationResult
        {
            ItemId = itemId,
            IdentityKey = $"stack:{itemId}:0",
            Tags = new HashSet<string>(),
            Evaluations = [],
        },
    };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
