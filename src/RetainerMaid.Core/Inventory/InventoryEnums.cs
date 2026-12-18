namespace RetainerMaid.Core.Inventory;

public enum ContainerType
{
    Unknown = 0,
    PlayerInventory = 1,
    ArmouryChest = 2,
    Equipped = 3,
    Saddlebag = 4,
    PremiumSaddlebag = 5,
    Retainer = 6,
    RetainerEquipped = 7,
    RetainerMarket = 8,
    GlamourDresser = 9,
    Armoire = 10,
    FreeCompanyChest = 11,
    HousingStorage = 12,
}

public enum ContainerAccess
{
    Unknown = 0,
    Live = 1,
    Cached = 2,
    BellRequired = 3,
    Inaccessible = 4,
}

[Flags]
public enum ContainerCapabilities
{
    None = 0,
    ReadLive = 1 << 0,
    ReadCached = 1 << 1,
    MoveIn = 1 << 2,
    MoveOut = 1 << 3,
    StackConsolidation = 1 << 4,
    NpcSell = 1 << 5,
    SharedOwnership = 1 << 6,
    PermissionRestricted = 1 << 7,
}

public enum SnapshotFreshness
{
    Unknown = 0,
    Fresh = 1,
    Cached = 2,
    Stale = 3,
}

/// <summary>
/// Matches FFXIVClientStructs InventoryItem.ItemFlags values.
/// </summary>
[Flags]
public enum ItemFlags
{
    None = 0,
    HighQuality = 1,
    CompanyCrestApplied = 2,
    Relic = 4,
    Collectable = 8,
}
