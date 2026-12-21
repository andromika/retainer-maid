using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class LayoutOptimizationServiceTests
{
    private readonly LayoutOptimizationService _planner = new();

    [Fact]
    public void Housing_PrefersTheRetainerAlreadyHoldingMostFurniture()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [100] = new() { ItemId = 100, Name = "Wooden Chair", UiCategoryName = "Furnishing" },
            [101] = new() { ItemId = 101, Name = "Wooden Table", UiCategoryName = "Table" },
            [102] = new() { ItemId = 102, Name = "Wooden Shelf", UiCategoryName = "Furnishing" },
            [103] = new() { ItemId = 103, Name = "Woven Rug", UiCategoryName = "Rug" },
            [104] = new() { ItemId = 104, Name = "Wooden Desk", UiCategoryName = "Table" },
        });
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 1),
                MakeStack("retainer:1", "RetainerPage1", 1, 103, 1),
                MakeStack("retainer:1", "RetainerPage1", 2, 104, 1),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 102, 1),
                MakeStack("retainer:2", "RetainerPage1", 1, 101, 1),
            ], retainerId: 2),
        ]);
        var decisions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(103, "stack:103:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(104, "stack:104:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|1"] = MakeDecision(101, "stack:101:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|0"] = MakeDecision(102, "stack:102:0", ItemDisposition.Keep),
        };
        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);
        Assert.All(layout.Placements, p => Assert.Equal("retainer:1", p.TargetContainerId));
    }

    [Fact]
    public void Inertia_KeepsItemInExistingAcceptableTier_WithZeroMoves()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [100] = new() { ItemId = 100, Name = "Crafting Ore", StackSize = 999, IsCraftingIngredient = true },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 50),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.MoveToFreeRetainer),
        };

        var layout = _planner.GenerateLayout(state, metadata, dispositions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        Assert.Equal(0, layout.PhysicalMoveCount);
        Assert.Equal(0, layout.RetainerVisitCount);
        Assert.Equal(PlannedChangeKind.Unchanged, Assert.Single(layout.Placements).ChangeKind);
    }

    [Fact]
    public void StackConsolidation_MergesPartialStacksAndFreesSlots()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [200] = new() { ItemId = 200, Name = "Dark Matter", StackSize = 999, IsCraftingIngredient = true },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 200, 300),
            ]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 200, 400),
            ], retainerId: 1),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(200, "stack:200:0", ItemDisposition.Consolidate),
            ["retainer:1|RetainerPage1|0"] = MakeDecision(200, "stack:200:0", ItemDisposition.MoveToFreeRetainer),
        };

        var layout = _planner.GenerateLayout(state, metadata, dispositions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        Assert.Equal(1, layout.SlotsFreedByConsolidation);
        var retainerSummary = layout.Containers.Single(c => c.ContainerId == "retainer:1");
        Assert.Equal(1, retainerSummary.PlannedOccupiedSlots);
        Assert.Equal(0, layout.Containers.Single(c => c.ContainerId == "player:inventory").PlannedOccupiedSlots);
    }

    [Fact]
    public void UnavailablePaidRetainer_IsExcluded_AndPaidItemsFallBackToFreeRetainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [300] = new() { ItemId = 300, Name = "Legacy Token", StackSize = 999 },
            [301] = new() { ItemId = 301, Name = "Locked Trophy", StackSize = 1, IsUnique = true },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 300, 10),
            ]),
            MakeContainer("retainer:1", "Free Retainer", ContainerType.Retainer, 175, true, now, [], retainerId: 1),
            MakeContainer("retainer:3", "Lapsed Paid Retainer", ContainerType.Retainer, 175, false, now.AddDays(-10), [
                MakeStack("retainer:3", "RetainerPage1", 0, 301, 1, identityKey: "inst:301:0"),
            ], retainerId: 3),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(300, "stack:300:0", ItemDisposition.MoveToPaidRetainer),
            ["retainer:3|RetainerPage1|0"] = MakeDecision(301, "inst:301:0", ItemDisposition.MoveToPaidRetainer),
        };

        var layout = _planner.GenerateLayout(state, metadata, dispositions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        var movedToken = layout.Placements.Single(p => p.OriginalStack.ItemId == 300);
        Assert.Equal("retainer:1", movedToken.TargetContainerId);
        Assert.Equal(PlannedChangeKind.Moved, movedToken.ChangeKind);

        var lockedItem = layout.Placements.Single(p => p.OriginalStack.ItemId == 301);
        Assert.Equal("retainer:3", lockedItem.TargetContainerId);
        Assert.Equal(PlannedChangeKind.Unchanged, lockedItem.ChangeKind);
        Assert.Contains(layout.Warnings, w => w.Contains("Lapsed Paid Retainer", StringComparison.Ordinal));
    }

    [Fact]
    public void FullTargetContainer_NeverOverflowsCapacity_AndKeepsOverflowInPlace()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [400] = new() { ItemId = 400, Name = "Material", StackSize = 999 },
            [401] = new() { ItemId = 401, Name = "Existing", StackSize = 1 },
        });

        var fullRetainerItems = Enumerable.Range(0, 5)
            .Select(i => MakeStack("retainer:1", "RetainerPage1", i, 401, 1, identityKey: $"inst:401:{i}"))
            .ToList();

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 10, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 400, 5),
            ]),
            MakeContainer("retainer:1", "Full Retainer", ContainerType.Retainer, 5, true, now, fullRetainerItems, retainerId: 1),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(400, "stack:400:0", ItemDisposition.MoveToFreeRetainer),
        };
        foreach (var item in fullRetainerItems)
        {
            dispositions[OwnershipAssessment.MakeSlotKey("retainer:1", "RetainerPage1", item.SlotIndex)]
                = MakeDecision(401, item.IdentityKey, ItemDisposition.OffLimits, isProtected: true);
        }

        var layout = _planner.GenerateLayout(state, metadata, dispositions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        var retainerSummary = layout.Containers.Single(c => c.ContainerId == "retainer:1");
        Assert.Equal(5, retainerSummary.PlannedOccupiedSlots);
        Assert.Equal(0, layout.PhysicalMoveCount);
        Assert.Contains(layout.Warnings, w => w.Contains("No capacity available", StringComparison.Ordinal));
    }

    [Fact]
    public void CuratedRulesRouteItemsUnlessDisabledOrExplicitlyPinned()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [42] = new() { ItemId = 42, Name = "Phoenix Down", StackSize = 99 },
        });
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player", ContainerType.PlayerInventory, 140, true, now, []),
            MakeContainer("retainer:1", "Retainer", ContainerType.Retainer, 175, true, now,
                [MakeStack("retainer:1", "RetainerPage1", 0, 42, 1)], retainerId: 1),
        ]);
        var decisions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(42, "stack:42:0", ItemDisposition.Keep),
        };
        var settings = new PlanningSettings();
        var overrides = new Dictionary<uint, UserItemOverride>();
        var plan = _planner.GenerateLayout(state, metadata, decisions, overrides, settings, now);
        Assert.Equal("player:inventory", Assert.Single(plan.Placements).TargetContainerId);
        overrides[42] = new() { ItemId = 42, PinnedContainerId = "retainer:1" };
        plan = _planner.GenerateLayout(state, metadata, decisions, overrides, settings, now);
        Assert.Equal("retainer:1", Assert.Single(plan.Placements).TargetContainerId);
        overrides.Clear();
        settings.Curated.Enabled = false;
        plan = _planner.GenerateLayout(state, metadata, decisions, overrides, settings, now);
        Assert.Equal("retainer:1", Assert.Single(plan.Placements).TargetContainerId);
    }

    [Fact]
    public void PinnedContainerOverride_RedirectsItemAndUpdatesCapacities_AndClearingRestoresDefault()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [500] = new() { ItemId = 500, Name = "Rare Widget", StackSize = 999 },
            [501] = new() { ItemId = 501, Name = "Locked Relic", StackSize = 1, IsUnique = true },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 500, 10),
                MakeStack("player:inventory", "Inventory1", 1, 501, 1, identityKey: "inst:501:0"),
            ]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(500, "stack:500:0", ItemDisposition.MoveToFreeRetainer),
            ["player:inventory|Inventory1|1"] = MakeDecision(501, "inst:501:0", ItemDisposition.OffLimits, isProtected: true),
        };

        var pinnedOverrides = new Dictionary<uint, UserItemOverride>
        {
            [500] = new() { ItemId = 500, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
            [501] = new() { ItemId = 501, IsOffLimits = true, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
        };

        // Explicit user protection on stack 501 prevents automatic movement; system OffLimits alone does not.
        var stackOverrides = new Dictionary<string, StackLayoutOverride>
        {
            ["player:inventory|Inventory1|1"] = new()
            {
                OriginSlotKey = "player:inventory|Inventory1|1",
                IdentityKey = "inst:501:0",
                ItemId = 501,
                LastKnownQuantity = 1,
                IsProtectedOverride = true,
            },
        };

        var pinnedLayout = _planner.GenerateLayout(state, metadata, dispositions, pinnedOverrides, new PlanningSettings(), now, stackOverrides: stackOverrides);
        Assert.Equal("retainer:2", pinnedLayout.Placements.Single(p => p.OriginalStack.ItemId == 500).TargetContainerId);
        // User-protected item cannot be moved even if PinnedContainerId is set
        Assert.Equal("player:inventory", pinnedLayout.Placements.Single(p => p.OriginalStack.ItemId == 501).TargetContainerId);
        Assert.Equal(1, pinnedLayout.Containers.Single(c => c.ContainerId == "retainer:2").PlannedOccupiedSlots);

        // Clearing pin restores default (retainer:1) while preserving user protection on 501
        var resetOverrides = new Dictionary<uint, UserItemOverride>
        {
            [501] = new() { ItemId = 501, IsOffLimits = true, PinnedContainerId = null, UpdatedAtUtc = now },
        };

        var resetLayout = _planner.GenerateLayout(state, metadata, dispositions, resetOverrides, new PlanningSettings(), now, stackOverrides: stackOverrides);
        Assert.Equal("retainer:1", resetLayout.Placements.Single(p => p.OriginalStack.ItemId == 500).TargetContainerId);
        Assert.Equal("player:inventory", resetLayout.Placements.Single(p => p.OriginalStack.ItemId == 501).TargetContainerId);
    }

    [Fact]
    public void GenerateLayout_GroupsSimilarItemsTogether_InsideEachTargetContainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [900] = new() { ItemId = 900, Name = "Zebra Widget", StackSize = 99, UiCategoryName = "Misc", SearchCategoryName = "Search Misc" },
            [700] = new() { ItemId = 700, Name = "Apple Potion", StackSize = 99, UiCategoryName = "Medicine", SearchCategoryName = "Search Medicine" },
            [701] = new() { ItemId = 701, Name = "Berry Potion", StackSize = 99, UiCategoryName = "Medicine", SearchCategoryName = "Search Medicine" },
            [500] = new() { ItemId = 500, Name = "Anvil", StackSize = 1, UiCategoryName = "Tools", SearchCategoryName = "Search Tools" },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 900, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 700, 5),
                MakeStack("retainer:1", "RetainerPage1", 2, 701, 5),
                MakeStack("retainer:1", "RetainerPage1", 3, 500, 1, identityKey: "inst:500:0"),
            ], retainerId: 1),
        ]);

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(900, "stack:900:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(700, "stack:700:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(701, "stack:701:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|3"] = MakeDecision(500, "inst:500:0", ItemDisposition.OffLimits, isProtected: true),
        };

        var stackOverrides = new Dictionary<string, StackLayoutOverride>
        {
            ["retainer:1|RetainerPage1|3"] = new()
            {
                OriginSlotKey = "retainer:1|RetainerPage1|3",
                IdentityKey = "inst:500:0",
                ItemId = 500,
                LastKnownQuantity = 1,
                IsProtectedOverride = true,
            },
        };

        var layout = _planner.GenerateLayout(state, metadata, dispositions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now, stackOverrides: stackOverrides);

        var targetOrder = layout.Placements
            .Where(p => p.TargetContainerId == "retainer:1")
            .ToList();

        // The user-protected stack keeps its anchor slot and leads the container block.
        var protectedPlacement = Assert.Single(targetOrder, p => p.ChangeKind == PlannedChangeKind.Protected);
        Assert.Equal(500u, protectedPlacement.OriginalStack.ItemId);
        Assert.Same(protectedPlacement, targetOrder[0]);

        // Everything movable is sorted by UI category, then item ID: both Medicine stacks
        // sit together and before the Misc stack, regardless of their original slot order.
        var sortedBlock = targetOrder
            .Where(p => p.ChangeKind != PlannedChangeKind.Protected)
            .Select(p => p.OriginalStack.ItemId)
            .ToList();
        Assert.Equal(new uint[] { 700, 701, 900 }, sortedBlock);

        // Slot pins stay reserved for explicit user placement; grouping must not invent them.
        Assert.All(
            targetOrder.Where(p => p.ChangeKind != PlannedChangeKind.Protected),
            p => Assert.False(p.PreferredTargetLinearSlot.HasValue));
    }

    [Fact]
    public void SameCategoryItems_SpreadAcrossRetainers_ConsolidateIntoSingleRetainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [100] = new() { ItemId = 100, Name = "Granite", UiCategoryName = "Stone", StackSize = 999 },
            [101] = new() { ItemId = 101, Name = "Marble", UiCategoryName = "Stone", StackSize = 999 },
            [102] = new() { ItemId = 102, Name = "Basalt", UiCategoryName = "Stone", StackSize = 999 },
            [103] = new() { ItemId = 103, Name = "Slate", UiCategoryName = "Stone", StackSize = 999 },
            [104] = new() { ItemId = 104, Name = "Limestone", UiCategoryName = "Stone", StackSize = 999 },
            [105] = new() { ItemId = 105, Name = "Obsidian", UiCategoryName = "Stone", StackSize = 999 },
            [200] = new() { ItemId = 200, Name = "Oak Lumber", UiCategoryName = "Lumber", StackSize = 999 },
            [201] = new() { ItemId = 201, Name = "Maple Lumber", UiCategoryName = "Lumber", StackSize = 999 },
            [202] = new() { ItemId = 202, Name = "Ash Lumber", UiCategoryName = "Lumber", StackSize = 999 },
            [203] = new() { ItemId = 203, Name = "Elm Lumber", UiCategoryName = "Lumber", StackSize = 999 },
            [204] = new() { ItemId = 204, Name = "Yew Lumber", UiCategoryName = "Lumber", StackSize = 999 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 105, 5),
            ]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 101, 5),
                MakeStack("retainer:1", "RetainerPage1", 2, 102, 5),
                MakeStack("retainer:1", "RetainerPage1", 3, 200, 5),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 103, 5),
                MakeStack("retainer:2", "RetainerPage1", 1, 104, 5),
                MakeStack("retainer:2", "RetainerPage1", 2, 201, 5),
                MakeStack("retainer:2", "RetainerPage1", 3, 202, 5),
                MakeStack("retainer:2", "RetainerPage1", 4, 203, 5),
                MakeStack("retainer:2", "RetainerPage1", 5, 204, 5),
            ], retainerId: 2),
        ]);

        var decisions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(105, "stack:105:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(101, "stack:101:0", ItemDisposition.Unknown),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(102, "stack:102:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|3"] = MakeDecision(200, "stack:200:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|0"] = MakeDecision(103, "stack:103:0", ItemDisposition.Unknown),
            ["retainer:2|RetainerPage1|1"] = MakeDecision(104, "stack:104:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|2"] = MakeDecision(201, "stack:201:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|3"] = MakeDecision(202, "stack:202:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|4"] = MakeDecision(203, "stack:203:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|5"] = MakeDecision(204, "stack:204:0", ItemDisposition.Keep),
        };

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        var stoneTargets = layout.Placements.Where(p => p.OriginalStack.ItemId is >= 100 and <= 105).Select(p => p.TargetContainerId).ToList();
        var lumberTargets = layout.Placements.Where(p => p.OriginalStack.ItemId is >= 200 and <= 204).Select(p => p.TargetContainerId).ToList();

        Assert.All(stoneTargets, id => Assert.Equal("retainer:1", id));
        // Pass 7g consolidates Lumber into retainer:1 (the retainer with the most crafting materials) since space allows.
        Assert.All(lumberTargets, id => Assert.Equal("retainer:1", id));
    }

    [Fact]
    public void SameCategoryItems_PreferRetainerThatFitsWholeCategory_AvoidsSplit()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Protected Relic", UiCategoryName = "Miscellany", StackSize = 1 },
            [100] = new() { ItemId = 100, Name = "Oak Lumber", UiCategoryName = "Lumber", StackSize = 1 },
            [200] = new() { ItemId = 200, Name = "Granite", UiCategoryName = "Stone", StackSize = 1 },
        });

        var r1Locked = Enumerable.Range(0, 7)
            .Select(i => MakeStack("retainer:1", "RetainerPage1", i, 10, 1, identityKey: $"inst:10:{i}"))
            .ToList();
        var playerItems = Enumerable.Range(0, 5)
            .Select(i => MakeStack("player:inventory", "Inventory1", i, 100, 1, identityKey: $"inst:100:{i}"))
            .Concat(Enumerable.Range(5, 3).Select(i => MakeStack("player:inventory", "Inventory1", i, 200, 1, identityKey: $"inst:200:{i}")))
            .ToList();

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, playerItems),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 10, true, now, r1Locked, retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 10, true, now, [], retainerId: 2),
        ]);

        var decisions = playerItems.ToDictionary(
            s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
            s => MakeDecision(s.ItemId, s.IdentityKey, ItemDisposition.MoveToFreeRetainer),
            StringComparer.Ordinal);
        var stackOverrides = r1Locked.ToDictionary(
            s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
            s => new StackLayoutOverride
            {
                OriginSlotKey = OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
                IdentityKey = s.IdentityKey,
                ItemId = s.ItemId,
                LastKnownQuantity = 1,
                IsProtectedOverride = true,
            },
            StringComparer.Ordinal);

        var settings = new PlanningSettings { DefaultMaxUtilization = 1.0 };
        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), settings, now, stackOverrides: stackOverrides);

        // 5 Lumber cannot fit in retainer:1 (only 3 free), so all 5 go together to retainer:2;
        // Pass 7g then consolidates the 3 Stone into retainer:2 alongside Lumber since space allows. Zero categories split!
        Assert.All(layout.Placements.Where(p => p.OriginalStack.ItemId == 100), p => Assert.Equal("retainer:2", p.TargetContainerId));
        Assert.All(layout.Placements.Where(p => p.OriginalStack.ItemId == 200), p => Assert.Equal("retainer:2", p.TargetContainerId));
    }

    [Fact]
    public void CuratedRules_HavePriorityOverCategoryCohesion()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Snow White Dye", UiCategoryName = "Dye", Rarity = 1, StackSize = 99 },
            [11] = new() { ItemId = 11, Name = "Soot Black Dye", UiCategoryName = "Dye", Rarity = 1, StackSize = 99 },
            [12] = new() { ItemId = 12, Name = "Dalamud Red Dye", UiCategoryName = "Dye", Rarity = 1, StackSize = 99 },
            [13] = new() { ItemId = 13, Name = "Metallic Gold Dye", UiCategoryName = "Dye", Rarity = 2, StackSize = 99 },
            [20] = new() { ItemId = 20, Name = "Hi-Elixir", UiCategoryName = "Medicine", ItemLevel = 100, StackSize = 99 },
            [21] = new() { ItemId = 21, Name = "Cordial", UiCategoryName = "Medicine", ItemLevel = 100, StackSize = 99 },
            [22] = new() { ItemId = 22, Name = "Spine Drops", UiCategoryName = "Medicine", ItemLevel = 100, StackSize = 99 },
            [23] = new() { ItemId = 23, Name = "Grade 3 Gemdraught of Strength", UiCategoryName = "Medicine", ItemLevel = 740, StackSize = 99 },
            [24] = new() { ItemId = 24, Name = "Grade 1 Tincture of Strength", UiCategoryName = "Medicine", ItemLevel = 500, VendorSellPrice = 0, StackSize = 99 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, []),
            MakeContainer("player:saddlebag", "Saddlebag", ContainerType.Saddlebag, 70, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 10, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 11, 5),
                MakeStack("retainer:1", "RetainerPage1", 2, 20, 5),
                MakeStack("retainer:1", "RetainerPage1", 3, 21, 5),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 12, 5),
                MakeStack("retainer:2", "RetainerPage1", 1, 13, 5),
                MakeStack("retainer:2", "RetainerPage1", 2, 22, 5),
                MakeStack("retainer:2", "RetainerPage1", 3, 23, 5),
                MakeStack("retainer:2", "RetainerPage1", 4, 24, 5),
            ], retainerId: 2),
            MakeContainer("retainer:3", "Old Content Retainer", ContainerType.Retainer, 175, true, now, [], retainerId: 3),
        ]);

        var decisions = state.Containers
            .SelectMany(c => c.Snapshot.Items)
            .ToDictionary(
                s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
                s => MakeDecision(s.ItemId, s.IdentityKey, ItemDisposition.Keep),
                StringComparer.Ordinal);

        var settings = new PlanningSettings();
        settings.Curated.RetainerTargets[CuratedTarget.OldContentRetainer] = "retainer:3";

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), settings, now);

        // Non-curated dyes and medicines coalesce into retainer:1.
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 10).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 11).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 12).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 20).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 21).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 22).TargetContainerId);

        // Curated rules override category cohesion for specific items.
        Assert.Equal("player:saddlebag", layout.Placements.Single(p => p.OriginalStack.ItemId == 13).TargetContainerId);
        Assert.Equal("player:inventory", layout.Placements.Single(p => p.OriginalStack.ItemId == 23).TargetContainerId);
        Assert.Equal("retainer:3", layout.Placements.Single(p => p.OriginalStack.ItemId == 24).TargetContainerId);
    }

    [Fact]
    public void SameCategoryItems_AcrossFreeAndPaidRetainers_CoalesceIntoOneRetainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [100] = new() { ItemId = 100, Name = "Alumen", UiCategoryName = "Reagent", StackSize = 999 },
            [101] = new() { ItemId = 101, Name = "Natron", UiCategoryName = "Reagent", StackSize = 999 },
            [102] = new() { ItemId = 102, Name = "Vitriol", UiCategoryName = "Reagent", StackSize = 999 },
            [103] = new() { ItemId = 103, Name = "Quicksilver", UiCategoryName = "Reagent", StackSize = 999 },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Free 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 10),
                MakeStack("retainer:1", "RetainerPage1", 1, 101, 10),
                MakeStack("retainer:1", "RetainerPage1", 2, 102, 10),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Free 2", ContainerType.Retainer, 175, true, now, [], retainerId: 2),
            MakeContainer("retainer:3", "Paid 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:3", "RetainerPage1", 0, 103, 10),
            ], retainerId: 3),
        ]);

        var decisions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(101, "stack:101:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(102, "stack:102:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:3|RetainerPage1|0"] = MakeDecision(103, "stack:103:0", ItemDisposition.MoveToPaidRetainer),
        };

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        Assert.All(layout.Placements, p => Assert.Equal("retainer:1", p.TargetContainerId));
    }

    [Fact]
    public void SameCategoryUniqueItems_NeverPlaceDuplicateUniqueInSameRetainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [800] = new() { ItemId = 800, Name = "Unique Ring", UiCategoryName = "Ring", StackSize = 1, IsUnique = true },
            [801] = new() { ItemId = 801, Name = "Silver Ring", UiCategoryName = "Ring", StackSize = 1, IsUnique = false },
            [802] = new() { ItemId = 802, Name = "Gold Ring", UiCategoryName = "Ring", StackSize = 1, IsUnique = false },
        });

        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 800, 1, identityKey: "inst:800:1"),
                MakeStack("retainer:1", "RetainerPage1", 1, 801, 1, identityKey: "inst:801:1"),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 800, 1, identityKey: "inst:800:2"),
                MakeStack("retainer:2", "RetainerPage1", 1, 802, 1, identityKey: "inst:802:1"),
            ], retainerId: 2),
        ]);

        var decisions = state.Containers
            .SelectMany(c => c.Snapshot.Items)
            .ToDictionary(
                s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
                s => MakeDecision(s.ItemId, s.IdentityKey, ItemDisposition.Keep),
                StringComparer.Ordinal);

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        // Non-unique ring 802 joins retainer:1, while the two copies of unique ring 800 stay in distinct retainers.
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 801).TargetContainerId);
        Assert.Equal("retainer:1", layout.Placements.Single(p => p.OriginalStack.ItemId == 802).TargetContainerId);
        var uniqueTargets = layout.Placements.Where(p => p.OriginalStack.ItemId == 800).Select(p => p.TargetContainerId).Distinct().ToList();
        Assert.Equal(2, uniqueTargets.Count);
    }

    [Fact]
    public void PlannerWizard_ReduceRetainers_KeepsSameCategoryTogether_WithCuratedPriority()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [100] = new() { ItemId = 100, Name = "Iron Ingot", UiCategoryName = "Metal", StackSize = 999 },
            [101] = new() { ItemId = 101, Name = "Steel Ingot", UiCategoryName = "Metal", StackSize = 999 },
            [102] = new() { ItemId = 102, Name = "Mythril Ingot", UiCategoryName = "Metal", StackSize = 999 },
            [200] = new() { ItemId = 200, Name = "Oak Lumber", UiCategoryName = "Lumber", StackSize = 999 },
            [201] = new() { ItemId = 201, Name = "Ash Lumber", UiCategoryName = "Lumber", StackSize = 999 },
            [202] = new() { ItemId = 202, Name = "Elm Lumber", UiCategoryName = "Lumber", StackSize = 999 },
            [300] = new() { ItemId = 300, Name = "Phoenix Down", UiCategoryName = "Medicine", StackSize = 99 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 10, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 101, 5),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 10, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 200, 5),
                MakeStack("retainer:2", "RetainerPage1", 1, 201, 5),
            ], retainerId: 2),
            MakeContainer("retainer:3", "Retainer 3", ContainerType.Retainer, 10, true, now, [
                MakeStack("retainer:3", "RetainerPage1", 0, 102, 5),
                MakeStack("retainer:3", "RetainerPage1", 1, 202, 5),
                MakeStack("retainer:3", "RetainerPage1", 2, 300, 1),
            ], retainerId: 3),
        ]);

        var suggestion = PlannerWizard.Suggest(
            state,
            metadata,
            new PlanningSettings(),
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<string, StackLayoutOverride>(),
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            reduceOptions: new ReduceRetainersOptions(RetainersToKeep: 2));

        Assert.Empty(suggestion.UnassignedKeys);
        // All Metals and Lumber consolidate together into retainer:1 (primary materials retainer), while curated Phoenix Down goes to Player Inventory.
        Assert.Equal("retainer:1", suggestion.Destinations["retainer:3|RetainerPage1|0"]);
        Assert.Equal("retainer:1", suggestion.Destinations["retainer:3|RetainerPage1|1"]);
        Assert.Equal("player:inventory", suggestion.Destinations["retainer:3|RetainerPage1|2"]);
    }

    [Fact]
    public void BattleTotems_AcrossMultipleInventories_AlwaysCoalesceIntoSingleContainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [500] = new() { ItemId = 500, Name = "Valigarmanda Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [501] = new() { ItemId = 501, Name = "Zoraal Ja Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [502] = new() { ItemId = 502, Name = "AAC Light-heavyweight Mythos I", UiCategoryName = "Other", ExchangesForDyeableGear = true, StackSize = 99 },
            [503] = new() { ItemId = 503, Name = "Eternal Queen Totem", UiCategoryName = "Miscellany", StackSize = 99 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 503, 2),
            ]),
            MakeContainer("player:saddlebag", "Saddlebag", ContainerType.Saddlebag, 70, true, now, [
                MakeStack("player:saddlebag", "SaddleBag1", 0, 502, 4),
            ]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 500, 10),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 501, 5),
            ], retainerId: 2),
        ]);

        var decisions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(500, "stack:500:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|0"] = MakeDecision(501, "stack:501:0", ItemDisposition.Keep),
            ["player:saddlebag|SaddleBag1|0"] = MakeDecision(502, "stack:502:0", ItemDisposition.MoveToSaddlebag),
            ["player:inventory|Inventory1|0"] = MakeDecision(503, "stack:503:0", ItemDisposition.Keep),
        };

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        // Every single totem/book must land in the exact same container (none left separate as "Already in a suitable place").
        var targetContainers = layout.Placements.Select(p => p.TargetContainerId).Distinct(StringComparer.Ordinal).ToList();
        Assert.Single(targetContainers);
        Assert.Equal("retainer:1", targetContainers[0]);
    }

    [Fact]
    public void BattleTotems_OnlySplitAcrossContainers_WhenPrimaryContainerRunsOutOfSpace()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [500] = new() { ItemId = 500, Name = "Valigarmanda Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [501] = new() { ItemId = 501, Name = "Zoraal Ja Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [502] = new() { ItemId = 502, Name = "Eternal Queen Totem", UiCategoryName = "Miscellany", StackSize = 99 },
            [503] = new() { ItemId = 503, Name = "Zelenia Totem", UiCategoryName = "Miscellany", StackSize = 99 },
        });

        // Retainer 1 has effective capacity 2 (3 * 0.95 -> 2), Retainer 2 has effective capacity 2.
        // 4 totems cannot fit in one retainer, so Retainer 1 fills to 2 and only the remaining 2 overflow to Retainer 2.
        var state = MakeState(now, [
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 3, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 500, 10),
                MakeStack("retainer:1", "RetainerPage1", 1, 501, 10),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 3, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 502, 10),
                MakeStack("retainer:2", "RetainerPage1", 1, 503, 10),
            ], retainerId: 2),
        ]);

        var decisions = state.Containers
            .SelectMany(c => c.Snapshot.Items)
            .ToDictionary(
                s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex),
                s => MakeDecision(s.ItemId, s.IdentityKey, ItemDisposition.Keep),
                StringComparer.Ordinal);

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        Assert.Equal(2, layout.Placements.Count(p => p.TargetContainerId == "retainer:1"));
        Assert.Equal(2, layout.Placements.Count(p => p.TargetContainerId == "retainer:2"));
    }

    [Fact]
    public void Materia_NeverSplitsAcrossInventoriesOrSaddlebag_AndPrefersMarketableOverCraftingRichRetainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            // Materia (including low-level Piety materia)
            [600] = new() { ItemId = 600, Name = "Savage Aim Materia XII", UiCategoryName = "Materia", ItemLevel = 690, StackSize = 999 },
            [601] = new() { ItemId = 601, Name = "Heavens' Eye Materia XII", UiCategoryName = "Materia", ItemLevel = 690, StackSize = 999 },
            [602] = new() { ItemId = 602, Name = "Savage Might Materia XI", UiCategoryName = "Materia", ItemLevel = 650, StackSize = 999 },
            [603] = new() { ItemId = 603, Name = "Piety Materia X", UiCategoryName = "Materia", ItemLevel = 560, MateriaStatName = "Piety", StackSize = 999 },
            // Crafting materials in retainer:1
            [700] = new() { ItemId = 700, Name = "Iron Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [701] = new() { ItemId = 701, Name = "Oak Lumber", UiCategoryName = "Lumber", IsCraftingIngredient = true, StackSize = 999 },
            [702] = new() { ItemId = 702, Name = "Linen Cloth", UiCategoryName = "Cloth", IsCraftingIngredient = true, StackSize = 999 },
            // Marketable items in retainer:2
            [800] = new() { ItemId = 800, Name = "Casual Jacket", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1, StackSize = 1 },
            [801] = new() { ItemId = 801, Name = "Stylish Boots", UiCategoryName = "Feet", IsEquippable = true, EquipLevel = 1, StackSize = 1 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, true, now, [
                MakeStack("player:inventory", "Inventory1", 0, 603, 5),
            ]),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, true, now, [
                MakeStack("player:saddlebag", "SaddleBag1", 0, 601, 10),
            ]),
            // retainer:1 is crafting-material-rich AND already holds two materia stacks
            MakeContainer("retainer:1", "Crafting Retainer", ContainerType.Retainer, 50, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 700, 99),
                MakeStack("retainer:1", "RetainerPage1", 1, 701, 99),
                MakeStack("retainer:1", "RetainerPage1", 2, 702, 99),
                MakeStack("retainer:1", "RetainerPage1", 3, 600, 12),
                MakeStack("retainer:1", "RetainerPage1", 4, 602, 8),
            ], retainerId: 1),
            // retainer:2 holds marketable items (no crafting materials)
            MakeContainer("retainer:2", "Market Retainer", ContainerType.Retainer, 50, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 800, 1),
                MakeStack("retainer:2", "RetainerPage1", 1, 801, 1),
            ], retainerId: 2),
        ]);

        var decisions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(603, "stack:603:0", ItemDisposition.Keep),
            ["player:saddlebag|SaddleBag1|0"] = MakeDecision(601, "stack:601:0", ItemDisposition.MoveToSaddlebag),
            ["retainer:1|RetainerPage1|0"] = MakeDecision(700, "stack:700:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(701, "stack:701:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(702, "stack:702:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:1|RetainerPage1|3"] = MakeDecision(600, "stack:600:0", ItemDisposition.PrepareForMarketBoard),
            ["retainer:1|RetainerPage1|4"] = MakeDecision(602, "stack:602:0", ItemDisposition.Keep),
            ["retainer:2|RetainerPage1|0"] = MakeDecision(800, "stack:800:0", ItemDisposition.PrepareForMarketBoard),
            ["retainer:2|RetainerPage1|1"] = MakeDecision(801, "stack:801:0", ItemDisposition.PrepareForMarketBoard),
        };

        var layout = _planner.GenerateLayout(state, metadata, decisions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);

        var materiaItemIds = new HashSet<uint> { 600, 601, 602, 603 };
        var materiaTargets = layout.Placements
            .Where(p => materiaItemIds.Contains(p.OriginalStack.ItemId))
            .Select(p => p.TargetContainerId)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        // All materia must land together in one container, never in saddlebag, and in the marketable retainer (not crafting-rich retainer:1).
        Assert.Single(materiaTargets);
        Assert.Equal("retainer:2", materiaTargets[0]);
    }

    [Fact]
    public void PlannerWizard_PlacesAllMateriaTogetherInMarketableNonCraftingRetainer()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [600] = new() { ItemId = 600, Name = "Savage Aim Materia XII", UiCategoryName = "Materia", ItemLevel = 690, StackSize = 999 },
            [601] = new() { ItemId = 601, Name = "Heavens' Eye Materia XII", UiCategoryName = "Materia", ItemLevel = 690, StackSize = 999 },
            [700] = new() { ItemId = 700, Name = "Iron Ingot", UiCategoryName = "Metal", IsCraftingIngredient = true, StackSize = 999 },
            [701] = new() { ItemId = 701, Name = "Oak Lumber", UiCategoryName = "Lumber", IsCraftingIngredient = true, StackSize = 999 },
            [800] = new() { ItemId = 800, Name = "Casual Jacket", UiCategoryName = "Body", IsEquippable = true, EquipLevel = 1, StackSize = 1 },
        });

        var state = MakeState(now, [
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, true, now, [
                MakeStack("player:saddlebag", "SaddleBag1", 0, 601, 10),
            ]),
            MakeContainer("retainer:1", "Crafting Retainer", ContainerType.Retainer, 50, true, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 700, 99),
                MakeStack("retainer:1", "RetainerPage1", 1, 701, 99),
                MakeStack("retainer:1", "RetainerPage1", 2, 600, 12),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Market Retainer", ContainerType.Retainer, 50, true, now, [
                MakeStack("retainer:2", "RetainerPage1", 0, 800, 1),
            ], retainerId: 2),
        ]);

        var decisions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:2|RetainerPage1|0"] = MakeDecision(800, "stack:800:0", ItemDisposition.PrepareForMarketBoard),
        };

        var suggestion = PlannerWizard.Suggest(
            state,
            metadata,
            new PlanningSettings(),
            decisions,
            new Dictionary<string, StackLayoutOverride>(),
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            reduceOptions: new ReduceRetainersOptions(RetainersToKeep: 2));

        Assert.Equal("retainer:2", suggestion.Destinations["retainer:1|RetainerPage1|2"]);
        Assert.Equal("retainer:2", suggestion.Destinations["player:saddlebag|SaddleBag1|0"]);
    }

    private static DispositionDecision MakeDecision(uint itemId, string idKey, ItemDisposition action, bool isProtected = false) => new()
    {
        ItemId = itemId,
        IdentityKey = idKey,
        Action = action,
        Reason = "Test",
        Confidence = 1.0f,
        Classification = new ClassificationResult
        {
            ItemId = itemId,
            IdentityKey = idKey,
            Tags = isProtected ? new HashSet<string> { ClassificationTags.Protected } : new HashSet<string>(),
            Evaluations = [],
        },
    };

    private static CharacterInventoryState MakeState(DateTimeOffset now, List<ContainerStateEntry> containers) => new()
    {
        CharacterContentId = 1,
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
        DateTimeOffset? capturedAt,
        List<ItemStack> items,
        ulong? retainerId = null)
        => new()
        {
            Freshness = available ? SnapshotFreshness.Fresh : SnapshotFreshness.Cached,
            Snapshot = new ContainerSnapshot
            {
                ContainerId = id,
                DisplayName = name,
                Type = type,
                Capacity = capacity,
                IsAvailable = available,
                Access = available ? ContainerAccess.Live : ContainerAccess.Inaccessible,
                Capabilities = ContainerCapabilities.ReadCached,
                RetainerId = retainerId,
                CapturedAtUtc = capturedAt,
                IsLiveCapture = available,
                Items = items,
            },
        };

    private static ItemStack MakeStack(string cId, string subKey, int slot, uint itemId, int qty, string? identityKey = null) => new()
    {
        ContainerId = cId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        CapturedAtUtc = DateTimeOffset.UtcNow,
        IdentityKey = identityKey ?? $"stack:{itemId}:0",
    };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
