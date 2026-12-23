// plan manager.cs
using System.Security.Cryptography;
using System.Text;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.ExecutionPlanner;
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
    public ExecutionPlan? AtomicExecutionPlan { get; init; }
    public required DateTimeOffset CalculatedAtUtc { get; init; }
}

/// <summary>
/// Manages the separately calculated execution plan derived from the current Planner state
/// using the new deadlock-free ExecutionPlanner (DeterministicPlanSolver).
/// Automatically invalidates any previously calculated execution plan whenever the Planner
/// layout, constraints, or underlying inventory snapshot change.
/// </summary>
public sealed class ExecutionPlanManager
{
    private readonly IPlanValidationService _planValidator;

    private string? _currentPlannerFingerprint;
    private CalculatedExecutionPlan? _calculatedPlan;
    private bool _wasInvalidated;
    private string? _invalidationReason;

    public ExecutionPlanManager(
        IMoveGraphService? moveGraphService = null,
        IPlanValidationService? planValidator = null)
    {
        _ = moveGraphService; // Legacy MoveGraphService is no longer used; replaced by ExecutionPlanner.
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

    public CalculatedExecutionPlan? FreshPlan => IsFresh ? _calculatedPlan : null;

    public string? InvalidationReason => Status == ExecutionPlanStatus.Invalidated ? _invalidationReason : null;

    public bool NotifyPlannerState(
        CharacterInventoryState? state,
        ReorganizationPlan? plannerPlan,
        string? reason = null,
        IReadOnlySet<string>? protectedSlotKeys = null,
        IReadOnlySet<(string ContainerId, uint ItemId, string IdentityKey)>? excludedContainerItems = null)
    {
        var newFingerprint = ComputePlannerFingerprint(state, plannerPlan, protectedSlotKeys, excludedContainerItems);
        var hadFingerprint = !string.IsNullOrEmpty(_currentPlannerFingerprint);
        var plannerChanged = hadFingerprint
            && !string.Equals(_currentPlannerFingerprint, newFingerprint, StringComparison.Ordinal);
        var hadPlan = _calculatedPlan is not null;
        _currentPlannerFingerprint = newFingerprint;

        if (hadPlan
            && (string.IsNullOrEmpty(newFingerprint)
                || !string.Equals(_calculatedPlan!.PlannerFingerprint, newFingerprint, StringComparison.Ordinal)))
        {
            _calculatedPlan = null;
            _wasInvalidated = true;
            _invalidationReason = reason ?? "Planner state changed. Recalculate the execution plan before running.";
            return true;
        }

        if (plannerChanged)
        {
            _calculatedPlan = null;
            _wasInvalidated = true;
            _invalidationReason = reason ?? "Planner changed. Execution was reset; open the plan to calculate a new execution plan.";
            return true;
        }

        return false;
    }

    public CalculatedExecutionPlan? CalculateFromScratch(
        CharacterInventoryState? state,
        ReorganizationPlan? plannerPlan,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IMetadataService metadataService,
        DateTimeOffset nowUtc,
        IReadOnlySet<(string ContainerId, uint ItemId, string IdentityKey)>? excludedContainerItems = null)
    {
        ArgumentNullException.ThrowIfNull(dispositions);
        ArgumentNullException.ThrowIfNull(metadataService);

        var protectedSlotKeys = plannerPlan?.Layout.Placements
            .Where(p => p.IsProtected)
            .Select(p => OwnershipAssessment.MakeSlotKey(
                p.OriginalStack.ContainerId,
                p.OriginalStack.SubContainerKey,
                p.OriginalStack.SlotIndex))
            .ToHashSet(StringComparer.Ordinal)
            ?? new HashSet<string>(StringComparer.Ordinal);

        _currentPlannerFingerprint = ComputePlannerFingerprint(state, plannerPlan, protectedSlotKeys, excludedContainerItems);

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

        var bridged = ExecutionPlannerBridge.BuildPlan(
            state,
            plannerPlan,
            metadataService,
            nowUtc,
            protectedSlotKeys: protectedSlotKeys,
            excludedContainerItems: excludedContainerItems);

        var effectiveLayout = bridged.EffectiveLayout;
        var effectiveMoveGraph = bridged.MoveGraph;
        var validation = _planValidator.Validate(state, effectiveLayout, effectiveMoveGraph, dispositions, metadataService);

        var macroSteps = effectiveMoveGraph.Operations.Count == 0
            ? []
            : ExecutionPlanMacroStepsService.BuildSteps(state, effectiveMoveGraph);

        var freshReorgPlan = new ReorganizationPlan
        {
            Layout = effectiveLayout,
            MoveGraph = effectiveMoveGraph,
            Validation = validation,
            UnassignedStackCount = plannerPlan.UnassignedStackCount,
            DecisionLimboSlotKeys = plannerPlan.DecisionLimboSlotKeys,
            NonMainContainerIds = plannerPlan.NonMainContainerIds,
            SpaceBudget = PlanSpaceGuard.BuildSpaceBudget(state, effectiveLayout, effectiveMoveGraph),
        };

        _calculatedPlan = new CalculatedExecutionPlan
        {
            PlannerFingerprint = _currentPlannerFingerprint,
            InventoryState = state,
            Plan = freshReorgPlan,
            MacroSteps = macroSteps,
            AtomicExecutionPlan = bridged.ExecutionPlan,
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

    public static string? ComputePlannerFingerprint(
        CharacterInventoryState? state,
        ReorganizationPlan? plannerPlan,
        IReadOnlySet<string>? protectedSlotKeys = null,
        IReadOnlySet<(string ContainerId, uint ItemId, string IdentityKey)>? excludedContainerItems = null)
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

        if (protectedSlotKeys is not null)
        {
            foreach (var slotKey in protectedSlotKeys.OrderBy(k => k, StringComparer.Ordinal))
            {
                sb.Append("protected:").Append(slotKey).Append('\n');
            }
        }

        if (excludedContainerItems is not null)
        {
            foreach (var (cid, itemId, idKey) in excludedContainerItems
                         .OrderBy(x => x.ContainerId, StringComparer.Ordinal)
                         .ThenBy(x => x.ItemId)
                         .ThenBy(x => x.IdentityKey, StringComparer.Ordinal))
            {
                sb.Append("excluded:").Append(cid).Append('|').Append(itemId).Append('|').Append(idKey).Append('\n');
            }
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