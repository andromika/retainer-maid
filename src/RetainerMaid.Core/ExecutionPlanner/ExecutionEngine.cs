namespace RetainerMaid.Core.ExecutionPlanner;

public enum ExecutionEngineState
{
    Idle = 0,
    AwaitingSync = 1,
    Planning = 2,
    Ready = 3,
    Running = 4,
    Paused = 5,
    Completed = 6,
    Aborted = 7,
}

public enum ExecutionMode
{
    Guided = 0,
    Automated = 1,
}

public sealed record ActionExecutionResult(
    bool Succeeded,
    string? ErrorMessage = null,
    bool TimedOut = false)
{
    public static ActionExecutionResult Ok() => new(true);
    public static ActionExecutionResult Fail(string errorMessage, bool timedOut = false) => new(false, errorMessage, timedOut);
}

public sealed record ExecutionStepResult(
    bool Executed,
    bool Succeeded,
    AtomicAction? Action,
    int StepIndexExecuted,
    string? DiagnosticMessage = null);

public sealed record ResumeResult(
    bool Resumed,
    bool DriftDetected,
    string Message)
{
    public static ResumeResult Ok() => new(true, false, "Resumed execution cleanly.");
    public static ResumeResult Drift(string details) => new(false, true, details);
    public static ResumeResult Blocked(string reason) => new(false, false, reason);
}

/// <summary>
/// Clean driver boundary between the ExecutionEngine and the live game client (or test double).
/// </summary>
public interface IExecutionActionDriver
{
    Task<ActionExecutionResult> ExecuteActionAsync(AtomicAction action, CancellationToken cancellationToken = default);
    WorldStateSnapshot CaptureLiveState();
    UIContext GetCurrentUIContext();
}

/// <summary>
/// Phase 5: Execution Engine supporting strict 1:1 Guided Mode, verified Automated Mode,
/// and full Pause/Resume parity with live-state drift detection.
/// </summary>
public sealed class ExecutionEngine
{
    private readonly IExecutionActionDriver _driver;
    private readonly List<UntouchedUniqueItemRecord> _runtimeUntouchedUniqueItems = [];
    private readonly HashSet<string> _untouchedInstanceIds = new(StringComparer.Ordinal);
    private ExecutionPlan? _plan;
    private VirtualState? _expectedState;
    private volatile bool _pauseRequested;
    private bool _actionInFlight;

    public ExecutionEngine(IExecutionActionDriver driver)
    {
        _driver = driver ?? throw new ArgumentNullException(nameof(driver));
    }

    public ExecutionEngineState State { get; private set; } = ExecutionEngineState.Idle;
    public ExecutionMode Mode { get; private set; } = ExecutionMode.Guided;
    public int CurrentStepIndex { get; private set; }
    public bool IsWaitingForUserInput { get; private set; }
    public bool IsActionInFlight => _actionInFlight;
    public string? LastDiagnosticMessage { get; private set; }
    public ExecutionPlan? ActivePlan => _plan;
    public IReadOnlyList<UntouchedUniqueItemRecord> RuntimeUntouchedUniqueItems => _runtimeUntouchedUniqueItems;

    public AtomicAction? CurrentStep =>
        _plan is not null && CurrentStepIndex < _plan.Steps.Count
            ? _plan.Steps[CurrentStepIndex]
            : null;

    public void BeginAwaitingSync()
    {
        EnsureNotInFlight();
        _plan = null;
        _expectedState = null;
        CurrentStepIndex = 0;
        IsWaitingForUserInput = false;
        _pauseRequested = false;
        LastDiagnosticMessage = null;
        State = ExecutionEngineState.AwaitingSync;
    }

    public void BeginPlanning()
    {
        EnsureNotInFlight();
        State = ExecutionEngineState.Planning;
        LastDiagnosticMessage = null;
    }

    public void LoadPlan(ExecutionPlan plan)
    {
        EnsureNotInFlight();
        _plan = plan ?? throw new ArgumentNullException(nameof(plan));
        _expectedState = new VirtualState(plan.FrozenInitialState);
        _runtimeUntouchedUniqueItems.Clear();
        _untouchedInstanceIds.Clear();
        CurrentStepIndex = 0;
        IsWaitingForUserInput = false;
        _pauseRequested = false;
        LastDiagnosticMessage = null;
        State = ExecutionEngineState.Ready;
    }

