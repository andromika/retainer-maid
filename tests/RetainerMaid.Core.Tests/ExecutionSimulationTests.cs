using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class ExecutionSimulationTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;
    private readonly LayoutOptimizationService _planner = new();
    private readonly MoveGraphService _moveGraphService = new();
    private readonly PlanValidationService _validator = new();
    private readonly ExecutionCoordinator _coordinator;

    public ExecutionSimulationTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-sim-{Guid.NewGuid():N}.db");
        _repository = new SqliteSnapshotRepository(_dbPath);
        _repository.Initialize();
        _coordinator = new ExecutionCoordinator(_repository);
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
    public void FullSimulation_CrossRetainerAndConsolidation_PreservesAllInvariants()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildRichScenario(now);

        var backend = new SimulatedInventoryBackend(state);
        var result = _coordinator.RunSimulation(state, plan, metadata, dispositions, backend, now);

        Assert.True(result.Succeeded);
        Assert.Equal(ExecutionRunStatus.Completed, result.RunRecord.Status);
        Assert.Empty(result.InvariantViolations);
        Assert.All(result.RunRecord.Entries, e => Assert.Equal(OperationJournalStatus.VerifiedAfter, e.Status));

        // Verify consolidation: item 200 (100 + 250 = 350) now in 1 stack in retainer:1
        var retainer1 = result.FinalState.Containers.Single(c => c.Snapshot.ContainerId == "retainer:1").Snapshot;
        var consolidated = Assert.Single(retainer1.Items, i => i.ItemId == 200);
        Assert.Equal(350, consolidated.Quantity);

        // Verify cross-retainer moved item 10 is now in retainer:2
        var retainer2 = result.FinalState.Containers.Single(c => c.Snapshot.ContainerId == "retainer:2").Snapshot;
        Assert.Contains(retainer2.Items, i => i.ItemId == 10 && i.Quantity == 5);

        // Verify protected item 999 never moved from player:inventory
        var player = result.FinalState.Containers.Single(c => c.Snapshot.ContainerId == "player:inventory").Snapshot;
        Assert.Contains(player.Items, i => i.ItemId == 999 && i.Quantity == 1);

        // Verify unavailable retainer 9 remained untouched
        var unavailable = result.FinalState.Containers.Single(c => c.Snapshot.ContainerId == "retainer:9").Snapshot;
        Assert.Single(unavailable.Items);
    }

    [Fact]
    public void InterruptedSimulation_ReconcilesAndResumesWithoutDuplication()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildCrossRetainerOnlyScenario(now);

        var backend = new SimulatedInventoryBackend(state)
        {
            InjectFailureOnOperationId = plan.MoveGraph.Operations[1].OperationId, // fail on DepositFromPlayer
        };

        var interrupted = _coordinator.RunSimulation(state, plan, metadata, dispositions, backend, now);
        Assert.Equal(ExecutionRunStatus.Failed, interrupted.RunRecord.Status);
        Assert.Equal(OperationJournalStatus.VerifiedAfter, interrupted.RunRecord.Entries[0].Status);
        Assert.Equal(OperationJournalStatus.Failed, interrupted.RunRecord.Entries[1].Status);

        // Reconcile against post-crash state (item is now staged in player:inventory)
        backend.OpenRetainer(1);
        var crashState = backend.CaptureCurrentState(now.AddSeconds(5));
        var report = _coordinator.ReconcileRun(interrupted.RunRecord, crashState, now.AddSeconds(5));

        Assert.Equal(ReconciliationStatus.ReadyToResume, report.Status);
        Assert.Equal(1, report.CompletedCount);
        Assert.Equal(1, report.RemainingCount);

        // Clear fault and resume
        backend.InjectFailureOnOperationId = null;
        var resumed = _coordinator.ResumeSimulation(report.UpdatedRun, state, metadata, dispositions, backend, now.AddSeconds(10));

        Assert.True(resumed.Succeeded);
        Assert.Empty(resumed.InvariantViolations);
        var retainer2 = resumed.FinalState.Containers.Single(c => c.Snapshot.ContainerId == "retainer:2").Snapshot;
        var moved = Assert.Single(retainer2.Items, i => i.ItemId == 10);
        Assert.Equal(5, moved.Quantity);
    }

    [Fact]
    public void EmergencyStop_HaltsAtSafeBoundaryWithoutStartingNextOperation()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildCrossRetainerOnlyScenario(now);

        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var backend = new SimulatedInventoryBackend(state);
        var result = _coordinator.RunSimulation(state, plan, metadata, dispositions, backend, now, cts.Token);

        Assert.Equal(ExecutionRunStatus.Cancelled, result.RunRecord.Status);
        Assert.All(result.RunRecord.Entries, e => Assert.Equal(OperationJournalStatus.Pending, e.Status));
        Assert.Empty(SimulationInvariantChecker.CheckInvariants(state, result.FinalState, dispositions));
    }

    [Fact]
    public void StateDivergence_DetectedByReconciliation_NeverBlindlyReplays()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildCrossRetainerOnlyScenario(now);

        var backend = new SimulatedInventoryBackend(state)
        {
            FailAfterOperations = 1,
        };

        var interrupted = _coordinator.RunSimulation(state, plan, metadata, dispositions, backend, now);
        Assert.Equal(ExecutionRunStatus.Failed, interrupted.RunRecord.Status);

        // Simulate external mutation: player discarded/sold the staged item outside the plugin
        Assert.True(backend.RemoveFirstMatchingItemForTest("player:inventory", 10));
        var divergedState = backend.CaptureCurrentState(now.AddMinutes(1));

        var report = _coordinator.ReconcileRun(interrupted.RunRecord, divergedState, now.AddMinutes(1));

        Assert.Equal(ReconciliationStatus.StateDiverged_ReplanRequired, report.Status);
        Assert.Equal(ExecutionRunStatus.Interrupted, report.UpdatedRun.Status);
        Assert.Contains(report.Findings, f => f.Contains("state diverged", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void SqliteExecutionJournal_PersistsAndReloadsActiveGuidedRuns()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, _, _, plan) = BuildCrossRetainerOnlyScenario(now);

        var run = _coordinator.StartGuidedRun(state, plan, now);
        var reloaded = _repository.LoadLatestActiveRun(state.CharacterContentId);

        Assert.NotNull(reloaded);
        Assert.Equal(run.ExecutionId, reloaded.ExecutionId);
        Assert.Equal(run.PlanHash, reloaded.PlanHash);
        Assert.Equal(ExecutionMode.Guided, reloaded.Mode);
        Assert.Equal(2, reloaded.Entries.Count);
        Assert.Equal(OperationJournalStatus.Pending, reloaded.Entries[0].Status);
    }

    [Fact]
    public void DryRunSimulationSession_StepByStepAndReset_VerifiesInvariantsAtEveryStep()
    {
        var now = DateTimeOffset.UtcNow;
        var (state, metadata, dispositions, plan) = BuildRichScenario(now);

        var session = new DryRunSimulationSession(state, plan, metadata, dispositions, now);
        Assert.False(session.IsFinished);
        Assert.Empty(session.InvariantViolations);

        // Step 1
        Assert.True(session.StepNext(now.AddSeconds(1)));
        Assert.Empty(session.InvariantViolations);
        Assert.Equal(1, session.Run.Entries.Count(e => e.Status == OperationJournalStatus.VerifiedAfter));

        // Finish remaining steps
        session.RunAllRemaining(now.AddSeconds(2));
        Assert.True(session.IsFinished);
        Assert.Equal(ExecutionRunStatus.Completed, session.Run.Status);
        Assert.Empty(session.InvariantViolations);
        Assert.Null(session.SimulatedActiveRetainerId);

        // Reset restores initial state cleanly
        session.Reset(now.AddSeconds(3));
        Assert.False(session.IsFinished);
        Assert.Equal(ExecutionRunStatus.InProgress, session.Run.Status);
        Assert.All(session.Run.Entries, e => Assert.Equal(OperationJournalStatus.Pending, e.Status));
        Assert.Empty(SimulationInvariantChecker.CheckInvariants(state, session.CurrentSimulatedState, dispositions));
    }

    private (CharacterInventoryState State, IMetadataService Metadata, Dictionary<string, DispositionDecision> Dispositions, ReorganizationPlan Plan)
        BuildRichScenario(DateTimeOffset now)
    {
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Market Item", StackSize = 999 },
            [200] = new() { ItemId = 200, Name = "Dark Matter", StackSize = 999, IsCraftingIngredient = true },
            [999] = new() { ItemId = 999, Name = "Ultimate Relic", StackSize = 1, IsUnique = true, IsIndisposable = true },
            [888] = new() { ItemId = 888, Name = "Lapsed Item", StackSize = 1 },
        });

        var settings = new PlanningSettings
        {
            PlayerInventoryFreeSlotReserve = 5,
            DefaultMaxUtilization = 1.0,
            RetainerRoles =
            {
                ["retainer:1"] = new() { ContainerId = "retainer:1", RoleName = "Active", Tier = StorageTier.Tier1_FreeRetainer, Priority = 1, MaxUtilization = 1.0 },
                ["retainer:2"] = new() { ContainerId = "retainer:2", RoleName = "Market", Tier = StorageTier.Tier1_FreeRetainer, Priority = 2, MaxUtilization = 1.0 },
            },
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, [
                    MakeStack("player:inventory", "Inventory1", 0, 200, 100),
                    MakeStack("player:inventory", "Inventory1", 1, 999, 1, "inst:999:0"),
                ]),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [
                    MakeStack("retainer:1", "RetainerPage1", 0, 200, 250),
                    MakeStack("retainer:1", "RetainerPage1", 1, 10, 5),
                ], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
                MakeContainer("retainer:9", "Lapsed Retainer", ContainerType.Retainer, 20, false, now.AddDays(-5), [
                    MakeStack("retainer:9", "RetainerPage1", 0, 888, 1, "inst:888:0"),
                ], retainerId: 9),
            ],
        };

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["player:inventory|Inventory1|0"] = MakeDecision(200, "stack:200:0", ItemDisposition.Consolidate),
            ["player:inventory|Inventory1|1"] = MakeDecision(999, "inst:999:0", ItemDisposition.OffLimits, isProtected: true),
            ["retainer:1|RetainerPage1|0"] = MakeDecision(200, "stack:200:0", ItemDisposition.MoveToFreeRetainer),
            ["retainer:1|RetainerPage1|1"] = MakeDecision(10, "stack:10:0", ItemDisposition.PrepareForMarketBoard),
            ["retainer:9|RetainerPage1|0"] = MakeDecision(888, "inst:888:0", ItemDisposition.Keep),
        };

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [10] = new() { ItemId = 10, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
        };

        var stackOverrides = new Dictionary<string, StackLayoutOverride>
        {
            ["player:inventory|Inventory1|1"] = new()
            {
                OriginSlotKey = "player:inventory|Inventory1|1",
                IdentityKey = "inst:999:0",
                ItemId = 999,
                LastKnownQuantity = 1,
                IsProtectedOverride = true,
            },
        };

        var layout = _planner.GenerateLayout(state, metadata, dispositions, overrides, settings, now, stackOverrides: stackOverrides);
        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, dispositions);

        return (state, metadata, dispositions, new ReorganizationPlan
        {
            Layout = layout,
            MoveGraph = graph,
            Validation = validation,
        });
    }

    private (CharacterInventoryState State, IMetadataService Metadata, Dictionary<string, DispositionDecision> Dispositions, ReorganizationPlan Plan)
        BuildCrossRetainerOnlyScenario(DateTimeOffset now)
    {
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [10] = new() { ItemId = 10, Name = "Market Item", StackSize = 999 },
        });

        var settings = new PlanningSettings
        {
            PlayerInventoryFreeSlotReserve = 5,
            DefaultMaxUtilization = 1.0,
        };

        var state = new CharacterInventoryState
        {
            CharacterContentId = 7777,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, true, now, []),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, true, now, [
                    MakeStack("retainer:1", "RetainerPage1", 0, 10, 5),
                ], retainerId: 1),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 20, true, now, [], retainerId: 2),
            ],
        };

        var dispositions = new Dictionary<string, DispositionDecision>
        {
            ["retainer:1|RetainerPage1|0"] = MakeDecision(10, "stack:10:0", ItemDisposition.PrepareForMarketBoard),
        };

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [10] = new() { ItemId = 10, PinnedContainerId = "retainer:2", UpdatedAtUtc = now },
        };

        var layout = _planner.GenerateLayout(state, metadata, dispositions, overrides, settings, now);
        var graph = _moveGraphService.BuildMoveGraph(state, layout);
        var validation = _validator.Validate(state, layout, graph, dispositions);

        return (state, metadata, dispositions, new ReorganizationPlan
        {
            Layout = layout,
            MoveGraph = graph,
            Validation = validation,
        });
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
