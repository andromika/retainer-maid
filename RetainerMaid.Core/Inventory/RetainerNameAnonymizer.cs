namespace RetainerMaid.Core.Inventory;

/// <summary>
/// Replaces real retainer display names with stable numeric placeholders
/// ("Retainer 1", "Retainer 2", ...) for both live and cached snapshots.
/// </summary>
public static class RetainerNameAnonymizer
{
    public static CharacterInventoryState Apply(CharacterInventoryState state)
    {
        ArgumentNullException.ThrowIfNull(state);

        var hasRetainer = state.Containers.Any(c =>
            c.Snapshot.Type is ContainerType.Retainer or ContainerType.RetainerMarket);
        if (!hasRetainer)
        {
            return state;
        }

        // Group retainer containers by retainer identity so the inventory and the market
        // listings for the same retainer receive the same number.
        var identities = new Dictionary<string, (int? Order, ulong? Id)>(StringComparer.Ordinal);
        foreach (var entry in state.Containers)
        {
            var snapshot = entry.Snapshot;
            if (snapshot.Type is not (ContainerType.Retainer or ContainerType.RetainerMarket))
            {
                continue;
            }

            var key = GetRetainerKey(snapshot);
            if (!identities.TryGetValue(key, out var current))
            {
                identities[key] = (snapshot.RetainerOrder, snapshot.RetainerId);
                continue;
            }

            var order = current.Order is null
                ? snapshot.RetainerOrder
                : snapshot.RetainerOrder is null
                    ? current.Order
                    : Math.Min(current.Order.Value, snapshot.RetainerOrder.Value);
            var id = current.Id is null
                ? snapshot.RetainerId
                : snapshot.RetainerId is null
                    ? current.Id
                    : Math.Min(current.Id.Value, snapshot.RetainerId.Value);
            identities[key] = (order, id);
        }

        var orderedKeys = identities
            .OrderBy(kvp => kvp.Value.Order ?? int.MaxValue)
            .ThenBy(kvp => kvp.Value.Id ?? ulong.MaxValue)
            .ThenBy(kvp => kvp.Key, StringComparer.Ordinal)
            .Select((kvp, index) => (kvp.Key, Number: index + 1))
            .ToDictionary(x => x.Key, x => x.Number, StringComparer.Ordinal);

        var entries = new List<ContainerStateEntry>(state.Containers.Count);
        foreach (var entry in state.Containers)
        {
            var snapshot = entry.Snapshot;
            if (snapshot.Type is not (ContainerType.Retainer or ContainerType.RetainerMarket))
            {
                entries.Add(entry);
                continue;
            }

            var number = orderedKeys[GetRetainerKey(snapshot)];
            var maskedName = snapshot.Type == ContainerType.RetainerMarket
                ? $"Retainer {number} (Market Listings)"
                : $"Retainer {number}";

            entries.Add(new ContainerStateEntry
            {
                Snapshot = new ContainerSnapshot
                {
                    ContainerId = snapshot.ContainerId,
                    DisplayName = maskedName,
                    Type = snapshot.Type,
                    Capacity = snapshot.Capacity,
                    IsAvailable = snapshot.IsAvailable,
                    Access = snapshot.Access,
                    Capabilities = snapshot.Capabilities,
                    RetainerId = snapshot.RetainerId,
                    RetainerOrder = snapshot.RetainerOrder,
                    IsPaidRetainer = snapshot.IsPaidRetainer,
                    CapturedAtUtc = snapshot.CapturedAtUtc,
                    IsLiveCapture = snapshot.IsLiveCapture,
                    Items = snapshot.Items,
                },
                Freshness = entry.Freshness,
            });
        }

        return new CharacterInventoryState
        {
            CharacterContentId = state.CharacterContentId,
            CharacterName = state.CharacterName,
            HomeWorld = state.HomeWorld,
            DataCenter = state.DataCenter,
            EvaluatedAtUtc = state.EvaluatedAtUtc,
            Containers = entries,
        };
    }

    private static string GetRetainerKey(ContainerSnapshot snapshot)
    {
        if (snapshot.RetainerId is ulong id)
        {
            return id.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }

        var separator = snapshot.ContainerId.LastIndexOf(':');
        return separator >= 0 && separator + 1 < snapshot.ContainerId.Length
            ? snapshot.ContainerId[(separator + 1)..]
            : snapshot.ContainerId;
    }
}
