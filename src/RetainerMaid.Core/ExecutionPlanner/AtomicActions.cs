using System.Collections.ObjectModel;

namespace RetainerMaid.Core.ExecutionPlanner;

public enum AtomicActionType
{
    OpenRetainerBell = 0,
    CloseRetainerBell = 1,
    SelectRetainer = 2,
    CloseRetainer = 3,
    DepositToRetainer = 4,
    RetrieveFromRetainer = 5,
    OpenSaddlebag = 6,
    CloseSaddlebag = 7,
    MoveInventoryToSaddlebag = 8,
    RetrieveFromSaddlebag = 9,
    DiversionNotice = 10,
}

public enum DiversionReason
{
    None = 0,
    BufferDump80Percent = 1,
    FullInventoryNoDropAtNext = 2,
}

public sealed record AtomicAction
{
    public AtomicActionType Type { get; init; }
    public string? RetainerId { get; init; }
    public ContainerType? TabId { get; init; }
    public string? ItemKey { get; init; }
    public string? ItemInstanceId { get; init; }
    public int Quantity { get; init; }
    public SlotRef? FromSlot { get; init; }
    public DiversionReason Reason { get; init; }
    public string Description { get; init; } = string.Empty;

    public static AtomicAction OpenRetainerBell() => new()
    {
        Type = AtomicActionType.OpenRetainerBell,
        Description = "Open Retainer Summoning Bell",
    };

    public static AtomicAction CloseRetainerBell() => new()
    {
        Type = AtomicActionType.CloseRetainerBell,
        Description = "Close Retainer Summoning Bell",
    };

    public static AtomicAction SelectRetainer(string retainerId) => new()
    {
        Type = AtomicActionType.SelectRetainer,
        RetainerId = retainerId,
        Description = $"Open retainer '{retainerId}'",
    };

    public static AtomicAction CloseRetainer(string retainerId) => new()
    {
        Type = AtomicActionType.CloseRetainer,
        RetainerId = retainerId,
        Description = $"Close retainer '{retainerId}'",
    };

    public static AtomicAction DepositToRetainer(
        string itemKey,
        string itemInstanceId,
        int quantity,
        SlotRef fromSlot,
        string toRetainerId) => new()
        {
            Type = AtomicActionType.DepositToRetainer,
            ItemKey = itemKey,
            ItemInstanceId = itemInstanceId,
            Quantity = quantity,
            FromSlot = fromSlot,
            RetainerId = toRetainerId,
            Description = $"Deposit {quantity}x {itemKey} from {fromSlot} to retainer '{toRetainerId}'",
        };

    public static AtomicAction RetrieveFromRetainer(
        string itemKey,
        string itemInstanceId,
        int quantity,
        string fromRetainerId,
        SlotRef fromSlot) => new()
        {
            Type = AtomicActionType.RetrieveFromRetainer,
            ItemKey = itemKey,
            ItemInstanceId = itemInstanceId,
            Quantity = quantity,
            RetainerId = fromRetainerId,
            FromSlot = fromSlot,
            Description = $"Retrieve {quantity}x {itemKey} from retainer '{fromRetainerId}' ({fromSlot})",
        };

    public static AtomicAction OpenSaddlebag(ContainerType tabId)
    {
        if (!ContainerId.IsSaddlebagType(tabId))
        {
            throw new ArgumentException($"ContainerType {tabId} is not a saddlebag tab.", nameof(tabId));
        }

        return new()
        {
            Type = AtomicActionType.OpenSaddlebag,
            TabId = tabId,
            Description = $"Open saddlebag tab '{tabId}'",
        };
    }

    public static AtomicAction CloseSaddlebag() => new()
    {
        Type = AtomicActionType.CloseSaddlebag,
        Description = "Close saddlebag UI",
    };

