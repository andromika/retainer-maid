namespace RetainerMaid.Core.ExecutionPlanner;

public sealed class PlanningCalculationOutput
{
    public ExecutionPlan Plan { get; }
    public ReconciliationReport ReconciliationReport { get; }

    public PlanningCalculationOutput(ExecutionPlan plan, ReconciliationReport reconciliationReport)
    {
        Plan = plan;
        ReconciliationReport = reconciliationReport;
    }
}

/// <summary>
/// Clean top-level entry point orchestrating:
/// Phase 1 (Pre-Flight Sync & Freshness Gate) ->
/// Phase 2 (3-Way Reconciliation & Freeze) ->
/// Phase 3 (Deterministic Plan Solver).
/// </summary>
public sealed class ExecutionPlannerService
{
    private readonly PreFlightSyncGate _syncGate;
    private readonly DeterministicPlanSolver _solver;

    public ExecutionPlannerService(
        PreFlightSyncGate syncGate,
        DeterministicPlanSolver? solver = null)
    {
        _syncGate = syncGate ?? throw new ArgumentNullException(nameof(syncGate));
        _solver = solver ?? new DeterministicPlanSolver();
    }

    public PreFlightSyncGate SyncGate => _syncGate;

    public PlannerResult<PlanningCalculationOutput> CalculateExecutionPlan(
        WorldStateSnapshot presumedOldState,
        TargetPlan targetPlan,
        WorldStateSnapshot liveCurrentState,
        IReadOnlyList<string> retainerOrder,
        UniqueConflictPolicy uniqueConflictPolicy = UniqueConflictPolicy.LeaveUntouched)
    {
        ArgumentNullException.ThrowIfNull(presumedOldState);
        ArgumentNullException.ThrowIfNull(targetPlan);
        ArgumentNullException.ThrowIfNull(liveCurrentState);
        ArgumentNullException.ThrowIfNull(retainerOrder);

        // Phase 1: Freshness Gate (no skip or stale-cache override)
        var gateResult = _syncGate.Evaluate(liveCurrentState.HasPremiumSaddlebag, retainerOrder);
        if (!gateResult.IsReady)
        {
            return PlannerResult<PlanningCalculationOutput>.Fail(
                new FreshnessGateBlockedError(gateResult.MissingOrStaleSources, gateResult.StatusMessage));
        }

        // Phase 2: 3-Way State Reconciliation & Freeze
        var reconciled = StateReconciler.Reconcile(presumedOldState, targetPlan, liveCurrentState);

        // Phase 3: Deterministic Plan Solver on immutable frozen snapshots
        var solveResult = _solver.Solve(
            reconciled.FrozenInitialState,
            reconciled.FrozenTargetPlan,
            retainerOrder,
            uniqueConflictPolicy);

        if (!solveResult.IsSuccess)
        {
            return PlannerResult<PlanningCalculationOutput>.Fail(solveResult.Error!);
        }

        return PlannerResult<PlanningCalculationOutput>.Ok(
            new PlanningCalculationOutput(solveResult.Value!, reconciled.Report));
    }
}
