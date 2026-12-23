using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Core.Execution;

/// <summary>
/// In-memory fake inventory backend simulating FFXIV container constraints,
/// Summoning Bell single-retainer access, stack merges, and fault injection.
/// </summary>
public sealed class SimulatedInventoryBackend : IInventoryExecutionBackend
{
    private sealed class MutableContainer
    {
        public required ContainerSnapshot Template { get; init; }
        public required List<ItemStack> Items { get; init; }
    }

    private readonly ulong _characterContentId;
    private readonly string _characterName;
    private readonly string _homeWorld;
    private readonly string _dataCenter;
    private readonly Dictionary<string, MutableContainer> _containers;
    private int _executedSuccessCount;

    public ulong? ActiveRetainerId { get; private set; }
    public string? InjectFailureOnOperationId { get; set; }
    public int? FailAfterOperations { get; set; }

    public SimulatedInventoryBackend(CharacterInventoryState initialState)
    {
        ArgumentNullException.ThrowIfNull(initialState);
        _characterContentId = initialState.CharacterContentId;
        _characterName = initialState.CharacterName;
        _homeWorld = initialState.HomeWorld;
        _dataCenter = initialState.DataCenter;

        _containers = initialState.Containers.ToDictionary(
            c => c.Snapshot.ContainerId,
            c => new MutableContainer
            {
                Template = c.Snapshot,
                Items = c.Snapshot.Items.Select(CloneStack).ToList(),
            },
            StringComparer.Ordinal);
    }

    public bool IsContainerAvailable(string containerId)
        => _containers.TryGetValue(containerId, out var c) && c.Template.IsAvailable;

    public ContainerSnapshot? GetLiveContainer(string containerId)
    {
        if (!_containers.TryGetValue(containerId, out var c) || !CanAccessLive(c))
        {
            return null;
        }

        return SnapshotOf(c, DateTimeOffset.UtcNow, isLive: true);
    }

    public bool OpenRetainer(ulong retainerId)
    {
        var retainerContainer = _containers.Values.FirstOrDefault(c =>
            c.Template.Type == ContainerType.Retainer && c.Template.RetainerId == retainerId);

        if (retainerContainer is null || !retainerContainer.Template.IsAvailable)
        {
            return false;
        }

        ActiveRetainerId = retainerId;
        return true;
    }

    public void CloseRetainer()
    {
        ActiveRetainerId = null;
    }

    public ExecutionStepResult ExecuteMove(MoveOperation operation, int maxStackSize, DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(operation);

        if (string.Equals(InjectFailureOnOperationId, operation.OperationId, StringComparison.Ordinal))
        {
            return new ExecutionStepResult(false, "Simulated fault", "Aborted", $"Injected failure on {operation.OperationId}.");
        }

        if (FailAfterOperations.HasValue && _executedSuccessCount >= FailAfterOperations.Value)
        {
            return new ExecutionStepResult(false, "Simulated interruption", "Aborted", $"Simulated interruption after {_executedSuccessCount} operations.");
        }

        if (!_containers.TryGetValue(operation.SourceContainerId, out var src) || !CanAccessLive(src))
        {
            return new ExecutionStepResult(false, "", "", $"Source container '{operation.SourceContainerId}' is not accessible live.");
        }

        if (!_containers.TryGetValue(operation.DestinationContainerId, out var dst) || !CanAccessLive(dst))
        {
            return new ExecutionStepResult(false, "", "", $"Destination container '{operation.DestinationContainerId}' is not accessible live.");
        }

        var sourceIndex = FindSourceStackIndex(src, operation);
        if (sourceIndex < 0)
        {
            return new ExecutionStepResult(false, "", "", $"Expected source stack #{operation.ItemId} (qty {operation.Quantity}) not found in '{src.Template.DisplayName}'.");
        }

        var sourceStack = src.Items[sourceIndex];
        var beforeSummary = $"{src.Template.DisplayName}({src.Items.Count}/{src.Template.Capacity}) -> {dst.Template.DisplayName}({dst.Items.Count}/{dst.Template.Capacity})";

        if (operation.Kind == MoveOperationKind.ConsolidateMerge && maxStackSize > 1)
        {
            var result = ExecuteConsolidateMerge(src, sourceIndex, sourceStack, dst, maxStackSize, nowUtc, beforeSummary);
            if (result.Success)
            {
                _executedSuccessCount++;
            }
            return result;
        }

        if (dst.Items.Count >= dst.Template.Capacity)
        {
            return new ExecutionStepResult(false, beforeSummary, beforeSummary, $"Destination '{dst.Template.DisplayName}' is full ({dst.Items.Count}/{dst.Template.Capacity}).");
        }

        src.Items.RemoveAt(sourceIndex);
        var destSubKey = operation.Kind == MoveOperationKind.StageToPlayer
            ? "Staging"
            : InferSubContainerKey(dst);
        var nextSlot = AllocateNextSlot(dst, destSubKey);

        dst.Items.Add(new ItemStack
        {
            ContainerId = dst.Template.ContainerId,
            SubContainerKey = destSubKey,
            SlotIndex = nextSlot,
            ItemId = sourceStack.ItemId,
            Quantity = sourceStack.Quantity,
            IsHq = sourceStack.IsHq,
            SpiritbondOrCollectability = sourceStack.SpiritbondOrCollectability,
            Condition = sourceStack.Condition,
            MateriaIds = [.. sourceStack.MateriaIds],
            MateriaGrades = [.. sourceStack.MateriaGrades],
            StainIds = [.. sourceStack.StainIds],
            GlamourId = sourceStack.GlamourId,
            CrafterContentId = sourceStack.CrafterContentId,
            Flags = sourceStack.Flags,
            CapturedAtUtc = nowUtc,
            IdentityKey = sourceStack.IdentityKey,
        });

        _executedSuccessCount++;
        var afterSummary = $"{src.Template.DisplayName}({src.Items.Count}/{src.Template.Capacity}) -> {dst.Template.DisplayName}({dst.Items.Count}/{dst.Template.Capacity})";
        return new ExecutionStepResult(true, beforeSummary, afterSummary);
    }