    public static AtomicAction MoveInventoryToSaddlebag(
        string itemKey,
        string itemInstanceId,
        int quantity,
        SlotRef fromSlot,
        ContainerType toTabId)
    {
        if (!ContainerId.IsSaddlebagType(toTabId))
        {
            throw new ArgumentException($"ContainerType {toTabId} is not a saddlebag tab.", nameof(toTabId));
        }

        return new()
        {
            Type = AtomicActionType.MoveInventoryToSaddlebag,
            ItemKey = itemKey,
            ItemInstanceId = itemInstanceId,
            Quantity = quantity,
            FromSlot = fromSlot,
            TabId = toTabId,
            Description = $"Move {quantity}x {itemKey} from {fromSlot} to {toTabId}",
        };
    }

    public static AtomicAction RetrieveFromSaddlebag(
        string itemKey,
        string itemInstanceId,
        int quantity,
        ContainerType fromTabId,
        SlotRef fromSlot)
    {
        if (!ContainerId.IsSaddlebagType(fromTabId))
        {
            throw new ArgumentException($"ContainerType {fromTabId} is not a saddlebag tab.", nameof(fromTabId));
        }

        return new()
        {
            Type = AtomicActionType.RetrieveFromSaddlebag,
            ItemKey = itemKey,
            ItemInstanceId = itemInstanceId,
            Quantity = quantity,
            TabId = fromTabId,
            FromSlot = fromSlot,
            Description = $"Retrieve {quantity}x {itemKey} from {fromTabId} ({fromSlot})",
        };
    }

    public static AtomicAction DiversionNotice(DiversionReason reason, string targetRetainerId) => new()
    {
        Type = AtomicActionType.DiversionNotice,
        Reason = reason,
        RetainerId = targetRetainerId,
        Description = $"Diversion ({reason}) -> retainer '{targetRetainerId}'",
    };
}

public sealed class ExecutionPlan
{
    public IReadOnlyList<AtomicAction> Steps { get; }
    public WorldStateSnapshot FrozenInitialState { get; }
    public TargetPlan FrozenTargetPlan { get; }
    public IReadOnlyList<string> RetainerOrder { get; }

    public ExecutionPlan(
        IEnumerable<AtomicAction> steps,
        WorldStateSnapshot frozenInitialState,
        TargetPlan frozenTargetPlan,
        IEnumerable<string> retainerOrder)
    {
        Steps = new ReadOnlyCollection<AtomicAction>((steps ?? throw new ArgumentNullException(nameof(steps))).ToList());
        FrozenInitialState = (frozenInitialState ?? throw new ArgumentNullException(nameof(frozenInitialState))).DeepClone();
        FrozenTargetPlan = (frozenTargetPlan ?? throw new ArgumentNullException(nameof(frozenTargetPlan))).DeepClone();
        RetainerOrder = new ReadOnlyCollection<string>((retainerOrder ?? throw new ArgumentNullException(nameof(retainerOrder))).ToList());
    }
}

public abstract record PlannerError(string Code, string Message);

public sealed record FreshnessGateBlockedError(
    IReadOnlyList<string> MissingOrStaleSources,
    string Message)
    : PlannerError("FRESHNESS_GATE_BLOCKED", Message);

public sealed record InsufficientGlobalSpaceError(
    int NeededSlots,
    string Message)
    : PlannerError("INSUFFICIENT_GLOBAL_SPACE", Message);

public sealed record SolverDeadlockError(
    string Message,
    WorldStateSnapshot DiagnosticState)
    : PlannerError("SOLVER_DEADLOCK", Message);

public readonly struct PlannerResult<T>
{
    public bool IsSuccess { get; }
    public T? Value { get; }
    public PlannerError? Error { get; }

    private PlannerResult(bool isSuccess, T? value, PlannerError? error)
    {
        IsSuccess = isSuccess;
        Value = value;
        Error = error;
    }

    public static PlannerResult<T> Ok(T value) => new(true, value, null);
    public static PlannerResult<T> Fail(PlannerError error) => new(false, default, error);
}
