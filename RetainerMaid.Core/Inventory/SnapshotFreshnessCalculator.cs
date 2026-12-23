using RetainerMaid.Core.Configuration;

namespace RetainerMaid.Core.Inventory;

public static class SnapshotFreshnessCalculator
{
    public static SnapshotFreshness ComputeFreshness(
        ContainerSnapshot snapshot,
        DateTimeOffset nowUtc,
        FreshnessSettings settings)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(settings);

        if (snapshot.CapturedAtUtc is null)
        {
            return SnapshotFreshness.Unknown;
        }

        var age = nowUtc - snapshot.CapturedAtUtc.Value;
        var threshold = GetThreshold(snapshot.Type, settings);

        if (age > threshold)
        {
            return SnapshotFreshness.Stale;
        }

        return snapshot.IsLiveCapture
            ? SnapshotFreshness.Fresh
            : SnapshotFreshness.Cached;
    }

    private static TimeSpan GetThreshold(ContainerType type, FreshnessSettings settings)
    {
        return type switch
        {
            ContainerType.PlayerInventory or ContainerType.ArmouryChest or ContainerType.Equipped => settings.PlayerInventoryMaxAge,
            ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => settings.SaddlebagMaxAge,
            ContainerType.Retainer or ContainerType.RetainerEquipped or ContainerType.RetainerMarket => settings.RetainerMaxAge,
            _ => settings.DefaultContainerMaxAge,
        };
    }
}