    public CharacterInventoryState CaptureCurrentState(DateTimeOffset nowUtc)
    {
        var entries = _containers.Values.Select(c =>
        {
            var isLive = CanAccessLive(c);
            return new ContainerStateEntry
            {
                Snapshot = SnapshotOf(c, c.Template.CapturedAtUtc ?? nowUtc, isLive),
                Freshness = isLive ? SnapshotFreshness.Fresh : SnapshotFreshness.Cached,
            };
        }).ToList();

        return new CharacterInventoryState
        {
            CharacterContentId = _characterContentId,
            CharacterName = _characterName,
            HomeWorld = _homeWorld,
            DataCenter = _dataCenter,
            EvaluatedAtUtc = nowUtc,
            Containers = entries,
        };
    }

    public bool RemoveFirstMatchingItemForTest(string containerId, uint itemId)
    {
        if (!_containers.TryGetValue(containerId, out var c))
        {
            return false;
        }

        var idx = c.Items.FindIndex(i => i.ItemId == itemId);
        if (idx < 0)
        {
            return false;
        }

        c.Items.RemoveAt(idx);
        return true;
    }

    private ExecutionStepResult ExecuteConsolidateMerge(
        MutableContainer src,
        int sourceIndex,
        ItemStack sourceStack,
        MutableContainer dst,
        int maxStackSize,
        DateTimeOffset nowUtc,
        string beforeSummary)
    {
        // First calculate how much capacity partial matching stacks in destination can absorb
        var absorbable = 0;
        var candidateIndices = new List<int>();
        for (var i = 0; i < dst.Items.Count; i++)
        {
            if (ReferenceEquals(src, dst) && i == sourceIndex)
            {
                continue;
            }

            var target = dst.Items[i];
            if (string.Equals(target.IdentityKey, sourceStack.IdentityKey, StringComparison.Ordinal) && target.Quantity < maxStackSize)
            {
                absorbable += maxStackSize - target.Quantity;
                candidateIndices.Add(i);
            }
        }

        var remainder = Math.Max(0, sourceStack.Quantity - absorbable);
        var needsNewSlot = remainder > 0;
        var effectiveDestCountAfterRemoval = ReferenceEquals(src, dst) ? dst.Items.Count - 1 : dst.Items.Count;

        if (needsNewSlot && effectiveDestCountAfterRemoval >= dst.Template.Capacity)
        {
            return new ExecutionStepResult(false, beforeSummary, beforeSummary, $"Destination '{dst.Template.DisplayName}' lacks space for merge remainder.");
        }

        var toDistribute = sourceStack.Quantity;
        foreach (var idx in candidateIndices)
        {
            if (toDistribute <= 0)
            {
                break;
            }

            var target = dst.Items[idx];
            var add = Math.Min(toDistribute, maxStackSize - target.Quantity);
            dst.Items[idx] = CloneStackWithQty(target, target.Quantity + add, nowUtc);
            toDistribute -= add;
        }

        // Remove source stack after distribution; if same container, adjust index if needed (source wasn't in candidateIndices, so index is safe except indices > sourceIndex, none removed before)
        src.Items.RemoveAt(sourceIndex);

        if (toDistribute > 0)
        {
            var destSubKey = InferSubContainerKey(dst);
            var nextSlot = AllocateNextSlot(dst, destSubKey);
            dst.Items.Add(CloneStackWithQty(sourceStack, toDistribute, nowUtc, dst.Template.ContainerId, destSubKey, nextSlot));
        }

        var afterSummary = $"{src.Template.DisplayName}({src.Items.Count}/{src.Template.Capacity}) -> {dst.Template.DisplayName}({dst.Items.Count}/{dst.Template.Capacity})";
        return new ExecutionStepResult(true, beforeSummary, afterSummary);
    }

