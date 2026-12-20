using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Inventory;

public static class ItemTradeability
{
    // Collectables share the spiritbond field, so only interpret it as binding for equipment.
    public static bool IsBound(ItemStack stack, ItemMetadata? metadata)
        => metadata is not null && !metadata.IsCollectable
           && (metadata.IsEquippable || metadata.EquipLevel > 0)
           && stack.SpiritbondOrCollectability > 0;

    public static bool CanSellOnMarket(ItemStack stack, ItemMetadata? metadata)
        => metadata is not null && !metadata.IsUntradable && !IsBound(stack, metadata);
}
