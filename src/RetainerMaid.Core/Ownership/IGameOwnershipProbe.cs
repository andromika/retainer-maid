using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Ownership;

/// <summary>
/// Read-only abstraction over live FFXIV ownership structures (Gearsets, Armoire, Glamour Dresser, Unlocks).
/// </summary>
public interface IGameOwnershipProbe
{
    GearsetMembershipSnapshot CaptureGearsetMembership();

    bool IsCabinetLoaded { get; }
    bool? IsItemInArmoire(uint cabinetRowId);

    bool IsGlamourDresserLoaded { get; }
    IReadOnlySet<uint>? CaptureGlamourDresserItemIds();

    (OwnershipStatus Status, OwnershipConfidence Confidence, string Detail) CheckCollectibleUnlock(ItemMetadata metadata);
}
