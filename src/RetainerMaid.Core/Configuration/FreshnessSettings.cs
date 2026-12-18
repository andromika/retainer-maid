namespace RetainerMaid.Core.Configuration;

/// <summary>
/// Configurable thresholds governing when cached container snapshots transition to Stale.
/// </summary>
public sealed class FreshnessSettings
{
    public TimeSpan PlayerInventoryMaxAge { get; init; } = TimeSpan.FromMinutes(5);
    public TimeSpan SaddlebagMaxAge { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan RetainerMaxAge { get; init; } = TimeSpan.FromHours(24);
    public TimeSpan DefaultContainerMaxAge { get; init; } = TimeSpan.FromHours(24);
}
