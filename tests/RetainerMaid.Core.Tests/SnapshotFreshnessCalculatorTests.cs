using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Inventory;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class SnapshotFreshnessCalculatorTests
{
    private readonly FreshnessSettings _settings = new()
    {
        PlayerInventoryMaxAge = TimeSpan.FromMinutes(5),
        SaddlebagMaxAge = TimeSpan.FromHours(24),
        RetainerMaxAge = TimeSpan.FromHours(24),
    };

    [Fact]
    public void NeverCapturedContainer_IsUnknown()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var snap = CreateSnapshot(ContainerType.Retainer, capturedAt: null, isLive: false);

        var result = SnapshotFreshnessCalculator.ComputeFreshness(snap, now, _settings);

        Assert.Equal(SnapshotFreshness.Unknown, result);
    }

    [Fact]
    public void LivePlayerInventory_WithinThreshold_IsFresh_AndBeyondThreshold_IsStale()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var recent = CreateSnapshot(ContainerType.PlayerInventory, now.AddMinutes(-2), isLive: true);
        var old = CreateSnapshot(ContainerType.PlayerInventory, now.AddMinutes(-10), isLive: true);

        Assert.Equal(SnapshotFreshness.Fresh, SnapshotFreshnessCalculator.ComputeFreshness(recent, now, _settings));
        Assert.Equal(SnapshotFreshness.Stale, SnapshotFreshnessCalculator.ComputeFreshness(old, now, _settings));
    }

    [Fact]
    public void CachedRetainer_Within24Hours_IsCached_AndBeyond24Hours_IsStale()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var withinWindow = CreateSnapshot(ContainerType.Retainer, now.AddHours(-12), isLive: false);
        var expired = CreateSnapshot(ContainerType.Retainer, now.AddHours(-25), isLive: false);

        Assert.Equal(SnapshotFreshness.Cached, SnapshotFreshnessCalculator.ComputeFreshness(withinWindow, now, _settings));
        Assert.Equal(SnapshotFreshness.Stale, SnapshotFreshnessCalculator.ComputeFreshness(expired, now, _settings));
    }

    private static ContainerSnapshot CreateSnapshot(ContainerType type, DateTimeOffset? capturedAt, bool isLive)
    {
        return new ContainerSnapshot
        {
            ContainerId = "test",
            DisplayName = "Test",
            Type = type,
            Capacity = 100,
            IsAvailable = true,
            Access = isLive ? ContainerAccess.Live : ContainerAccess.Cached,
            Capabilities = ContainerCapabilities.ReadCached,
            CapturedAtUtc = capturedAt,
            IsLiveCapture = isLive,
            Items = [],
        };
    }
}
