using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class GuidedExecutionSessionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private static ItemStack MakeStack(string containerId, int slot, uint itemId, int qty, string? identityKey = null) => new()
    {
        ContainerId = containerId,
        SubContainerKey = "Bag0",
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        IdentityKey = identityKey ?? $"stack:{itemId}:0",
        CapturedAtUtc = Now,
    };

    private static ContainerStateEntry MakeContainer(
        string id,
        string name,
        ContainerType type,
        int cap,
        List<ItemStack> items,
        SnapshotFreshness freshness = SnapshotFreshness.Fresh,
        ulong? retainerId = null) => new()
        {
            Freshness = freshness,
            Snapshot = new ContainerSnapshot
            {
                ContainerId = id,
                DisplayName = name,
                Type = type,
                Capacity = cap,
                IsAvailable = true,
                Access = freshness == SnapshotFreshness.Fresh ? ContainerAccess.Live : ContainerAccess.Cached,
                Capabilities = ContainerCapabilities.ReadCached,
                RetainerId = retainerId,
                CapturedAtUtc = Now,
                IsLiveCapture = freshness == SnapshotFreshness.Fresh,
                Items = items,
            },
        };

    private static CharacterInventoryState MakeState(params ContainerStateEntry[] containers) => new()
    {
        CharacterContentId = 1001,
        CharacterName = "Test Character",
        HomeWorld = "Gilgamesh",
        EvaluatedAtUtc = Now,
        Containers = containers,
    };

    private static MoveOperation MakeOp(
        string id,
        MoveOperationKind kind,
        uint itemId,
        int qty,
        string src,
        string dst,
        int wave = 0,
        ulong? reqRetainer = null,
        string? identityKey = null) => new()
        {
            OperationId = id,
            Kind = kind,
            ItemId = itemId,
            IdentityKey = identityKey ?? $"stack:{itemId}:0",
            Quantity = qty,
            SourceContainerId = src,
            SourceSubContainerKey = "Bag0",
            SourceSlotIndex = 0,
            DestinationContainerId = dst,
            RequiredRetainerId = reqRetainer,
            WaveIndex = wave,
        };

    private static (ReorganizationPlan Plan, ExecutionRunRecord Run) MakePlanAndRun(params MoveOperation[] ops)
    {
        var graph = new MoveGraph
        {
            IsFeasible = true,
            Operations = ops,
        };

        var plan = new ReorganizationPlan
        {
            Layout = new ProposedLayout
            {
                CharacterContentId = 1001,
                GeneratedAtUtc = Now,
                Placements = [],
            },
            MoveGraph = graph,
            Validation = new PlanValidationResult(),
        };

        var run = new ExecutionRunRecord
        {
            ExecutionId = "run_test",
            CharacterContentId = 1001,
            PlanHash = PlanHasher.ComputeHash(graph),
            Mode = ExecutionMode.Guided,
            Status = ExecutionRunStatus.InProgress,
            StartedAtUtc = Now,
            UpdatedAtUtc = Now,
            Entries = ops.Select((op, i) => new ExecutionJournalEntry
            {
                ExecutionId = "run_test",
                OperationId = op.OperationId,
                SequenceOrder = i,
                WaveIndex = op.WaveIndex,
                Kind = op.Kind,
                ItemId = op.ItemId,
                IdentityKey = op.IdentityKey,
                Quantity = op.Quantity,
                SourceContainerId = op.SourceContainerId,
                SourceSubContainerKey = op.SourceSubContainerKey,
                SourceSlotIndex = op.SourceSlotIndex,
                DestinationContainerId = op.DestinationContainerId,
                RequiredRetainerId = op.RequiredRetainerId,
                Status = OperationJournalStatus.Pending,
                TimestampUtc = Now,
            }).ToList(),
        };

        return (plan, run);
    }

    [Fact]
    public void GuidedSession_WaitsForTargetRetainer_TracksDepositsAndGrabs_AndAdvancesToNextStep()
    {
        var initial = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 0, 100, 5)]),
            MakeContainer("retainer:1", "Retainer A", ContainerType.Retainer, 175,
                [MakeStack("retainer:1", 0, 200, 10)],
                freshness: SnapshotFreshness.Cached,
                retainerId: 1),
            MakeContainer("retainer:2", "Retainer B", ContainerType.Retainer, 175,
                [],
                freshness: SnapshotFreshness.Cached,
                retainerId: 2));

        var (plan, run) = MakePlanAndRun(
            MakeOp("op_1", MoveOperationKind.DirectMove, 100, 5, "player:inventory", "retainer:1", wave: 0, reqRetainer: 1),
            MakeOp("op_2", MoveOperationKind.StageToPlayer, 200, 10, "retainer:1", "player:inventory", wave: 0, reqRetainer: 1),
            MakeOp("op_3", MoveOperationKind.DepositFromPlayer, 200, 10, "player:inventory", "retainer:2", wave: 1, reqRetainer: 2));

        var session = new GuidedExecutionSession(initial, plan, run);

        Assert.Equal(2, session.Steps.Count);
        Assert.Equal(0, session.CurrentStepIndex);
        Assert.Equal(GuidedSessionPhase.WaitingForInventory, session.Phase);
        Assert.Equal(2, session.CurrentStep!.RemainingOperations.Count);

        // Wrong retainer open -> still waiting for Retainer A
        var wrongRetainerUi = new LiveInventoryUiState(true, true, ActiveRetainerId: 2, false, false);
        var tickWrong = session.Evaluate(initial, wrongRetainerUi, Now.AddSeconds(1));
        Assert.Equal(GuidedSessionPhase.WaitingForInventory, tickWrong.Phase);
        Assert.Equal(0, session.CurrentStepIndex);

        // Retainer A opens (live)
        var retAOpenState = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 0, 100, 5)]),
            MakeContainer("retainer:1", "Retainer A", ContainerType.Retainer, 175,
                [MakeStack("retainer:1", 0, 200, 10)],
                freshness: SnapshotFreshness.Fresh,
                retainerId: 1),
            MakeContainer("retainer:2", "Retainer B", ContainerType.Retainer, 175,
                [],
                freshness: SnapshotFreshness.Cached,
                retainerId: 2));
        var retAUi = new LiveInventoryUiState(true, true, ActiveRetainerId: 1, false, false);

        var tickOpen = session.Evaluate(retAOpenState, retAUi, Now.AddSeconds(2));
        Assert.Equal(GuidedSessionPhase.WaitingForMoves, tickOpen.Phase);
        Assert.Equal(0, session.CurrentStep.CompletedCount);

        // Player grabs item 200 FIRST (out of order relative to op_1 deposit) -> op_2 completes, highlight updates
        var afterGrab = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 0, 100, 5), MakeStack("player:inventory", 1, 200, 10)]),
            MakeContainer("retainer:1", "Retainer A", ContainerType.Retainer, 175,
                [],
                freshness: SnapshotFreshness.Fresh,
                retainerId: 1),
            MakeContainer("retainer:2", "Retainer B", ContainerType.Retainer, 175,
                [],
                freshness: SnapshotFreshness.Cached,
                retainerId: 2));

        var tickGrab = session.Evaluate(afterGrab, retAUi, Now.AddSeconds(3));
        Assert.True(tickGrab.Changed);
        Assert.False(tickGrab.StepAdvanced);
        Assert.True(tickGrab.HighlightNeedsUpdate);
        Assert.Equal(1, session.CurrentStep.CompletedCount);
        Assert.Single(session.CurrentStep.RemainingOperations);
        Assert.Equal("op_1", session.CurrentStep.RemainingOperations[0].OperationId);

        // Player deposits item 100 -> Step 1 finishes and advances to Step 2 (Retainer B)
        var afterDeposit = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 1, 200, 10)]),
            MakeContainer("retainer:1", "Retainer A", ContainerType.Retainer, 175,
                [MakeStack("retainer:1", 0, 100, 5)],
                freshness: SnapshotFreshness.Fresh,
                retainerId: 1),
            MakeContainer("retainer:2", "Retainer B", ContainerType.Retainer, 175,
                [],
                freshness: SnapshotFreshness.Cached,
                retainerId: 2));

        var tickDoneStep1 = session.Evaluate(afterDeposit, retAUi, Now.AddSeconds(4));
        Assert.True(tickDoneStep1.StepAdvanced);
        Assert.True(tickDoneStep1.HighlightNeedsUpdate);
        Assert.Equal(1, session.CurrentStepIndex);
        Assert.Equal(GuidedStepStatus.Completed, session.Steps[0].Status);
        Assert.Equal(GuidedSessionPhase.WaitingForInventory, session.Phase);

        // Player opens Retainer B and deposits item 200 -> Session completes!
        var retBDepositState = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, []),
            MakeContainer("retainer:1", "Retainer A", ContainerType.Retainer, 175,
                [MakeStack("retainer:1", 0, 100, 5)],
                freshness: SnapshotFreshness.Cached,
                retainerId: 1),
            MakeContainer("retainer:2", "Retainer B", ContainerType.Retainer, 175,
                [MakeStack("retainer:2", 0, 200, 10)],
                freshness: SnapshotFreshness.Fresh,
                retainerId: 2));
        var retBUi = new LiveInventoryUiState(true, true, ActiveRetainerId: 2, false, false);

        var tickComplete = session.Evaluate(retBDepositState, retBUi, Now.AddSeconds(6));
        Assert.True(tickComplete.StepAdvanced);
        Assert.Equal(GuidedSessionPhase.Completed, session.Phase);
        Assert.True(session.IsFinished);
        Assert.Equal(ExecutionRunStatus.Completed, run.Status);
        Assert.All(run.Entries, e => Assert.Equal(OperationJournalStatus.VerifiedAfter, e.Status));
    }

    [Fact]
    public void GuidedSession_MultipleIdenticalStacks_RequiresBothMovedBeforeCompleting()
    {
        var initial = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140, []),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70,
                [
                    MakeStack("player:saddlebag", 0, 300, 99),
                    MakeStack("player:saddlebag", 1, 300, 45),
                ]));

        var (plan, run) = MakePlanAndRun(
            MakeOp("op_1", MoveOperationKind.DirectMove, 300, 99, "player:saddlebag", "player:inventory"),
            MakeOp("op_2", MoveOperationKind.DirectMove, 300, 45, "player:saddlebag", "player:inventory"));

        var session = new GuidedExecutionSession(initial, plan, run);
        var sbUi = new LiveInventoryUiState(true, false, null, IsSaddlebagOpen: true, false);

        // Move only first stack (99)
        var afterFirst = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 0, 300, 99)]),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70,
                [MakeStack("player:saddlebag", 1, 300, 45)]));

        var tick1 = session.Evaluate(afterFirst, sbUi, Now.AddSeconds(1));
        Assert.Equal(GuidedSessionPhase.WaitingForMoves, tick1.Phase);
        Assert.Equal(1, session.CurrentStep!.CompletedCount);
        Assert.Single(session.CurrentStep.RemainingOperations);

        // Move second stack (45)
        var afterBoth = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 0, 300, 99), MakeStack("player:inventory", 1, 300, 45)]),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, []));

        var tick2 = session.Evaluate(afterBoth, sbUi, Now.AddSeconds(2));
        Assert.Equal(GuidedSessionPhase.Completed, tick2.Phase);
    }

    [Fact]
    public void GuidedSession_RevertMoveMidStep_UnmarksItemSoHighlighterResumes()
    {
        var initial = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 0, 100, 1), MakeStack("player:inventory", 1, 200, 1)]),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70, []));

        var (plan, run) = MakePlanAndRun(
            MakeOp("op_1", MoveOperationKind.DirectMove, 100, 1, "player:inventory", "player:saddlebag"),
            MakeOp("op_2", MoveOperationKind.DirectMove, 200, 1, "player:inventory", "player:saddlebag"));

        var session = new GuidedExecutionSession(initial, plan, run);
        var sbUi = new LiveInventoryUiState(true, false, null, IsSaddlebagOpen: true, false);

        // Deposit item 100
        var afterOne = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 1, 200, 1)]),
            MakeContainer("player:saddlebag", "Chocobo Saddlebag", ContainerType.Saddlebag, 70,
                [MakeStack("player:saddlebag", 0, 100, 1)]));

        session.Evaluate(afterOne, sbUi, Now.AddSeconds(1));
        Assert.Equal(1, session.CurrentStep!.CompletedCount);

        // Pull item 100 back to player inventory
        var tickReverted = session.Evaluate(initial, sbUi, Now.AddSeconds(2));
        Assert.True(tickReverted.HighlightNeedsUpdate);
        Assert.Equal(0, session.CurrentStep.CompletedCount);
        Assert.Equal(2, session.CurrentStep.RemainingOperations.Count);
    }

    [Fact]
    public void GuidedSession_ConsolidateMergeStep_CompletesWhenStackCountDrops()
    {
        var initial = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [
                    MakeStack("player:inventory", 0, 400, 10),
                    MakeStack("player:inventory", 1, 400, 15),
                ]));

        var (plan, run) = MakePlanAndRun(
            MakeOp("op_1", MoveOperationKind.ConsolidateMerge, 400, 10, "player:inventory", "player:inventory"));

        var session = new GuidedExecutionSession(initial, plan, run);
        var closedUi = new LiveInventoryUiState(false, false, null, false, false);
        var openUi = new LiveInventoryUiState(true, false, null, false, false);

        Assert.Equal(GuidedSessionPhase.WaitingForInventory, session.Evaluate(initial, closedUi, Now.AddSeconds(1)).Phase);
        Assert.Equal(GuidedSessionPhase.WaitingForMoves, session.Evaluate(initial, openUi, Now.AddSeconds(2)).Phase);

        var merged = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 0, 400, 25)]));

        var tickMerged = session.Evaluate(merged, openUi, Now.AddSeconds(3));
        Assert.Equal(GuidedSessionPhase.Completed, tickMerged.Phase);
    }

    [Fact]
    public void GuidedSession_SkipAndCancel_UpdateStepsAndRunStatus()
    {
        var initial = MakeState(
            MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 140,
                [MakeStack("player:inventory", 0, 100, 1), MakeStack("player:inventory", 1, 200, 1)]),
            MakeContainer("retainer:1", "Retainer A", ContainerType.Retainer, 175, [], retainerId: 1),
            MakeContainer("retainer:2", "Retainer B", ContainerType.Retainer, 175, [], retainerId: 2));

        var (plan, run) = MakePlanAndRun(
            MakeOp("op_1", MoveOperationKind.DirectMove, 100, 1, "player:inventory", "retainer:1", reqRetainer: 1),
            MakeOp("op_2", MoveOperationKind.DirectMove, 200, 1, "player:inventory", "retainer:2", reqRetainer: 2));

        var session = new GuidedExecutionSession(initial, plan, run);
        var skipResult = session.SkipCurrentStep("User skipped", Now.AddSeconds(1));

        Assert.True(skipResult.StepAdvanced);
        Assert.Equal(GuidedStepStatus.Skipped, session.Steps[0].Status);
        Assert.Equal(1, session.CurrentStepIndex);
        Assert.Equal(OperationJournalStatus.Skipped, run.Entries[0].Status);

        session.Cancel(Now.AddSeconds(2));
        Assert.Equal(GuidedSessionPhase.Cancelled, session.Phase);
        Assert.True(session.IsFinished);
        Assert.Equal(ExecutionRunStatus.Cancelled, run.Status);
    }
}
