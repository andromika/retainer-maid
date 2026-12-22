using System.Security.Cryptography;
using System.Text;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Core.Validation;

namespace RetainerMaid.Core.Execution;

public enum ExecutionPlanStatus
{
    NotCalculated = 0,
    Fresh = 1,
    Invalidated = 2,
}

public sealed class CalculatedExecutionPlan
{
    public required string PlannerFingerprint { get; init; }
    public required CharacterInventoryState InventoryState { get; init; }
    public required ReorganizationPlan Plan { get; init; }
    public required IReadOnlyList<ExecutionMacroStep> MacroSteps { get; init; }
    public required DateTimeOffset CalculatedAtUtc { get; init; }
}

/// <summary>
/// Manages the separately calculated execution plan derived from the current Planner state.
/// Automatically invalidates any previously calculated execution plan whenever the Planner
/// layout or underlying inventory snapshot changes, ensuring no execution mode accepts a stale plan.
/// </summary>
public sealed class ExecutionPlanManager
{
    private readonly IMoveGraphService _moveGraphService;
    private readonly IPlanValidationService _planValidator;

    private string? _currentPlannerFingerprint;
    private CalculatedExecutionPlan? _calculatedPlan;
    private bool _wasInvalidated;
    private string? _invalidationReason;

    public ExecutionPlanManager(
        IMoveGraphService? moveGraphService = null,
        IPlanValidationService? planValidator = null)
    {
        _moveGraphService = moveGraphService ?? new MoveGraphService();
        _planValidator = planValidator ?? new PlanValidationService();
    }

    public ExecutionPlanStatus Status
    {
        get
        {
            if (_calculatedPlan is not null
                && !string.IsNullOrEmpty(_currentPlannerFingerprint)
                && string.Equals(_calculatedPlan.PlannerFingerprint, _currentPlannerFingerprint, StringComparison.Ordinal))
            {
                return ExecutionPlanStatus.Fresh;
            }

            return _wasInvalidated ? ExecutionPlanStatus.Invalidated : ExecutionPlanStatus.NotCalculated;
        }
    }

    public bool IsFresh => Status == ExecutionPlanStatus.Fresh;

    /// <summary>
    /// Returns the calculated execution plan ONLY when it matches the current Planner state;
    /// returns null when not yet calculated or invalidated.
    /// </summary>
    public CalculatedExecutionPlan? FreshPlan => IsFresh ? _calculatedPlan : null;

    public string? InvalidationReason => Status == ExecutionPlanStatus.Invalidated ? _invalidationReason : null;

    /// <summary>
    /// Updates the tracked Planner fingerprint. If a previously calculated execution plan no longer
    /// matches the Planner state, it is invalidated and discarded.
    /// Returns true if a fresh execution plan was just invalidated.
    /// </summary>
    public bool NotifyPlannerState(
        CharacterInventoryState? state,
        ReorganizationPlan? plannerPlan,
        string? reason = null)
    {
        var newFingerprint = ComputePlannerFingerprint(state, plannerPlan);
        _currentPlannerFingerprint = newFingerprint;

        if (_calculatedPlan is null)
        {
            return false;
        }

        if (string.IsNullOrEmpty(newFingerprint)
            || !string.Equals(_calculatedPlan.PlannerFingerprint, newFingerprint, StringComparison.Ordinal))
        {
            _calculatedPlan = null;
            _wasInvalidated = true;
            _invalidationReason = reason ?? "Planner state changed. Recalculate the execution plan before running.";
            return true;
        }

        return false;
    }

