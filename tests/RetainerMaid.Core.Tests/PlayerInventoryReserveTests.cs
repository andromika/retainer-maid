using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class PlayerInventoryReserveTests
{
    [Fact]
    public void LayoutOptimization_KeepsTwoFullInventoriesVacant_AndPlacesImmediateSaleInReservedBags()
    {
        var now = DateTimeOffset.UtcNow;
        var metaDict = new Dictionary<uint, ItemMetadata>();
        var playerItems = new List<ItemStack>();
        var dispositions = new Dictionary<string, DispositionDecision>(StringComparer.Ordinal);

        // 85 quick-access consumables currently in Player Inventory (exceeds 70-slot regular cap by 15)
        for (var i = 0; i < 85; i++)
        {
            var itemId = (uint)(1000 + i);
            metaDict[itemId] = new ItemMetadata
            {
                ItemId = itemId,
                Name = $"Raid Potion {i}",
                UiCategoryName = "Medicine",
                StackSize = 99,
            };
            var (subKey, slotIdx) = SlotLinearMapper.FromLinear(ContainerType.PlayerInventory, i);
            var stack = MakeStack("player:inventory", subKey, slotIdx, itemId, 10, now);
            playerItems.Add(stack);
            dispositions[OwnershipAssessment.MakeSlotKey("player:inventory", subKey, slotIdx)] =
                MakeDecision(itemId, stack.IdentityKey, ItemDisposition.KeepAccessible);
        }

        // 5 immediate-sale items in Player Inventory (allowed in reserved bags 3-4, marked PlannedNpcSale)
        for (var i = 0; i < 5; i++)
        {
            var itemId = (uint)(2000 + i);
            metaDict[itemId] = new ItemMetadata
            {
                ItemId = itemId,
                Name = $"Vendor Trash {i}",
                UiCategoryName = "Miscellany",
                StackSize = 99,
                VendorSellPrice = 50,
                Rarity = 1,
            };
            var (subKey, slotIdx) = SlotLinearMapper.FromLinear(ContainerType.PlayerInventory, 85 + i);
            var stack = MakeStack("player:inventory", subKey, slotIdx, itemId, 1, now);
            playerItems.Add(stack);
            dispositions[OwnershipAssessment.MakeSlotKey("player:inventory", subKey, slotIdx)] =
                MakeDecision(itemId, stack.IdentityKey, ItemDisposition.PrepareForNpcSale);
        }

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, playerItems),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [], retainerId: 1),
        ]);

        var settings = new PlanningSettings { PlayerInventoryFreeSlotReserve = 0 }; // even if configured lower, 2 full bags (70) are enforced
        var layout = new LayoutOptimizationService().GenerateLayout(
            state, new FakeMetadataService(metaDict), dispositions, new Dictionary<uint, UserItemOverride>(), settings, now);

        var regularInPlayer = layout.Placements.Count(p =>
            p.TargetContainerId == "player:inventory"
            && !PlayerInventoryPolicy.IsImmediateSalePlacement(p));
        var saleInPlayer = layout.Placements.Where(p =>
            p.TargetContainerId == "player:inventory"
            && PlayerInventoryPolicy.IsImmediateSalePlacement(p)).ToList();

        Assert.Equal(70, regularInPlayer);
        Assert.Equal(5, saleInPlayer.Count);
        Assert.All(saleInPlayer, p => Assert.Equal(PlannedChangeKind.PlannedNpcSale, p.ChangeKind));

        // Visual slots: regular items stay in bags 1-2 (0..69), immediate-sale items land in reserved bags 3-4 (70..139).
        var visualSlots = PlannedSlotLayout.Compute(layout, state, new FakeMetadataService(metaDict));
        foreach (var p in layout.Placements.Where(p => p.TargetContainerId == "player:inventory"))
        {
            var slot = visualSlots[PlannedSlotLayout.KeyOf(p)];
            if (PlayerInventoryPolicy.IsImmediateSalePlacement(p))
            {
                Assert.InRange(slot, 70, 139);
            }
            else
            {
                Assert.InRange(slot, 0, 69);
            }
        }

        var moveGraph = new MoveGraphService().BuildMoveGraph(state, layout);
        var validation = new PlanValidationService().Validate(state, layout, moveGraph, dispositions);
        Assert.True(validation.IsValid, string.Join("; ", validation.Errors));
    }

    [Fact]
    public void PlannerWizard_EnforcesTwoVacantInventories_AndStagesImmediateSaleInReservedSpace()
    {
        var now = DateTimeOffset.UtcNow;
        var metaDict = new Dictionary<uint, ItemMetadata>();
        var playerItems = new List<ItemStack>();
        var retainerItems = new List<ItemStack>();
        var dispositions = new Dictionary<string, DispositionDecision>(StringComparer.Ordinal);

        // 80 regular items in Player Inventory; retainer:1 has 10 slots so 10 overflow to retainer:1
        for (var i = 0; i < 80; i++)
        {
            var itemId = (uint)(3000 + i);
            metaDict[itemId] = new ItemMetadata { ItemId = itemId, Name = $"Item {i}", UiCategoryName = "Miscellany", StackSize = 99 };
            var (subKey, slotIdx) = SlotLinearMapper.FromLinear(ContainerType.PlayerInventory, i);
            var stack = MakeStack("player:inventory", subKey, slotIdx, itemId, 1, now);
            playerItems.Add(stack);
            dispositions[OwnershipAssessment.MakeSlotKey("player:inventory", subKey, slotIdx)] =
                MakeDecision(itemId, stack.IdentityKey, ItemDisposition.Keep);
        }

        // 3 immediate-sale items sitting on retainer:2 -> staged into Player Inventory's reserved 2-bag space
        for (var i = 0; i < 3; i++)
        {
            var itemId = (uint)(4000 + i);
            metaDict[itemId] = new ItemMetadata { ItemId = itemId, Name = $"Sellable Junk {i}", UiCategoryName = "Miscellany", StackSize = 99, VendorSellPrice = 30, Rarity = 1 };
            var stack = MakeStack("retainer:2", "RetainerPage1", i, itemId, 1, now);
            retainerItems.Add(stack);
            dispositions[OwnershipAssessment.MakeSlotKey("retainer:2", "RetainerPage1", i)] =
                MakeDecision(itemId, stack.IdentityKey, ItemDisposition.PrepareForNpcSale);
        }

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, playerItems),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 10, now, [], retainerId: 2),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 10, now, retainerItems, retainerId: 1),
        ]);

        var metadata = new FakeMetadataService(metaDict);
        var groups = new Dictionary<string, HashSet<StorageGroup>>(StringComparer.Ordinal)
        {
            ["player:inventory"] = [StorageGroup.Miscellaneous],
        };

        var suggestion = PlannerWizard.Suggest(
            state, metadata, new PlanningSettings(), dispositions,
            new Dictionary<string, StackLayoutOverride>(), PlannerWizardGoal.ReduceRetainers, groups,
            reduceOptions: new ReduceRetainersOptions(RetainersToKeep: 1));

        var regularInPlayer = suggestion.Destinations.Count(kv =>
            kv.Value == "player:inventory"
            && !PlayerInventoryPolicy.IsImmediateSaleDisposition(dispositions.GetValueOrDefault(kv.Key)));
        var saleInPlayer = suggestion.Destinations.Count(kv =>
            kv.Value == "player:inventory"
            && PlayerInventoryPolicy.IsImmediateSaleDisposition(dispositions.GetValueOrDefault(kv.Key)));

        Assert.Equal(70, regularInPlayer);
        Assert.Equal(3, saleInPlayer);
        Assert.Empty(suggestion.UnassignedKeys);

        // Applying the wizard plan places immediate-sale items into reserved slots 70..139 and passes validation.
        var service = new DesiredLayoutService();
        service.SynchronizeState(state, metadata, dispositions, new Dictionary<uint, UserItemOverride>(), new PlanningSettings(), now);
        var applied = service.ApplyPlannerAssignments(suggestion.Destinations, now);
        Assert.True(applied.Accepted, applied.Message);
        Assert.True(applied.UpdatedPlan!.Validation.IsValid, string.Join("; ", applied.UpdatedPlan.Validation.Errors));

        var slots = PlannedSlotLayout.Compute(applied.UpdatedPlan.Layout, state, metadata);
        foreach (var saleKey in retainerItems.Select(s => OwnershipAssessment.MakeSlotKey(s.ContainerId, s.SubContainerKey, s.SlotIndex)))
        {
            Assert.InRange(slots[saleKey], 70, 139);
        }
    }

    [Fact]
    public void PlanValidation_RejectsFinishedPlanWithFewerThanTwoVacantInventoriesForRegularItems()
    {
        var now = DateTimeOffset.UtcNow;
        var playerItems = new List<ItemStack>();
        var placements = new List<PlannedItemPlacement>();
        var dispositions = new Dictionary<string, DispositionDecision>(StringComparer.Ordinal);

        // 75 regular items in 140-slot Player Inventory leaves only 65 vacant slots (< 70 required).
        for (var i = 0; i < 75; i++)
        {
            var itemId = (uint)(5000 + i);
            var (subKey, slotIdx) = SlotLinearMapper.FromLinear(ContainerType.PlayerInventory, i);
            var stack = MakeStack("player:inventory", subKey, slotIdx, itemId, 1, now);
            playerItems.Add(stack);
            dispositions[OwnershipAssessment.MakeSlotKey("player:inventory", subKey, slotIdx)] =
                MakeDecision(itemId, stack.IdentityKey, ItemDisposition.Keep);
            placements.Add(new PlannedItemPlacement
            {
                OriginalStack = stack,
                SourceContainerId = "player:inventory",
                TargetContainerId = "player:inventory",
                PlannedQuantity = 1,
                ChangeKind = PlannedChangeKind.Unchanged,
                Disposition = ItemDisposition.Keep,
            });
        }

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, playerItems),
        ]);

        var layout = new ProposedLayout
        {
            CharacterContentId = 1,
            GeneratedAtUtc = now,
            Containers =
            [
                new PlannedContainerSummary
                {
                    ContainerId = "player:inventory",
                    DisplayName = "Player Inventory",
                    Type = ContainerType.PlayerInventory,
                    Tier = StorageTier.Tier0_PlayerInventory,
                    IsAvailable = true,
                    Capacity = 140,
                    EffectiveCapacity = 70,
                    OriginalOccupiedSlots = 75,
                    PlannedOccupiedSlots = 75,
                    IncomingCount = 0,
                    OutgoingCount = 0,
                    Freshness = SnapshotFreshness.Fresh,
                },
            ],
            Placements = placements,
        };

        var moveGraph = new MoveGraph { IsFeasible = true, InitialFreePlayerSlots = 65 };
        var validation = new PlanValidationService().Validate(state, layout, moveGraph, dispositions);

        Assert.False(validation.IsValid);
        Assert.Contains(validation.Errors, e => e.Contains("2 full inventories", StringComparison.OrdinalIgnoreCase));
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

    private static ItemStack MakeStack(string containerId, string subKey, int slot, uint itemId, int qty, DateTimeOffset now) => new()
    {
        ContainerId = containerId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        CapturedAtUtc = now,
        IdentityKey = $"stack:{itemId}:0",
    };

    private static DispositionDecision MakeDecision(uint itemId, string idKey, ItemDisposition action) => new()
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
