using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Automation;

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
