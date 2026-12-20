namespace RetainerMaid.Core.Metadata;

/// <summary>
/// Normalized item metadata enriched from Lumina sheets.
/// </summary>
public sealed class ItemMetadata
{
    public required uint ItemId { get; init; }
    public required string Name { get; init; }
    public ushort IconId { get; init; }
    public uint UiCategoryId { get; init; }
    public string UiCategoryName { get; init; } = string.Empty;
    public uint SortCategoryId { get; init; }
    public uint SubcategorySort { get; init; }
    public uint SearchCategoryId { get; init; }
    public string SearchCategoryName { get; init; } = string.Empty;
    public int StackSize { get; init; } = 1;
    public uint VendorSellPrice { get; init; }
    public byte Rarity { get; init; }
    public bool IsUnique { get; init; }
    public bool IsUntradable { get; init; }
    public bool IsIndisposable { get; init; }
    public bool CanBeHq { get; init; }
    public bool IsCollectable { get; init; }
    public byte EquipLevel { get; init; }
    public uint ItemLevel { get; init; }
    public string ClassJobCategoryName { get; init; } = string.Empty;
    public uint ItemActionType { get; init; }
    public ushort ItemActionData0 { get; init; }
    public bool IsCraftingIngredient { get; init; }
    public bool IsCraftableResult { get; init; }
    public bool IsArmoireEligible { get; init; }
    public uint? CabinetRowId { get; init; }
    public bool IsEquippable { get; init; }
    public ushort DesynthLevel { get; init; }
    public ushort AetherialReduce { get; init; }
}