    public void Start(ExecutionMode mode)
    {
        EnsureNotInFlight();
        if (State != ExecutionEngineState.Ready || _plan is null)
        {
            throw new InvalidOperationException($"Cannot start execution from state {State}. Load a plan first.");
        }

        Mode = mode;
        _pauseRequested = false;
        LastDiagnosticMessage = null;

        if (_plan.Steps.Count == 0)
        {
            State = ExecutionEngineState.Completed;
            IsWaitingForUserInput = false;
            return;
        }

        State = ExecutionEngineState.Running;
        IsWaitingForUserInput = mode == ExecutionMode.Guided;
    }

    /// <summary>
    /// Guided Mode (Strict 1:1 Rule):
    /// Executes strictly ONE atomic action at Steps[CurrentStepIndex], verifies outcome,
    /// increments CurrentStepIndex, and immediately returns to WaitingForUserInput.
    /// Zero timers, zero auto-advance, zero chaining, zero automatic retries.
    /// </summary>
    public async Task<ExecutionStepResult> TriggerGuidedInputAsync(CancellationToken cancellationToken = default)
    {
        if (Mode != ExecutionMode.Guided)
        {
            throw new InvalidOperationException("TriggerGuidedInputAsync is only valid in Guided mode.");
        }

        if (State != ExecutionEngineState.Running || !IsWaitingForUserInput || _plan is null)
        {
            return new ExecutionStepResult(
                Executed: false,
                Succeeded: false,
                Action: null,
                StepIndexExecuted: CurrentStepIndex,
                DiagnosticMessage: $"Engine is not waiting for user input (State={State}).");
        }

        if (CurrentStepIndex >= _plan.Steps.Count)
        {
            State = ExecutionEngineState.Completed;
            IsWaitingForUserInput = false;
            return new ExecutionStepResult(false, true, null, CurrentStepIndex);
        }

        IsWaitingForUserInput = false;
        var result = await ExecuteSingleAtomicStepAsync(enforceUiPrecondition: false, cancellationToken).ConfigureAwait(false);

        if (State == ExecutionEngineState.Running)
        {
            if (_pauseRequested)
            {
                _pauseRequested = false;
                State = ExecutionEngineState.Paused;
                IsWaitingForUserInput = false;
            }
            else if (CurrentStepIndex >= _plan.Steps.Count)
            {
                State = ExecutionEngineState.Completed;
                IsWaitingForUserInput = false;
            }
            else
            {
                // Strict 1:1: always return immediately to WaitingForUserInput
                IsWaitingForUserInput = true;
            }
        }

        return result;
    }

    /// <summary>
    /// Automated Mode:
    /// Continuously executes Steps[CurrentStepIndex] one by one, verifying UI context
    /// and live postconditions before advancing. Transitions immediately to Paused on
    /// error/timeout/mismatch (never skips a step).
    /// </summary>
    public async Task RunAutomatedAsync(CancellationToken cancellationToken = default)
    {
        if (Mode != ExecutionMode.Automated)
        {
            throw new InvalidOperationException("RunAutomatedAsync is only valid in Automated mode.");
        }

        if (State != ExecutionEngineState.Running || _plan is null)
        {
            throw new InvalidOperationException($"Cannot run automated execution in state {State}.");
        }

        while (State == ExecutionEngineState.Running && CurrentStepIndex < _plan.Steps.Count)
        {
            if (_pauseRequested || cancellationToken.IsCancellationRequested)
            {
                _pauseRequested = false;
                State = ExecutionEngineState.Paused;
                LastDiagnosticMessage ??= cancellationToken.IsCancellationRequested
                    ? "Paused by cancellation request."
                    : "Paused by user request.";
                return;
            }

            var stepResult = await ExecuteSingleAtomicStepAsync(enforceUiPrecondition: true, cancellationToken).ConfigureAwait(false);
            if (!stepResult.Succeeded)
            {
                return;
            }

            if (_pauseRequested)
            {
                _pauseRequested = false;
                State = ExecutionEngineState.Paused;
                return;
            }
        }

        if (State == ExecutionEngineState.Running && _plan is not null && CurrentStepIndex >= _plan.Steps.Count)
        {
            State = ExecutionEngineState.Completed;
        }
    }

