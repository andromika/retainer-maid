using System.Collections.ObjectModel;

namespace RetainerMaid.Core.ExecutionPlanner;

public enum ContainerType
{
    PlayerInventory = 0,
    SaddlebagStandardTab1 = 1,
    SaddlebagStandardTab2 = 2,
    SaddlebagPremiumTab1 = 3,
    SaddlebagPremiumTab2 = 4,
    Retainer = 5,
}

public readonly record struct ContainerId : IComparable<ContainerId>
{
    public ContainerType Type { get; }
    public string? RetainerId { get; }

    public ContainerId(ContainerType type, string? retainerId = null)
    {
        if (type == ContainerType.Retainer)
        {
            if (string.IsNullOrWhiteSpace(retainerId))
            {
                throw new ArgumentException("RetainerId must be non-null and non-whitespace when Type is Retainer.", nameof(retainerId));
            }
        }
        else if (retainerId is not null)
        {
            throw new ArgumentException("RetainerId must be null when Type is not Retainer.", nameof(retainerId));
        }

        Type = type;
        RetainerId = retainerId;
    }

    public static ContainerId PlayerInventory => new(ContainerType.PlayerInventory);
    public static ContainerId SaddlebagStandardTab1 => new(ContainerType.SaddlebagStandardTab1);
    public static ContainerId SaddlebagStandardTab2 => new(ContainerType.SaddlebagStandardTab2);
    public static ContainerId SaddlebagPremiumTab1 => new(ContainerType.SaddlebagPremiumTab1);
    public static ContainerId SaddlebagPremiumTab2 => new(ContainerType.SaddlebagPremiumTab2);

    public static ContainerId ForRetainer(string retainerId) => new(ContainerType.Retainer, retainerId);

    public bool IsSaddlebag => IsSaddlebagType(Type);

    public static bool IsSaddlebagType(ContainerType type) => type is
        ContainerType.SaddlebagStandardTab1 or
        ContainerType.SaddlebagStandardTab2 or
        ContainerType.SaddlebagPremiumTab1 or
        ContainerType.SaddlebagPremiumTab2;

    public static bool IsPremiumSaddlebagType(ContainerType type) => type is
        ContainerType.SaddlebagPremiumTab1 or
        ContainerType.SaddlebagPremiumTab2;

    public int CompareTo(ContainerId other)
    {
        var typeCmp = Type.CompareTo(other.Type);
        if (typeCmp != 0)
        {
            return typeCmp;
        }

        return string.Compare(RetainerId, other.RetainerId, StringComparison.Ordinal);
    }

    public override string ToString() =>
        Type == ContainerType.Retainer ? $"Retainer:{RetainerId}" : Type.ToString();
}

public readonly record struct SlotRef(ContainerId Container, int SlotIndex) : IComparable<SlotRef>
{
    public int CompareTo(SlotRef other)
    {
        var containerCmp = Container.CompareTo(other.Container);
        return containerCmp != 0 ? containerCmp : SlotIndex.CompareTo(other.SlotIndex);
    }

    public override string ToString() => $"{Container}[{SlotIndex}]";
}

public sealed record ItemInstance
{
    public string InstanceId { get; }
    public string ItemKey { get; }
    public int Quantity { get; }
    public SlotRef SourceSlot { get; }
    public bool IsLocked { get; }

    public ItemInstance(
        string itemKey,
        int quantity,
        SlotRef sourceSlot,
        bool isLocked = false,
        string? instanceId = null)
    {
        if (string.IsNullOrWhiteSpace(itemKey))
        {
            throw new ArgumentException("ItemKey must be non-empty.", nameof(itemKey));
        }

        if (quantity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be positive.");
        }

        ItemKey = itemKey;
        Quantity = quantity;
        SourceSlot = sourceSlot;
        IsLocked = isLocked;
        InstanceId = string.IsNullOrWhiteSpace(instanceId)
            ? $"{sourceSlot}:{itemKey}:{quantity}"
            : instanceId;
    }

