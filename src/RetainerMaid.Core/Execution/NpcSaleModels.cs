using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Execution;

public enum NpcSaleAuditStatus
{
    VerifiedSold = 0,
    RejectedPrecheck = 1,
    FailedDriver = 2,
    HaltedUncertain = 3,
}

public sealed class NpcSaleAuditRecord
{
    public required string AuditId { get; init; }
    public required string SaleBatchId { get; init; }
    public required ulong CharacterContentId { get; init; }
    public required string VendorName { get; init; }
    public required uint ItemId { get; init; }
    public required string ItemName { get; init; }
    public required string IdentityKey { get; init; }
    public required int Quantity { get; init; }
    public required bool IsHq { get; init; }
    public required string SourceContainerId { get; init; }
    public required string SourceSubContainerKey { get; init; }
    public required int SourceSlotIndex { get; init; }
    public required long ExpectedUnitVendorGil { get; init; }
    public required long ExpectedTotalVendorGil { get; init; }
    public long? ActualGilDelta { get; init; }
    public required NpcSaleAuditStatus Status { get; init; }
    public string? ErrorMessage { get; init; }
    public DateTimeOffset TimestampUtc { get; init; }
}

public sealed class NpcSaleSettings
{
    public bool AllowHqItems { get; set; }
    public bool AllowRareItems { get; set; }
    public int HighValueVendorThresholdGil { get; set; } = 10_000;
    public int HighValueMarketThresholdGil { get; set; } = 5_000;
    public TimeSpan OperationCooldown { get; set; } = TimeSpan.FromMilliseconds(350);
    public TimeSpan AckTimeout { get; set; } = TimeSpan.FromSeconds(5);
}

[Flags]
public enum NpcSaleWarningFlags
{
    None = 0,
    HighQuality = 1 << 0,
    Rare = 1 << 1,
    Untradable = 1 << 2,
    HighValue = 1 << 3,
    NeedsRetrieval = 1 << 4,
}

public sealed class NpcSaleLineItem
{
    public required string SlotKey { get; init; }
    public required uint ItemId { get; init; }
    public required string ItemName { get; init; }
    public required string IdentityKey { get; init; }
    public required int Quantity { get; init; }
    public required bool IsHq { get; init; }
    public required byte Rarity { get; init; }
    public required bool IsUntradable { get; init; }
    public required string SourceContainerId { get; init; }
    public required string SourceContainerName { get; init; }
    public required string SourceSubContainerKey { get; init; }
    public required int SourceSlotIndex { get; init; }
    public required long UnitVendorGil { get; init; }
    public required long TotalVendorGil { get; init; }
    public int? MarketUnitGil { get; init; }
    public required string Reason { get; init; }
    public NpcSaleWarningFlags Warnings { get; init; }
    public bool IsBlocked { get; init; }
    public string? BlockReason { get; init; }
    public bool IsSelected { get; set; }

    public bool IsEligible => !IsBlocked;
}

public sealed class NpcSaleCommand
{
    public required string SourceSubContainerKey { get; init; }
    public required int SourceSlotIndex { get; init; }
    public required uint ExpectedItemId { get; init; }
    public required string ExpectedIdentityKey { get; init; }
    public required int ExpectedQuantity { get; init; }
    public required bool ExpectedIsHq { get; init; }
}

public sealed record VendorStatusInfo(bool IsVendorOpen, string VendorName, ulong CurrentPlayerGil);

/// <summary>
/// Isolated interface for live NPC vendor inspection and selling.
/// </summary>
public interface INpcVendorDriver
{
    ExecutionPreconditionResult CheckPreconditions();
    VendorStatusInfo GetVendorStatus();
    ContainerSnapshot? ReadLivePlayerInventory(DateTimeOffset nowUtc);
    bool TrySellSlot(NpcSaleCommand command, out string? errorMessage);
}