    /// <summary>
    /// Pause can be triggered at any time in both Guided and Automated modes.
    /// If an atomic action is mid-flight, lets that single atomic action finish,
    /// then halts before CurrentStepIndex + 1.
    /// </summary>
    public void RequestPause()
    {
        if (State != ExecutionEngineState.Running)
        {
            return;
        }

        if (_actionInFlight)
        {
            _pauseRequested = true;
        }
        else
        {
            _pauseRequested = false;
            IsWaitingForUserInput = false;
            State = ExecutionEngineState.Paused;
            LastDiagnosticMessage = "Paused at step boundary.";
        }
    }

    /// <summary>
    /// Resume validates that the live state of all involved containers matches the
    /// expected VirtualState at CurrentStepIndex. If drift is detected, refuses to
    /// execute blindly and prompts re-sync and re-reconcile.
    /// </summary>
    public ResumeResult Resume()
    {
        EnsureNotInFlight();

        if (State != ExecutionEngineState.Paused)
        {
            return ResumeResult.Blocked($"Cannot resume from state {State}.");
        }

        if (_plan is null || _expectedState is null)
        {
            return ResumeResult.Blocked("No active execution plan to resume.");
        }

        var liveState = _driver.CaptureLiveState();
        var driftError = DetectStateDrift(_expectedState, liveState);
        if (driftError is not null)
        {
            LastDiagnosticMessage = $"State drift detected while paused: {driftError} Re-sync and re-reconcile before continuing.";
            return ResumeResult.Drift(LastDiagnosticMessage);
        }

        _pauseRequested = false;
        LastDiagnosticMessage = null;
        State = ExecutionEngineState.Running;
        IsWaitingForUserInput = Mode == ExecutionMode.Guided;
        return ResumeResult.Ok();
    }

    public void Abort(string? reason = null)
    {
        EnsureNotInFlight();
        _pauseRequested = false;
        IsWaitingForUserInput = false;
        LastDiagnosticMessage = reason ?? "Execution aborted.";
        State = ExecutionEngineState.Aborted;
    }

