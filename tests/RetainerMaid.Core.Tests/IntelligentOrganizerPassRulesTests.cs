using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class IntelligentOrganizerPassRulesTests
{
    private readonly LayoutOptimizationService _planner = new();

    [Fact]
    public void IntelligentOrganizer_EmitsAllSevenPassesInOrder_BothLiveAndInLayoutResult()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Iron Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, StackSize = 999 },
        });
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [MakeStack("retainer:1", 0, 1)], retainerId: 1),
        ]);

        var liveEvents = new List<OrganizationPassSummary>();
        var layout = _planner.GenerateLayout(
            state,
            metadata,
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<uint, UserItemOverride>(),
            new PlanningSettings(),
            now,
            onPassProgress: liveEvents.Add);

        Assert.Equal(LayoutOptimizationService.TotalOrganizationPasses, layout.Passes.Count);
        Assert.Equal(Enumerable.Range(1, LayoutOptimizationService.TotalOrganizationPasses), layout.Passes.Select(p => p.PassNumber));
        Assert.All(layout.Passes, p => Assert.Equal(OrganizationPassStatus.Completed, p.Status));

        // Each pass emits Running then Completed in realtime
        Assert.Equal(LayoutOptimizationService.TotalOrganizationPasses * 2, liveEvents.Count);
        for (var i = 0; i < LayoutOptimizationService.TotalOrganizationPasses; i++)
        {
            Assert.Equal(i + 1, liveEvents[i * 2].PassNumber);
            Assert.Equal(OrganizationPassStatus.Running, liveEvents[i * 2].Status);
            Assert.Equal(i + 1, liveEvents[(i * 2) + 1].PassNumber);
            Assert.Equal(OrganizationPassStatus.Completed, liveEvents[(i * 2) + 1].Status);
        }
    }

    [Fact]
    public void ExpiredCeremonyInvitations_DefaultsToLastRetainerThenPremiumSaddlebag()
    {
        var targets = CuratedArrangementRules.Targets("expired-invitations", new CuratedArrangementSettings());
        Assert.Equal(CuratedTarget.LastRetainer, targets[0]);
        Assert.Equal(CuratedTarget.PremiumSaddlebag, targets[1]);
    }

    [Fact]
    public void MarketStagingExcludes_AuthenticMogstation_Untradable_Bound_AndMarketProhibitedItems()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Authentic Eastern Cherry Tree", UiCategoryName = "Outdoor Furnishing", StackSize = 1 },
            [11] = new() { ItemId = 11, Name = "Untradable Trophy", UiCategoryName = "Tabletop", IsUntradable = true, StackSize = 1 },
            [12] = new() { ItemId = 12, Name = "Market Prohibited Charm", UiCategoryName = "Miscellany", IsMarketProhibited = true, StackSize = 99 },
            [13] = new() { ItemId = 13, Name = "Bound Glamour Coat", UiCategoryName = "Body", IsEquippable = true, StackSize = 1 },
            [14] = new() { ItemId = 14, Name = "Tradable Market Coat", UiCategoryName = "Body", IsEquippable = true, StackSize = 1 },
        });

        var authenticStack = MakeStack("retainer:1", 0, 10);
        var untradableStack = MakeStack("retainer:1", 1, 11);
        var prohibitedStack = MakeStack("retainer:1", 2, 12);
        var boundStack = MakeStack("retainer:1", 3, 13, spiritbond: 100);
        var tradableStack = MakeStack("retainer:2", 0, 14);

        Assert.False(ItemTradeability.CanSellOnMarket(authenticStack, metadata.GetItemMetadata(10)));
        Assert.False(ItemTradeability.CanSellOnMarket(untradableStack, metadata.GetItemMetadata(11)));
        Assert.False(ItemTradeability.CanSellOnMarket(prohibitedStack, metadata.GetItemMetadata(12)));
        Assert.False(ItemTradeability.CanSellOnMarket(boundStack, metadata.GetItemMetadata(13)));
        Assert.True(ItemTradeability.CanSellOnMarket(tradableStack, metadata.GetItemMetadata(14)));

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Market Retainer", ContainerType.Retainer, 20, now, [
                authenticStack, untradableStack, prohibitedStack, boundStack,
            ], retainerId: 1),
            MakeContainer("retainer:2", "Storage Retainer", ContainerType.Retainer, 20, now, [
                tradableStack,
            ], retainerId: 2),
        ]);

        var settings = new PlanningSettings();
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Market Staging",
            Tier = StorageTier.Tier1_FreeRetainer,
            PreferredStorageGroups = [StorageGroup.MarketStaging],
            PreferredDispositions = [ItemDisposition.PrepareForMarketBoard],
        };

        var decisions = new Dictionary<string, DispositionDecision>
        {
            [OwnershipAssessment.MakeSlotKey("retainer:2", "page0", 0)] = MakeDecision(14, ItemDisposition.PrepareForMarketBoard),
        };

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), settings, now);

        // None of Authentic / Untradable / Market Prohibited / Bound may remain in Market Retainer (retainer:1).
        foreach (var itemId in new uint[] { 10, 11, 12, 13 })
        {
            var placement = layout.Placements.Single(p => p.OriginalStack.ItemId == itemId);
            Assert.Equal("retainer:2", placement.TargetContainerId);
        }

        // Tradable marketable item moves into Market Retainer (retainer:1).
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 14).TargetContainerId);
    }

    [Fact]
    public void FurnitureClusters_SeparateFixturesFromGeneralFurniture_AndBleedGeneralFurnitureBySubCluster()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Oasis Chair", UiCategoryName = "Furnishing" },
            [2] = new() { ItemId = 2, Name = "Garden Pond", UiCategoryName = "Outdoor Furnishing" },
            [3] = new() { ItemId = 3, Name = "Tea Set", UiCategoryName = "Tabletop" },
            [4] = new() { ItemId = 4, Name = "Wall Planter", UiCategoryName = "Wall-mounted" },
            [5] = new() { ItemId = 5, Name = "Riviera Interior Wall", UiCategoryName = "Interior Wall" },
            [6] = new() { ItemId = 6, Name = "Marble Flooring", UiCategoryName = "Flooring" },
        });

        Assert.Equal(HousingSubCluster.Indoor, StorageGroupResolver.ResolveHousingSubCluster(metadata.GetItemMetadata(1)));
        Assert.Equal(HousingSubCluster.Outdoor, StorageGroupResolver.ResolveHousingSubCluster(metadata.GetItemMetadata(2)));
        Assert.Equal(HousingSubCluster.Tabletop, StorageGroupResolver.ResolveHousingSubCluster(metadata.GetItemMetadata(3)));
        Assert.Equal(HousingSubCluster.WallMounted, StorageGroupResolver.ResolveHousingSubCluster(metadata.GetItemMetadata(4)));
        Assert.Equal(HousingSubCluster.Fixtures, StorageGroupResolver.ResolveHousingSubCluster(metadata.GetItemMetadata(5)));
        Assert.Equal(HousingSubCluster.Fixtures, StorageGroupResolver.ResolveHousingSubCluster(metadata.GetItemMetadata(6)));

        // Fixtures stay in retainer:2 separately from general furniture in retainer:1.
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Furniture Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 2),
                MakeStack("retainer:1", 2, 3),
                MakeStack("retainer:1", 3, 4),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Fixtures Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 5),
                MakeStack("retainer:2", 1, 6),
            ], retainerId: 2),
        ]);

        var layout = _planner.GenerateLayout(
            state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 4).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 5).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 6).TargetContainerId);
    }

    [Fact]
    public void WeaponCoffers_NormalRaidExchange_AndSavageBooks_ShareRetainerWithTotems()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Valigarmanda Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [2] = new() { ItemId = 2, Name = "Dark Horse Champion's Weapon Coffer (IL 735)", UiCategoryName = "Miscellany", StackSize = 1 },
            [3] = new() { ItemId = 3, Name = "Holoblade", UiCategoryName = "Miscellany", IsNormalRaidNonDyeableExchange = true, StackSize = 99 },
            [4] = new() { ItemId = 4, Name = "Anabaseios Mythos IV", UiCategoryName = "Miscellany", ExchangesForDyeableGear = true, StackSize = 99 },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 4),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 2),
                MakeStack("retainer:2", 1, 3),
            ], retainerId: 2),
        ]);

        var layout = _planner.GenerateLayout(
            state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        var targets = layout.Placements.Select(p => p.TargetContainerId).Distinct(StringComparer.Ordinal).ToList();
        Assert.Single(targets);
        Assert.Equal("retainer:1", targets[0]);
    }

    [Fact]
    public void AllaganGilPieces_AndDuckBones_HavePriorityEnteringMarketRetainers()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Allagan Platinum Piece", UiCategoryName = "Miscellany", IsMarketProhibited = true, VendorSellPrice = 10000, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Duck Bones", UiCategoryName = "Miscellany", IsMarketProhibited = true, VendorSellPrice = 200, StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Iron Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, StackSize = 999 },
        });

        // Market retainer has effective capacity 2 (3 * 0.95 = 2) -> Allagan Platinum Piece and Duck Bones take priority over Iron Ore.
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Market Retainer", ContainerType.Retainer, 3, now, [], retainerId: 1),
            MakeContainer("retainer:2", "General Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 1),
                MakeStack("retainer:2", 1, 2),
                MakeStack("retainer:2", 2, 3),
            ], retainerId: 2),
        ]);

        var settings = new PlanningSettings();
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Market",
            Tier = StorageTier.Tier1_FreeRetainer,
            PreferredStorageGroups = [StorageGroup.MarketStaging],
            PreferredDispositions = [ItemDisposition.PrepareForMarketBoard],
        };

        var decisions = new Dictionary<string, DispositionDecision>
        {
            [OwnershipAssessment.MakeSlotKey("retainer:2", "page0", 0)] = MakeDecision(1, ItemDisposition.PrepareForNpcSale),
            [OwnershipAssessment.MakeSlotKey("retainer:2", "page0", 1)] = MakeDecision(2, ItemDisposition.PrepareForNpcSale),
            [OwnershipAssessment.MakeSlotKey("retainer:2", "page0", 2)] = MakeDecision(3, ItemDisposition.PrepareForMarketBoard),
        };

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), settings, now);

        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
    }

    [Fact]
    public void FieldOperations_EurekaBozjaOccult_AvoidMarketRetainer_PreferFieldOpsOrCohesiveFamilyHome()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Protean Crystal", UiCategoryName = "Miscellany", StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Concealed Logogram", UiCategoryName = "Miscellany", StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Anemos Crystal", UiCategoryName = "Miscellany", StackSize = 999 },
            [4] = new() { ItemId = 4, Name = "Bozjan Cluster", UiCategoryName = "Miscellany", StackSize = 999 },
            [5] = new() { ItemId = 5, Name = "Forgotten Fragment of Skill", UiCategoryName = "Miscellany", StackSize = 999 },
            [6] = new() { ItemId = 6, Name = "Sanguinite", UiCategoryName = "Miscellany", StackSize = 999 },
            [7] = new() { ItemId = 7, Name = "Soul of the Phantom Knight", UiCategoryName = "Miscellany", StackSize = 1 },
        });

        // No Field Operations retainer configured:
        // - retainer:1 is Market Retainer (must NEVER receive Eureka/Bozja/Occult items)
        // - retainer:2 holds 2 Eureka items -> Logogram from retainer:1 must join Eureka in retainer:2
        // - retainer:3 holds 1 Bozja & 1 Occult item -> matching family items coalesce with them
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Market Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 2), // Concealed Logogram sitting in Market Retainer
                MakeStack("retainer:1", 1, 5), // Bozja fragment sitting in Market Retainer
                MakeStack("retainer:1", 2, 7), // Occult Phantom Job Soul sitting in Market Retainer
            ], retainerId: 1),
            MakeContainer("retainer:2", "Eureka Home", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 1),
                MakeStack("retainer:2", 1, 3),
            ], retainerId: 2),
            MakeContainer("retainer:3", "Bozja & Occult Home", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:3", 0, 4),
                MakeStack("retainer:3", 1, 6),
            ], retainerId: 3),
        ]);

        var settings = new PlanningSettings();
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Market Staging",
            Tier = StorageTier.Tier1_FreeRetainer,
            PreferredStorageGroups = [StorageGroup.MarketStaging],
            PreferredDispositions = [ItemDisposition.PrepareForMarketBoard],
        };

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);

        // None in market retainer
        Assert.DoesNotContain(layout.Placements, p => p.TargetContainerId == "retainer:1");
        // All Eureka and Occult Crescent items consolidate together into the most empty non-market retainer (retainer:2)
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 6).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 7).TargetContainerId);
        // All Bozja together in retainer:3
        Assert.Equal("retainer:3", layout.Placements.Single(p => p.OriginalStack.ItemId == 4).TargetContainerId);
        Assert.Equal("retainer:3", layout.Placements.Single(p => p.OriginalStack.ItemId == 5).TargetContainerId);

        // Now configure retainer:3 as explicit Field Operations retainer -> ALL field ops route to retainer:3!
        settings.Curated.RetainerTargets[CuratedTarget.FieldOperationsRetainer] = "retainer:3";
        var withFieldOps = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);
        Assert.All(withFieldOps.Placements, p => Assert.Equal("retainer:3", p.TargetContainerId));
    }

    [Fact]
    public void CraftingMaterials_OverflowToSecondRetainer_AndFlagLowValuePruningWhenSpaceIsTight()
    {
        var now = DateTimeOffset.UtcNow;
        var metaDict = new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Copper Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, IsUnrestrictedNpcVendorItem = true, VendorSellPrice = 1, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Tin Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, IsNonTimedGatherable = true, GatheringLevel = 10, VendorSellPrice = 2, StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Ra'Kaznar Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, StackSize = 999 },
            [4] = new() { ItemId = 4, Name = "Rare Alloy", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
        };
        var metadata = new DictMetadata(metaDict);

        // Two retainers with capacity 2 each (effective capacity 2 at maxUtil=1.0 -> total 4 slots, 100% full of crafting mats).
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Materials 1", ContainerType.Retainer, 2, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 2),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Materials 2", ContainerType.Retainer, 2, now, [
                MakeStack("retainer:2", 0, 3),
                MakeStack("retainer:2", 1, 4),
            ], retainerId: 2),
        ]);

        var settings = new PlanningSettings { DefaultMaxUtilization = 1.0 };
        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);

        // Overflowed cleanly across both retainers (2 + 2)
        Assert.Equal(2, layout.Placements.Count(p => p.TargetContainerId == "retainer:1"));
        Assert.Equal(2, layout.Placements.Count(p => p.TargetContainerId == "retainer:2"));

        // Tight crafting material space flagged Copper Ore (unrestricted vendor mat) & Tin Ore (low-level gatherable) for pruning,
        // with Copper Ore ordered first as least valuable.
        var copperKey = OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 0);
        var tinKey = OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 1);
        Assert.Equal([copperKey, tinKey], layout.CraftingMaterialPruningCandidateKeys);
        Assert.Contains(layout.Warnings, w => w.Contains("crafting materials", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void HighestItemLevelFood_BringsAllFoodsOfThatSameItemLevelIntoMainInventory()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Moqueca", UiCategoryName = "Meal", ItemLevel = 710, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Mate Cookie", UiCategoryName = "Meal", ItemLevel = 710, StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Roast Chicken", UiCategoryName = "Meal", ItemLevel = 710, StackSize = 999 },
            [4] = new() { ItemId = 4, Name = "Old Raid Food", UiCategoryName = "Meal", ItemLevel = 640, StackSize = 999 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 2),
                MakeStack("retainer:1", 2, 3),
                MakeStack("retainer:1", 3, 4),
            ], retainerId: 1),
        ]);

        var decisions = new Dictionary<string, DispositionDecision>
        {
            [OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 0)] = MakeDecision(1, ItemDisposition.MoveToFreeRetainer),
            [OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 1)] = MakeDecision(2, ItemDisposition.PrepareForNpcSale),
            [OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 2)] = MakeDecision(3, ItemDisposition.Keep),
            [OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 3)] = MakeDecision(4, ItemDisposition.Keep),
        };

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        // All 3 foods of highest IL (710) come to Main Inventory; lower IL (640) stays in retainer.
        Assert.Equal("player:inventory", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("player:inventory", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("player:inventory", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 4).TargetContainerId);
    }

    [Fact]
    public void BicolorVouchers_AndTripleTriadCards_GoToMarketRetainer_OrFollowAllaganPieces()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Allagan Platinum Piece", UiCategoryName = "Miscellany", IsMarketProhibited = true, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Turali Bicolor Gemstone Voucher", UiCategoryName = "Miscellany", StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Bicolor Gemstone Voucher", UiCategoryName = "Miscellany", StackSize = 999 },
            [4] = new() { ItemId = 4, Name = "Y'shtola Card", UiCategoryName = "Triple Triad Card", IsUntradable = true, StackSize = 999 },
        });

        // Case 1: Explicit Market Retainer configured -> all go to retainer:1.
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Market Retainer", ContainerType.Retainer, 20, now, [], retainerId: 1),
            MakeContainer("retainer:2", "Other Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 1),
                MakeStack("retainer:2", 1, 2),
                MakeStack("retainer:2", 2, 3),
                MakeStack("retainer:2", 3, 4),
            ], retainerId: 2),
        ]);

        var settings = new PlanningSettings();
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Market",
            Tier = StorageTier.Tier1_FreeRetainer,
            PreferredStorageGroups = [StorageGroup.MarketStaging],
            PreferredDispositions = [ItemDisposition.PrepareForMarketBoard],
        };

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);
        Assert.All(layout.Placements, p => Assert.Equal("retainer:1", p.TargetContainerId));

        // Case 2: No explicit Market Retainer -> Triple Triad Card follows Allagan Platinum Piece in retainer:2.
        var noMarketState = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 4), // Triple Triad Card starts in retainer:1
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 1), // Allagan Platinum Piece is in retainer:2
            ], retainerId: 2),
        ]);
        var noMarketLayout = _planner.GenerateLayout(noMarketState, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);
        Assert.Equal("retainer:2", noMarketLayout.Placements.Single(p => p.OriginalStack.ItemId == 4).TargetContainerId);
    }

    [Fact]
    public void SaddlebagRestrictions_HousingCraftingTotemsLeaveSaddle_WheelsAndChocoboFoodAllowed()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Oasis Chair", UiCategoryName = "Furnishing", StackSize = 1 },
            [2] = new() { ItemId = 2, Name = "Iron Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Valigarmanda Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [4] = new() { ItemId = 4, Name = "Anabaseios Mythos IV", UiCategoryName = "Miscellany", ExchangesForDyeableGear = true, StackSize = 99 },
            [5] = new() { ItemId = 5, Name = "Grade 3 Wheel of Company Action", UiCategoryName = "Miscellany", StackSize = 1 },
            [6] = new() { ItemId = 6, Name = "Primed Grade 3 Wheel of Industry", UiCategoryName = "Miscellany", StackSize = 1 },
            [7] = new() { ItemId = 7, Name = "Gysahl Greens", UiCategoryName = "Miscellany", StackSize = 999 },
        });

        var state = MakeState(now, [
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, now, [
                MakeStack("player:saddlebag", 0, 1), // Housing in saddle -> must leave
                MakeStack("player:saddlebag", 1, 2), // Ore in saddle -> must leave
                MakeStack("player:saddlebag", 2, 3), // Totem in saddle -> must leave
                MakeStack("player:saddlebag", 3, 4), // Raid book in saddle -> must leave
            ]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 50, now, [
                MakeStack("retainer:1", 0, 5), // Grade 3 wheel -> goes to main saddlebag
                MakeStack("retainer:1", 1, 6), // Primed Grade 3 wheel -> goes to main saddlebag
                MakeStack("retainer:1", 2, 7), // Chocobo food -> can go to saddlebag
            ], retainerId: 1),
        ]);

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        // Housing, Ores/Crafting, Totems, Raid Books leave saddlebag for retainer:1
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 4).TargetContainerId);

        // Grade 3 wheels (including primed) and chocobo food go to main saddlebag
        Assert.Equal("player:saddlebag", layout.Placements.Single(p => p.OriginalStack.ItemId == 5).TargetContainerId);
        Assert.Equal("player:saddlebag", layout.Placements.Single(p => p.OriginalStack.ItemId == 6).TargetContainerId);
        Assert.Equal("player:saddlebag", layout.Placements.Single(p => p.OriginalStack.ItemId == 7).TargetContainerId);
    }

    [Fact]
    public void GearCoffersShareWithTotems_VentureCoffersGroupWithRng_MagickedPrismsAvoidTotems_AtmasJoinEureka()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Valigarmanda Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [2] = new() { ItemId = 2, Name = "Quetzalli Body Gear Coffer (IL 730)", UiCategoryName = "Miscellany", StackSize = 1 },
            [3] = new() { ItemId = 3, Name = "Magicked Prism (Wings)", UiCategoryName = "Miscellany", StackSize = 999 },
            [4] = new() { ItemId = 4, Name = "Venture Coffer", UiCategoryName = "Miscellany", StackSize = 999 },
            [5] = new() { ItemId = 5, Name = "Anemos Lockbox", UiCategoryName = "Miscellany", StackSize = 999 },
            [6] = new() { ItemId = 6, Name = "Protean Crystal", UiCategoryName = "Miscellany", StackSize = 999 },
            [7] = new() { ItemId = 7, Name = "Atma of the Lion", UiCategoryName = "Miscellany", StackSize = 99 },
            [8] = new() { ItemId = 8, Name = "Realgar Demiatma", UiCategoryName = "Miscellany", StackSize = 99 },
        });

        var state = MakeState(now, [
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, now, []),
            MakeContainer("retainer:1", "Totem Retainer", ContainerType.Retainer, 30, now, [
                MakeStack("retainer:1", 0, 1), // Totem
                MakeStack("retainer:1", 1, 3), // Magicked Prism (must move away from totems!)
                MakeStack("retainer:1", 2, 7), // Atma (must join Eureka in retainer:2!)
                MakeStack("retainer:1", 3, 8), // Demiatma (must join Eureka in retainer:2!)
            ], retainerId: 1),
            MakeContainer("retainer:2", "Eureka & Misc Retainer", ContainerType.Retainer, 30, now, [
                MakeStack("retainer:2", 0, 2), // Gear Coffer (must join Totem in retainer:1!)
                MakeStack("retainer:2", 1, 4), // Venture Coffer (must join RNG lockbox in saddlebag!)
                MakeStack("retainer:2", 2, 5), // Anemos Lockbox (RNG)
                MakeStack("retainer:2", 3, 6), // Protean Crystal (Eureka)
            ], retainerId: 2),
        ]);

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        // Gear Coffer joins Totem in retainer:1
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);

        // Magicked Prism avoids retainer:1 (which holds totems/coffers)
        Assert.NotEqual("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);

        // Venture Coffer groups with RNG Lockbox in Saddlebag
        Assert.Equal("player:saddlebag", layout.Placements.Single(p => p.OriginalStack.ItemId == 4).TargetContainerId);
        Assert.Equal("player:saddlebag", layout.Placements.Single(p => p.OriginalStack.ItemId == 5).TargetContainerId);

        // Atmas & Demiatmas join Eureka in retainer:2
        var eurekaTarget = layout.Placements.Single(p => p.OriginalStack.ItemId == 6).TargetContainerId;
        Assert.Equal(eurekaTarget, layout.Placements.Single(p => p.OriginalStack.ItemId == 7).TargetContainerId);
        Assert.Equal(eurekaTarget, layout.Placements.Single(p => p.OriginalStack.ItemId == 8).TargetContainerId);
    }

    [Fact]
    public void RefinementPass_RareDyesEnforcedWithMaxPriority_AndOverflowToMarketStagingWhenSaddleFull()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Jet Black Dye", UiCategoryName = "Dye", Rarity = 2, StackSize = 99 },
            [2] = new() { ItemId = 2, Name = "Pure White Dye", UiCategoryName = "Dye", Rarity = 2, StackSize = 99 },
            [3] = new() { ItemId = 3, Name = "Metallic Gold Dye", UiCategoryName = "Dye", Rarity = 2, StackSize = 99 },
            [4] = new() { ItemId = 4, Name = "Random Trinket", UiCategoryName = "Miscellany", StackSize = 99 },
            [5] = new() { ItemId = 5, Name = "Grade 3 Wheel of Industry", UiCategoryName = "Miscellany", StackSize = 1 },
        });

        // Saddlebag has effective capacity 2 (capacity 2 at maxUtil=1.0):
        // - 1 slot held by a curated Grade 3 Wheel (cannot be evicted)
        // - 1 slot held by a non-curated Random Trinket (MUST be evicted for rare dye!)
        // Result: 1 rare dye evicts Random Trinket and enters Saddlebag; remaining 2 rare dyes overflow to Market Staging (retainer:1).
        var state = MakeState(now, [
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 2, now, [
                MakeStack("player:saddlebag", 0, 5),
                MakeStack("player:saddlebag", 1, 4),
            ]),
            MakeContainer("retainer:1", "Market Staging", ContainerType.Retainer, 20, now, [], retainerId: 1),
            MakeContainer("retainer:2", "General Storage", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 1),
                MakeStack("retainer:2", 1, 2),
                MakeStack("retainer:2", 2, 3),
            ], retainerId: 2),
        ]);

        var settings = new PlanningSettings { DefaultMaxUtilization = 1.0 };
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Market Staging",
            Tier = StorageTier.Tier1_FreeRetainer,
            PreferredStorageGroups = [StorageGroup.MarketStaging],
            PreferredDispositions = [ItemDisposition.PrepareForMarketBoard],
        };

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);

        var rareDyeTargets = layout.Placements
            .Where(p => p.OriginalStack.ItemId is 1 or 2 or 3)
            .Select(p => p.TargetContainerId)
            .ToList();

        Assert.Equal(1, rareDyeTargets.Count(t => t == "player:saddlebag"));
        Assert.Equal(2, rareDyeTargets.Count(t => t == "retainer:1"));
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 4).TargetContainerId);
    }

    [Fact]
    public void RefinementPass_GcNpcAndArmoireItems_MoveToMainInventoryInInventory3Onwards()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Dungeon Coat", UiCategoryName = "Body", IsEquippable = true, Rarity = 2, IsUntradable = true, EquipLevel = 90 },
            [2] = new() { ItemId = 2, Name = "Old Vendor Junk", UiCategoryName = "Miscellany", VendorSellPrice = 100 },
            [3] = new() { ItemId = 3, Name = "Seasonal Hat", UiCategoryName = "Head", IsEquippable = true, IsArmoireEligible = true, EquipLevel = 1 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 1), // Green dungeon gear -> GC turn-in
                MakeStack("retainer:1", 1, 2), // NPC sale
                MakeStack("retainer:1", 2, 3), // Armoire eligible
            ], retainerId: 1),
        ]);

        var decisions = new Dictionary<string, DispositionDecision>
        {
            [OwnershipAssessment.MakeSlotKey("retainer:1", "page0", 1)] = MakeDecision(2, ItemDisposition.PrepareForNpcSale),
        };

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);
        var slots = PlannedSlotLayout.Compute(layout, state, metadata);

        foreach (var itemId in new uint[] { 1, 2, 3 })
        {
            var placement = layout.Placements.Single(p => p.OriginalStack.ItemId == itemId);
            Assert.Equal("player:inventory", placement.TargetContainerId);
            Assert.True(placement.StageInInventory3Plus);
            var linearSlot = slots[PlannedSlotLayout.KeyOf(placement)];
            Assert.True(linearSlot >= 70, $"Expected item #{itemId} in Inventory 3 onwards (slot >= 70), got slot {linearSlot}.");
        }
    }

    [Fact]
    public void RefinementPass_EurekaAndOccultConsolidateIntoMostEmptyRetainer_SkippingMainInventoryAndSaddle()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Protean Crystal", UiCategoryName = "Miscellany", StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Sanguinite", UiCategoryName = "Miscellany", StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Anemos Crystal", UiCategoryName = "Miscellany", StackSize = 999 },
            [10] = new() { ItemId = 10, Name = "Iron Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, StackSize = 999 },
            [11] = new() { ItemId = 11, Name = "Silver Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, StackSize = 999 },
            [12] = new() { ItemId = 12, Name = "Gold Ore", UiCategoryName = "Stone", IsCraftingIngredient = true, StackSize = 999 },
        });

        // retainer:1 has 3 crafting mats (less empty); retainer:2 is completely empty (most empty!).
        // Item 3 (Anemos Crystal) is explicitly pinned in Saddlebag so it stays in Saddlebag.
        var state = MakeState(now, [
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, now, [
                MakeStack("player:saddlebag", 0, 3),
            ]),
            MakeContainer("retainer:1", "Busy Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 10),
                MakeStack("retainer:1", 1, 11),
                MakeStack("retainer:1", 2, 12),
                MakeStack("retainer:1", 3, 1), // Eureka
                MakeStack("retainer:1", 4, 2), // Occult Crescent
            ], retainerId: 1),
            MakeContainer("retainer:2", "Empty Retainer", ContainerType.Retainer, 20, now, [], retainerId: 2),
        ]);

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [3] = new() { ItemId = 3, PinnedContainerId = "player:saddlebag" },
        };

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), overrides, new PlanningSettings(), now);

        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("player:saddlebag", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
    }

    [Fact]
    public void RefinementPass_ConsolidatesOtherCraftingMaterialKindsIntoPrimaryMaterialsRetainerWhenSpaceAllows()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Iron Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Steel Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Mythril Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [4] = new() { ItemId = 4, Name = "Oak Lumber", UiCategoryName = "Lumber", IsCraftingIngredient = true, StackSize = 999 },
            [5] = new() { ItemId = 5, Name = "Ash Lumber", UiCategoryName = "Lumber", IsCraftingIngredient = true, StackSize = 999 },
        });

        // retainer:1 holds 3 metals (most crafting materials) with plenty of space;
        // retainer:2 holds 2 lumber -> Pass 7d consolidates lumber into retainer:1.
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 2),
                MakeStack("retainer:1", 2, 3),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 4),
                MakeStack("retainer:2", 1, 5),
            ], retainerId: 2),
        ]);

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        Assert.All(layout.Placements, p => Assert.Equal("retainer:1", p.TargetContainerId));
        Assert.Equal("Crafting Materials", layout.Containers.Single(c => c.ContainerId == "retainer:1").SuggestedDescriptor);
        Assert.Equal("Available Storage", layout.Containers.Single(c => c.ContainerId == "retainer:2").SuggestedDescriptor);
    }

    [Fact]
    public void RetainerDescriptorService_ReplacesGeneralMaterialsWithContentsAndDesignations()
    {
        Assert.True(RetainerDescriptorService.IsGenericPlaceholderRoleName("General Materials", "Retainer 2"));
        Assert.True(RetainerDescriptorService.IsGenericPlaceholderRoleName("", "Retainer 2"));
        Assert.True(RetainerDescriptorService.IsGenericPlaceholderRoleName("Retainer 2", "Retainer 2"));
        Assert.False(RetainerDescriptorService.IsGenericPlaceholderRoleName("Raid Vault", "Retainer 2"));

        var settings = new PlanningSettings();
        settings.Curated.RetainerTargets[CuratedTarget.FieldOperationsRetainer] = "retainer:3";

        var totemDesc = RetainerDescriptorService.ComputeDescriptor(
            "retainer:1",
            [new ItemMetadata { ItemId = 1, Name = "Valigarmanda Totem", UiCategoryName = "Miscellany" }],
            null,
            settings);
        Assert.Equal("Totems, Books & Coffers", totemDesc);

        var fixtureDesc = RetainerDescriptorService.ComputeDescriptor(
            "retainer:2",
            [new ItemMetadata { ItemId = 2, Name = "Marble Flooring", UiCategoryName = "Flooring" }],
            null,
            settings);
        Assert.Equal("Housing Fixtures", fixtureDesc);

        var fieldOpsDesc = RetainerDescriptorService.ComputeDescriptor(
            "retainer:3",
            [new ItemMetadata { ItemId = 3, Name = "Protean Crystal", UiCategoryName = "Miscellany" }],
            null,
            settings);
        Assert.Equal("Field Operations", fieldOpsDesc);

        var marketMateriaDesc = RetainerDescriptorService.ComputeDescriptor(
            "retainer:4",
            [new ItemMetadata { ItemId = 4, Name = "Savage Aim Materia XII", UiCategoryName = "Materia" }],
            new RetainerRoleConfig { ContainerId = "retainer:4", RoleName = "General Materials", PreferredStorageGroups = [StorageGroup.MarketStaging] },
            settings);
        Assert.Equal("Market Staging & Materia", marketMateriaDesc);
    }

    [Fact]
    public void Relics_MoveOutOfArmouryUnlessGearsetLocked_PrioritizePremiumSaddleThenRegularSaddle()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Manderville Sword", UiCategoryName = "Gladiator's Arm", IsEquippable = true, Rarity = 4, EquipLevel = 90 },
            [2] = new() { ItemId = 2, Name = "Anima Bow", UiCategoryName = "Archer's Arm", IsEquippable = true, Rarity = 4, EquipLevel = 60 },
            [3] = new() { ItemId = 3, Name = "Zodiac Axe", UiCategoryName = "Marauder's Arm", IsEquippable = true, Rarity = 4, EquipLevel = 50 },
            [4] = new() { ItemId = 4, Name = "Random Trinket", UiCategoryName = "Miscellany", StackSize = 99 },
        });

        // Case 1: Premium Saddlebag available (capacity 2 at maxUtil=1.0, holding 1 non-relic trinket).
        // Item 1 (gearset-locked in Armoury) stays in Armoury; Item 2 (unlocked in Armoury) and Item 3 (in retainer:1)
        // both move together into Premium Saddlebag, evicting Random Trinket to retainer:1.
        var armLockedKey = OwnershipAssessment.MakeSlotKey("player:armoury", "ArmoryMainHand", 0);
        var stateWithPremium = MakeState(now, [
            MakeContainer("player:armoury", "Armoury Chest", ContainerType.ArmouryChest, 50, now, [
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryMainHand", SlotIndex = 0, ItemId = 1, Quantity = 1, Flags = ItemFlags.Relic, IdentityKey = "inst:1:0" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryMainHand", SlotIndex = 1, ItemId = 2, Quantity = 1, Flags = ItemFlags.Relic, IdentityKey = "inst:2:1" },
            ]),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 10, now, []),
            MakeContainer("player:premium_saddlebag", "Premium Saddlebag", ContainerType.PremiumSaddlebag, 2, now, [
                MakeStack("player:premium_saddlebag", 0, 4),
            ]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 3),
            ], retainerId: 1),
        ]);

        var settings = new PlanningSettings { DefaultMaxUtilization = 1.0 };
        var gearsetLocked = new HashSet<string>(StringComparer.Ordinal) { armLockedKey };
        var layoutPremium = _planner.GenerateLayout(
            stateWithPremium, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(),
            settings, now, gearsetLockedSlotKeys: gearsetLocked);

        Assert.Equal("player:armoury", layoutPremium.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("player:premium_saddlebag", layoutPremium.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("player:premium_saddlebag", layoutPremium.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
        Assert.Equal("retainer:1", layoutPremium.Placements.Single(p => p.OriginalStack.ItemId == 4).TargetContainerId);

        // Case 2: No Premium Saddlebag -> unlocked Relics fall back to Regular Saddlebag together.
        var stateNoPremium = MakeState(now, [
            MakeContainer("player:armoury", "Armoury Chest", ContainerType.ArmouryChest, 50, now, [
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryMainHand", SlotIndex = 0, ItemId = 1, Quantity = 1, Flags = ItemFlags.Relic, IdentityKey = "inst:1:0" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryMainHand", SlotIndex = 1, ItemId = 2, Quantity = 1, Flags = ItemFlags.Relic, IdentityKey = "inst:2:1" },
            ]),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 10, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 3),
            ], retainerId: 1),
        ]);

        var layoutRegular = _planner.GenerateLayout(
            stateNoPremium, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(),
            settings, now, gearsetLockedSlotKeys: gearsetLocked);

        Assert.Equal("player:armoury", layoutRegular.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("player:saddlebag", layoutRegular.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("player:saddlebag", layoutRegular.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
    }

    [Fact]
    public void BlueWeaponsAndNonGlamGear_AndUntradableGlam_EachConsolidateTogetherAmongRetainers()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Augmented Quetzalli Blade", UiCategoryName = "Gladiator's Arm", IsEquippable = true, Rarity = 3, EquipLevel = 100 },
            [2] = new() { ItemId = 2, Name = "Augmented Quetzalli Cuirass", UiCategoryName = "Body", IsEquippable = true, Rarity = 3, EquipLevel = 100 },
            [3] = new() { ItemId = 3, Name = "Augmented Quetzalli Greaves", UiCategoryName = "Feet", IsEquippable = true, Rarity = 3, EquipLevel = 100 },
            [10] = new() { ItemId = 10, Name = "Bound Event Jacket", UiCategoryName = "Body", IsEquippable = true, Rarity = 1, EquipLevel = 1, IsUntradable = true },
            [11] = new() { ItemId = 11, Name = "Bound Event Boots", UiCategoryName = "Feet", IsEquippable = true, Rarity = 1, EquipLevel = 1, IsUntradable = true },
            [12] = new() { ItemId = 12, Name = "Bound Event Hat", UiCategoryName = "Head", IsEquippable = true, Rarity = 1, EquipLevel = 1, IsUntradable = true },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 2),
                MakeStack("retainer:1", 2, 10),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 3),
                MakeStack("retainer:2", 1, 11),
                MakeStack("retainer:2", 2, 12),
            ], retainerId: 2),
        ]);

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        var blueTargets = layout.Placements
            .Where(p => p.OriginalStack.ItemId is 1 or 2 or 3)
            .Select(p => p.TargetContainerId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.Single(blueTargets);

        var untradableGlamTargets = layout.Placements
            .Where(p => p.OriginalStack.ItemId is 10 or 11 or 12)
            .Select(p => p.TargetContainerId)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        Assert.Single(untradableGlamTargets);
    }

    [Fact]
    public void ArmouryAccessories_NonGearsetNonSpecial_MoveOutToInventory3ForGcDesynthOrNpc_WhileSpecialAndXpStay()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            // Should be removed from Armoury -> Main Inventory (Inventory 3+)
            [1] = new() { ItemId = 1, Name = "Dungeon Fending Earrings", UiCategoryName = "Earrings", IsEquippable = true, Rarity = 2, EquipLevel = 90, DesynthLevel = 650, VendorSellPrice = 300 },
            [2] = new() { ItemId = 2, Name = "Mythril Ring", UiCategoryName = "Ring", IsEquippable = true, Rarity = 1, EquipLevel = 35, DesynthLevel = 35, VendorSellPrice = 100 },
            [3] = new() { ItemId = 3, Name = "Copper Wristlets", UiCategoryName = "Bracelets", IsEquippable = true, Rarity = 1, EquipLevel = 10, DesynthLevel = 0, VendorSellPrice = 50 },
            // Must STAY in Armoury Chest
            [10] = new() { ItemId = 10, Name = "Gearset Raid Ring", UiCategoryName = "Ring", IsEquippable = true, Rarity = 3, EquipLevel = 100, VendorSellPrice = 400 },
            [11] = new() { ItemId = 11, Name = "Azeyma's Earring", UiCategoryName = "Earrings", IsEquippable = true, Rarity = 2, EquipLevel = 1, VendorSellPrice = 0 },
            [12] = new() { ItemId = 12, Name = "Brand-new Ring", UiCategoryName = "Ring", IsEquippable = true, Rarity = 2, EquipLevel = 1, VendorSellPrice = 0 },
            [13] = new() { ItemId = 13, Name = "Cassie's Earrings", UiCategoryName = "Earrings", IsEquippable = true, Rarity = 2, EquipLevel = 70, VendorSellPrice = 500 },
            [14] = new() { ItemId = 14, Name = "Bozjan Earring", UiCategoryName = "Earrings", IsEquippable = true, Rarity = 2, EquipLevel = 80, VendorSellPrice = 500 },
            [15] = new() { ItemId = 15, Name = "Occult Crescent Ring", UiCategoryName = "Ring", IsEquippable = true, Rarity = 2, EquipLevel = 100, VendorSellPrice = 500 },
        });

        var gearsetKey = OwnershipAssessment.MakeSlotKey("player:armoury", "ArmoryRings", 3);
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("player:armoury", "Armoury Chest", ContainerType.ArmouryChest, 50, now, [
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryEar", SlotIndex = 0, ItemId = 1, Quantity = 1, IdentityKey = "inst:1:0" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryRings", SlotIndex = 1, ItemId = 2, Quantity = 1, IdentityKey = "inst:2:1" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryWrist", SlotIndex = 2, ItemId = 3, Quantity = 1, IdentityKey = "inst:3:2" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryRings", SlotIndex = 3, ItemId = 10, Quantity = 1, IdentityKey = "inst:10:3" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryEar", SlotIndex = 4, ItemId = 11, Quantity = 1, IdentityKey = "inst:11:4" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryRings", SlotIndex = 5, ItemId = 12, Quantity = 1, IdentityKey = "inst:12:5" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryEar", SlotIndex = 6, ItemId = 13, Quantity = 1, IdentityKey = "inst:13:6" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryEar", SlotIndex = 7, ItemId = 14, Quantity = 1, IdentityKey = "inst:14:7" },
                new ItemStack { ContainerId = "player:armoury", SubContainerKey = "ArmoryRings", SlotIndex = 8, ItemId = 15, Quantity = 1, IdentityKey = "inst:15:8" },
            ]),
        ]);

        var layout = _planner.GenerateLayout(
            state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(),
            new PlanningSettings(), now, gearsetLockedSlotKeys: new HashSet<string>(StringComparer.Ordinal) { gearsetKey });
        var slots = PlannedSlotLayout.Compute(layout, state, metadata);

        // Disposable non-gearset accessories move out to Main Inventory (Inventory 3+, slot >= 70) with most-valuable disposal reason
        var pGc = layout.Placements.Single(p => p.OriginalStack.ItemId == 1);
        var pDesynth = layout.Placements.Single(p => p.OriginalStack.ItemId == 2);
        var pNpc = layout.Placements.Single(p => p.OriginalStack.ItemId == 3);

        foreach (var pl in new[] { pGc, pDesynth, pNpc })
        {
            Assert.Equal("player:inventory", pl.TargetContainerId);
            Assert.True(pl.StageInInventory3Plus);
            Assert.True(slots[PlannedSlotLayout.KeyOf(pl)] >= 70);
        }
        Assert.Contains("Grand Company", pGc.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("desynthesis", pDesynth.Reason, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("NPC sale", pNpc.Reason, StringComparison.OrdinalIgnoreCase);

        // Gearset-locked, XP, Cassie, Bozjan, and Occult accessories all stay in Armoury Chest
        foreach (var stayId in new uint[] { 10, 11, 12, 13, 14, 15 })
        {
            Assert.Equal("player:armoury", layout.Placements.Single(p => p.OriginalStack.ItemId == stayId).TargetContainerId);
        }
    }

    [Fact]
    public void RefinementPass_ConsolidatesReagentsClothAndMetalsIntoMaterialsRetainer_EvenWithCrafterRolesAndVacatedRelicSlots()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Iron Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Steel Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Mythril Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [4] = new() { ItemId = 4, Name = "Alumen", UiCategoryName = "Reagent", IsCraftingIngredient = true, StackSize = 999 },
            [5] = new() { ItemId = 5, Name = "Natron", UiCategoryName = "Reagent", IsCraftingIngredient = true, StackSize = 999 },
            [6] = new() { ItemId = 6, Name = "Linen Cloth", UiCategoryName = "Cloth", IsCraftingIngredient = true, StackSize = 999 },
            [7] = new() { ItemId = 7, Name = "Woolen Cloth", UiCategoryName = "Cloth", IsCraftingIngredient = true, StackSize = 999 },
            [8] = new() { ItemId = 8, Name = "Zodiac Axe", UiCategoryName = "Marauder's Arm", IsEquippable = true, Rarity = 4, EquipLevel = 50 },
        });

        var state = MakeState(now, [
            MakeContainer("player:premium_saddlebag", "Premium Saddlebag", ContainerType.PremiumSaddlebag, 10, now, []),
            MakeContainer("retainer:1", "Materials 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 2),
                MakeStack("retainer:1", 2, 3),
                MakeStack("retainer:1", 3, 8), // Relic moves to Premium Saddlebag in 7d
            ], retainerId: 1),
            MakeContainer("retainer:2", "Reagents Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 4),
                MakeStack("retainer:2", 1, 5),
            ], retainerId: 2),
            MakeContainer("retainer:3", "Cloth Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:3", 0, 6),
                MakeStack("retainer:3", 1, 7),
            ], retainerId: 3),
        ]);

        // Simulate CrafterGatherer preset where every retainer has PrepareForMarketBoard in PreferredDispositions
        var settings = new PlanningSettings();
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Crafting Metals & Lumber",
            Tier = StorageTier.Tier1_FreeRetainer,
            PreferredStorageGroups = [StorageGroup.CraftingMetals, StorageGroup.Lumber],
            PreferredDispositions = [ItemDisposition.MoveToFreeRetainer, ItemDisposition.PrepareForMarketBoard],
        };
        settings.RetainerRoles["retainer:2"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:2",
            RoleName = "Alchemy & Reagents",
            Tier = StorageTier.Tier1_FreeRetainer,
            PreferredStorageGroups = [StorageGroup.Reagents],
            PreferredDispositions = [ItemDisposition.MoveToFreeRetainer, ItemDisposition.PrepareForMarketBoard],
        };
        settings.RetainerRoles["retainer:3"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:3",
            RoleName = "Cloth & Leather",
            Tier = StorageTier.Tier1_FreeRetainer,
            PreferredStorageGroups = [StorageGroup.ClothAndLeather],
            PreferredDispositions = [ItemDisposition.MoveToFreeRetainer, ItemDisposition.PrepareForMarketBoard],
        };

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);

        // Relic moves to Premium Saddlebag; ALL metals, reagents, and cloth consolidate together into retainer:1!
        Assert.Equal("player:premium_saddlebag", layout.Placements.Single(p => p.OriginalStack.ItemId == 8).TargetContainerId);
        foreach (var matId in new uint[] { 1, 2, 3, 4, 5, 6, 7 })
        {
            Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == matId).TargetContainerId);
        }
    }

    [Fact]
    public void DuckBones_AlwaysGoTogetherWithAllaganPlatinum_WhereverItIs()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Allagan Platinum Piece", UiCategoryName = "Miscellany", IsMarketProhibited = true, VendorSellPrice = 10000, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Duck Bones", UiCategoryName = "Miscellany", IsMarketProhibited = true, VendorSellPrice = 200, StackSize = 999 },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 2), // Duck Bones starts in retainer:1
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 1), // Allagan Platinum Piece pinned in retainer:2
            ], retainerId: 2),
        ]);

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [1] = new() { ItemId = 1, PinnedContainerId = "retainer:2" },
        };

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), overrides, new PlanningSettings(), now);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
    }

    [Fact]
    public void RefinementPass_EvictsNonCraftingItemsFromPrimaryMaterialsRetainerToFitReagentsAndCloth()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Iron Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Steel Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Random Hat", UiCategoryName = "Head", IsEquippable = true, EquipLevel = 1, StackSize = 1 },
            [4] = new() { ItemId = 4, Name = "Alumen", UiCategoryName = "Reagent", IsCraftingIngredient = true, StackSize = 999 },
            [5] = new() { ItemId = 5, Name = "Linen Cloth", UiCategoryName = "Cloth", IsCraftingIngredient = true, StackSize = 999 },
        });

        // retainer:1 (cap 4 at maxUtil=1.0) holds 2 metals + 1 non-crafting hat (only 1 free slot left).
        // retainer:2 holds 1 reagent + 1 cloth (2 crafting mats -> needs 2 slots in retainer:1).
        // Pass 7g evicts Random Hat from retainer:1 to retainer:2 so BOTH Alumen and Linen Cloth join Metals in retainer:1!
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Materials Retainer", ContainerType.Retainer, 4, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 2),
                MakeStack("retainer:1", 2, 3),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Other Retainer", ContainerType.Retainer, 10, now, [
                MakeStack("retainer:2", 0, 4),
                MakeStack("retainer:2", 1, 5),
            ], retainerId: 2),
        ]);

        var settings = new PlanningSettings { DefaultMaxUtilization = 1.0 };
        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);

        foreach (var matId in new uint[] { 1, 2, 4, 5 })
        {
            Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == matId).TargetContainerId);
        }
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
    }

    [Fact]
    public void Totems_NeverEndUpSeparated_EvenWithStrictCategoryShareCapAndFullRetainerEviction()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Valigarmanda Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [2] = new() { ItemId = 2, Name = "Zoraal Ja Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [3] = new() { ItemId = 3, Name = "Eternal Queen Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [4] = new() { ItemId = 4, Name = "Holoblade", UiCategoryName = "Miscellany", IsNormalRaidNonDyeableExchange = true, StackSize = 99 },
            [10] = new() { ItemId = 10, Name = "Random Hat 1", UiCategoryName = "Head", IsEquippable = true, EquipLevel = 1, StackSize = 1 },
            [11] = new() { ItemId = 11, Name = "Random Hat 2", UiCategoryName = "Head", IsEquippable = true, EquipLevel = 1, StackSize = 1 },
        });

        // retainer:1 (cap 4 at maxUtil=1.0, strict MaxCategoryShare = 0.25) holds 2 totems + 2 hats (full!).
        // retainer:2 (cap 10) holds 2 more totems (including low-importance normal raid exchange).
        // Pass 7i + MaxCategoryShare bypass MUST keep ALL 4 totems together in a single retainer (evicting hats if needed).
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 4, now, [
                MakeStack("retainer:1", 0, 1),
                MakeStack("retainer:1", 1, 2),
                MakeStack("retainer:1", 2, 10),
                MakeStack("retainer:1", 3, 11),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 10, now, [
                MakeStack("retainer:2", 0, 3),
                MakeStack("retainer:2", 1, 4),
            ], retainerId: 2),
        ]);

        var settings = new PlanningSettings { DefaultMaxUtilization = 1.0 };
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Totems",
            Tier = StorageTier.Tier1_FreeRetainer,
            MaxUtilization = 1.0,
            MaxCategoryShare = 0.25,
            PreferredStorageGroups = [StorageGroup.BattleTotems],
        };

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);

        var totemTargets = layout.Placements
            .Where(p => p.OriginalStack.ItemId is 1 or 2 or 3 or 4)
            .Select(p => p.TargetContainerId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        Assert.Single(totemTargets);
        Assert.Equal("retainer:1", totemTargets[0]);
    }

    [Fact]
    public void Materia_IsNeverOffLimits_EvenWithIndisposableOrOffLimitsOverride()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Savage Aim Materia XII", UiCategoryName = "Materia", IsIndisposable = true, StackSize = 999 },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 1, qty: 10),
            ], retainerId: 1),
        ]);

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [1] = new() { ItemId = 1, IsOffLimits = true, ForcedDisposition = ItemDisposition.OffLimits },
        };

        var decisions = new DispositionService(new ClassificationService()).EvaluateInventory(
            state,
            metadata,
            new Dictionary<uint, RetainerMaid.Core.MarketData.MarketPriceEvaluation>(),
            ownership: null,
            overrides: overrides,
            settings: new RetainerMaid.Core.Configuration.RuleSettings());

        var decision = Assert.Single(decisions).Value;
        Assert.NotEqual(ItemDisposition.OffLimits, decision.Action);
        Assert.DoesNotContain(ClassificationTags.OffLimits, decision.Classification.Tags);
        Assert.DoesNotContain(ClassificationTags.Protected, decision.Classification.Tags);
    }

    [Fact]
    public void CrackedClusters_ConsolidateTogetherOnEmptiestBetweenMarketStagingAndMateriaRetainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Cracked Novacluster", UiCategoryName = "Miscellany", IsUntradable = true, StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Cracked Prismaticluster", UiCategoryName = "Miscellany", IsUntradable = true, StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Cracked Dendrocluster", UiCategoryName = "Miscellany", IsUntradable = true, StackSize = 999 },
            [10] = new() { ItemId = 10, Name = "Savage Aim Materia XII", UiCategoryName = "Materia", StackSize = 999 },
            [20] = new() { ItemId = 20, Name = "Tradable Coat 1", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1 },
            [21] = new() { ItemId = 21, Name = "Tradable Coat 2", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1 },
            [22] = new() { ItemId = 22, Name = "Tradable Coat 3", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1 },
        });

        // retainer:1 is Market Staging with 3 coats (17 free); retainer:2 holds Materia with 1 stack (19 free -> emptier!).
        // All 3 cracked clusters must land together on retainer:2 (the emptiest between Market Staging and Materia retainer).
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Market Staging", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:1", 0, 20),
                MakeStack("retainer:1", 1, 21),
                MakeStack("retainer:1", 2, 22),
                MakeStack("retainer:1", 3, 1),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Materia Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:2", 0, 10),
                MakeStack("retainer:2", 1, 2),
            ], retainerId: 2),
            MakeContainer("retainer:3", "Empty Other Retainer", ContainerType.Retainer, 20, now, [
                MakeStack("retainer:3", 0, 3),
            ], retainerId: 3),
        ]);

        var settings = new PlanningSettings { DefaultMaxUtilization = 1.0 };
        settings.RetainerRoles["retainer:1"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:1",
            RoleName = "Market Staging",
            Tier = StorageTier.Tier1_FreeRetainer,
            MaxUtilization = 1.0,
            PreferredStorageGroups = [StorageGroup.MarketStaging],
            PreferredDispositions = [ItemDisposition.PrepareForMarketBoard],
        };
        settings.RetainerRoles["retainer:2"] = new RetainerRoleConfig
        {
            ContainerId = "retainer:2",
            RoleName = "Materia",
            Tier = StorageTier.Tier1_FreeRetainer,
            MaxUtilization = 1.0,
            PreferredStorageGroups = [StorageGroup.Materia],
        };

        var layout = _planner.GenerateLayout(state, metadata, new Dictionary<string, DispositionDecision>(), new Dictionary<uint, UserItemOverride>(), settings, now);

        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 1).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 2).TargetContainerId);
        Assert.Equal("retainer:2", layout.Placements.Single(p => p.OriginalStack.ItemId == 3).TargetContainerId);
    }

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

    [Fact]
    public void GearsetAssignedItems_AreNeverStagedForGcTurnIn_InArmouryOrStorage()
    {
        var now = DateTimeOffset.UtcNow;
        var armouryRing = new ItemStack
        {
            ContainerId = "player:armoury",
            SubContainerKey = "ArmoryRings",
            SlotIndex = 0,
            ItemId = 9001,
            Quantity = 1,
            IdentityKey = "stack:9001:0",
        };
        var saddleDungeonChest = new ItemStack
        {
            ContainerId = "saddlebag:0",
            SubContainerKey = "SaddleBag1",
            SlotIndex = 0,
            ItemId = 9002,
            Quantity = 1,
            IdentityKey = "stack:9002:0",
        };

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("player:armoury", "Armoury Chest", ContainerType.ArmouryChest, 50, now, [armouryRing]),
            MakeContainer("saddlebag:0", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, now, [saddleDungeonChest]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [], retainerId: 1),
        ]);

        var metadata = new DictMetadata(new Dictionary<uint, ItemMetadata>
        {
            [9001] = new()
            {
                ItemId = 9001,
                Name = "Raid Ring of Slaying",
                UiCategoryName = "Ring",
                IsEquippable = true,
                Rarity = 3,
                ItemLevel = 730,
                EquipLevel = 100,
                StackSize = 1,
                IsUntradable = true,
            },
            [9002] = new()
            {
                ItemId = 9002,
                Name = "Dungeon Coat of Casting",
                UiCategoryName = "Body",
                IsEquippable = true,
                Rarity = 2,
                ItemLevel = 660,
                EquipLevel = 95,
                StackSize = 1,
                IsUntradable = true,
            },
        });

        var ringKey = OwnershipAssessment.MakeSlotKey("player:armoury", "ArmoryRings", 0);
        var coatKey = OwnershipAssessment.MakeSlotKey("saddlebag:0", "SaddleBag1", 0);
        var dispositions = new Dictionary<string, DispositionDecision>(StringComparer.Ordinal)
        {
            [ringKey] = new()
            {
                ItemId = 9001,
                IdentityKey = "stack:9001:0",
                Action = ItemDisposition.OffLimits,
                Reason = "equipped or member of an active gearset",
                Confidence = 1.0f,
                Classification = new ClassificationResult
                {
                    ItemId = 9001,
                    IdentityKey = "stack:9001:0",
                    Tags = new HashSet<string> { ClassificationTags.Protected },
                    Evaluations = [],
                },
            },
            [coatKey] = new()
            {
                ItemId = 9002,
                IdentityKey = "stack:9002:0",
                Action = ItemDisposition.OffLimits,
                Reason = "equipped or member of an active gearset",
                Confidence = 1.0f,
                Classification = new ClassificationResult
                {
                    ItemId = 9002,
                    IdentityKey = "stack:9002:0",
                    Tags = new HashSet<string> { ClassificationTags.Protected },
                    Evaluations = [],
                },
            },
        };

        var settings = new PlanningSettings();
        // Deliberately pass gearsetLockedSlotKeys: null to verify disposition gearset protection alone blocks GC turn-in
        var layout = _planner.GenerateLayout(state, metadata, dispositions, new Dictionary<uint, UserItemOverride>(), settings, now);

        var ringPlacement = Assert.Single(layout.Placements, p => p.OriginalStack.ItemId == 9001);
        Assert.Equal("player:armoury", ringPlacement.TargetContainerId);
        Assert.False(ringPlacement.StageInInventory3Plus);
        Assert.DoesNotContain("Grand Company", ringPlacement.Reason, StringComparison.OrdinalIgnoreCase);

        var coatPlacement = Assert.Single(layout.Placements, p => p.OriginalStack.ItemId == 9002);
        Assert.False(coatPlacement.StageInInventory3Plus);
        Assert.DoesNotContain("Grand Company", coatPlacement.Reason, StringComparison.OrdinalIgnoreCase);
    }

    private static CharacterInventoryState MakeState(DateTimeOffset now, List<ContainerStateEntry> containers) => new()
    {
        CharacterContentId = 1,
        CharacterName = "WoL",
        HomeWorld = "Gilgamesh",
        EvaluatedAtUtc = now,
        Containers = containers,
    };

    private static ContainerStateEntry MakeContainer(
        string id, string name, ContainerType type, int capacity, DateTimeOffset now, List<ItemStack> items, ulong? retainerId = null) => new()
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
            Items = items,
        },
    };

    private static ItemStack MakeStack(string containerId, int slot, uint itemId, int qty = 1, ushort spiritbond = 0) => new()
    {
        ContainerId = containerId,
        SubContainerKey = "page0",
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        SpiritbondOrCollectability = spiritbond,
        IdentityKey = $"stack:{itemId}:{slot}",
    };

    private sealed class DictMetadata(Dictionary<uint, ItemMetadata> map) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => map.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(map.ContainsKey).ToDictionary(id => id, id => map[id]);
    }
}
