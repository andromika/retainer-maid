using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class OrganizerInteractionTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public OrganizerInteractionTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-interaction-{Guid.NewGuid():N}.db");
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
    public void NavigationState_FocusesExactSlot_HighlightsTemporarily_AndClearsOnOtherSelection()
    {
        var now = new DateTimeOffset(2026, 12, 19, 12, 0, 0, TimeSpan.Zero);
        var state = new OrganizerNavigationState { HighlightDuration = TimeSpan.FromSeconds(6) };
        Assert.True(SlotKeyReference.TryParse("retainer:1|RetainerPage1|40", out var reference));

        state.FocusSlot(reference, "retainer:2", OrganizerNavigationView.Planned, now);

        Assert.Equal("retainer:1|RetainerPage1|40", state.PendingFocusSlotKey);
        Assert.True(state.IsTargetHighlighted("retainer:1|RetainerPage1|40", now.AddSeconds(1)));
        Assert.False(state.IsTargetHighlighted("retainer:1|RetainerPage1|41", now.AddSeconds(1)));
        Assert.True(state.IsContainerHighlighted("retainer:1", now.AddSeconds(1)));
        Assert.True(state.IsDestinationHighlighted("retainer:2", now.AddSeconds(1)));
        Assert.False(state.IsDestinationHighlighted("retainer:1", now.AddSeconds(1)));
        Assert.Equal(OrganizerNavigationView.Planned, state.PreferredView);

        state.Tick(now.AddSeconds(7));
        Assert.False(state.IsTargetHighlighted("retainer:1|RetainerPage1|40", now.AddSeconds(7)));
        Assert.False(state.IsContainerHighlighted("retainer:1", now.AddSeconds(7)));

        state.FocusSlot(reference, "retainer:2", OrganizerNavigationView.Planned, now);
        state.OnSelectionChanged("player:inventory|Inventory1|0");
        Assert.False(state.IsTargetHighlighted("retainer:1|RetainerPage1|40", now.AddSeconds(1)));
    }

    [Fact]
    public void NavigationScrollMath_ScrollsOnlyTheTargetPanel_AndKeepsVisibleItemsStill()
    {
        // Target below viewport: scroll down until it is centered and inside the viewport.
        var deltaBelow = NavigationScrollMath.ComputeScrollDelta(
            targetMinY: 1200f,
            targetMaxY: 1240f,
            viewportTopY: 100f,
            viewportBottomY: 600f,
            currentScrollY: 0f,
            maxScrollY: 2000f,
            margin: 16f);
        Assert.True(deltaBelow > 0f);
        var afterBelowCenter = 1220f - deltaBelow;
        Assert.InRange(afterBelowCenter, 116f, 584f);

        // Target above viewport: scroll up.
        var deltaAbove = NavigationScrollMath.ComputeScrollDelta(
            targetMinY: -300f,
            targetMaxY: -260f,
            viewportTopY: 100f,
            viewportBottomY: 600f,
            currentScrollY: 500f,
            maxScrollY: 2000f,
            margin: 16f);
        Assert.True(deltaAbove < 0f);
        Assert.Equal(0f, 500f + deltaAbove);

        // Already visible target: no scroll, so unrelated panel positions stay unchanged.
        var visibleDelta = NavigationScrollMath.ComputeScrollDelta(
            targetMinY: 200f,
            targetMaxY: 240f,
            viewportTopY: 100f,
            viewportBottomY: 600f,
            currentScrollY: 0f,
            maxScrollY: 2000f,
            margin: 16f);
        Assert.Equal(0f, visibleDelta);

        // Outer nested panel does not move when only inner panel needs scrolling.
        var outerDelta = NavigationScrollMath.ComputeScrollDelta(
            targetMinY: 250f,
            targetMaxY: 290f,
            viewportTopY: 100f,
            viewportBottomY: 600f,
            currentScrollY: 0f,
            maxScrollY: 2000f,
            margin: 16f);
        Assert.Equal(0f, outerDelta);
    }

    [Fact]
    public void ExactItemSearch_MatchesOnlyExactItemIdAndHqIdentity()
    {
        var hq = MakeStack("player:inventory", "Inventory1", 0, 12345, 1, isHq: true);
        var nq = MakeStack("player:inventory", "Inventory1", 1, 12345, 1, isHq: false);
        var similarId = MakeStack("player:inventory", "Inventory1", 2, 1234, 1, isHq: true);

        var hqSearch = ExactItemSearch.ForStack(hq);
        Assert.Equal("#12345 HQ", hqSearch.DisplayText);
        Assert.True(hqSearch.Matches(hq));
        Assert.False(hqSearch.Matches(nq));
        Assert.False(hqSearch.Matches(similarId));

        var anyQuality = new ExactItemSearch(12345);
        Assert.True(anyQuality.Matches(hq));
        Assert.True(anyQuality.Matches(nq));
        Assert.False(anyQuality.Matches(similarId));
    }

    [Fact]
    public void SystemProtectedItem_MovesImmediatelyWithoutConfirmation_AndKeepsTargetSlot()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = MakeMetadata();
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now,
                [MakeStack("player:inventory", "Inventory1", 0, 100, 5)]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now,
                [MakeStack("retainer:1", "RetainerPage1", 0, 104, 1, identityKey: "inst:104:0")], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, now, [], retainerId: 2),
        ]);
        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:1|RetainerPage1|0"] = MakeDecision(104, "inst:104:0", ItemDisposition.OffLimits, isProtected: true),
        };

        var service = new DesiredLayoutService(repository: _repository);
        service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), new PlanningSettings(), now);

        // System safety protection (OffLimits / Protected tag) is not a manual movement lock.
        var move = service.TryMoveStacks(["retainer:1|RetainerPage1|0"], "retainer:2", 7, now.AddSeconds(1));

        Assert.True(move.Accepted);
        Assert.Equal(DesiredLayoutRejectionCode.None, move.RejectionCode);
        Assert.NotNull(move.UpdatedPlan);
        var placement = move.UpdatedPlan!.Layout.Placements.Single(p => p.OriginalStack.ItemId == 104);
        Assert.Equal("retainer:2", placement.TargetContainerId);
        var slots = PlannedSlotLayout.Compute(move.UpdatedPlan.Layout, state);
        Assert.Equal(7, slots["retainer:1|RetainerPage1|0"]);
    }

    [Fact]
    public void UserProtection_BlocksManualAndAutomaticMovement_Persists_AndCanBeRemoved()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = MakeMetadata();
        var stackA = MakeStack("player:inventory", "Inventory1", 0, 100, 5, identityKey: "inst:100:0");
        var stackB = MakeStack("player:inventory", "Inventory1", 1, 100, 5, identityKey: "inst:100:1");
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, [stackA, stackB]),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, now, [], retainerId: 2),
        ]);
        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(100, "inst:100:0", ItemDisposition.MoveToFreeRetainer),
            ["player:inventory|Inventory1|1"] = MakeDecision(100, "inst:100:1", ItemDisposition.MoveToFreeRetainer),
        };
        const ulong charId = 42;
        var settings = new PlanningSettings();

        var service = new DesiredLayoutService(repository: _repository);
        service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), settings, now);
        var protect = service.SetStacksProtected(["player:inventory|Inventory1|0"], true, now.AddSeconds(1));
        Assert.True(protect.Accepted);

        var protectedPlacement = protect.UpdatedPlan!.Layout.Placements
            .Single(p => p.OriginalStack.IdentityKey == "inst:100:0");
        Assert.Equal("player:inventory", protectedPlacement.TargetContainerId);
        Assert.Equal(PlannedChangeKind.Protected, protectedPlacement.ChangeKind);
        Assert.True(protectedPlacement.IsProtected);

        // The same ItemId in another exact stack is still movable.
        var blocked = service.TryMoveStacks(["player:inventory|Inventory1|0"], "retainer:2", null, now.AddSeconds(2));
        Assert.False(blocked.Accepted);
        Assert.Equal(DesiredLayoutRejectionCode.ProtectedItem, blocked.RejectionCode);
        var otherMove = service.TryMoveStacks(["player:inventory|Inventory1|1"], "retainer:2", null, now.AddSeconds(2));
        Assert.True(otherMove.Accepted);

        // Protection persists through SQLite reload.
        Assert.True(_repository.LoadStackLayoutOverrides(charId)["player:inventory|Inventory1|0"].IsProtectedOverride);
        var reloaded = new DesiredLayoutService(repository: _repository);
        var reloadedPlan = reloaded.SynchronizeState(
            state,
            metadata,
            dispositions,
            EmptyItemOverrides(),
            settings,
            now.AddSeconds(3),
            loadedOverrides: _repository.LoadStackLayoutOverrides(charId),
            loadedLayoutOrder: _repository.LoadLayoutOrder(charId));
        Assert.Equal(
            "player:inventory",
            reloadedPlan.Layout.Placements.Single(p => p.OriginalStack.IdentityKey == "inst:100:0").TargetContainerId);

        // Remove protection from the same exact stack; movement works again.
        var unprotect = reloaded.SetStacksProtected(["player:inventory|Inventory1|0"], false, now.AddSeconds(4));
        Assert.True(unprotect.Accepted);
        Assert.DoesNotContain(
            _repository.LoadStackLayoutOverrides(charId).Values,
            o => o.OriginSlotKey == "player:inventory|Inventory1|0" && o.IsProtectedOverride == true);
        var afterRemove = reloaded.TryMoveStacks(["player:inventory|Inventory1|0"], "retainer:2", null, now.AddSeconds(5));
        Assert.True(afterRemove.Accepted);
    }

    [Fact]
    public void ManualMove_PreservesVisualOrder_NoSortingOnRefreshUndoOrRedo_AndPersists()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = MakeMetadata();
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 101, 5),
                MakeStack("retainer:1", "RetainerPage1", 2, 102, 5),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, now, [], retainerId: 2),
        ]);
        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(101, "stack:101:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(102, "stack:102:0", ItemDisposition.Keep),
        };
        var settings = new PlanningSettings();

        var service = new DesiredLayoutService(repository: _repository);
        service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), settings, now);
        service.KeepRemainingInPlace(now);
        var initialPlan = service.ReSort(now.AddMilliseconds(1)).UpdatedPlan!;

        // The user explicitly sorts before making a manual move.
        var initialSlots = PlannedSlotLayout.Compute(initialPlan.Layout, state);
        Assert.Equal(0, initialSlots["retainer:1|RetainerPage1|1"]);
        Assert.Equal(1, initialSlots["retainer:1|RetainerPage1|2"]);
        Assert.Equal(2, initialSlots["retainer:1|RetainerPage1|0"]);

        // Dropping on the occupied second slot swaps the visible stacks without moving the third.
        var move = service.TryMoveStacks(["retainer:1|RetainerPage1|0"], "retainer:1", 1, now.AddMilliseconds(100));
        Assert.True(move.Accepted);
        var movedSlots = PlannedSlotLayout.ComputeOrganizerVisual(move.UpdatedPlan!.Layout, state);
        Assert.Equal(1, movedSlots["retainer:1|RetainerPage1|0"]);
        Assert.Equal(0, movedSlots["retainer:1|RetainerPage1|1"]);
        Assert.Equal(2, movedSlots["retainer:1|RetainerPage1|2"]);

        // A snapshot/UI refresh does not sort.
        var refreshed = service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), settings, now.AddMilliseconds(200));
        var refreshedSlots = PlannedSlotLayout.ComputeOrganizerVisual(refreshed.Layout, state);
        Assert.Equal(1, refreshedSlots["retainer:1|RetainerPage1|0"]);
        Assert.Equal(0, refreshedSlots["retainer:1|RetainerPage1|1"]);
        Assert.Equal(2, refreshedSlots["retainer:1|RetainerPage1|2"]);

        // Undo restores the exact previous visible arrangement without sorting.
        var undo = service.Undo(now.AddMilliseconds(300));
        Assert.True(undo.Accepted);
        var undoneSlots = PlannedSlotLayout.ComputeOrganizerVisual(undo.UpdatedPlan!.Layout, state);
        Assert.Equal(0, undoneSlots["retainer:1|RetainerPage1|1"]);
        Assert.Equal(1, undoneSlots["retainer:1|RetainerPage1|2"]);
        Assert.Equal(2, undoneSlots["retainer:1|RetainerPage1|0"]);

        // Redo restores the exact manual arrangement without sorting.
        var redo = service.Redo(now.AddMilliseconds(400));
        Assert.True(redo.Accepted);
        var redoneSlots = PlannedSlotLayout.ComputeOrganizerVisual(redo.UpdatedPlan!.Layout, state);
        Assert.Equal(1, redoneSlots["retainer:1|RetainerPage1|0"]);
        Assert.Equal(0, redoneSlots["retainer:1|RetainerPage1|1"]);
        Assert.Equal(2, redoneSlots["retainer:1|RetainerPage1|2"]);

        // Reopening the plugin restores persisted manual ordering without sorting.
        var reopened = new DesiredLayoutService(repository: _repository);
        var reopenedPlan = reopened.SynchronizeState(
            state,
            metadata,
            dispositions,
            EmptyItemOverrides(),
            settings,
            now.AddMilliseconds(500),
            loadedOverrides: _repository.LoadStackLayoutOverrides(42),
            loadedLayoutOrder: _repository.LoadLayoutOrder(42));
        var reopenedSlots = PlannedSlotLayout.ComputeOrganizerVisual(reopenedPlan.Layout, state);
        Assert.Equal(1, reopenedSlots["retainer:1|RetainerPage1|0"]);
        Assert.Equal(0, reopenedSlots["retainer:1|RetainerPage1|1"]);
        Assert.Equal(2, reopenedSlots["retainer:1|RetainerPage1|2"]);
    }

    [Fact]
    public void ReSort_OnlyOnExplicitCall_SortsCurrentLayout_AndKeepsProtectedPositions()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = MakeMetadata();
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 101, 5),
                MakeStack("retainer:1", "RetainerPage1", 2, 102, 5),
                MakeStack("retainer:1", "RetainerPage1", 5, 104, 1, identityKey: "inst:104:0"),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, now, [], retainerId: 2),
        ]);
        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(101, "stack:101:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(102, "stack:102:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|5"] = MakeDecision(104, "inst:104:0", ItemDisposition.Keep),
        };
        var settings = new PlanningSettings();

        var service = new DesiredLayoutService(repository: _repository);
        service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), settings, now);
        service.KeepRemainingInPlace(now);
        service.SetStacksProtected(["retainer:1|RetainerPage1|5"], true, now.AddMilliseconds(10));

        // Manually place ZZZ first; regular refresh/navigation keeps it there.
        var move = service.TryMoveStacks(["retainer:1|RetainerPage1|0"], "retainer:1", 0, now.AddMilliseconds(20));
        Assert.True(move.Accepted);
        var beforeSort = PlannedSlotLayout.Compute(move.UpdatedPlan!.Layout, state);
        Assert.Equal(0, beforeSort["retainer:1|RetainerPage1|0"]);
        Assert.Equal(5, beforeSort["retainer:1|RetainerPage1|5"]);

        service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), settings, now.AddMilliseconds(30));
        Assert.Equal(0, PlannedSlotLayout.Compute(service.CurrentPlan!.Layout, state)["retainer:1|RetainerPage1|0"]);

        var resort = service.ReSort(now.AddMilliseconds(40));
        Assert.True(resort.Accepted);
        var afterSort = PlannedSlotLayout.ComputeOrganizerVisual(resort.UpdatedPlan!.Layout, state);
        Assert.Equal(0, afterSort["retainer:1|RetainerPage1|1"]);
        Assert.Equal(1, afterSort["retainer:1|RetainerPage1|2"]);
        Assert.Equal(2, afterSort["retainer:1|RetainerPage1|0"]);
        Assert.Equal(5, afterSort["retainer:1|RetainerPage1|5"]);
        Assert.True(resort.UpdatedPlan.Layout.Placements.Single(p => p.OriginalStack.IdentityKey == "inst:104:0").IsProtected);
    }

    [Fact]
    public void ReSort_RemovesEmptySpaces_CreatedByManualMove()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = MakeMetadata();
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 101, 5),
                MakeStack("retainer:1", "RetainerPage1", 2, 102, 5),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, now, [], retainerId: 2),
        ]);
        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(101, "stack:101:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(102, "stack:102:0", ItemDisposition.Keep),
        };
        var service = new DesiredLayoutService(repository: _repository);
        service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), new PlanningSettings(), now);
        service.KeepRemainingInPlace(now);

        // Dropping an item into a far slot leaves gaps in the planned grid.
        var move = service.TryMoveStacks(["retainer:1|RetainerPage1|0"], "retainer:1", 5, now.AddMilliseconds(10));
        Assert.True(move.Accepted);
        var movedSlots = PlannedSlotLayout.ComputeOrganizerVisual(move.UpdatedPlan!.Layout, state);
        Assert.Equal(5, movedSlots["retainer:1|RetainerPage1|0"]);

        // Re-sort compacts the container again: no empty spaces before the last item.
        var resort = service.ReSort(now.AddMilliseconds(20));
        Assert.True(resort.Accepted);
        var sortedSlots = PlannedSlotLayout.ComputeOrganizerVisual(resort.UpdatedPlan!.Layout, state);
        var usedSlots = sortedSlots.Values.OrderBy(s => s).ToList();
        Assert.Equal([0, 1, 2], usedSlots);
        Assert.Equal(0, sortedSlots["retainer:1|RetainerPage1|1"]);
        Assert.Equal(1, sortedSlots["retainer:1|RetainerPage1|2"]);
        Assert.Equal(2, sortedSlots["retainer:1|RetainerPage1|0"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Sort_SortsByGameCategoryThenSubcategoryThenItemId(bool singleContainer)
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [200] = new() { ItemId = 200, Name = "Zeta", StackSize = 99, SortCategoryId = 50, SubcategorySort = 20 },
            [201] = new() { ItemId = 201, Name = "Alpha", StackSize = 99, SortCategoryId = 50, SubcategorySort = 20 },
            [150] = new() { ItemId = 150, Name = "Misc", StackSize = 99, SortCategoryId = 50, SubcategorySort = 10 },
        });
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 200, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 201, 5),
                MakeStack("retainer:1", "RetainerPage1", 2, 150, 5),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, now, [], retainerId: 2),
        ]);
        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(200, "stack:200:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(201, "stack:201:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(150, "stack:150:0", ItemDisposition.Keep),
        };
        var service = new DesiredLayoutService(repository: _repository);
        service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), new PlanningSettings(), now);
        service.KeepRemainingInPlace(now);

        // User swaps ZZZ items so 201 is before 200.
        var move = service.TryMoveStacks(["retainer:1|RetainerPage1|1"], "retainer:1", 2, now.AddMilliseconds(10));
        Assert.True(move.Accepted);

        var resort = singleContainer
            ? service.SortContainerByGameOrder("retainer:1", now.AddMilliseconds(20))
            : service.ReSort(now.AddMilliseconds(20));
        Assert.True(resort.Accepted);
        var slots = PlannedSlotLayout.ComputeOrganizerVisual(resort.UpdatedPlan!.Layout, state);
        Assert.Equal(0, slots["retainer:1|RetainerPage1|2"]);
        Assert.Equal(1, slots["retainer:1|RetainerPage1|0"]);
        Assert.Equal(2, slots["retainer:1|RetainerPage1|1"]);
    }

    [Fact]
    public void NewPlanner_StartsEmptyAndCompletesOnlyAfterAllStacksAreAssigned()
    {
        var now = DateTimeOffset.UtcNow;
        var stacks = new[]
        {
            MakeStack("player:inventory", "Inventory1", 5, 100, 5),
            MakeStack("player:inventory", "Inventory2", 3, 100, 5),
        };
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, stacks.ToList()),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [], retainerId: 1),
        ]);
        var decisions = stacks.ToDictionary(s => $"{s.ContainerId}|{s.SubContainerKey}|{s.SlotIndex}",
            s => MakeDecision(s.ItemId, s.IdentityKey, ItemDisposition.MoveToFreeRetainer));
        var service = new DesiredLayoutService();
        var initial = service.SynchronizeState(state, MakeMetadata(), decisions, EmptyItemOverrides(), new PlanningSettings(), now);
        Assert.Empty(initial.Layout.Placements);
        Assert.Equal(2, initial.UnassignedStackCount);
        Assert.False(initial.IsComplete);
        Assert.Equal(0, initial.Layout.PhysicalMoveCount);
        Assert.Equal(0, initial.Layout.ConsolidationCount);
        Assert.Empty(initial.MoveGraph.Operations);

        var moved = service.TryMoveStacks(["player:inventory|Inventory1|5"], "retainer:1", 0, now.AddMilliseconds(100));
        Assert.True(moved.Accepted);
        Assert.Equal(1, moved.UpdatedPlan!.UnassignedStackCount);
        Assert.Empty(moved.UpdatedPlan.MoveGraph.Operations);
        var kept = service.KeepRemainingInPlace(now.AddMilliseconds(200));
        Assert.True(kept.Accepted);
        Assert.True(kept.UpdatedPlan!.IsComplete);

        var organized = service.RecalculateProposal(now.AddSeconds(1));
        Assert.True(organized.Accepted);
        Assert.True(organized.UpdatedPlan!.Layout.PhysicalMoveCount > 0);
        var undone = service.Undo(now.AddSeconds(2));
        Assert.Equal(kept.UpdatedPlan.Layout.PhysicalMoveCount, undone.UpdatedPlan!.Layout.PhysicalMoveCount);
        Assert.True(undone.UpdatedPlan.IsComplete);
        service.Redo(now.AddSeconds(3));
        var reset = service.ResetToCurrentInventory(now.AddSeconds(4));
        Assert.Equal(0, reset.UpdatedPlan!.Layout.PhysicalMoveCount);
        Assert.Empty(reset.UpdatedPlan.Layout.Placements);
        Assert.Equal(2, reset.UpdatedPlan.UnassignedStackCount);
    }

    [Fact]
    public void ContainerSort_GroupsAcrossAllRetainerPages()
    {
        var now = DateTimeOffset.UtcNow;
        var stacks = Enumerable.Range(0, 60)
            .Select(i => MakeStack("retainer:1", $"RetainerPage{1 + i / 25}", i % 25, (uint)(1000 + 59 - i), 1))
            .ToList();
        var metadata = new FakeMetadataService(stacks.ToDictionary(s => s.ItemId, s => new ItemMetadata
        {
            ItemId = s.ItemId, Name = $"Item {s.ItemId}", StackSize = 1,
            SortCategoryId = s.ItemId % 3 + 1, SubcategorySort = s.ItemId % 5,
        }));
        var state = MakeState(now, [MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, stacks, retainerId: 1)]);
        var decisions = stacks.ToDictionary(
            s => $"{s.ContainerId}|{s.SubContainerKey}|{s.SlotIndex}",
            s => MakeDecision(s.ItemId, s.IdentityKey, ItemDisposition.Keep));
        var service = new DesiredLayoutService();
        service.SynchronizeState(state, metadata, decisions, EmptyItemOverrides(), new PlanningSettings(), now);
        service.KeepRemainingInPlace(now);

        var sorted = service.SortContainerByGameOrder("retainer:1", now.AddSeconds(1));
        Assert.True(sorted.Accepted);
        var slots = PlannedSlotLayout.Compute(sorted.UpdatedPlan!.Layout, state);
        var actual = stacks.OrderBy(s => slots[$"{s.ContainerId}|{s.SubContainerKey}|{s.SlotIndex}"]).Select(s => s.ItemId);
        var expected = stacks.OrderBy(s => s.ItemId % 3 + 1).ThenBy(s => s.ItemId % 5).ThenBy(s => s.ItemId).Select(s => s.ItemId);
        Assert.Equal(expected, actual);
        Assert.Equal(Enumerable.Range(0, 60), slots.Values.Order());
    }

    [Fact]
    public void RecalculateProposal_SortsOnce_PreservingUserProtection()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = MakeMetadata();
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [
                MakeStack("retainer:1", "RetainerPage1", 0, 100, 5),
                MakeStack("retainer:1", "RetainerPage1", 1, 101, 5),
                MakeStack("retainer:1", "RetainerPage1", 2, 102, 5),
            ], retainerId: 1),
            MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 175, now, [], retainerId: 2),
        ]);
        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(101, "stack:101:0", ItemDisposition.Keep),
            ["retainer:1|RetainerPage1|2"] = MakeDecision(102, "stack:102:0", ItemDisposition.Keep),
        };
        var service = new DesiredLayoutService(repository: _repository);
        service.SynchronizeState(state, metadata, dispositions, EmptyItemOverrides(), new PlanningSettings(), now);
        service.SetStacksProtected(["retainer:1|RetainerPage1|2"], true, now.AddMilliseconds(10));
        service.TryMoveStacks(["retainer:1|RetainerPage1|0"], "retainer:1", 0, now.AddMilliseconds(20));

        var recalculated = service.RecalculateProposal(now.AddMilliseconds(30));
        Assert.True(recalculated.Accepted);
        var slots = PlannedSlotLayout.Compute(recalculated.UpdatedPlan!.Layout, state);
        Assert.Equal(2, slots["retainer:1|RetainerPage1|2"]);
        Assert.True(recalculated.UpdatedPlan.Layout.Placements.Single(p => p.OriginalStack.ItemId == 102).IsProtected);
        // The two unprotected items are sorted again (AAA 101 before ZZZ 100).
        Assert.True(slots["retainer:1|RetainerPage1|1"] < slots["retainer:1|RetainerPage1|0"]);
    }

    [Fact]
    public void DropOnMatchingStackableItem_CombinesAtOccupiedSlot()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = MakeMetadata();
        var first = MakeStack("retainer:1", "RetainerPage1", 0, 100, 5, identityKey: "stack:100:0");
        var second = MakeStack("retainer:1", "RetainerPage1", 1, 100, 5, identityKey: "stack:100:0");
        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 175, now, [first, second], retainerId: 1),
        ]);
        var overrides = new Dictionary<string, StackLayoutOverride>
        {
            ["retainer:1|RetainerPage1|0"] = MakeSlotOverride(first, 0),
            ["retainer:1|RetainerPage1|1"] = MakeSlotOverride(second, 1),
        };
        var service = new DesiredLayoutService();
        service.SynchronizeState(
            state,
            metadata,
            new Dictionary<string, DispositionDecision>
            {
                ["retainer:1|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.Keep),
                ["retainer:1|RetainerPage1|1"] = MakeDecision(100, "stack:100:0", ItemDisposition.Keep),
            },
            EmptyItemOverrides(),
            new PlanningSettings(),
            now,
            loadedOverrides: overrides);

        var merge = service.TryMoveStacks(["retainer:1|RetainerPage1|0"], "retainer:1", 1, now.AddSeconds(1));

        Assert.True(merge.Accepted);
        Assert.Contains(merge.UpdatedPlan!.Layout.Placements, p => p.ConsolidateIntoSlotKey is not null);
        var slots = PlannedSlotLayout.Compute(merge.UpdatedPlan.Layout, state);
        Assert.Equal(slots["retainer:1|RetainerPage1|1"], slots["retainer:1|RetainerPage1|0"]);
    }

    [Fact]
    public void Wizard_ReducesToSelectedRetainers_AndReviewsTrashWithoutDisposal()
    {
        var now = DateTimeOffset.UtcNow;
        var state = MakeState(now, [
            MakeContainer("retainer:1", "One", ContainerType.Retainer, 2, now, [], 1),
            MakeContainer("retainer:2", "Two", ContainerType.Retainer, 2, now, [], 2),
            MakeContainer("retainer:3", "Three", ContainerType.Retainer, 2, now,
                [MakeStack("retainer:3", "RetainerPage1", 0, 100, 1), MakeStack("retainer:3", "RetainerPage1", 1, 101, 1)], 3),
        ]);
        var decisions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:3|RetainerPage1|0"] = MakeDecision(100, "stack:100:0", ItemDisposition.PrepareForNpcSale),
        };
        var groups = new Dictionary<string, HashSet<StorageGroup>>();
        var overrides = new Dictionary<string, StackLayoutOverride>();
        var reduced = PlannerWizard.Suggest(state, MakeMetadata(), new PlanningSettings(), decisions, overrides,
            PlannerWizardGoal.ReduceRetainers, groups, reduceOptions: new ReduceRetainersOptions(RetainersToKeep: 2));
        Assert.Empty(reduced.UnassignedKeys);
        Assert.All(reduced.Destinations.Values, id => Assert.Contains(id, new[] { "retainer:1", "retainer:2" }));
        var review = PlannerWizard.Suggest(state, MakeMetadata(), new PlanningSettings(), decisions, overrides,
            PlannerWizardGoal.ReviewTrash, groups);
        Assert.Equal(new[] { "retainer:3|RetainerPage1|0" }, review.TrashReviewKeys);
        Assert.All(review.Destinations.Values, id => Assert.Equal("retainer:3", id));
    }

    [Fact]
    public void ArmouryChest_GearsetAndProtectedItems_CanBeSorted_WithoutUserProtectionFlag()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [200] = new() { ItemId = 200, Name = "Zeta Sword", StackSize = 1, IsEquippable = true, UiCategoryName = "Gladiator's Arm", SortCategoryId = 10 },
            [201] = new() { ItemId = 201, Name = "Alpha Sword", StackSize = 1, IsEquippable = true, UiCategoryName = "Gladiator's Arm", SortCategoryId = 1 },
            [202] = new() { ItemId = 202, Name = "Beta Sword", StackSize = 1, IsEquippable = true, UiCategoryName = "Gladiator's Arm", SortCategoryId = 5 },
        });

        var armouryId = "player:armoury";
        var stackA = MakeStack(armouryId, SlotLinearMapper.ArmouryMainHandKey, 5, 200, 1, identityKey: "gear:200:5");
        var stackB = MakeStack(armouryId, SlotLinearMapper.ArmouryMainHandKey, 10, 201, 1, identityKey: "gear:201:10");
        var stackC = MakeStack(armouryId, SlotLinearMapper.ArmouryMainHandKey, 2, 202, 1, identityKey: "gear:202:2");
        var keyA = OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryMainHandKey, 5);
        var keyB = OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryMainHandKey, 10);
        var keyC = OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryMainHandKey, 2);

        var state = MakeState(now, [
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, now, []),
            MakeContainer(armouryId, "Armoury Chest", ContainerType.ArmouryChest, SlotLinearMapper.ArmouryTotalSlots, now, [stackA, stackB, stackC]),
        ]);
        var decisions = new Dictionary<string, DispositionDecision>
        {
            [keyA] = MakeDecision(200, stackA.IdentityKey, ItemDisposition.Keep),
            [keyB] = MakeDecision(201, stackB.IdentityKey, ItemDisposition.Keep),
            [keyC] = MakeDecision(202, stackC.IdentityKey, ItemDisposition.Keep),
        };
        var ownership = new OwnershipAnalysisResult
        {
            GearsetsLoaded = true,
            AssessmentsBySlotKey = new Dictionary<string, OwnershipAssessment>
            {
                [keyA] = new()
                {
                    ItemId = 200,
                    IdentityKey = stackA.IdentityKey,
                    OverallStatus = OwnershipStatus.Owned,
                    HighestConfidence = OwnershipConfidence.Verified,
                    Flags = OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned,
                    Summary = "Protected (Equipped/Gearset)",
                    Evidences = [new OwnershipEvidence(OwnershipSource.Gearset, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Member of gearset(s): PLD.")],
                },
                [keyB] = new()
                {
                    ItemId = 201,
                    IdentityKey = stackB.IdentityKey,
                    OverallStatus = OwnershipStatus.Owned,
                    HighestConfidence = OwnershipConfidence.Verified,
                    Flags = OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned,
                    Summary = "Protected (Equipped/Gearset)",
                    Evidences = [new OwnershipEvidence(OwnershipSource.Gearset, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Member of gearset(s): PLD, DRK.")],
                },
            },
        };

        var service = new DesiredLayoutService();
        service.SynchronizeState(state, metadata, decisions, EmptyItemOverrides(), new PlanningSettings(), now, ownership: ownership);
        service.KeepRemainingInPlace(now.AddMilliseconds(5));
        service.SetStacksProtected([keyC], true, now.AddMilliseconds(10));

        // Gearset-locked items are not marked as user-protected (no blue highlight), yet cannot move out of Armoury Chest.
        var placementA = service.CurrentPlan!.Layout.Placements.Single(p => p.OriginalStack.ItemId == 200);
        var placementB = service.CurrentPlan.Layout.Placements.Single(p => p.OriginalStack.ItemId == 201);
        Assert.False(placementA.IsProtected);
        Assert.False(placementB.IsProtected);
        Assert.NotEqual(PlannedChangeKind.Protected, placementA.ChangeKind);
        Assert.NotEqual(PlannedChangeKind.Protected, placementB.ChangeKind);

        var moveOut = service.TryMoveStacks([keyA], "player:inventory", null, now.AddMilliseconds(15));
        Assert.False(moveOut.Accepted);
        Assert.Equal(DesiredLayoutRejectionCode.ProtectedItem, moveOut.RejectionCode);

        // Sorting the Armoury Chest sorts both gearset-locked and user-protected Armoury Chest items.
        var sorted = service.SortContainerByGameOrder(armouryId, now.AddMilliseconds(20));
        Assert.True(sorted.Accepted);
        var sortedSlots = PlannedSlotLayout.Compute(sorted.UpdatedPlan!.Layout, state, metadata);
        Assert.Equal(0, sortedSlots[keyB]); // SortCategoryId 1
        Assert.Equal(1, sortedSlots[keyC]); // SortCategoryId 5
        Assert.Equal(2, sortedSlots[keyA]); // SortCategoryId 10

        // Undo restores the pre-sort positions.
        var undone = service.Undo(now.AddMilliseconds(30));
        Assert.True(undone.Accepted);
        var restoredSlots = PlannedSlotLayout.Compute(undone.UpdatedPlan!.Layout, state, metadata);
        Assert.Equal(1, restoredSlots[keyA]);
        Assert.Equal(0, restoredSlots[keyB]);
        Assert.Equal(2, restoredSlots[keyC]);
    }

    private static StackLayoutOverride MakeSlotOverride(ItemStack stack, int slot) => new()
    {
        OriginSlotKey = $"{stack.ContainerId}|{stack.SubContainerKey}|{stack.SlotIndex}",
        IdentityKey = stack.IdentityKey,
        ItemId = stack.ItemId,
        IsHq = stack.IsHq,
        LastKnownQuantity = stack.Quantity,
        TargetContainerId = stack.ContainerId,
        PreferredTargetLinearSlot = slot,
        UpdatedAtUtc = DateTimeOffset.UtcNow,
    };

    private static IMetadataService MakeMetadata() => new FakeMetadataService(new Dictionary<uint, ItemMetadata>
    {
        [100] = new() { ItemId = 100, Name = "Zebra Widget", StackSize = 99, UiCategoryName = "ZZZ", SortCategoryId = 3 },
        [101] = new() { ItemId = 101, Name = "Apple Potion", StackSize = 99, UiCategoryName = "AAA", SortCategoryId = 1 },
        [102] = new() { ItemId = 102, Name = "Middle Material", StackSize = 99, UiCategoryName = "MMM", SortCategoryId = 2 },
        [104] = new() { ItemId = 104, Name = "Protected Helm", StackSize = 1, IsEquippable = true, UiCategoryName = "ZZZ", SortCategoryId = 3 },
    });

    [Fact]
    public void ReduceRetainers_GearsetItemOutsideArmouryChest_IsExemptAndMovesCleanly()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [200] = new() { ItemId = 200, Name = "Paladin Sword", StackSize = 1, IsEquippable = true, UiCategoryName = "Gladiator's Arm" },
            [201] = new() { ItemId = 201, Name = "Backup Sword", StackSize = 1, IsEquippable = true, UiCategoryName = "Gladiator's Arm" },
        });

        var armouryId = "player:armoury";
        var armouryStack = MakeStack(armouryId, SlotLinearMapper.ArmouryMainHandKey, 0, 200, 1, identityKey: "gear:200:0");
        var retainerStack = MakeStack("retainer:3", "RetainerPage1", 0, 201, 1, identityKey: "gear:201:0");
        var armouryKey = OwnershipAssessment.MakeSlotKey(armouryId, SlotLinearMapper.ArmouryMainHandKey, 0);
        var retainerKey = OwnershipAssessment.MakeSlotKey("retainer:3", "RetainerPage1", 0);

        var state = MakeState(now, [
            MakeContainer(armouryId, "Armoury Chest", ContainerType.ArmouryChest, SlotLinearMapper.ArmouryTotalSlots, now, [armouryStack]),
            MakeContainer("retainer:1", "One", ContainerType.Retainer, 4, now, [], 1),
            MakeContainer("retainer:2", "Two", ContainerType.Retainer, 4, now, [], 2),
            MakeContainer("retainer:3", "Three", ContainerType.Retainer, 4, now, [retainerStack], 3),
        ]);

        var ownership = new OwnershipAnalysisResult
        {
            GearsetsLoaded = true,
            AssessmentsBySlotKey = new Dictionary<string, OwnershipAssessment>
            {
                [armouryKey] = new()
                {
                    ItemId = 200,
                    IdentityKey = armouryStack.IdentityKey,
                    OverallStatus = OwnershipStatus.Owned,
                    HighestConfidence = OwnershipConfidence.Verified,
                    Flags = OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned,
                    Evidences = [new OwnershipEvidence(OwnershipSource.Gearset, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Member of gearset(s): PLD.")],
                },
                [retainerKey] = new()
                {
                    ItemId = 201,
                    IdentityKey = retainerStack.IdentityKey,
                    OverallStatus = OwnershipStatus.Owned,
                    HighestConfidence = OwnershipConfidence.Verified,
                    Flags = OwnershipFlags.Protected | OwnershipFlags.AlreadyOwned,
                    Evidences = [new OwnershipEvidence(OwnershipSource.Gearset, OwnershipStatus.Owned, OwnershipConfidence.Verified, "Member of gearset(s): PLD.")],
                },
            },
        };

        var service = new DesiredLayoutService();
        service.SynchronizeState(state, metadata, new Dictionary<string, DispositionDecision>(), EmptyItemOverrides(), new PlanningSettings(), now, ownership: ownership);

        // Gearset item in Armoury Chest remains locked against manual moves.
        var lockedMove = service.TryMoveStacks([armouryKey], "retainer:1", null, now);
        Assert.False(lockedMove.Accepted);

        // Gearset item outside Armoury Chest is exempt from locking and moves cleanly.
        var suggestion = service.SuggestWizardPlan(
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            new ReduceRetainersOptions(RetainersToKeep: 2));
        Assert.NotNull(suggestion);
        Assert.Empty(suggestion!.UnassignedKeys);
        Assert.Equal(armouryId, suggestion.Destinations[armouryKey]);
        Assert.NotEqual("retainer:3", suggestion.Destinations[retainerKey]);

        var applied = service.ApplyPlannerAssignments(suggestion.Destinations, now);
        Assert.True(applied.Accepted, applied.Message);
        Assert.True(applied.UpdatedPlan!.IsComplete);
        Assert.False(applied.UpdatedPlan.HasUnresolvedLimbo);
    }

    [Fact]
    public void ReduceRetainers_WithLeftovers_PopulatesDecisionLimboArea_UntilResolved()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [100] = new() { ItemId = 100, Name = "Iron Ore", StackSize = 999, UiCategoryName = "Stone" },
            [101] = new() { ItemId = 101, Name = "Copper Ore", StackSize = 999, UiCategoryName = "Stone" },
            [102] = new() { ItemId = 102, Name = "Silver Ore", StackSize = 999, UiCategoryName = "Stone" },
            [103] = new() { ItemId = 103, Name = "Gold Ore", StackSize = 999, UiCategoryName = "Stone" },
        });

        var state = MakeState(now, [
            MakeContainer("player:armoury", "Armoury Chest", ContainerType.ArmouryChest, SlotLinearMapper.ArmouryTotalSlots, now, []),
            MakeContainer("retainer:1", "One", ContainerType.Retainer, 1, now, [MakeStack("retainer:1", "RetainerPage1", 0, 100, 10)], 1),
            MakeContainer("retainer:2", "Two", ContainerType.Retainer, 1, now, [MakeStack("retainer:2", "RetainerPage1", 0, 101, 10)], 2),
            MakeContainer("retainer:3", "Three", ContainerType.Retainer, 2, now, [
                MakeStack("retainer:3", "RetainerPage1", 0, 102, 10),
                MakeStack("retainer:3", "RetainerPage1", 1, 103, 10),
            ], 3),
        ]);

        var service = new DesiredLayoutService();
        service.SynchronizeState(state, metadata, new Dictionary<string, DispositionDecision>(), EmptyItemOverrides(), new PlanningSettings(), now);

        var suggestion = service.SuggestWizardPlan(
            PlannerWizardGoal.ReduceRetainers,
            new Dictionary<string, HashSet<StorageGroup>>(),
            new ReduceRetainersOptions(RetainersToKeep: 2, KeepExceedingInNextUnlockableRetainer: false));
        Assert.NotNull(suggestion);
        // Non-equipment leftovers must NOT spill into Armoury Chest; they must go to UnassignedKeys (Decision Limbo).
        Assert.Equal(2, suggestion!.UnassignedKeys.Count);
        Assert.DoesNotContain("player:armoury", suggestion.Destinations.Values);

        var applied = service.ApplyPlannerAssignments(suggestion.Destinations, now, limboSlotKeys: suggestion.UnassignedKeys);
        Assert.True(applied.Accepted, applied.Message);
        Assert.True(applied.UpdatedPlan!.HasUnresolvedLimbo);
        Assert.False(applied.UpdatedPlan.IsComplete);
        Assert.Equal(2, applied.UpdatedPlan.DecisionLimboSlotKeys.Count);

        // Resolving one limbo item removes it from Decision Limbo while keeping the other unresolved.
        var firstLimboKey = applied.UpdatedPlan.DecisionLimboSlotKeys[0];
        var resolvedOne = service.TryMoveStacks([firstLimboKey], "retainer:3", null, now);
        Assert.True(resolvedOne.Accepted, resolvedOne.Message);
        Assert.Single(resolvedOne.UpdatedPlan!.DecisionLimboSlotKeys);
        Assert.True(resolvedOne.UpdatedPlan.HasUnresolvedLimbo);

        // Undo restores the resolved item back into Decision Limbo.
        var undone = service.Undo(now);
        Assert.True(undone.Accepted);
        Assert.Equal(2, undone.UpdatedPlan!.DecisionLimboSlotKeys.Count);

        // Resolving all remaining items clears Decision Limbo and completes the plan.
        var resolvedAll = service.KeepRemainingInPlace(now);
        Assert.True(resolvedAll.Accepted, resolvedAll.Message);
        Assert.False(resolvedAll.UpdatedPlan!.HasUnresolvedLimbo);
        Assert.Empty(resolvedAll.UpdatedPlan.DecisionLimboSlotKeys);
        Assert.True(resolvedAll.UpdatedPlan.IsComplete);
    }

    private static IReadOnlyDictionary<uint, UserItemOverride> EmptyItemOverrides()
        => new Dictionary<uint, UserItemOverride>();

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
            Capabilities = ContainerCapabilities.ReadCached,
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
        string? identityKey = null,
        bool isHq = false) => new()
    {
        ContainerId = containerId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        IsHq = isHq,
        CapturedAtUtc = DateTimeOffset.UtcNow,
        IdentityKey = identityKey ?? $"stack:{itemId}:0",
    };

    private static DispositionDecision MakeDecision(
        uint itemId,
        string identityKey,
        ItemDisposition action,
        bool isProtected = false) => new()
    {
        ItemId = itemId,
        IdentityKey = identityKey,
        Action = action,
        Reason = "Test",
        Confidence = 1.0f,
        Classification = new ClassificationResult
        {
            ItemId = itemId,
            IdentityKey = identityKey,
            Tags = isProtected ? new HashSet<string> { ClassificationTags.Protected } : new HashSet<string>(),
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
