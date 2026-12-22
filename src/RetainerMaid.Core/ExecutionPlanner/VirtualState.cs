using System.Security.Cryptography;
using System.Text;

namespace RetainerMaid.Core.ExecutionPlanner;

public sealed class VirtualContainer
{
    public ContainerId Id { get; }
    public int TotalCapacity { get; }
    public List<ItemInstance> Items { get; }

    public VirtualContainer(ContainerId id, int totalCapacity, IEnumerable<ItemInstance> items)
    {
        Id = id;
        TotalCapacity = totalCapacity;
        Items = items.Select(i => i with { }).ToList();
    }

    public int UsedSlots() => Items.Count;

    public int FreeSlots() => TotalCapacity - Items.Count;

    public double CapacityRatio() => TotalCapacity == 0 ? 1.0 : (double)UsedSlots() / TotalCapacity;

    public int NextFreeSlotIndex()
    {
        var used = new HashSet<int>(Items.Select(i => i.SourceSlot.SlotIndex));
        for (var slot = 0; slot < TotalCapacity; slot++)
        {
            if (!used.Contains(slot))
            {
                return slot;
            }
        }

        throw new InvalidOperationException($"Container {Id} has no free slots.");
    }

    public ContainerState ToImmutable() => new(Id, TotalCapacity, Items);
}

/// <summary>
/// Mutable virtual world state used exclusively inside the solver and
/// for deterministic replay during Pause/Resume drift verification.
/// </summary>
public sealed class VirtualState
{
    private readonly Dictionary<ContainerId, VirtualContainer> _containers;

    public VirtualState(WorldStateSnapshot frozenSnapshot)
    {
        ArgumentNullException.ThrowIfNull(frozenSnapshot);
        _containers = new Dictionary<ContainerId, VirtualContainer>();
        foreach (var (id, container) in frozenSnapshot.Containers)
        {
            _containers[id] = new VirtualContainer(id, container.TotalCapacity, container.Items);
        }
    }

    public IReadOnlyDictionary<ContainerId, VirtualContainer> Containers => _containers;

    public VirtualContainer PlayerInventory => Get(ContainerId.PlayerInventory);

    public VirtualContainer Get(ContainerId id) =>
        _containers.TryGetValue(id, out var container)
            ? container
            : throw new KeyNotFoundException($"Container {id} not found in VirtualState.");

    public bool TryGet(ContainerId id, out VirtualContainer container) =>
        _containers.TryGetValue(id, out container!);

    public ItemInstance Transfer(ContainerId from, ContainerId to, string instanceId)
    {
        var source = Get(from);
        var destination = Get(to);

        var idx = source.Items.FindIndex(i => string.Equals(i.InstanceId, instanceId, StringComparison.Ordinal));
        if (idx < 0)
        {
            throw new InvalidOperationException($"Item instance '{instanceId}' not found in {from}.");
        }

        var item = source.Items[idx];
        if (item.IsLocked)
        {
            throw new InvalidOperationException($"Invariant violation: attempted to move locked item '{item.ItemKey}' ({item.InstanceId}).");
        }

        if (destination.FreeSlots() < 1)
        {
            throw new InvalidOperationException($"Invariant violation: destination {to} has 0 free slots.");
        }

        source.Items.RemoveAt(idx);
        var newSlot = new SlotRef(to, destination.NextFreeSlotIndex());
        var moved = item.WithSlot(newSlot);
        destination.Items.Add(moved);
        return moved;
    }

    public void ApplyAction(AtomicAction action)
    {
        ArgumentNullException.ThrowIfNull(action);

        switch (action.Type)
        {
            case AtomicActionType.DepositToRetainer:
                TransferByAction(ContainerId.PlayerInventory, ContainerId.ForRetainer(action.RetainerId!), action);
                break;

            case AtomicActionType.RetrieveFromRetainer:
                TransferByAction(ContainerId.ForRetainer(action.RetainerId!), ContainerId.PlayerInventory, action);
                break;

            case AtomicActionType.MoveInventoryToSaddlebag:
                TransferByAction(ContainerId.PlayerInventory, new ContainerId(action.TabId!.Value), action);
                break;

            case AtomicActionType.RetrieveFromSaddlebag:
                TransferByAction(new ContainerId(action.TabId!.Value), ContainerId.PlayerInventory, action);
                break;

            case AtomicActionType.OpenRetainerBell:
            case AtomicActionType.CloseRetainerBell:
            case AtomicActionType.SelectRetainer:
            case AtomicActionType.CloseRetainer:
            case AtomicActionType.OpenSaddlebag:
            case AtomicActionType.CloseSaddlebag:
            case AtomicActionType.DiversionNotice:
                break;

            default:
                throw new ArgumentOutOfRangeException(nameof(action), $"Unknown action type: {action.Type}");
        }
    }

    public WorldStateSnapshot ToSnapshot(DateTimeOffset timestamp) =>
        new(timestamp, _containers.Values.Select(c => c.ToImmutable()));

    public string ComputeCanonicalStateHash()
    {
        var sb = new StringBuilder();
        foreach (var (id, container) in _containers.OrderBy(kv => kv.Key))
        {
            sb.Append(id).Append('|');
            foreach (var item in container.Items
                .OrderBy(i => i.InstanceId, StringComparer.Ordinal)
                .ThenBy(i => i.ItemKey, StringComparer.Ordinal))
            {
                sb.Append(item.InstanceId)
                  .Append(':')
                  .Append(item.ItemKey)
                  .Append(':')
                  .Append(item.Quantity)
                  .Append(':')
                  .Append(item.IsLocked ? 'L' : 'U')
                  .Append(';');
            }

            sb.Append('\n');
        }

        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexString(bytes);
    }

    private void TransferByAction(ContainerId from, ContainerId to, AtomicAction action)
    {
        if (!string.IsNullOrWhiteSpace(action.ItemInstanceId))
        {
            Transfer(from, to, action.ItemInstanceId);
            return;
        }

        var source = Get(from);
        var match = source.Items.FirstOrDefault(i =>
            !i.IsLocked &&
            string.Equals(i.ItemKey, action.ItemKey, StringComparison.Ordinal) &&
            i.Quantity == action.Quantity &&
            (action.FromSlot is null || i.SourceSlot == action.FromSlot.Value));

        if (match is null)
        {
            throw new InvalidOperationException($"Could not locate item '{action.ItemKey}' in {from} for action {action.Type}.");
        }

        Transfer(from, to, match.InstanceId);
    }
}
