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
    public bool IsMarketProhibited { get; init; }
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

    /// <summary>Number of dye channels on this item (0 = undyeable, 1-2 = dyeable).</summary>
    public byte DyeCount { get; init; }

    /// <summary>True when the item can be dyed (DyeCount > 0).</summary>
    public bool IsDyeable => DyeCount > 0;

    /// <summary>True when purchasable for gil from an unrestricted NPC vendor (no quest/achievement/state/festival gate).</summary>
    public bool IsUnrestrictedNpcVendorItem { get; init; }

    /// <summary>True when gatherable from a standard non-timed, non-ephemeral gathering node.</summary>
    public bool IsNonTimedGatherable { get; init; }

    /// <summary>Minimum gathering level among non-timed nodes that yield this item (0 if not non-timed gatherable).</summary>
    public byte GatheringLevel { get; init; }

    /// <summary>True for Normal Raid Miscellany drops that exchange exclusively for non-dyeable equippable gear.</summary>
    public bool IsNormalRaidNonDyeableExchange { get; init; }

    /// <summary>True for Miscellany totems/books that exchange for dyeable equippable gear.</summary>
    public bool ExchangesForDyeableGear { get; init; }

    /// <summary>BaseParam stat name for Materia items (e.g., "Piety", "Tenacity"), or empty if not materia.</summary>
    public string MateriaStatName { get; init; } = string.Empty;
}
