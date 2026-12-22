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

    /// <summary>
    /// Returns the FFXIV uniqueness domain key for this container.
    /// Standard Saddlebag tabs 1 &amp; 2 share one uniqueness domain;
    /// Premium Saddlebag tabs 1 &amp; 2 share one uniqueness domain;
    /// PlayerInventory and each Retainer have their own domains.
    /// </summary>
    public string GetUniquenessDomain() => Type switch
    {
        ContainerType.PlayerInventory => "PlayerInventory",
        ContainerType.SaddlebagStandardTab1 or ContainerType.SaddlebagStandardTab2 => "SaddlebagStandard",
        ContainerType.SaddlebagPremiumTab1 or ContainerType.SaddlebagPremiumTab2 => "SaddlebagPremium",
        ContainerType.Retainer => $"Retainer:{RetainerId}",
        _ => ToString(),
    };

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
    public uint ItemId { get; }
    public string ItemName { get; }
    public string ItemKey { get; }
    public int Quantity { get; }
    public SlotRef SourceSlot { get; }
    public bool IsLocked { get; }
    public bool IsUnique { get; }
    public string UniqueKey { get; }

    public ItemInstance(
        string itemKey,
        int quantity,
        SlotRef sourceSlot,
        bool isLocked = false,
        string? instanceId = null,
        bool isUnique = false,
        string? uniqueKey = null,
        uint itemId = 0,
        string? itemName = null)
    {
        if (string.IsNullOrWhiteSpace(itemKey))
        {
            throw new ArgumentException("ItemKey must be non-empty.", nameof(itemKey));
        }

        if (quantity <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(quantity), "Quantity must be positive.");
        }

        ItemId = itemId;
        ItemName = string.IsNullOrWhiteSpace(itemName) ? itemKey : itemName;
        ItemKey = itemKey;
        Quantity = quantity;
        SourceSlot = sourceSlot;
        IsLocked = isLocked;
        IsUnique = isUnique;
        UniqueKey = !string.IsNullOrWhiteSpace(uniqueKey)
            ? uniqueKey
            : (itemId != 0 ? $"id:{itemId}" : itemKey);
        InstanceId = string.IsNullOrWhiteSpace(instanceId)
            ? $"{sourceSlot}:{itemKey}:{quantity}"
            : instanceId;
    }

    public bool MatchesUniqueIdentity(ItemInstance other)
    {
        if (!IsUnique || !other.IsUnique)
        {
            return false;
        }

        if (ItemId != 0 && other.ItemId != 0)
        {
            return ItemId == other.ItemId;
        }

        return string.Equals(UniqueKey, other.UniqueKey, StringComparison.Ordinal);
    }

    public ItemInstance WithLocked(bool isLocked) =>
        new(ItemKey, Quantity, SourceSlot, isLocked, InstanceId, IsUnique, UniqueKey, ItemId, ItemName);

    public ItemInstance WithQuantity(int quantity, string? instanceId = null) =>
        new(ItemKey, quantity, SourceSlot, IsLocked, instanceId ?? InstanceId, IsUnique, UniqueKey, ItemId, ItemName);

    public ItemInstance WithSlot(SlotRef newSlot) =>
        new(ItemKey, Quantity, newSlot, IsLocked, InstanceId, IsUnique, UniqueKey, ItemId, ItemName);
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
/// Also captures read-only player-side Unique item IDs (Equipped Gear + Armoury Chest)
/// and their human-readable locations for actionable diagnostics.
/// </summary>
public sealed class WorldStateSnapshot
{
    public DateTimeOffset Timestamp { get; }
    public IReadOnlyDictionary<ContainerId, ContainerState> Containers { get; }
    public IReadOnlySet<uint> ReadOnlyPlayerUniqueIds { get; }
    public IReadOnlyDictionary<uint, string> ReadOnlyPlayerUniqueLocations { get; }

    public WorldStateSnapshot(
        DateTimeOffset timestamp,
        IEnumerable<ContainerState> containers,
        IEnumerable<uint>? readOnlyPlayerUniqueIds = null,
        IReadOnlyDictionary<uint, string>? readOnlyPlayerUniqueLocations = null)
    {
        Timestamp = timestamp;
        var dict = new Dictionary<ContainerId, ContainerState>();
        foreach (var container in containers ?? throw new ArgumentNullException(nameof(containers)))
        {
            dict[container.Id] = container.DeepClone();
        }

        Containers = new ReadOnlyDictionary<ContainerId, ContainerState>(dict);

        var uniqueIds = new HashSet<uint>(readOnlyPlayerUniqueIds ?? []);
        var locations = new Dictionary<uint, string>();
        if (readOnlyPlayerUniqueLocations is not null)
        {
            foreach (var (id, loc) in readOnlyPlayerUniqueLocations)
            {
                uniqueIds.Add(id);
                locations[id] = loc;
            }
        }

        ReadOnlyPlayerUniqueIds = uniqueIds;
        ReadOnlyPlayerUniqueLocations = new ReadOnlyDictionary<uint, string>(locations);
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
        new(
            Timestamp,
            Containers.Values.Select(c => c.DeepClone()),
            ReadOnlyPlayerUniqueIds,
            ReadOnlyPlayerUniqueLocations);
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
