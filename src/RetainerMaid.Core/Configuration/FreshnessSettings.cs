namespace RetainerMaid.Core.Configuration;

/// <summary>
/// Configurable thresholds governing when cached container snapshots transition to Stale.
/// </summary>
public sealed class FreshnessSettings
{
    public TimeSpan PlayerInventoryMaxAge { get; set; } = TimeSpan.FromMinutes(5);
    public TimeSpan SaddlebagMaxAge { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan RetainerMaxAge { get; set; } = TimeSpan.FromHours(24);
    public TimeSpan DefaultContainerMaxAge { get; set; } = TimeSpan.FromHours(24);
}
