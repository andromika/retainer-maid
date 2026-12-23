namespace RetainerMaid.Core.Inventory;

/// <summary>
/// Represents a single observed inventory slot entry with full instance attributes.
/// </summary>
public sealed class ItemStack
{
    public required string ContainerId { get; init; }
    public required string SubContainerKey { get; init; }
    public required int SlotIndex { get; init; }
    public required uint ItemId { get; init; }
    public required int Quantity { get; init; }
    public bool IsHq { get; init; }
    public ushort SpiritbondOrCollectability { get; init; }
    public ushort Condition { get; init; }
    public ushort[] MateriaIds { get; init; } = [];
    public byte[] MateriaGrades { get; init; } = [];
    public byte[] StainIds { get; init; } = [];
    public uint GlamourId { get; init; }
    public ulong CrafterContentId { get; init; }
    public ItemFlags Flags { get; init; }
    public DateTimeOffset CapturedAtUtc { get; init; }
    public string IdentityKey { get; init; } = string.Empty;
}

/// <summary>
/// Metadata describing a discovered storage container and its current accessibility.
/// </summary>
public sealed class ContainerDescriptor
{
    public required string ContainerId { get; init; }
    public required string DisplayName { get; init; }
    public required ContainerType Type { get; init; }
    public required int Capacity { get; init; }
    public required ContainerAccess Access { get; init; }
    public required ContainerCapabilities Capabilities { get; init; }
    public required bool IsAvailable { get; init; }
    public required bool CanReadLive { get; init; }
    public ulong? RetainerId { get; init; }
    public int? RetainerOrder { get; init; }
    public bool? IsPaidRetainer { get; init; }
}

/// <summary>
/// Persisted or live-captured snapshot of a single container.
/// </summary>
public sealed class ContainerSnapshot
{
    public required string ContainerId { get; init; }
    public required string DisplayName { get; init; }
    public required ContainerType Type { get; init; }
    public required int Capacity { get; init; }
    public required bool IsAvailable { get; init; }
    public required ContainerAccess Access { get; init; }
    public required ContainerCapabilities Capabilities { get; init; }
    public ulong? RetainerId { get; init; }
    public int? RetainerOrder { get; init; }
    public bool? IsPaidRetainer { get; init; }
    public DateTimeOffset? CapturedAtUtc { get; init; }
    public bool IsLiveCapture { get; init; }
    public IReadOnlyList<ItemStack> Items { get; init; } = [];
}
