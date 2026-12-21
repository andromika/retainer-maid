namespace RetainerMaid.Core.Inventory;

/// <summary>
/// Canonical ordering for containers and retainers.
/// Retainers are always ordered from oldest to newest registered, using the server-assigned
/// <see cref="ContainerSnapshot.RetainerOrder"/> (raw <c>RetainerManager.Retainers</c> slot index)
/// as primary key, falling back to <see cref="ContainerSnapshot.RetainerId"/> ascending when
/// registration order is not yet recorded (e.g. legacy cached snapshots).
/// </summary>
public static class ContainerOrdering
{
    public static int GetTypeRank(ContainerType type) => type switch
    {
        ContainerType.PlayerInventory => 0,
        ContainerType.Saddlebag => 1,
        ContainerType.PremiumSaddlebag => 2,
        ContainerType.Retainer => 3,
        ContainerType.ArmouryChest => 4,
        ContainerType.Equipped => 5,
        ContainerType.RetainerMarket => 6,
        ContainerType.RetainerEquipped => 7,
        _ => 10,
    };

    public static bool IsRetainerScoped(ContainerType type) => type is
        ContainerType.Retainer
        or ContainerType.RetainerMarket
        or ContainerType.RetainerEquipped;

    public static int CompareRetainers(ContainerSnapshot a, ContainerSnapshot b)
    {
        var orderA = a.RetainerOrder ?? int.MaxValue;
        var orderB = b.RetainerOrder ?? int.MaxValue;
        var orderCmp = orderA.CompareTo(orderB);
        if (orderCmp != 0)
        {
            return orderCmp;
        }

        var idA = a.RetainerId ?? ulong.MaxValue;
        var idB = b.RetainerId ?? ulong.MaxValue;
        var idCmp = idA.CompareTo(idB);
        if (idCmp != 0)
        {
            return idCmp;
        }

        return string.CompareOrdinal(a.ContainerId, b.ContainerId);
    }

    public static int CompareContainers(ContainerSnapshot a, ContainerSnapshot b)
    {
        var typeCmp = GetTypeRank(a.Type).CompareTo(GetTypeRank(b.Type));
        if (typeCmp != 0)
        {
            return typeCmp;
        }

        if (IsRetainerScoped(a.Type))
        {
            return CompareRetainers(a, b);
        }

        var nameCmp = string.Compare(a.DisplayName, b.DisplayName, StringComparison.OrdinalIgnoreCase);
        if (nameCmp != 0)
        {
            return nameCmp;
        }

        return string.CompareOrdinal(a.ContainerId, b.ContainerId);
    }

    public static IReadOnlyList<ContainerSnapshot> OrderRetainersOldestFirst(IEnumerable<ContainerSnapshot> containers)
    {
        var list = containers.Where(c => c.Type == ContainerType.Retainer).ToList();
        list.Sort(CompareRetainers);
        return list;
    }

    public static IReadOnlyList<ContainerSnapshot> OrderContainers(IEnumerable<ContainerSnapshot> containers)
    {
        var list = containers.ToList();
        list.Sort(CompareContainers);
        return list;
    }

    public static IReadOnlyList<ContainerStateEntry> OrderContainerEntries(IEnumerable<ContainerStateEntry> entries)
    {
        var list = entries.ToList();
        list.Sort((a, b) => CompareContainers(a.Snapshot, b.Snapshot));
        return list;
    }
}
