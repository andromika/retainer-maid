using RetainerMaid.Core.ExecutionPlanner;
using Xunit;

namespace RetainerMaid.Core.Tests.ExecutionPlanner;

public sealed class ExecutionPlannerRewriteTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);

    private sealed class TestSimulatedDriver : IExecutionActionDriver
    {
        private VirtualState _liveState;
        private UIContext _uiContext = UIContext.None;
        public List<AtomicAction> ExecutedActions { get; } = [];
        public Func<AtomicAction, ActionExecutionResult?>? InterceptAction { get; set; }

        public TestSimulatedDriver(WorldStateSnapshot initialState)
        {
            _liveState = new VirtualState(initialState);
        }

        public Task<ActionExecutionResult> ExecuteActionAsync(AtomicAction action, CancellationToken cancellationToken = default)
        {
            ExecutedActions.Add(action);

            if (InterceptAction is not null)
            {
                var overrideResult = InterceptAction(action);
                if (overrideResult is not null)
                {
                    return Task.FromResult(overrideResult);
                }
            }

            switch (action.Type)
            {
                case AtomicActionType.OpenRetainerBell:
                    _uiContext = UIContext.RetainerBellMenu;
                    break;
                case AtomicActionType.CloseRetainerBell:
                    _uiContext = UIContext.None;
                    break;
                case AtomicActionType.SelectRetainer:
                    _uiContext = UIContext.ForRetainer(action.RetainerId!);
                    break;
                case AtomicActionType.CloseRetainer:
                    _uiContext = UIContext.RetainerBellMenu;
                    break;
                case AtomicActionType.OpenSaddlebag:
                    _uiContext = UIContext.ForSaddlebag(action.TabId!.Value);
                    break;
                case AtomicActionType.CloseSaddlebag:
                    _uiContext = UIContext.None;
                    break;
                case AtomicActionType.DepositToRetainer:
                case AtomicActionType.RetrieveFromRetainer:
                case AtomicActionType.MoveInventoryToSaddlebag:
                case AtomicActionType.RetrieveFromSaddlebag:
                    _liveState.ApplyAction(action);
                    break;
                case AtomicActionType.DiversionNotice:
                    break;
            }

            return Task.FromResult(ActionExecutionResult.Ok());
        }

        public WorldStateSnapshot CaptureLiveState() => _liveState.ToSnapshot(BaseTime);

        public UIContext GetCurrentUIContext() => _uiContext;

        public void MutateExternally(Action<VirtualState> mutator) => mutator(_liveState);
    }

    private static ItemInstance MakeItem(ContainerId container, int slot, string key, int qty = 1, bool isLocked = false) =>
        new(key, qty, new SlotRef(container, slot), isLocked, instanceId: $"{container}:{slot}:{key}");

    private static PreFlightSyncGate CreateFullySyncedGate(bool hasPremium, params string[] retainers)
    {
        var gate = new PreFlightSyncGate();
        gate.MarkPlannerFinished(BaseTime);
        var syncedAt = BaseTime.AddSeconds(5);
        gate.RecordPlayerInventorySynced(syncedAt);
        gate.RecordSaddlebagTabSynced(ContainerType.SaddlebagStandardTab1, syncedAt);
        gate.RecordSaddlebagTabSynced(ContainerType.SaddlebagStandardTab2, syncedAt);
        if (hasPremium)
        {
            gate.RecordSaddlebagTabSynced(ContainerType.SaddlebagPremiumTab1, syncedAt);
            gate.RecordSaddlebagTabSynced(ContainerType.SaddlebagPremiumTab2, syncedAt);
        }

        gate.RecordRetainerBellOpened(syncedAt);
        foreach (var r in retainers)
        {
            gate.RecordRetainerSynced(r, syncedAt);
        }

        return gate;
    }

    // -------------------------------------------------------------------------
    // 1. Freshness Gate Test
    // -------------------------------------------------------------------------

    [Fact]
    public void FreshnessGate_Rejects_WhenSaddlebagUnopened_OrRetainerBellStale()
    {
        var retA = ContainerId.ForRetainer("A");
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 10, [MakeItem(ContainerId.PlayerInventory, 0, "Ore", 5)]),
            new ContainerState(ContainerId.SaddlebagStandardTab1, 5, []),
            new ContainerState(ContainerId.SaddlebagStandardTab2, 5, []),
            new ContainerState(ContainerId.SaddlebagPremiumTab1, 5, []),
            new ContainerState(ContainerId.SaddlebagPremiumTab2, 5, []),
            new ContainerState(retA, 10, []),
        ]);
        var target = new TargetPlan([new TargetAssignment("Ore", 5, retA)]);

        // Case 1: Premium saddlebag tab 2 never opened
        var gate = new PreFlightSyncGate();
        gate.MarkPlannerFinished(BaseTime);
        gate.RecordPlayerInventorySynced(BaseTime.AddSeconds(1));
        gate.RecordSaddlebagTabSynced(ContainerType.SaddlebagStandardTab1, BaseTime.AddSeconds(1));
        gate.RecordSaddlebagTabSynced(ContainerType.SaddlebagStandardTab2, BaseTime.AddSeconds(1));
        gate.RecordSaddlebagTabSynced(ContainerType.SaddlebagPremiumTab1, BaseTime.AddSeconds(1));
        // Deliberately omit SaddlebagPremiumTab2
        gate.RecordRetainerBellOpened(BaseTime.AddSeconds(1));
        gate.RecordRetainerSynced("A", BaseTime.AddSeconds(1));

        var planner = new ExecutionPlannerService(gate);
        var res1 = planner.CalculateExecutionPlan(snapshot, target, snapshot, ["A"]);

        Assert.False(res1.IsSuccess);
        var gateErr1 = Assert.IsType<FreshnessGateBlockedError>(res1.Error);
        Assert.Contains("SaddlebagPremiumTab2", gateErr1.MissingOrStaleSources);

        // Case 2: Open PremiumTab2, then close Retainer Bell + external change -> must reject
        gate.RecordSaddlebagTabSynced(ContainerType.SaddlebagPremiumTab2, BaseTime.AddSeconds(2));
        gate.NotifyRetainerBellClosed();
        gate.NotifyExternalChange();

        var res2 = planner.CalculateExecutionPlan(snapshot, target, snapshot, ["A"]);
        Assert.False(res2.IsSuccess);
        var gateErr2 = Assert.IsType<FreshnessGateBlockedError>(res2.Error);
        Assert.Contains("Retainer Bell", gateErr2.MissingOrStaleSources);
        Assert.Contains("Retainer:A", gateErr2.MissingOrStaleSources);

        // Case 3: Re-open Retainer Bell and refresh Retainer A -> passes
        gate.RecordRetainerBellOpened(BaseTime.AddSeconds(3));
        gate.RecordRetainerSynced("A", BaseTime.AddSeconds(3));

        var res3 = planner.CalculateExecutionPlan(snapshot, target, snapshot, ["A"]);
        Assert.True(res3.IsSuccess);
        Assert.NotNull(res3.Value);
    }

    // -------------------------------------------------------------------------
    // 2. 3-Way Reconciliation Test
    // -------------------------------------------------------------------------

    [Fact]
    public void ThreeWayReconciliation_PrunesMissingItems_AndLocksUnexpectedNewItems()
    {
        var retA = ContainerId.ForRetainer("A");

        var presumedOld = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 5, [
                MakeItem(ContainerId.PlayerInventory, 0, "Item_Keep", 10),
                MakeItem(ContainerId.PlayerInventory, 1, "Item_Missing", 5),
            ]),
            new ContainerState(ContainerId.SaddlebagStandardTab1, 5, []),
            new ContainerState(ContainerId.SaddlebagStandardTab2, 5, []),
            new ContainerState(retA, 5, []),
        ]);

        var targetPlan = new TargetPlan([
            new TargetAssignment("Item_Keep", 10, retA),
            new TargetAssignment("Item_Missing", 5, retA),
        ]);

        // Live state: Item_Missing is gone, and Item_Unexpected appeared in slot 2
        var liveCurrent = new WorldStateSnapshot(BaseTime.AddSeconds(10), [
            new ContainerState(ContainerId.PlayerInventory, 5, [
                MakeItem(ContainerId.PlayerInventory, 0, "Item_Keep", 10),
                MakeItem(ContainerId.PlayerInventory, 2, "Item_Unexpected", 3),
            ]),
            new ContainerState(ContainerId.SaddlebagStandardTab1, 5, []),
            new ContainerState(ContainerId.SaddlebagStandardTab2, 5, []),
            new ContainerState(retA, 5, []),
        ]);

        var reconciled = StateReconciler.Reconcile(presumedOld, targetPlan, liveCurrent);

        // Missing item pruned from target plan & recorded
        Assert.Single(reconciled.Report.RemovedMissingItems);
        Assert.Equal("Item_Missing", reconciled.Report.RemovedMissingItems[0].ItemKey);
        Assert.Equal(5, reconciled.Report.RemovedMissingItems[0].MissingQuantity);
        Assert.Single(reconciled.FrozenTargetPlan.Assignments);
        Assert.Equal("Item_Keep", reconciled.FrozenTargetPlan.Assignments[0].ItemKey);

        // Unexpected item locked in place, slot still occupied, recorded in report
        Assert.Single(reconciled.Report.UntouchedNewItems);
        Assert.Equal("Item_Unexpected", reconciled.Report.UntouchedNewItems[0].ItemKey);
        var frozenPlayer = reconciled.FrozenInitialState.Get(ContainerId.PlayerInventory);
        Assert.Equal(2, frozenPlayer.UsedSlots());
        var lockedItem = Assert.Single(frozenPlayer.Items, i => i.ItemKey == "Item_Unexpected");
        Assert.True(lockedItem.IsLocked);
        Assert.Equal(new SlotRef(ContainerId.PlayerInventory, 2), lockedItem.SourceSlot);

        // Solver must never move the locked item
        var solver = new DeterministicPlanSolver();
        var solveRes = solver.Solve(reconciled.FrozenInitialState, reconciled.FrozenTargetPlan, ["A"]);
        Assert.True(solveRes.IsSuccess);
        Assert.DoesNotContain(solveRes.Value!.Steps, s => s.ItemKey == "Item_Unexpected");
        Assert.Contains(solveRes.Value.Steps, s => s.Type == AtomicActionType.DepositToRetainer && s.ItemKey == "Item_Keep");
    }

    // -------------------------------------------------------------------------
    // 3. Saddlebag Tab Routing Test
    // -------------------------------------------------------------------------

    [Fact]
    public void SaddlebagTabRouting_GeneratesDistinctTabTargetedActions_WithoutCollision()
    {
        var retA = ContainerId.ForRetainer("A");
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 10, [
                MakeItem(ContainerId.PlayerInventory, 0, "Potion_Std2", 12),
                MakeItem(ContainerId.PlayerInventory, 1, "Materia_Prem1", 8),
            ]),
            new ContainerState(ContainerId.SaddlebagStandardTab1, 5, []),
            new ContainerState(ContainerId.SaddlebagStandardTab2, 5, []),
            new ContainerState(ContainerId.SaddlebagPremiumTab1, 5, []),
            new ContainerState(ContainerId.SaddlebagPremiumTab2, 5, []),
            new ContainerState(retA, 5, []),
        ]);

        var target = new TargetPlan([
            new TargetAssignment("Potion_Std2", 12, ContainerId.SaddlebagStandardTab2),
            new TargetAssignment("Materia_Prem1", 8, ContainerId.SaddlebagPremiumTab1),
        ]);

        var solver = new DeterministicPlanSolver();
        var result = solver.Solve(snapshot, target, ["A"]);

        Assert.True(result.IsSuccess);
        var steps = result.Value!.Steps;

        Assert.Contains(steps, s => s.Type == AtomicActionType.OpenSaddlebag && s.TabId == ContainerType.SaddlebagStandardTab2);
        Assert.Contains(steps, s => s.Type == AtomicActionType.MoveInventoryToSaddlebag && s.TabId == ContainerType.SaddlebagStandardTab2 && s.ItemKey == "Potion_Std2");
        Assert.Contains(steps, s => s.Type == AtomicActionType.OpenSaddlebag && s.TabId == ContainerType.SaddlebagPremiumTab1);
        Assert.Contains(steps, s => s.Type == AtomicActionType.MoveInventoryToSaddlebag && s.TabId == ContainerType.SaddlebagPremiumTab1 && s.ItemKey == "Materia_Prem1");

        // Verify via simulation that both items landed in their exact distinct tabs
        var replay = new VirtualState(snapshot);
        foreach (var step in steps)
        {
            replay.ApplyAction(step);
        }

        Assert.Single(replay.Get(ContainerId.SaddlebagStandardTab2).Items, i => i.ItemKey == "Potion_Std2");
        Assert.Single(replay.Get(ContainerId.SaddlebagPremiumTab1).Items, i => i.ItemKey == "Materia_Prem1");
        Assert.Empty(replay.Get(ContainerId.SaddlebagStandardTab1).Items);
        Assert.Empty(replay.Get(ContainerId.SaddlebagPremiumTab2).Items);
    }

    // -------------------------------------------------------------------------
    // 4. 80% Buffer Diversion Test
    // -------------------------------------------------------------------------

    [Fact]
    public void BufferDiversion80Percent_UnblocksFullRetainerAndFullPlayerInventory_WithoutDeadlock()
    {
        var retA = ContainerId.ForRetainer("A");
        var retB = ContainerId.ForRetainer("B");

        // PlayerInventory: capacity 4, 100% full (4 items destined for A)
        // Retainer A: capacity 4, 100% full (4 items destined for PlayerInventory)
        // Retainer B: capacity 10, 0% full -> 80% cap is floor(10 * 0.80) = 8 slots max
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 4, [
                MakeItem(ContainerId.PlayerInventory, 0, "ForA_1"),
                MakeItem(ContainerId.PlayerInventory, 1, "ForA_2"),
                MakeItem(ContainerId.PlayerInventory, 2, "ForA_3"),
                MakeItem(ContainerId.PlayerInventory, 3, "ForA_4"),
            ]),
            new ContainerState(ContainerId.SaddlebagStandardTab1, 0, []),
            new ContainerState(ContainerId.SaddlebagStandardTab2, 0, []),
            new ContainerState(retA, 4, [
                MakeItem(retA, 0, "ForP_1"),
                MakeItem(retA, 1, "ForP_2"),
                MakeItem(retA, 2, "ForP_3"),
                MakeItem(retA, 3, "ForP_4"),
            ]),
            new ContainerState(retB, 10, []),
        ]);

        var target = new TargetPlan([
            new TargetAssignment("ForA_1", 1, retA),
            new TargetAssignment("ForA_2", 1, retA),
            new TargetAssignment("ForA_3", 1, retA),
            new TargetAssignment("ForA_4", 1, retA),
            new TargetAssignment("ForP_1", 1, ContainerId.PlayerInventory),
            new TargetAssignment("ForP_2", 1, ContainerId.PlayerInventory),
            new TargetAssignment("ForP_3", 1, ContainerId.PlayerInventory),
            new TargetAssignment("ForP_4", 1, ContainerId.PlayerInventory),
        ]);

        var solver = new DeterministicPlanSolver();
        var result = solver.Solve(snapshot, target, ["A", "B"]);

        Assert.True(result.IsSuccess);
        var steps = result.Value!.Steps;

        // Verify explicit 80% buffer diversion notice to Retainer B
        Assert.Contains(steps, s =>
            s.Type == AtomicActionType.DiversionNotice &&
            s.Reason == DiversionReason.BufferDump80Percent &&
            s.RetainerId == "B");

        // Replay all steps and verify B never exceeds 80% capacity (8) and final state is 100% solved
        var replay = new VirtualState(snapshot);
        var maxUsedInB = 0;
        foreach (var step in steps)
        {
            replay.ApplyAction(step);
            maxUsedInB = Math.Max(maxUsedInB, replay.Get(retB).UsedSlots());
        }

        Assert.True(maxUsedInB <= 8, $"Buffer retainer B exceeded 80% capacity: used {maxUsedInB}/10.");
        Assert.Equal(4, replay.Get(retA).Items.Count(i => i.ItemKey.StartsWith("ForA_", StringComparison.Ordinal)));
        Assert.Equal(4, replay.PlayerInventory.Items.Count(i => i.ItemKey.StartsWith("ForP_", StringComparison.Ordinal)));
        Assert.Empty(replay.Get(retB).Items);
    }

    [Fact]
    public void BufferDiversion80Percent_ExactCapStop_AndHardDeadlockGuard()
    {
        var retA = ContainerId.ForRetainer("A");
        var retB = ContainerId.ForRetainer("B");

        // Retainer B already at 80% (8/10) -> no retainer below 80% -> must fail with InsufficientGlobalSpaceError
        var bItems = Enumerable.Range(0, 8).Select(i => MakeItem(retB, i, $"StayB_{i}")).ToList();
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 2, [
                MakeItem(ContainerId.PlayerInventory, 0, "ForA_1"),
                MakeItem(ContainerId.PlayerInventory, 1, "ForA_2"),
            ]),
            new ContainerState(retA, 2, [
                MakeItem(retA, 0, "ForP_1"),
                MakeItem(retA, 1, "ForP_2"),
            ]),
            new ContainerState(retB, 10, bItems),
        ]);

        var target = new TargetPlan([
            new TargetAssignment("ForA_1", 1, retA),
            new TargetAssignment("ForA_2", 1, retA),
            new TargetAssignment("ForP_1", 1, ContainerId.PlayerInventory),
            new TargetAssignment("ForP_2", 1, ContainerId.PlayerInventory),
        ]);

        var solver = new DeterministicPlanSolver();
        var result = solver.Solve(snapshot, target, ["A", "B"]);

        Assert.False(result.IsSuccess);
        Assert.IsType<InsufficientGlobalSpaceError>(result.Error);
    }

    // -------------------------------------------------------------------------
    // 5. Full-Inventory No-Drop Diversion Test
    // -------------------------------------------------------------------------

    [Fact]
    public void FullInventoryNoDropDiversion_DivertsToRetainerC_BeforeRetainerB_ThenReturnsToA()
    {
        var retA = ContainerId.ForRetainer("A");
        var retB = ContainerId.ForRetainer("B");
        var retC = ContainerId.ForRetainer("C");

        // PlayerInventory capacity 2 (empty initially).
        // Retainer A has 3 items destined for C (more than PlayerInventory can hold at once).
        // Retainer B (next in bell order) has 1 item destined for A, and nothing in PlayerInventory is for B.
        // After visiting A, PlayerInventory fills up (2/2) with items for C, while A still has 1 item left.
        // Next in order is B, but PlayerInventory has 0 items for B -> must divert to C, then return to A!
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 2, []),
            new ContainerState(retA, 5, [
                MakeItem(retA, 0, "ForC_1"),
                MakeItem(retA, 1, "ForC_2"),
                MakeItem(retA, 2, "ForC_3"),
            ]),
            new ContainerState(retB, 5, [
                MakeItem(retB, 0, "ForA_1"),
            ]),
            new ContainerState(retC, 5, []),
        ]);

        var target = new TargetPlan([
            new TargetAssignment("ForC_1", 1, retC),
            new TargetAssignment("ForC_2", 1, retC),
            new TargetAssignment("ForC_3", 1, retC),
            new TargetAssignment("ForA_1", 1, retA),
        ]);

        var solver = new DeterministicPlanSolver();
        var result = solver.Solve(snapshot, target, ["A", "B", "C"]);

        Assert.True(result.IsSuccess);
        var steps = result.Value!.Steps;

        // Must emit FullInventoryNoDropAtNext diversion to C
        var diversionIdx = steps.ToList().FindIndex(s =>
            s.Type == AtomicActionType.DiversionNotice &&
            s.Reason == DiversionReason.FullInventoryNoDropAtNext &&
            s.RetainerId == "C");
        Assert.True(diversionIdx >= 0, "Expected FullInventoryNoDropAtNext diversion to Retainer C.");

        // Retainer selection order should visit A -> C (diversion) -> A (return) before B
        var visitedOrder = steps
            .Where(s => s.Type == AtomicActionType.SelectRetainer)
            .Select(s => s.RetainerId)
            .ToList();
        Assert.True(visitedOrder.Count >= 4);
        Assert.Equal("A", visitedOrder[0]);
        Assert.Equal("C", visitedOrder[1]);
        Assert.Equal("A", visitedOrder[2]);

        // Replay and confirm final state matches target plan 100%
        var replay = new VirtualState(snapshot);
        foreach (var step in steps)
        {
            replay.ApplyAction(step);
        }

        Assert.Equal(3, replay.Get(retC).Items.Count(i => i.ItemKey.StartsWith("ForC_", StringComparison.Ordinal)));
        Assert.Single(replay.Get(retA).Items, i => i.ItemKey == "ForA_1");
        Assert.Empty(replay.PlayerInventory.Items);
    }

    // -------------------------------------------------------------------------
    // 6. Guided Mode 1:1 Test
    // -------------------------------------------------------------------------

    [Fact]
    public async Task GuidedMode_StrictOneToOne_ZeroInputsExecutesZero_OneInputExecutesExactlyOne()
    {
        var retA = ContainerId.ForRetainer("A");
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 5, [
                MakeItem(ContainerId.PlayerInventory, 0, "Crystal", 50),
            ]),
            new ContainerState(retA, 5, []),
        ]);
        var target = new TargetPlan([new TargetAssignment("Crystal", 50, retA)]);

        var solver = new DeterministicPlanSolver();
        var plan = solver.Solve(snapshot, target, ["A"]).Value!;
        Assert.True(plan.Steps.Count >= 3); // OpenRetainerBell, SelectRetainer, DepositToRetainer, CloseRetainer, CloseRetainerBell

        var driver = new TestSimulatedDriver(snapshot);
        var engine = new ExecutionEngine(driver);
        engine.LoadPlan(plan);
        engine.Start(ExecutionMode.Guided);

        // 0 inputs -> 0 actions executed
        Assert.Equal(ExecutionEngineState.Running, engine.State);
        Assert.True(engine.IsWaitingForUserInput);
        Assert.Equal(0, engine.CurrentStepIndex);
        Assert.Empty(driver.ExecutedActions);

        // 1 input -> strictly 1 atomic action executed, then halts waiting for next input
        var step0 = await engine.TriggerGuidedInputAsync();
        Assert.True(step0.Executed);
        Assert.True(step0.Succeeded);
        Assert.Equal(0, step0.StepIndexExecuted);
        Assert.Equal(1, engine.CurrentStepIndex);
        Assert.Single(driver.ExecutedActions);
        Assert.Equal(plan.Steps[0], driver.ExecutedActions[0]);
        Assert.True(engine.IsWaitingForUserInput);
        Assert.Equal(ExecutionEngineState.Running, engine.State);

        // Execute remaining steps strictly 1:1
        for (var expectedIdx = 1; expectedIdx < plan.Steps.Count; expectedIdx++)
        {
            var res = await engine.TriggerGuidedInputAsync();
            Assert.True(res.Executed);
            Assert.True(res.Succeeded);
            Assert.Equal(expectedIdx, res.StepIndexExecuted);
            Assert.Equal(expectedIdx + 1, driver.ExecutedActions.Count);
        }

        Assert.Equal(ExecutionEngineState.Completed, engine.State);
        Assert.False(engine.IsWaitingForUserInput);
        Assert.Single(driver.CaptureLiveState().Get(retA).Items, i => i.ItemKey == "Crystal");
    }

    // -------------------------------------------------------------------------
    // 7. Pause / Resume Drift Test (Guided & Automated Parity)
    // -------------------------------------------------------------------------

    [Fact]
    public async Task PauseResume_DetectsExternalInventoryDrift_AndRefusesBlindExecution()
    {
        var retA = ContainerId.ForRetainer("A");
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 5, [
                MakeItem(ContainerId.PlayerInventory, 0, "Gem_1", 1),
                MakeItem(ContainerId.PlayerInventory, 1, "Gem_2", 1),
            ]),
            new ContainerState(retA, 5, []),
        ]);
        var target = new TargetPlan([
            new TargetAssignment("Gem_1", 1, retA),
            new TargetAssignment("Gem_2", 1, retA),
        ]);

        var plan = new DeterministicPlanSolver().Solve(snapshot, target, ["A"]).Value!;
        var driver = new TestSimulatedDriver(snapshot);
        var engine = new ExecutionEngine(driver);
        engine.LoadPlan(plan);
        engine.Start(ExecutionMode.Guided);

        // Execute 2 steps (OpenRetainerBell, SelectRetainer), then pause
        await engine.TriggerGuidedInputAsync();
        await engine.TriggerGuidedInputAsync();
        engine.RequestPause();
        Assert.Equal(ExecutionEngineState.Paused, engine.State);
        var pausedIndex = engine.CurrentStepIndex;

        // Mutate live inventory externally while paused (user manually removed Gem_2)
        driver.MutateExternally(vs =>
        {
            vs.PlayerInventory.Items.RemoveAll(i => i.ItemKey == "Gem_2");
        });

        // Attempt Resume -> must detect drift and refuse to execute
        var resumeResult = engine.Resume();
        Assert.False(resumeResult.Resumed);
        Assert.True(resumeResult.DriftDetected);
        Assert.Equal(ExecutionEngineState.Paused, engine.State);
        Assert.Equal(pausedIndex, engine.CurrentStepIndex);

        // Attempting guided trigger while paused must execute 0 actions
        var countBefore = driver.ExecutedActions.Count;
        var blockedTrigger = await engine.TriggerGuidedInputAsync();
        Assert.False(blockedTrigger.Executed);
        Assert.Equal(countBefore, driver.ExecutedActions.Count);
    }

    [Fact]
    public async Task AutomatedMode_PausesOnErrorWithoutSkipping_AndResumesCleanlyWhenStateMatches()
    {
        var retA = ContainerId.ForRetainer("A");
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 5, [
                MakeItem(ContainerId.PlayerInventory, 0, "Ingot", 20),
            ]),
            new ContainerState(retA, 5, []),
        ]);
        var target = new TargetPlan([new TargetAssignment("Ingot", 20, retA)]);

        var plan = new DeterministicPlanSolver().Solve(snapshot, target, ["A"]).Value!;
        var driver = new TestSimulatedDriver(snapshot);

        var failOnce = true;
        driver.InterceptAction = action =>
        {
            if (failOnce && action.Type == AtomicActionType.DepositToRetainer)
            {
                failOnce = false;
                return ActionExecutionResult.Fail("Simulated transient timeout", timedOut: true);
            }

            return null;
        };

        var engine = new ExecutionEngine(driver);
        engine.LoadPlan(plan);
        engine.Start(ExecutionMode.Automated);

        await engine.RunAutomatedAsync();

        // Must have paused at the exact DepositToRetainer step without skipping it
        Assert.Equal(ExecutionEngineState.Paused, engine.State);
        Assert.NotNull(engine.CurrentStep);
        Assert.Equal(AtomicActionType.DepositToRetainer, engine.CurrentStep!.Type);

        // State did not drift -> Resume succeeds and completes the remaining steps
        var resume = engine.Resume();
        Assert.True(resume.Resumed);
        Assert.False(resume.DriftDetected);

        await engine.RunAutomatedAsync();
        Assert.Equal(ExecutionEngineState.Completed, engine.State);
        Assert.Single(driver.CaptureLiveState().Get(retA).Items, i => i.ItemKey == "Ingot");
    }

    [Fact]
    public void Solver_IsDeterministic_ProducesIdenticalStepsAcrossRuns()
    {
        var retA = ContainerId.ForRetainer("A");
        var retB = ContainerId.ForRetainer("B");
        var snapshot = new WorldStateSnapshot(BaseTime, [
            new ContainerState(ContainerId.PlayerInventory, 4, [
                MakeItem(ContainerId.PlayerInventory, 0, "Item_Z"),
                MakeItem(ContainerId.PlayerInventory, 1, "Item_A"),
            ]),
            new ContainerState(ContainerId.SaddlebagStandardTab1, 4, [
                MakeItem(ContainerId.SaddlebagStandardTab1, 0, "Item_S1"),
            ]),
            new ContainerState(ContainerId.SaddlebagStandardTab2, 4, []),
            new ContainerState(retA, 4, [
                MakeItem(retA, 0, "Item_B1"),
            ]),
            new ContainerState(retB, 4, [
                MakeItem(retB, 0, "Item_A1"),
            ]),
        ]);

        var target = new TargetPlan([
            new TargetAssignment("Item_Z", 1, retB),
            new TargetAssignment("Item_A", 1, ContainerId.SaddlebagStandardTab2),
            new TargetAssignment("Item_S1", 1, retA),
            new TargetAssignment("Item_B1", 1, retB),
            new TargetAssignment("Item_A1", 1, retA),
        ]);

        var solver = new DeterministicPlanSolver();
        var run1 = solver.Solve(snapshot, target, ["A", "B"]).Value!;
        var run2 = solver.Solve(snapshot, target, ["A", "B"]).Value!;

        Assert.Equal(run1.Steps.Count, run2.Steps.Count);
        for (var i = 0; i < run1.Steps.Count; i++)
        {
            Assert.Equal(run1.Steps[i], run2.Steps[i]);
        }
    }
}