    public ItemInstance WithLocked(bool isLocked) =>
        new(ItemKey, Quantity, SourceSlot, isLocked, InstanceId);

    public ItemInstance WithQuantity(int quantity, string? instanceId = null) =>
        new(ItemKey, quantity, SourceSlot, IsLocked, instanceId ?? InstanceId);

    public ItemInstance WithSlot(SlotRef newSlot) =>
        new(ItemKey, Quantity, newSlot, IsLocked, InstanceId);
}

public sealed class ContainerState
{
    public ContainerId Id { get; }
    public int TotalCapacity { get; }
    public IReadOnlyList<ItemInstance> Items { get; }

    public ContainerState(ContainerId id, int totalCapacity, IEnumerable<ItemInstance> items)
    {
        if (totalCapacity < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(totalCapacity), "TotalCapacity cannot be negative.");
        }

        Id = id;
        TotalCapacity = totalCapacity;
        var list = items?.Select(i => i with { }).ToList()
            ?? throw new ArgumentNullException(nameof(items));
        if (list.Count > totalCapacity)
        {
            throw new ArgumentException($"Container {id} has {list.Count} items, exceeding capacity {totalCapacity}.", nameof(items));
        }

        Items = new ReadOnlyCollection<ItemInstance>(list);
    }

    public int UsedSlots() => Items.Count;

    public int FreeSlots() => TotalCapacity - Items.Count;

    public double CapacityRatio() => TotalCapacity == 0 ? 1.0 : (double)UsedSlots() / TotalCapacity;

    public ContainerState DeepClone() => new(Id, TotalCapacity, Items.Select(i => i with { }));
}

/// <summary>
/// Immutable snapshot of all relevant containers once frozen.
/// </summary>
public sealed class WorldStateSnapshot
{
    public DateTimeOffset Timestamp { get; }
    public IReadOnlyDictionary<ContainerId, ContainerState> Containers { get; }

    public WorldStateSnapshot(DateTimeOffset timestamp, IEnumerable<ContainerState> containers)
    {
        Timestamp = timestamp;
        var dict = new Dictionary<ContainerId, ContainerState>();
        foreach (var container in containers ?? throw new ArgumentNullException(nameof(containers)))
        {
            dict[container.Id] = container.DeepClone();
        }

        Containers = new ReadOnlyDictionary<ContainerId, ContainerState>(dict);
    }

    public bool HasPremiumSaddlebag =>
        Containers.ContainsKey(ContainerId.SaddlebagPremiumTab1) ||
        Containers.ContainsKey(ContainerId.SaddlebagPremiumTab2);

    public ContainerState Get(ContainerId id) =>
        Containers.TryGetValue(id, out var state)
            ? state
            : throw new KeyNotFoundException($"Container {id} not found in WorldStateSnapshot.");

    public bool TryGet(ContainerId id, out ContainerState state) =>
        Containers.TryGetValue(id, out state!);

    public WorldStateSnapshot DeepClone() =>
        new(Timestamp, Containers.Values.Select(c => c.DeepClone()));
}

public sealed record TargetAssignment
{
    public string ItemKey { get; }
    public int Quantity { get; }
    public ContainerId Destination { get; }

    public TargetAssignment(string itemKey, int quantity, ContainerId destination)
    {
        if (string.IsNullOrWhiteSpace(itemKey))
        {
            throw new ArgumentException("ItemKey must be non-empty.", nameof(itemKey));
        }

        if (quantity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be positive.");
        }

        ItemKey = itemKey;
        Quantity = quantity;
        Destination = destination;
    }
}

public sealed class TargetPlan
{
    public IReadOnlyList<TargetAssignment> Assignments { get; }

    public TargetPlan(IEnumerable<TargetAssignment> assignments)
    {
        var list = assignments?.Select(a => a with { }).ToList()
            ?? throw new ArgumentNullException(nameof(assignments));
        Assignments = new ReadOnlyCollection<TargetAssignment>(list);
    }

    public TargetPlan DeepClone() => new(Assignments.Select(a => a with { }));
}
