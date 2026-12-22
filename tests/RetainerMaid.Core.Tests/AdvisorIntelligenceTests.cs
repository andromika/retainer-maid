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
    public void AdvisoryService_EmitsOnlyActionableCategories_AndAggregatesOneCardPerCategory()
    {
        var now = DateTimeOffset.UtcNow;
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            // 1. Good MB deal in retainer
            [100] = new() { ItemId = 100, Name = "Rare Dye", UiCategoryName = "Dye", StackSize = 999, VendorSellPrice = 10 },
            // 2. Bad MB deal low-qty crafting mat -> routed to Doman Enclave first (low-price trash!)
            [101] = new() { ItemId = 101, Name = "Leftover Ore", UiCategoryName = "Stone", StackSize = 999, VendorSellPrice = 15, IsCraftingIngredient = true },
            // 3. Regular NPC trash (large stack exceeding 10k base Doman cap -> fills Doman cap, overflow goes to Sell to NPC)
            [102] = new() { ItemId = 102, Name = "Old Potion", UiCategoryName = "Medicine", StackSize = 999, VendorSellPrice = 25 },
            // 4. Unregistered Triple Triad card
            [103] = new() { ItemId = 103, Name = "Bahamut Card", UiCategoryName = "Triple Triad Card", ItemActionType = 3357, ItemActionData0 = 77, StackSize = 999 },
            // 5. Already registered Triple Triad card (should NOT be in UnregisteredTripleTriad)
            [104] = new() { ItemId = 104, Name = "Dodo Card", UiCategoryName = "Triple Triad Card", ItemActionType = 3357, ItemActionData0 = 1, StackSize = 999 },
            // 6. Armoire-eligible item NOT in armoire
            [105] = new() { ItemId = 105, Name = "Seasonal Hat", UiCategoryName = "Head", IsEquippable = true, IsArmoireEligible = true, CabinetRowId = 10 },
            // 7. Armoire-eligible item ALREADY in armoire (should NOT be advised)
            [106] = new() { ItemId = 106, Name = "Stored Seasonal Boots", UiCategoryName = "Feet", IsEquippable = true, IsArmoireEligible = true, CabinetRowId = 11 },
            // 8. Trash grey gear (not in gearset) in retainer
            [107] = new() { ItemId = 107, Name = "Iron Cuirass", UiCategoryName = "Body", IsEquippable = true, Rarity = 1, EquipLevel = 30, ItemLevel = 30, DesynthLevel = 30, VendorSellPrice = 120 },
            // 9. Grey gear IN a gearset (must be protected!)
            [108] = new() { ItemId = 108, Name = "Crafting Apron", UiCategoryName = "Body", IsEquippable = true, Rarity = 1, EquipLevel = 50, ItemLevel = 50, DesynthLevel = 50, VendorSellPrice = 120 },
            // 10. Green dungeon gear (not in gearset) -> GC Turn-In
            [109] = new() { ItemId = 109, Name = "Dungeon Gloves", UiCategoryName = "Hands", IsEquippable = true, Rarity = 2, EquipLevel = 90, ItemLevel = 650, IsUntradable = true },
            // 11. Blue raid gear (not in gearset) -> GC Turn-In (same card as #109!)
            [110] = new() { ItemId = 110, Name = "Raid Ring", UiCategoryName = "Ring", IsEquippable = true, Rarity = 3, EquipLevel = 90, ItemLevel = 660, IsUntradable = true },
            // 12. Doman Enclave good deal
            [111] = new() { ItemId = 111, Name = "Allagan Gold Piece", UiCategoryName = "Miscellany", StackSize = 999, VendorSellPrice = 2500 },
            // 13. Duplicate weapon coffer (2 copies across containers)
            [112] = new() { ItemId = 112, Name = "Abyssos Weapon Coffer (IL 635)", UiCategoryName = "Miscellany", StackSize = 1, IsUnique = true },
            // 14. Single weapon coffer (NOT a duplicate)
            [113] = new() { ItemId = 113, Name = "Ascension Head Gear Coffer (IL 660)", UiCategoryName = "Miscellany", StackSize = 1, IsUnique = true },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 101, 4, now),
                MakeStack("player:inventory", "Inventory1", 1, 102, 420, now),
                MakeStack("player:inventory", "Inventory1", 2, 103, 1, now),
                MakeStack("player:inventory", "Inventory1", 3, 104, 1, now),
                MakeStack("player:inventory", "Inventory1", 4, 105, 1, now),
                MakeStack("player:inventory", "Inventory1", 5, 106, 1, now),
                MakeStack("player:inventory", "Inventory1", 6, 109, 1, now),
                MakeStack("player:inventory", "Inventory1", 7, 111, 3, now),
                MakeStack("player:inventory", "Inventory1", 8, 112, 1, now),
                MakeStack("player:inventory", "Inventory1", 9, 113, 1, now),
            ]),
            MakeContainer("retainer:1", "Retainer 01", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 2, now),
                MakeStack("retainer:1", "RetainerPage1", 1, 107, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 2, 108, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 3, 110, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 4, 112, 1, now),
            ], retainerId: 1),
        ]);

        var prices = new Dictionary<uint, MarketPriceEvaluation>
        {
            [100] = new()
            {
                ItemId = 100, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 100,
                    Scope = MarketScope.HomeWorld,
                    ScopeName = "Gilgamesh",
                    MinPriceNq = 50000,
                    AveragePurchasePrice3DaysNq = 50000,
                    LastPurchaseTimeUtc = now.AddDays(-1),
                    RegularSaleVelocity = 15.0,
                    FetchedAtUtc = now,
                },
            },
            [101] = new()
            {
                ItemId = 101, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord { ItemId = 101, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh", MinPriceNq = 12, RegularSaleVelocity = 1.0, FetchedAtUtc = now },
            },
        };

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|1"] = MakeDecision(102, ItemDisposition.PrepareForNpcSale),
        };

        var ownership = new OwnershipAnalysisResult
        {
            GearsetsLoaded = true,
            ArmoireLoaded = true,
            AssessmentsBySlotKey = new Dictionary<string, OwnershipAssessment>
            {
                ["player:inventory|Inventory1|2"] = new()
                {
                    ItemId = 103, IdentityKey = "stack:103:0", OverallStatus = OwnershipStatus.NotOwned,
                    HighestConfidence = OwnershipConfidence.Verified, Flags = OwnershipFlags.None,
                    Evidences = [new OwnershipEvidence(OwnershipSource.UnlockState, OwnershipStatus.NotOwned, OwnershipConfidence.Verified, "Triple Triad Card not unlocked.")],
                },
                ["player:inventory|Inventory1|3"] = new()
                {
                    ItemId = 104, IdentityKey = "stack:104:0", OverallStatus = OwnershipStatus.Owned,
                    HighestConfidence = OwnershipConfidence.Verified, Flags = OwnershipFlags.AlreadyOwned,
                    Evidences = [new OwnershipEvidence(OwnershipSource.UnlockState, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Triple Triad Card unlocked.")],
                },
                ["player:inventory|Inventory1|5"] = new()
                {
                    ItemId = 106, IdentityKey = "stack:106:0", OverallStatus = OwnershipStatus.Owned,
                    HighestConfidence = OwnershipConfidence.Verified, Flags = OwnershipFlags.AlreadyOwned,
                    Evidences = [new OwnershipEvidence(OwnershipSource.Armoire, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Already stored in Armoire.")],
                },
                ["retainer:1|RetainerPage1|2"] = new()
                {
                    ItemId = 108, IdentityKey = "stack:108:0", OverallStatus = OwnershipStatus.Owned,
                    HighestConfidence = OwnershipConfidence.Verified, Flags = OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned,
                    Evidences = [new OwnershipEvidence(OwnershipSource.Gearset, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Member of gearset: CRP.")],
                },
            },
        };

        var advisories = new AdvisoryService().GenerateAdvisories(
            state, meta, prices, dispositions, ownership, new AdvisoryContext { Rules = new RuleSettings() });

        // No redundant Relocation / Consolidation / CalamitySalvager / GlamourDresser / OwnershipReview cards.
        Assert.DoesNotContain(advisories, a => a.Category is
            AdvisoryCategory.Relocation or AdvisoryCategory.Consolidation or AdvisoryCategory.CalamitySalvager
            or AdvisoryCategory.GlamourDresser or AdvisoryCategory.OwnershipReview or AdvisoryCategory.CuratedReview);

        // Protected gearset item (#108), registered TT card (#104), already-in-Armoire (#106), single coffer (#113) are excluded.
        Assert.DoesNotContain(advisories, a => a.ItemId is 104 or 106 or 108 or 113);

        var groups = new AdvisoryAggregationService().Aggregate(advisories);

        // Exactly 1 card per actionable category (8 cards total).
        Assert.Equal(8, groups.Count);
        Assert.Equal(groups.Count, groups.Select(g => g.Category).Distinct().Count());

        var mb = groups.Single(g => g.Category == AdvisoryCategory.MarketBoardDeal);
        Assert.Single(mb.AffectedStacks);
        Assert.Equal(100u, mb.AffectedStacks[0].ItemId);
        Assert.Equal(95000, mb.EstimatedGil);

        var npc = groups.Single(g => g.Category == AdvisoryCategory.NpcSale);
        Assert.Single(npc.AffectedStacks); // Overflow of #102 beyond the 10k base Doman Enclave cap
        Assert.Contains(npc.AffectedStacks, s => s.ItemId == 102);

        var gc = groups.Single(g => g.Category == AdvisoryCategory.GrandCompanyExpertDelivery);
        Assert.Equal(2, gc.StackCount); // green dungeon gear (#109) + undyeable blue raid ring (#110) in ONE card

        var doman = groups.Single(g => g.Category == AdvisoryCategory.DomanEnclave);
        Assert.Equal(20_000, doman.EstimatedGil); // Capped at 20,000g/wk (10,000g base value)
        Assert.Contains(doman.AffectedStacks, s => s.ItemId == 101); // Low-price trash prioritized for Doman Enclave
        Assert.Contains(doman.AffectedStacks, s => s.ItemId == 102);

        var trash = groups.Single(g => g.Category == AdvisoryCategory.Desynthesis);
        Assert.Single(trash.AffectedStacks);
        Assert.Equal(107u, trash.AffectedStacks[0].ItemId);

        var armoire = groups.Single(g => g.Category == AdvisoryCategory.Armoire);
        Assert.Single(armoire.AffectedStacks);
        Assert.Equal(105u, armoire.AffectedStacks[0].ItemId);

        var tt = groups.Single(g => g.Category == AdvisoryCategory.UnregisteredTripleTriad);
        Assert.Single(tt.AffectedStacks);
        Assert.Equal(103u, tt.AffectedStacks[0].ItemId);

        var coffers = groups.Single(g => g.Category == AdvisoryCategory.DuplicateCoffers);
        Assert.Equal(2, coffers.StackCount);
        Assert.All(coffers.AffectedStacks, s => Assert.Equal(112u, s.ItemId));
    }

    [Fact]
    public void AdvisoryService_DomanEnclaveSkipsItemsWorthMoreOnMarketBoard()
    {
        var now = DateTimeOffset.UtcNow;
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [200] = new() { ItemId = 200, Name = "Clear Demimateria III", UiCategoryName = "Miscellany", StackSize = 999, VendorSellPrice = 5000, IsUntradable = false },
        });
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 01", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 200, 2, now),
            ], retainerId: 1),
        ]);
        var prices = new Dictionary<uint, MarketPriceEvaluation>
        {
            // MB net unit price = 25,000 * 0.95 = 23,750g > 2x Doman (10,000g) -> should go to MarketBoardDeal, not DomanEnclave!
            [200] = new()
            {
                ItemId = 200, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 200,
                    Scope = MarketScope.HomeWorld,
                    ScopeName = "Gilgamesh",
                    MinPriceNq = 25000,
                    AveragePurchasePrice3DaysNq = 25000,
                    LastPurchaseTimeUtc = now.AddDays(-1),
                    RegularSaleVelocity = 15.0,
                    FetchedAtUtc = now,
                },
            },
        };

        var advisories = new AdvisoryService().GenerateAdvisories(
            state, meta, prices, new Dictionary<string, DispositionDecision>(), ownership: null);

        Assert.DoesNotContain(advisories, a => a.Category == AdvisoryCategory.DomanEnclave);
        Assert.Contains(advisories, a => a.Category == AdvisoryCategory.MarketBoardDeal && a.ItemId == 200);
    }

    [Fact]
    public void AdvisoryService_MarketBoardDeal_RequiresPurchaseInLast7Days_Uses3DayAverage_AndIgnoresOverblownPrices()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [301] = new() { ItemId = 301, Name = "Overblown Listing Good Item", UiCategoryName = "Dye", StackSize = 999, VendorSellPrice = 10 },
            [302] = new() { ItemId = 302, Name = "Bought 5 Days Ago Item", UiCategoryName = "Dye", StackSize = 999, VendorSellPrice = 10 },
            [303] = new() { ItemId = 303, Name = "Bought 8 Days Ago Item", UiCategoryName = "Dye", StackSize = 999, VendorSellPrice = 10 },
            [304] = new() { ItemId = 304, Name = "Never Bought Item", UiCategoryName = "Dye", StackSize = 999, VendorSellPrice = 10 },
            [305] = new() { ItemId = 305, Name = "Overblown Cheap Item", UiCategoryName = "Dye", StackSize = 999, VendorSellPrice = 10 },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 01", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 301, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 1, 302, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 2, 303, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 3, 304, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 4, 305, 1, now),
            ], retainerId: 1),
        ]);

        var prices = new Dictionary<uint, MarketPriceEvaluation>
        {
            // 301: Listed at 5,000,000g (250x overblown), actual 3-day avg is 20,000g, bought 2d ago -> good deal at ~19,000g net.
            [301] = new()
            {
                ItemId = 301, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 301, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                    MinPriceNq = 5_000_000, CurrentAveragePrice = 20_000, AveragePurchasePrice3DaysNq = 20_000,
                    LastPurchaseTimeUtc = now.AddDays(-2), RegularSaleVelocity = 12.0, FetchedAtUtc = now,
                },
            },
            // 302: Bought 5 days ago (within 7d), no 3-day purchases, average 15,000g -> good deal.
            [302] = new()
            {
                ItemId = 302, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 302, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                    MinPriceNq = 15_000, CurrentAveragePrice = 15_000,
                    LastPurchaseTimeUtc = now.AddDays(-5), RegularSaleVelocity = 12.0, FetchedAtUtc = now,
                },
            },
            // 303: Last bought 8 days ago -> outside 7d window -> NOT a good deal.
            [303] = new()
            {
                ItemId = 303, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 303, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                    MinPriceNq = 50_000, CurrentAveragePrice = 50_000,
                    LastPurchaseTimeUtc = now.AddDays(-8), RegularSaleVelocity = 12.0, FetchedAtUtc = now,
                },
            },
            // 304: Never bought (LastPurchaseTimeUtc null) -> NOT a good deal.
            [304] = new()
            {
                ItemId = 304, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 304, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                    MinPriceNq = 50_000, CurrentAveragePrice = 50_000,
                    LastPurchaseTimeUtc = null, RegularSaleVelocity = 12.0, FetchedAtUtc = now,
                },
            },
            // 305: Listed at 50,000g (500x overblown), actual 3-day avg is 100g -> NOT a good deal (100g < 1,000g min).
            [305] = new()
            {
                ItemId = 305, Reliability = MarketDataReliability.Fresh, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                Record = new MarketPriceRecord
                {
                    ItemId = 305, Scope = MarketScope.HomeWorld, ScopeName = "Gilgamesh",
                    MinPriceNq = 50_000, CurrentAveragePrice = 100, AveragePurchasePrice3DaysNq = 100,
                    LastPurchaseTimeUtc = now.AddDays(-1), RegularSaleVelocity = 15.0, FetchedAtUtc = now,
                },
            },
        };

        var advisories = new AdvisoryService().GenerateAdvisories(
            state, meta, prices, new Dictionary<string, DispositionDecision>(), ownership: null);

        var mbDeals = advisories.Where(a => a.Category == AdvisoryCategory.MarketBoardDeal).ToList();
        Assert.Equal(2, mbDeals.Count);

        var deal301 = Assert.Single(mbDeals, d => d.ItemId == 301);
        Assert.Equal(19_000, deal301.EstimatedGil); // 20,000 * 0.95, NOT 5,000,000 * 0.95

        Assert.Contains(mbDeals, d => d.ItemId == 302);
        Assert.DoesNotContain(mbDeals, d => d.ItemId is 303 or 304 or 305);
    }

    [Fact]
    public void AdvisoryService_DomanEnclave_CapsAt20kWeeklyPayout_PrioritizesLowPriceTrash_AndOverflowsToNpcSale()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [401] = new() { ItemId = 401, Name = "Low Price Junk", UiCategoryName = "Miscellany", StackSize = 999, VendorSellPrice = 100 },
            [402] = new() { ItemId = 402, Name = "Allagan Gold Piece", UiCategoryName = "Miscellany", StackSize = 999, VendorSellPrice = 2500 },
        });

        // Case 1: Low-price trash (2,000g base -> 4,000g Doman) + 5x Allagan Gold Piece (12,500g base).
        // Doman should take all low-price trash (4,000g) + 3x Allagan Gold Pieces (15,000g) = 19,000g (4th would only yield 1,000g <= 2,500g NPC).
        // Excess Allagan Gold Pieces must NOT be dumped to regular NPC Sale.
        var state1 = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 401, 20, now),
                MakeStack("player:inventory", "Inventory1", 1, 402, 5, now),
            ]),
        ]);
        var dispositions1 = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(401, ItemDisposition.PrepareForNpcSale),
        };

        var advisories1 = new AdvisoryService().GenerateAdvisories(
            state1, meta, new Dictionary<uint, MarketPriceEvaluation>(), dispositions1, ownership: null);

        var doman1 = advisories1.Where(a => a.Category == AdvisoryCategory.DomanEnclave).ToList();
        Assert.Equal(2, doman1.Count);
        Assert.Equal(19_000, doman1.Sum(d => d.EstimatedGil));
        Assert.True(doman1.Sum(d => d.EstimatedGil) <= AdvisoryService.DomanEnclaveWeeklyPayoutCapGil);
        Assert.Contains(doman1, d => d.ItemId == 401 && d.Quantity == 20 && d.EstimatedGil == 4_000);
        Assert.Contains(doman1, d => d.ItemId == 402 && d.Quantity == 3 && d.EstimatedGil == 15_000);
        Assert.DoesNotContain(advisories1, a => a.Category == AdvisoryCategory.NpcSale);

        // Case 2: Low-price trash alone exceeds 10,000g base (150 * 100g = 15,000g base).
        // First 100 units (10,000g base -> 20,000g payout) go to Doman Enclave; remaining 50 units (5,000g) overflow to NPC Sale.
        var state2 = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 401, 150, now),
            ]),
        ]);
        var advisories2 = new AdvisoryService().GenerateAdvisories(
            state2, meta, new Dictionary<uint, MarketPriceEvaluation>(), dispositions1, ownership: null);

        var doman2 = Assert.Single(advisories2, a => a.Category == AdvisoryCategory.DomanEnclave);
        Assert.Equal(100, doman2.Quantity);
        Assert.Equal(20_000, doman2.EstimatedGil);

        var npc2 = Assert.Single(advisories2, a => a.Category == AdvisoryCategory.NpcSale);
        Assert.Equal(50, npc2.Quantity);
        Assert.Equal(5_000, npc2.EstimatedGil);
    }

    [Fact]
    public void AdvisoryService_TrashGear_ExcludesGlamourGear_RequiresEquipLevelAndItemLevelAboveOne()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [501] = new() { ItemId = 501, Name = "Lv1 IL1 Glam Coat", UiCategoryName = "Body", IsEquippable = true, Rarity = 1, EquipLevel = 1, ItemLevel = 1, DesynthLevel = 1, VendorSellPrice = 10 },
            [502] = new() { ItemId = 502, Name = "Lv1 IL90 Crafted Glam Coat", UiCategoryName = "Body", IsEquippable = true, Rarity = 1, EquipLevel = 1, ItemLevel = 90, DesynthLevel = 90, VendorSellPrice = 50 },
            [503] = new() { ItemId = 503, Name = "Lv50 IL1 Glam Boots", UiCategoryName = "Feet", IsEquippable = true, Rarity = 1, EquipLevel = 50, ItemLevel = 1, DesynthLevel = 1, VendorSellPrice = 10 },
            [504] = new() { ItemId = 504, Name = "Iron Cuirass", UiCategoryName = "Body", IsEquippable = true, Rarity = 1, EquipLevel = 30, ItemLevel = 30, DesynthLevel = 30, VendorSellPrice = 120 },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 01", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 501, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 1, 502, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 2, 503, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 3, 504, 1, now),
            ], retainerId: 1),
        ]);

        var advisories = new AdvisoryService().GenerateAdvisories(
            state, meta, new Dictionary<uint, MarketPriceEvaluation>(), new Dictionary<string, DispositionDecision>(), ownership: null);

        var trash = advisories.Where(a => a.Category == AdvisoryCategory.Desynthesis).ToList();
        var only = Assert.Single(trash);
        Assert.Equal(504u, only.ItemId);
        Assert.DoesNotContain(trash, a => a.ItemId is 501 or 502 or 503);
    }

    [Fact]
    public void AdvisoryService_GrandCompanyTurnIn_ExcludesDyeableRaidAndGoodItems_AllowsUndyeableNormalRaidGear()
    {
        var now = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var meta = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            // Undyeable normal raid gear (Rarity 3, DyeCount 0) -> OK for GC!
            [601] = new() { ItemId = 601, Name = "Anabaseios Jacket of Aiming", UiCategoryName = "Body", IsEquippable = true, Rarity = 3, EquipLevel = 90, ItemLevel = 640, IsUntradable = true, DyeCount = 0 },
            // Dyeable normal raid / savage gear (Rarity 3, DyeCount 2) -> MUST NOT be offered to GC!
            [602] = new() { ItemId = 602, Name = "Ascension Jacket of Aiming", UiCategoryName = "Body", IsEquippable = true, Rarity = 3, EquipLevel = 90, ItemLevel = 660, IsUntradable = true, DyeCount = 2 },
            // Augmented tomestone accessory (Rarity 3, DyeCount 0, Augmented) -> MUST NOT be offered to GC!
            [603] = new() { ItemId = 603, Name = "Augmented Credendum Earring of Fending", UiCategoryName = "Earrings", IsEquippable = true, Rarity = 3, EquipLevel = 90, ItemLevel = 660, IsUntradable = true, DyeCount = 0 },
            // Ultimate weapon (Rarity 3, DyeCount 0) -> MUST NOT be offered to GC!
            [604] = new() { ItemId = 604, Name = "Ultimate Dreadwyrm Blade", UiCategoryName = "Gladiator's Arm", IsEquippable = true, Rarity = 3, EquipLevel = 70, ItemLevel = 375, IsUntradable = true, DyeCount = 0 },
            // Crafted green gear -> MUST NOT be offered to GC!
            [605] = new() { ItemId = 605, Name = "Archeo Kingdom Cuirass", UiCategoryName = "Body", IsEquippable = true, Rarity = 2, EquipLevel = 100, ItemLevel = 710, IsUntradable = false, IsCraftableResult = true },
            // HQ green gear -> MUST NOT be offered to GC!
            [606] = new() { ItemId = 606, Name = "Diadochos Ring", UiCategoryName = "Ring", IsEquippable = true, Rarity = 2, EquipLevel = 90, ItemLevel = 640, IsUntradable = false },
            // Standard untradable green dungeon gear -> OK for GC!
            [607] = new() { ItemId = 607, Name = "Vanguard Gloves of Fending", UiCategoryName = "Hands", IsEquippable = true, Rarity = 2, EquipLevel = 97, ItemLevel = 672, IsUntradable = true, DyeCount = 1 },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 01", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 601, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 1, 602, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 2, 603, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 3, 604, 1, now),
                MakeStack("retainer:1", "RetainerPage1", 4, 605, 1, now),
                new ItemStack { ContainerId = "retainer:1", SubContainerKey = "RetainerPage1", SlotIndex = 5, ItemId = 606, Quantity = 1, IsHq = true, CapturedAtUtc = now, IdentityKey = "inst:606:5" },
                MakeStack("retainer:1", "RetainerPage1", 6, 607, 1, now),
            ], retainerId: 1),
        ]);

        var advisories = new AdvisoryService().GenerateAdvisories(
            state, meta, new Dictionary<uint, MarketPriceEvaluation>(), new Dictionary<string, DispositionDecision>(), ownership: null,
            new AdvisoryContext { PlanningSettings = new PlanningSettings(), Rules = new RuleSettings() });

        var gc = advisories.Where(a => a.Category == AdvisoryCategory.GrandCompanyExpertDelivery).Select(a => a.ItemId).ToList();
        Assert.Contains(601u, gc);
        Assert.Contains(607u, gc);
        Assert.DoesNotContain(602u, gc);
        Assert.DoesNotContain(603u, gc);
        Assert.DoesNotContain(604u, gc);
        Assert.DoesNotContain(605u, gc);
        Assert.DoesNotContain(606u, gc);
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
