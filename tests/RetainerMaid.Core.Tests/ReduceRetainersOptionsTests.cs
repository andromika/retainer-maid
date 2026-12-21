using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class ReduceRetainersOptionsTests
{
    [Fact]
    public void ReduceRetainers_MandatorilyKeepsOldestRegisteredRetainers()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Iron Ore", UiCategoryName = "Stone" },
            [11] = new() { ItemId = 11, Name = "Silver Ore", UiCategoryName = "Stone" },
        });

        // Registered in order: r1 (order 0, id 100), r2 (order 1, id 200), r3 (order 2, id 300), r4 (order 3, id 400).
        // Keeping 2 must mandatorily keep r1 and r2 (oldest registered), with r3 as next unlockable.
        var state = MakeState(now, [
            MakeRetainer("retainer:400", "AlphaNewest", 400, 5, now, [MakeStack("retainer:400", 0, 10)], retainerOrder: 3),
            MakeRetainer("retainer:300", "BetaThird", 300, 5, now, [MakeStack("retainer:300", 0, 11)], retainerOrder: 2),
            MakeRetainer("retainer:200", "GammaSecond", 200, 5, now, [], retainerOrder: 1),
            MakeRetainer("retainer:100", "ZetaOldest", 100, 5, now, [], retainerOrder: 0),
        ]);

        var selection = PlannerWizard.SelectRetainersForReduction(
            state.Containers.Select(c => c.Snapshot),
            retainersToKeep: 2);
        Assert.Equal(["retainer:100", "retainer:200"], selection.KeptRetainers.Select(r => r.ContainerId));
        Assert.Equal("retainer:300", selection.NextUnlockableRetainer?.ContainerId);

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
        Assert.Equal("retainer:300", suggestion.NextUnlockableRetainerId);
        Assert.All(suggestion.Destinations.Values, dest =>
            Assert.Contains(dest, new[] { "retainer:100", "retainer:200" }));
    }

    [Fact]
    public void ReduceRetainers_DefaultOptions_BleedsExceedingItemsIntoAvailableDroppedRetainersInRegistrationOrder()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Magicked Prism (Wings)", UiCategoryName = "Miscellany" },
            [2] = new() { ItemId = 2, Name = "Copper Ore", UiCategoryName = "Stone", IsUnrestrictedNpcVendorItem = true },
            [3] = new() { ItemId = 3, Name = "Mythril Ore", UiCategoryName = "Stone" },
            [4] = new() { ItemId = 4, Name = "Darksteel Ore", UiCategoryName = "Stone" },
            [5] = new() { ItemId = 5, Name = "Cobalt Ore", UiCategoryName = "Stone" },
        });

        // 4 available retainers, keeping 2 (r1 cap 1 + r2 cap 1 = 2 active slots).
        // Next unlockable is r3 (cap 1). Next older available dropped retainer is r4 (cap 1).
        // 5 items total -> 2 important go to r1/r2, 3rd goes to r3 (next unlockable),
        // 4th bleeds into r4 (older available dropped retainer), and the most insignificant
        // remaining item (Magicked Prism) goes to Decision Limbo.
        var state = MakeState(now, [
            MakeRetainer("retainer:1", "Kept1", 1, 1, now, [MakeStack("retainer:1", 0, 4)], retainerOrder: 0),
            MakeRetainer("retainer:2", "Kept2", 2, 1, now, [MakeStack("retainer:2", 0, 3)], retainerOrder: 1),
            MakeRetainer("retainer:3", "NextUnlockable", 3, 1, now, [MakeStack("retainer:3", 0, 5)], retainerOrder: 2),
            MakeRetainer("retainer:4", "OlderDropped", 4, 1, now, [
                MakeStack("retainer:4", 0, 1),
                MakeStack("retainer:4", 1, 2),
            ], retainerOrder: 3),
        ]);

        var defaults = new ReduceRetainersOptions();
        Assert.True(defaults.KeepExceedingInNextUnlockableRetainer);
        Assert.Equal(PremiumSaddlebagReductionMode.Excluded, defaults.PremiumSaddlebagMode);

        var suggestion = PlannerWizard.Suggest(
            state,
            metadata,
            new PlanningSettings(),
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<string, StackLayoutOverride>(),
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            reduceOptions: defaults);

        var prismKey = OwnershipAssessment.MakeSlotKey("retainer:4", "page0", 0);
        var copperKey = OwnershipAssessment.MakeSlotKey("retainer:4", "page0", 1);

        Assert.Equal("retainer:3", suggestion.NextUnlockableRetainerId);
        Assert.Equal(["retainer:3", "retainer:4"], suggestion.OffloadRetainerIds);
        Assert.Contains("retainer:3", suggestion.Destinations.Values);
        Assert.Equal("retainer:4", suggestion.Destinations[copperKey]);
        Assert.Equal([prismKey], suggestion.UnassignedKeys);
    }

    [Fact]
    public void ReduceRetainers_NonMainContainerIds_DimsDroppedRetainersAndInactivePremiumSaddlebag_AndPersistsInPlan()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Iron Ore", UiCategoryName = "Stone" },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, now, []),
            MakeContainer("player:premium_saddlebag", "Premium Saddlebag", ContainerType.PremiumSaddlebag, 70, now, []),
            MakeRetainer("retainer:1", "R1", 1, 10, now, [], retainerOrder: 0),
            MakeRetainer("retainer:2", "R2", 2, 10, now, [], retainerOrder: 1),
            MakeRetainer("retainer:3", "R3", 3, 10, now, [MakeStack("retainer:3", 0, 10)], retainerOrder: 2),
            MakeRetainer("retainer:4", "R4", 4, 10, now, [], retainerOrder: 3),
        ]);

        var containers = state.Containers.Select(c => c.Snapshot).ToList();

        // Keeping 2 retainers, Premium Saddlebag Excluded -> r3, r4, and premium saddlebag are non-main.
        var nonMainTwo = PlannerWizard.ComputeNonMainContainerIds(
            containers,
            new ReduceRetainersOptions(RetainersToKeep: 2, PremiumSaddlebagMode: PremiumSaddlebagReductionMode.Excluded));
        Assert.Equal(
            new HashSet<string>(["retainer:3", "retainer:4", "player:premium_saddlebag"], StringComparer.Ordinal),
            nonMainTwo);

        // Keeping 3 retainers, Premium Saddlebag OffloadArchive -> r4 and premium saddlebag are non-main.
        var nonMainOffload = PlannerWizard.ComputeNonMainContainerIds(
            containers,
            new ReduceRetainersOptions(RetainersToKeep: 3, PremiumSaddlebagMode: PremiumSaddlebagReductionMode.OffloadArchive));
        Assert.Equal(
            new HashSet<string>(["retainer:4", "player:premium_saddlebag"], StringComparer.Ordinal),
            nonMainOffload);

        // Keeping 3 retainers, Premium Saddlebag KeepActive -> only r4 is non-main (premium saddlebag is active).
        var nonMainKeepActive = PlannerWizard.ComputeNonMainContainerIds(
            containers,
            new ReduceRetainersOptions(RetainersToKeep: 3, PremiumSaddlebagMode: PremiumSaddlebagReductionMode.KeepActive));
        Assert.Equal(
            new HashSet<string>(["retainer:4"], StringComparer.Ordinal),
            nonMainKeepActive);

        // Applying reduction plan to DesiredLayoutService propagates NonMainContainerIds to ReorganizationPlan.
        var desired = new DesiredLayoutService();
        desired.SynchronizeState(
            state,
            metadata,
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<uint, UserItemOverride>(),
            new PlanningSettings(),
            now);

        var suggestion = desired.SuggestWizardPlan(
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            new ReduceRetainersOptions(RetainersToKeep: 2, PremiumSaddlebagMode: PremiumSaddlebagReductionMode.Excluded))!;
        var applied = desired.ApplyPlannerAssignments(
            suggestion.Destinations,
            now,
            limboSlotKeys: suggestion.UnassignedKeys,
            nonMainContainerIds: suggestion.NonMainContainerIds);

        Assert.True(applied.Accepted);
        Assert.Equal(nonMainTwo, applied.UpdatedPlan!.NonMainContainerIds);

        // Undoing back past ApplyPlannerAssignments (and its auto-sort step) clears NonMainContainerIds; Redo restores them.
        DesiredLayoutEditResult? undone = null;
        while (desired.CanUndo)
        {
            undone = desired.Undo(now);
            Assert.True(undone.Accepted);
        }
        Assert.NotNull(undone);
        Assert.Empty(undone!.UpdatedPlan!.NonMainContainerIds);

        DesiredLayoutEditResult? redone = null;
        while (desired.CanRedo)
        {
            redone = desired.Redo(now);
            Assert.True(redone.Accepted);
        }
        Assert.NotNull(redone);
        Assert.Equal(nonMainTwo, redone!.UpdatedPlan!.NonMainContainerIds);
    }

    [Fact]
    public void ReduceRetainers_PremiumSaddlebagKeepActive_RequiresThreeOrMoreRetainers()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Iron Ore", UiCategoryName = "Stone" },
            [11] = new() { ItemId = 11, Name = "Silver Ore", UiCategoryName = "Stone" },
            [12] = new() { ItemId = 12, Name = "Gold Ore", UiCategoryName = "Stone" },
            [13] = new() { ItemId = 13, Name = "Mythril Ore", UiCategoryName = "Stone" },
        });

        var state = MakeState(now, [
            MakeContainer("player:premium_saddlebag", "Premium Saddlebag", ContainerType.PremiumSaddlebag, 5, now, [
                MakeStack("player:premium_saddlebag", 0, 10),
            ]),
            MakeRetainer("retainer:1", "R1", 1, 1, now, [MakeStack("retainer:1", 0, 13)]),
            MakeRetainer("retainer:2", "R2", 2, 1, now, [MakeStack("retainer:2", 0, 11)]),
            MakeRetainer("retainer:3", "R3", 3, 1, now, [MakeStack("retainer:3", 0, 12)]),
            MakeRetainer("retainer:4", "R4", 4, 1, now, []),
        ]);

        // With 2 retainers kept (r4, r3 = 2 slots), KeepActive is normalized to Excluded -> 2 items overflow.
        var withTwo = PlannerWizard.Suggest(
            state,
            metadata,
            new PlanningSettings(),
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<string, StackLayoutOverride>(),
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            reduceOptions: new ReduceRetainersOptions(
                RetainersToKeep: 2,
                KeepExceedingInNextUnlockableRetainer: false,
                PremiumSaddlebagMode: PremiumSaddlebagReductionMode.KeepActive));

        Assert.DoesNotContain("player:premium_saddlebag", withTwo.Destinations.Values);
        Assert.Equal(2, withTwo.UnassignedKeys.Count);

        // With 3 retainers kept (r4, r3, r2 = 3 slots), KeepActive keeps Premium Saddlebag active -> 4th item fits there.
        var withThree = PlannerWizard.Suggest(
            state,
            metadata,
            new PlanningSettings(),
            new Dictionary<string, DispositionDecision>(),
            new Dictionary<string, StackLayoutOverride>(),
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            reduceOptions: new ReduceRetainersOptions(
                RetainersToKeep: 3,
                KeepExceedingInNextUnlockableRetainer: false,
                PremiumSaddlebagMode: PremiumSaddlebagReductionMode.KeepActive));

        Assert.Empty(withThree.UnassignedKeys);
        Assert.Contains("player:premium_saddlebag", withThree.Destinations.Values);
        Assert.Null(withThree.OffloadPremiumSaddlebagId);
    }

    [Fact]
    public void ReduceRetainers_PremiumSaddlebagOffloadArchive_RoutesNonNearFutureItemsAndKeepsActiveItems()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new DictMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Phoenix Down", UiCategoryName = "Medicine" },
            [2] = new() { ItemId = 2, Name = "Anemos Crystal", UiCategoryName = "Miscellany" },
            [3] = new() { ItemId = 3, Name = "Dormant Relic", UiCategoryName = "Miscellany" },
            [4] = new() { ItemId = 4, Name = "Raid Food", UiCategoryName = "Meal", ItemLevel = 740 },
        });

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("player:premium_saddlebag", "Premium Saddlebag", ContainerType.PremiumSaddlebag, 10, now, []),
            MakeRetainer("retainer:1", "Kept1", 1, 10, now, [], retainerOrder: 0),
            MakeRetainer("retainer:2", "Kept2", 2, 10, now, [], retainerOrder: 1),
            MakeRetainer("retainer:3", "Newest", 3, 10, now, [
                MakeStack("retainer:3", 0, 1),
                MakeStack("retainer:3", 1, 2),
                MakeStack("retainer:3", 2, 3),
                MakeStack("retainer:3", 3, 4),
            ], retainerOrder: 2),
        ]);

        var dormantKey = OwnershipAssessment.MakeSlotKey("retainer:3", "page0", 2);
        var decisions = new Dictionary<string, DispositionDecision>
        {
            [dormantKey] = new()
            {
                ItemId = 3,
                IdentityKey = "stack:3:2",
                Action = ItemDisposition.MoveToPaidRetainer,
                Reason = "Dormant long-term storage",
                Confidence = 0.85f,
                Classification = new ClassificationResult
                {
                    ItemId = 3,
                    IdentityKey = "stack:3:2",
                    Tags = new HashSet<string> { ClassificationTags.LongTermStorage },
                    Evaluations = [],
                },
            },
        };

        var suggestion = PlannerWizard.Suggest(
            state,
            metadata,
            new PlanningSettings(),
            decisions,
            new Dictionary<string, StackLayoutOverride>(),
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            reduceOptions: new ReduceRetainersOptions(
                RetainersToKeep: 2,
                KeepExceedingInNextUnlockableRetainer: true,
                PremiumSaddlebagMode: PremiumSaddlebagReductionMode.OffloadArchive));

        var phoenixKey = OwnershipAssessment.MakeSlotKey("retainer:3", "page0", 0);
        var anemosKey = OwnershipAssessment.MakeSlotKey("retainer:3", "page0", 1);
        var foodKey = OwnershipAssessment.MakeSlotKey("retainer:3", "page0", 3);

        Assert.Equal("player:premium_saddlebag", suggestion.OffloadPremiumSaddlebagId);
        // Field operations material + LongTermStorage item are offloaded to Premium Saddlebag
        Assert.Equal("player:premium_saddlebag", suggestion.Destinations[anemosKey]);
        Assert.Equal("player:premium_saddlebag", suggestion.Destinations[dormantKey]);
        // Active staple & top raid food stay in active storage (Player Inventory)
        Assert.Equal("player:inventory", suggestion.Destinations[phoenixKey]);
        Assert.Equal("player:inventory", suggestion.Destinations[foodKey]);
        Assert.Empty(suggestion.UnassignedKeys);
    }

    private static CharacterInventoryState MakeState(DateTimeOffset now, List<ContainerStateEntry> containers) => new()
    {
        CharacterContentId = 1,
        CharacterName = "Tester",
        HomeWorld = "Gilgamesh",
        EvaluatedAtUtc = now,
        Containers = containers,
    };

    private static ContainerStateEntry MakeRetainer(
        string id,
        string name,
        ulong retainerId,
        int capacity,
        DateTimeOffset now,
        List<ItemStack> items,
        int? retainerOrder = null) => new()
    {
        Freshness = SnapshotFreshness.Fresh,
        Snapshot = new ContainerSnapshot
        {
            ContainerId = id,
            DisplayName = name,
            Type = ContainerType.Retainer,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.MoveIn | ContainerCapabilities.MoveOut,
            RetainerId = retainerId,
            RetainerOrder = retainerOrder,
            IsAvailable = true,
            CapturedAtUtc = now,
            Capacity = capacity,
            Items = items,
        },
    };

    private static ContainerStateEntry MakeContainer(
        string id,
        string name,
        ContainerType type,
        int capacity,
        DateTimeOffset now,
        List<ItemStack> items) => new()
    {
        Freshness = SnapshotFreshness.Fresh,
        Snapshot = new ContainerSnapshot
        {
            ContainerId = id,
            DisplayName = name,
            Type = type,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive | ContainerCapabilities.MoveIn | ContainerCapabilities.MoveOut,
            IsAvailable = true,
            CapturedAtUtc = now,
            Capacity = capacity,
            Items = items,
        },
    };

    private static ItemStack MakeStack(string containerId, int slot, uint itemId, int quantity = 1) => new()
    {
        ContainerId = containerId,
        SubContainerKey = "page0",
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = quantity,
        IdentityKey = $"stack:{itemId}:{slot}",
    };

    private sealed class DictMetadataService(Dictionary<uint, ItemMetadata> map) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => map.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(map.ContainsKey).ToDictionary(id => id, id => map[id]);
    }
}