    private async Task<ExecutionStepResult> ExecuteSingleAtomicStepAsync(
        bool enforceUiPrecondition,
        CancellationToken cancellationToken)
    {
        var plan = _plan!;
        var expectedState = _expectedState!;
        var stepIndex = CurrentStepIndex;
        var action = plan.Steps[stepIndex];
        var liveBefore = _driver.CaptureLiveState();

        // Runtime unique-item guard: if this transfer targets an item already left untouched,
        // or if the live destination / PlayerInventory already contains a conflicting unique item,
        // leave the item untouched and advance cleanly without blocking execution.
        if (TryGetTransferEndpoints(action, out var sourceContainer, out var destContainer))
        {
            if (!string.IsNullOrWhiteSpace(action.ItemInstanceId) &&
                _untouchedInstanceIds.Contains(action.ItemInstanceId))
            {
                LastDiagnosticMessage = $"Step {stepIndex} ({action.Type}) skipped: unique item '{action.ItemKey}' was previously left untouched.";
                CurrentStepIndex = stepIndex + 1;
                return new ExecutionStepResult(false, true, action, stepIndex, LastDiagnosticMessage);
            }

            if (action.IsUnique)
            {
                var liveVirtual = new VirtualState(liveBefore);
                var uniqueKey = action.UniqueKey ?? action.ItemKey!;
                if (liveVirtual.HasUniqueItemInDomain(destContainer, uniqueKey, action.ItemId, excludeInstanceId: action.ItemInstanceId))
                {
                    if (!string.IsNullOrWhiteSpace(action.ItemInstanceId))
                    {
                        _untouchedInstanceIds.Add(action.ItemInstanceId);
                    }

                    var blockingLoc = (destContainer.Type == ContainerType.PlayerInventory &&
                                       action.ItemId != 0 &&
                                       liveVirtual.ReadOnlyPlayerUniqueIds.Contains(action.ItemId))
                        ? liveVirtual.GetReadOnlyUniqueLocation(action.ItemId)
                        : destContainer.GetUniquenessDomain();

                    var itemName = action.ItemName ?? action.ItemKey ?? string.Empty;
                    var blockedMove = $"{sourceContainer} -> {destContainer}";
                    var reason = $"Unique item '{itemName}' is already present in '{blockingLoc}'; item left untouched.";
                    _runtimeUntouchedUniqueItems.Add(new UntouchedUniqueItemRecord(
                        sourceContainer,
                        action.FromSlot ?? new SlotRef(sourceContainer, 0),
                        action.ItemId,
                        itemName,
                        action.ItemKey ?? string.Empty,
                        uniqueKey,
                        destContainer,
                        blockingLoc,
                        blockedMove,
                        reason));
                    LastDiagnosticMessage = reason;
                    CurrentStepIndex = stepIndex + 1;
                    return new ExecutionStepResult(false, true, action, stepIndex, reason);
                }
            }
        }

        if (enforceUiPrecondition)
        {
            var uiError = ValidateUiContextPrecondition(action, _driver.GetCurrentUIContext());
            if (uiError is not null)
            {
                PauseWithDiagnostic($"Step {stepIndex} ({action.Type}) precondition failed: {uiError}");
                return new ExecutionStepResult(false, false, action, stepIndex, LastDiagnosticMessage);
            }
        }

        _actionInFlight = true;
        ActionExecutionResult execResult;
        try
        {
            execResult = await _driver.ExecuteActionAsync(action, cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            _actionInFlight = false;
            PauseWithDiagnostic($"Step {stepIndex} ({action.Type}) was cancelled.");
            return new ExecutionStepResult(true, false, action, stepIndex, LastDiagnosticMessage);
        }
        catch (Exception ex)
        {
            _actionInFlight = false;
            PauseWithDiagnostic($"Step {stepIndex} ({action.Type}) threw exception: {ex.Message}");
            return new ExecutionStepResult(true, false, action, stepIndex, LastDiagnosticMessage);
        }
        finally
        {
            _actionInFlight = false;
        }

        if (!execResult.Succeeded)
        {
            var kind = execResult.TimedOut ? "timed out" : "failed";
            PauseWithDiagnostic($"Step {stepIndex} ({action.Type}) {kind}: {execResult.ErrorMessage}");
            return new ExecutionStepResult(true, false, action, stepIndex, LastDiagnosticMessage);
        }

        // Verify live game state postcondition relative to liveBefore for this single atomic action
        var expectedLiveAfter = new VirtualState(liveBefore);
        expectedLiveAfter.ApplyAction(action);

        var liveAfter = _driver.CaptureLiveState();
        var postconditionError = VerifyPostcondition(action, expectedLiveAfter, liveAfter);
        if (postconditionError is not null)
        {
            PauseWithDiagnostic($"Step {stepIndex} ({action.Type}) postcondition mismatch: {postconditionError}");
            return new ExecutionStepResult(true, false, action, stepIndex, LastDiagnosticMessage);
        }

        // Commit step advancement
        var nextExpected = new VirtualState(expectedState.ToSnapshot(plan.FrozenInitialState.Timestamp));
        nextExpected.ApplyAction(action);
        _expectedState = nextExpected;
        CurrentStepIndex = stepIndex + 1;

        return new ExecutionStepResult(true, true, action, stepIndex);
    }

    private void PauseWithDiagnostic(string message)
    {
        LastDiagnosticMessage = message;
        IsWaitingForUserInput = false;
        _pauseRequested = false;
        State = ExecutionEngineState.Paused;
    }

    private void EnsureNotInFlight()
    {
        if (_actionInFlight)
        {
            throw new InvalidOperationException("Cannot perform state transition while an atomic action is in flight.");
        }
    }

    private static bool TryGetTransferEndpoints(
        AtomicAction action,
        out ContainerId source,
        out ContainerId destination)
    {
        switch (action.Type)
        {
            case AtomicActionType.DepositToRetainer:
                source = ContainerId.PlayerInventory;
                destination = ContainerId.ForRetainer(action.RetainerId!);
                return true;

            case AtomicActionType.RetrieveFromRetainer:
                source = ContainerId.ForRetainer(action.RetainerId!);
                destination = ContainerId.PlayerInventory;
                return true;

            case AtomicActionType.MoveInventoryToSaddlebag:
                source = ContainerId.PlayerInventory;
                destination = new ContainerId(action.TabId!.Value);
                return true;

            case AtomicActionType.RetrieveFromSaddlebag:
                source = new ContainerId(action.TabId!.Value);
                destination = ContainerId.PlayerInventory;
                return true;

            default:
                source = default;
                destination = default;
                return false;
        }
    }

    private static string? ValidateUiContextPrecondition(AtomicAction action, UIContext liveUi)
    {
        return action.Type switch
        {
            AtomicActionType.DepositToRetainer or AtomicActionType.RetrieveFromRetainer =>
                liveUi.Type == UIContextType.RetainerOpen &&
                string.Equals(liveUi.RetainerId, action.RetainerId, StringComparison.Ordinal)
                    ? null
                    : $"Expected retainer '{action.RetainerId}' to be open, but live UI is {liveUi}.",

            AtomicActionType.MoveInventoryToSaddlebag or AtomicActionType.RetrieveFromSaddlebag =>
                liveUi.Type == UIContextType.SaddlebagOpen &&
                liveUi.SaddlebagTab == action.TabId
                    ? null
                    : $"Expected saddlebag tab '{action.TabId}' to be open, but live UI is {liveUi}.",

            _ => null,
        };
    }

    private static string? VerifyPostcondition(
        AtomicAction action,
        VirtualState expectedAfter,
        WorldStateSnapshot liveAfter)
    {
        ContainerId[] containersToVerify = action.Type switch
        {
            AtomicActionType.DepositToRetainer or AtomicActionType.RetrieveFromRetainer =>
                [ContainerId.PlayerInventory, ContainerId.ForRetainer(action.RetainerId!)],

            AtomicActionType.MoveInventoryToSaddlebag or AtomicActionType.RetrieveFromSaddlebag =>
                [ContainerId.PlayerInventory, new ContainerId(action.TabId!.Value)],

            _ => [],
        };

        foreach (var containerId in containersToVerify)
        {
            var err = CompareContainer(expectedAfter.Get(containerId), liveAfter, containerId);
            if (err is not null)
            {
                return err;
            }
        }

        return null;
    }

    private static string? DetectStateDrift(VirtualState expected, WorldStateSnapshot live)
    {
        foreach (var (containerId, expectedContainer) in expected.Containers.OrderBy(kv => kv.Key))
        {
            var err = CompareContainer(expectedContainer, live, containerId);
            if (err is not null)
            {
                return err;
            }
        }

        return null;
    }

    private static string? CompareContainer(
        VirtualContainer expectedContainer,
        WorldStateSnapshot liveSnapshot,
        ContainerId containerId)
    {
        if (!liveSnapshot.TryGet(containerId, out var liveContainer))
        {
            return $"Container {containerId} is missing from live state.";
        }

        if (expectedContainer.UsedSlots() != liveContainer.UsedSlots())
        {
            return $"Container {containerId} slot count mismatch: expected {expectedContainer.UsedSlots()}, live {liveContainer.UsedSlots()}.";
        }

        var expectedCounts = GroupItemQuantities(expectedContainer.Items);
        var liveCounts = GroupItemQuantities(liveContainer.Items);

        if (expectedCounts.Count != liveCounts.Count)
        {
            return $"Container {containerId} item set mismatch.";
        }

        foreach (var (itemKey, expectedQty) in expectedCounts)
        {
            if (!liveCounts.TryGetValue(itemKey, out var liveQty) || liveQty != expectedQty)
            {
                return $"Container {containerId} item '{itemKey}' quantity mismatch: expected {expectedQty}, live {liveQty}.";
            }
        }

        return null;
    }

    private static Dictionary<string, int> GroupItemQuantities(IEnumerable<ItemInstance> items)
    {
        var dict = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var item in items)
        {
            dict[item.ItemKey] = dict.GetValueOrDefault(item.ItemKey) + item.Quantity;
        }

        return dict;
    }
}