    /// <summary>
    /// Recalculates a fresh execution plan completely from scratch (MoveGraph + PlanValidation + MacroSteps)
    /// based on the current Planner layout and inventory snapshot.
    /// </summary>
    public CalculatedExecutionPlan? CalculateFromScratch(
        CharacterInventoryState? state,
        ReorganizationPlan? plannerPlan,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IMetadataService metadataService,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(metadataService);

        _currentPlannerFingerprint = ComputePlannerFingerprint(state, plannerPlan);

        if (state is null
            || state.CharacterContentId == 0
            || plannerPlan is null
            || !plannerPlan.IsComplete
            || plannerPlan.HasUnresolvedLimbo
            || string.IsNullOrEmpty(_currentPlannerFingerprint))
        {
            _calculatedPlan = null;
            return null;
        }

        // Compute a straight-path execution plan directly from current container contents to the
        // planner's desired container contents so items already in the right place are never moved.
        var desiredQuantities = ExecutionPlanReconciler.ComputeDesiredQuantities(state, plannerPlan);
        var protectedSlotKeys = plannerPlan.Layout.Placements
            .Where(p => p.IsProtected)
            .Select(p => OwnershipAssessment.MakeSlotKey(
                p.OriginalStack.ContainerId,
                p.OriginalStack.SubContainerKey,
                p.OriginalStack.SlotIndex))
            .ToHashSet(StringComparer.Ordinal);

        var (straightLayout, moveGraph) = ExecutionPlanReconciler.BuildStraightPath(
            state,
            desiredQuantities,
            protectedSlotKeys,
            metadataService,
            nowUtc,
            moveGraphService: _moveGraphService);

        var effectiveLayout = straightLayout ?? plannerPlan.Layout;
        var validation = _planValidator.Validate(state, effectiveLayout, moveGraph, dispositions, metadataService);

        var freshReorgPlan = new ReorganizationPlan
        {
            Layout = effectiveLayout,
            MoveGraph = moveGraph,
            Validation = validation,
            UnassignedStackCount = plannerPlan.UnassignedStackCount,
            DecisionLimboSlotKeys = plannerPlan.DecisionLimboSlotKeys,
            NonMainContainerIds = plannerPlan.NonMainContainerIds,
        };

        var macroSteps = ExecutionPlanMacroStepsService.BuildSteps(state, moveGraph);

        _calculatedPlan = new CalculatedExecutionPlan
        {
            PlannerFingerprint = _currentPlannerFingerprint,
            InventoryState = state,
            Plan = freshReorgPlan,
            MacroSteps = macroSteps,
            CalculatedAtUtc = nowUtc,
        };
        _wasInvalidated = false;
        _invalidationReason = null;

        return _calculatedPlan;
    }

    public void Invalidate(string? reason = null)
    {
        if (_calculatedPlan is not null || _wasInvalidated)
        {
            _calculatedPlan = null;
            _wasInvalidated = true;
            _invalidationReason = reason ?? "Execution plan invalidated. Recalculate from the current planner state.";
        }
    }

    public void Clear()
    {
        _currentPlannerFingerprint = null;
        _calculatedPlan = null;
        _wasInvalidated = false;
        _invalidationReason = null;
    }

    public static string? ComputePlannerFingerprint(CharacterInventoryState? state, ReorganizationPlan? plannerPlan)
    {
        if (state is null || state.CharacterContentId == 0 || plannerPlan is null)
        {
            return null;
        }

        var sb = new StringBuilder(4096);
        sb.Append("char:").Append(state.CharacterContentId).Append('\n');
        sb.Append("unassigned:").Append(plannerPlan.UnassignedStackCount).Append('\n');

        foreach (var limbo in plannerPlan.DecisionLimboSlotKeys.OrderBy(k => k, StringComparer.Ordinal))
        {
            sb.Append("limbo:").Append(limbo).Append('\n');
        }

        foreach (var nonMain in plannerPlan.NonMainContainerIds.OrderBy(k => k, StringComparer.Ordinal))
        {
            sb.Append("nonmain:").Append(nonMain).Append('\n');
        }

        foreach (var c in state.Containers
                     .Select(e => e.Snapshot)
                     .OrderBy(s => s.ContainerId, StringComparer.Ordinal))
        {
            sb.Append("src:")
              .Append(c.ContainerId).Append('|')
              .Append(c.Capacity).Append('|')
              .Append(c.IsAvailable ? '1' : '0').Append('\n');

            foreach (var item in c.Items
                         .OrderBy(i => i.SubContainerKey, StringComparer.Ordinal)
                         .ThenBy(i => i.SlotIndex))
            {
                sb.Append("  item:")
                  .Append(item.SubContainerKey).Append('|')
                  .Append(item.SlotIndex).Append('|')
                  .Append(item.ItemId).Append('|')
                  .Append(item.IdentityKey).Append('|')
                  .Append(item.Quantity).Append('|')
                  .Append(item.IsHq ? '1' : '0').Append('\n');
            }
        }

        foreach (var p in plannerPlan.Layout.Placements
                     .OrderBy(x => x.OriginalStack.ContainerId, StringComparer.Ordinal)
                     .ThenBy(x => x.OriginalStack.SubContainerKey, StringComparer.Ordinal)
                     .ThenBy(x => x.OriginalStack.SlotIndex)
                     .ThenBy(x => x.TargetContainerId, StringComparer.Ordinal))
        {
            sb.Append("dst:")
              .Append(p.OriginalStack.ContainerId).Append('|')
              .Append(p.OriginalStack.SubContainerKey).Append('|')
              .Append(p.OriginalStack.SlotIndex).Append('|')
              .Append(p.OriginalStack.ItemId).Append('|')
              .Append(p.OriginalStack.IdentityKey).Append('|')
              .Append(p.PlannedQuantity).Append("->")
              .Append(p.TargetContainerId).Append('|')
              .Append(p.IsProtected ? '1' : '0').Append('\n');
        }

        var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(hashBytes);
    }
}
