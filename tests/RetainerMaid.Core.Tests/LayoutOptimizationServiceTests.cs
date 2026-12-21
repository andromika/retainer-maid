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
