using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Plugin.Automation;

/// <summary>
/// Safe no-op implementation used when automation is stripped at compile time (-p:EnableAutomation=false).
/// Contains zero game-mutating or automation logic.
/// </summary>
public sealed class NullAutomationService : IAutomationService
{
    public static NullAutomationService Instance { get; } = new();

    private NullAutomationService()
    {
    }

    public bool IsCompiledIn => false;
    public bool IsEnabled => false;
    public bool IsAutomatedMovementActive => false;
    public bool IsNpcSaleActive => false;
    public bool IsAnyAutomationActive => false;

    public string? AwaitingGuidedVerificationOpId { get; set; }

    public AutomatedViewSnapshot GetAutomatedViewSnapshot() => AutomatedViewSnapshot.Idle;
    public NpcSaleViewSnapshot GetNpcSaleViewSnapshot() => NpcSaleViewSnapshot.Idle;

    public void OnAutomationFlagChanged(bool enabled, DateTimeOffset nowUtc) { }
    public void Tick(DateTimeOffset nowUtc, GuidedExecutionSession? activeGuidedSession, CharacterInventoryState? liveState) { }
    public void EmergencyStopAll(DateTimeOffset nowUtc) { }
    public void ResetMovementOnPlannerChange() { }
    public void ResetOnLogout(DateTimeOffset nowUtc) { }

    public bool StartAutomatedExecution(
        CalculatedExecutionPlan calc,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc) => false;

    public void ResumeAutomatedExecution(DateTimeOffset nowUtc) { }
    public void EmergencyStopAutomatedExecution(DateTimeOffset nowUtc) { }
    public void ToggleAutomatedHighlight(CharacterInventoryState? state, bool isGuidedActive) { }

    public AutomatedViewSnapshot? ReconcileAutomatedExecution(
        ExecutionCoordinator coordinator,
        CharacterInventoryState currentState,
        DateTimeOffset nowUtc) => null;

    public void SyncAutomatedHighlight(CharacterInventoryState? state, bool isGuidedActive) { }

    public void RequestGuidedOperation(
        string operationId,
        GuidedExecutionSession? session,
        CharacterInventoryState? liveState,
        DateTimeOffset nowUtc) { }

    public void CancelPendingGuidedOperation() { }
    public void EnqueueSortContainerOnExit(string containerId) { }
    public void EnqueuePendingSort(string containerId) { }
    public void ClearPendingSorts() { }

    public void StartNpcSales(
        ulong characterContentId,
        NpcSaleSession session,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc) { }

    public void ResumeNpcSales(DateTimeOffset nowUtc) { }
    public void EmergencyStopNpcSales(DateTimeOffset nowUtc) { }
}
