using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.Automation;

public enum AutomatedViewState
{
    Idle = 0,
    Running = 1,
    WaitingForRetainer = 2,
    WaitingForAck = 3,
    Paused = 4,
    Completed = 5,
    EmergencyStopped = 6,
    HaltedError = 7,
    HaltedUncertain = 8,
}

public sealed record AutomatedViewSnapshot(
    AutomatedViewState State,
    ExecutionRunRecord? Run,
    IReadOnlyList<ExecutionMacroStep> MacroSteps,
    string StatusMessage,
    ulong? WaitingRetainerId,
    int CurrentPass,
    int DeferredCount,
    int SkippedCount,
    bool HighlightEnabled,
    ReconciliationReport? Reconciliation = null)
{
    public static AutomatedViewSnapshot Idle { get; } = new(
        AutomatedViewState.Idle,
        null,
        [],
        "Idle.",
        null,
        1,
        0,
        0,
        true,
        null);

    public bool IsRunning => State is AutomatedViewState.Running
        or AutomatedViewState.WaitingForRetainer
        or AutomatedViewState.WaitingForAck;

    public bool IsRunningOrPaused => IsRunning || State == AutomatedViewState.Paused;
}

public enum NpcSaleViewState
{
    Idle = 0,
    Running = 1,
    WaitingForAck = 2,
    Paused = 3,
    Completed = 4,
    EmergencyStopped = 5,
    HaltedDiverged = 6,
    HaltedError = 7,
    HaltedUncertain = 8,
}

public sealed record NpcSaleViewSnapshot(
    NpcSaleViewState State,
    string StatusMessage,
    int CompletedCount,
    int TotalApprovedCount,
    long VerifiedGilEarned,
    bool IsVendorOpen,
    string VendorName,
    ulong CurrentPlayerGil)
{
    public static NpcSaleViewSnapshot Idle { get; } = new(
        NpcSaleViewState.Idle,
        "Idle.",
        0,
        0,
        0,
        false,
        string.Empty,
        0);

    public bool IsRunning => State is NpcSaleViewState.Running or NpcSaleViewState.WaitingForAck;
    public bool IsRunningOrPaused => IsRunning || State == NpcSaleViewState.Paused;
}

public sealed record AutomatedRunFinishedEvent(
    AutomatedViewState FinalState,
    ExecutionRunRecord? ActiveRun,
    int DeferredCount,
    int CurrentPass,
    int RecalculationCount);

/// <summary>
/// Decoupled boundary between RetainerMaid's core plugin/UI and optional game automation.
/// When automation is disabled in settings or stripped at compile time (-p:EnableAutomation=false),
/// all automated actions become safe no-ops.
/// </summary>
public interface IAutomationService
{
    /// <summary>True when automation code is compiled into this build; false in stripped Dalamud-compliant builds.</summary>
    bool IsCompiledIn { get; }

    /// <summary>True when automation is both compiled in and enabled via Settings.</summary>
    bool IsEnabled { get; }

    bool IsAutomatedMovementActive { get; }
    bool IsNpcSaleActive { get; }
    bool IsAnyAutomationActive { get; }

    string? AwaitingGuidedVerificationOpId { get; set; }

    AutomatedViewSnapshot GetAutomatedViewSnapshot();
    NpcSaleViewSnapshot GetNpcSaleViewSnapshot();

    void OnAutomationFlagChanged(bool enabled, DateTimeOffset nowUtc);
    void Tick(DateTimeOffset nowUtc, GuidedExecutionSession? activeGuidedSession, CharacterInventoryState? liveState);
    void EmergencyStopAll(DateTimeOffset nowUtc);
    void ResetMovementOnPlannerChange();
    void ResetOnLogout(DateTimeOffset nowUtc);

    // Automated Movement Mode
    bool StartAutomatedExecution(
        CalculatedExecutionPlan calc,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc);
    void ResumeAutomatedExecution(DateTimeOffset nowUtc);
    void EmergencyStopAutomatedExecution(DateTimeOffset nowUtc);
    void ToggleAutomatedHighlight(CharacterInventoryState? state, bool isGuidedActive);
    AutomatedViewSnapshot? ReconcileAutomatedExecution(
        ExecutionCoordinator coordinator,
        CharacterInventoryState currentState,
        DateTimeOffset nowUtc);
    void SyncAutomatedHighlight(CharacterInventoryState? state, bool isGuidedActive);

    // Guided Mode one-click auto-move & auto-sort helpers
    void RequestGuidedOperation(
        string operationId,
        GuidedExecutionSession? session,
        CharacterInventoryState? liveState,
        DateTimeOffset nowUtc);
    void CancelPendingGuidedOperation();
    void EnqueueSortContainerOnExit(string containerId);
    void EnqueuePendingSort(string containerId);
    void ClearPendingSorts();

    // Automated NPC Vendor Selling
    void StartNpcSales(
        ulong characterContentId,
        NpcSaleSession session,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc);
    void ResumeNpcSales(DateTimeOffset nowUtc);
    void EmergencyStopNpcSales(DateTimeOffset nowUtc);
}