    private bool CanAccessLive(MutableContainer container)
    {
        if (!container.Template.IsAvailable)
        {
            return false;
        }

        if (container.Template.Type == ContainerType.Retainer)
        {
            return ActiveRetainerId.HasValue && ActiveRetainerId == container.Template.RetainerId;
        }

        return container.Template.Type is ContainerType.PlayerInventory
            or ContainerType.Saddlebag
            or ContainerType.PremiumSaddlebag
            or ContainerType.ArmouryChest;
    }

    private static int FindSourceStackIndex(MutableContainer src, MoveOperation op)
    {
        if (op.SourceSlotIndex >= 0)
        {
            return src.Items.FindIndex(i =>
                string.Equals(i.SubContainerKey, op.SourceSubContainerKey, StringComparison.Ordinal)
                && i.SlotIndex == op.SourceSlotIndex
                && i.ItemId == op.ItemId
                && i.Quantity == op.Quantity
                && string.Equals(i.IdentityKey, op.IdentityKey, StringComparison.Ordinal));
        }

        var stagedIdx = src.Items.FindIndex(i =>
            string.Equals(i.SubContainerKey, "Staging", StringComparison.Ordinal)
            && i.ItemId == op.ItemId
            && i.Quantity == op.Quantity
            && string.Equals(i.IdentityKey, op.IdentityKey, StringComparison.Ordinal));

        if (stagedIdx >= 0)
        {
            return stagedIdx;
        }

        return src.Items.FindIndex(i =>
            i.ItemId == op.ItemId
            && i.Quantity == op.Quantity
            && string.Equals(i.IdentityKey, op.IdentityKey, StringComparison.Ordinal));
    }

    private static string InferSubContainerKey(MutableContainer container)
        => container.Template.Type switch
        {
            ContainerType.PlayerInventory => "Inventory1",
            ContainerType.Retainer => "RetainerPage1",
            ContainerType.Saddlebag => "SaddleBag1",
            ContainerType.PremiumSaddlebag => "PremiumSaddleBag1",
            _ => "Default",
        };

    private static int AllocateNextSlot(MutableContainer container, string subKey)
    {
        var used = container.Items
            .Where(i => string.Equals(i.SubContainerKey, subKey, StringComparison.Ordinal))
            .Select(i => i.SlotIndex)
            .ToHashSet();

        var slot = 0;
        while (used.Contains(slot))
        {
            slot++;
        }
        return slot;
    }

    private static ContainerSnapshot SnapshotOf(MutableContainer c, DateTimeOffset capturedAt, bool isLive) => new()
    {
        ContainerId = c.Template.ContainerId,
        DisplayName = c.Template.DisplayName,
        Type = c.Template.Type,
        Capacity = c.Template.Capacity,
        IsAvailable = c.Template.IsAvailable,
        Access = isLive ? ContainerAccess.Live : c.Template.Access,
        Capabilities = c.Template.Capabilities,
        RetainerId = c.Template.RetainerId,
        RetainerOrder = c.Template.RetainerOrder,
        IsPaidRetainer = c.Template.IsPaidRetainer,
        CapturedAtUtc = capturedAt,
        IsLiveCapture = isLive,
        Items = c.Items.Select(CloneStack).ToList(),
    };

    private static ItemStack CloneStack(ItemStack s) => new()
    {
        ContainerId = s.ContainerId,
        SubContainerKey = s.SubContainerKey,
        SlotIndex = s.SlotIndex,
        ItemId = s.ItemId,
        Quantity = s.Quantity,
        IsHq = s.IsHq,
        SpiritbondOrCollectability = s.SpiritbondOrCollectability,
        Condition = s.Condition,
        MateriaIds = [.. s.MateriaIds],
        MateriaGrades = [.. s.MateriaGrades],
        StainIds = [.. s.StainIds],
        GlamourId = s.GlamourId,
        CrafterContentId = s.CrafterContentId,
        Flags = s.Flags,
        CapturedAtUtc = s.CapturedAtUtc,
        IdentityKey = s.IdentityKey,
    };

    private static ItemStack CloneStackWithQty(
        ItemStack s,
        int qty,
        DateTimeOffset nowUtc,
        string? containerId = null,
        string? subKey = null,
        int? slot = null) => new()
    {
        ContainerId = containerId ?? s.ContainerId,
        SubContainerKey = subKey ?? s.SubContainerKey,
        SlotIndex = slot ?? s.SlotIndex,
        ItemId = s.ItemId,
        Quantity = qty,
        IsHq = s.IsHq,
        SpiritbondOrCollectability = s.SpiritbondOrCollectability,
        Condition = s.Condition,
        MateriaIds = [.. s.MateriaIds],
        MateriaGrades = [.. s.MateriaGrades],
        StainIds = [.. s.StainIds],
        GlamourId = s.GlamourId,
        CrafterContentId = s.CrafterContentId,
        Flags = s.Flags,
        CapturedAtUtc = nowUtc,
        IdentityKey = s.IdentityKey,
    };
}
