using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Inventory;

public static class ItemTradeability
{
    // Collectables share the spiritbond field, so exclude collectables when checking binding
    // for equipment and bind-on-place items such as furnishings.
    public static bool IsBound(ItemStack stack, ItemMetadata? metadata)
        => metadata is not null
           && !metadata.IsCollectable
           && !stack.Flags.HasFlag(ItemFlags.Collectable)
           && (metadata.IsEquippable || metadata.EquipLevel > 0 || metadata.StackSize == 1)
           && stack.SpiritbondOrCollectability > 0;

    public static bool IsMogstationAuthentic(ItemMetadata? metadata)
        => metadata is not null
           && metadata.Name.StartsWith("Authentic ", StringComparison.OrdinalIgnoreCase);

    public static bool IsMarketProhibited(ItemMetadata? metadata)
        => metadata is not null && (metadata.IsMarketProhibited || IsMogstationAuthentic(metadata));

    public static bool CanSellOnMarket(ItemStack stack, ItemMetadata? metadata)
        => metadata is not null
           && !metadata.IsUntradable
           && !IsMarketProhibited(metadata)
           && !IsBound(stack, metadata);
}
