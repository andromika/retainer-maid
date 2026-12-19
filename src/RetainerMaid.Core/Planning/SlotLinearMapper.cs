using RetainerMaid.Core.Inventory;

namespace RetainerMaid.Core.Planning;

/// <summary>
/// Shared linear-slot mapping used by the planner, manual ordering, navigation scrolling
/// and the Organizer grid so every layer agrees on slot positions.
/// </summary>
public static class SlotLinearMapper
{
    public static int ToLinear(
        ContainerType type,
        string? subKey,
        int slotIndex,
        int sequentialIndex,
        int totalSlots)
    {
        var maxIndex = Math.Max(0, totalSlots - 1);
        if (slotIndex < 0)
        {
            return Math.Clamp(sequentialIndex, 0, maxIndex);
        }

        var linear = type switch
        {
            ContainerType.PlayerInventory => ((ParseTrailingPageNumber(subKey, 1) - 1) * 35) + slotIndex,
            ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => ((ParseTrailingPageNumber(subKey, 1) - 1) * 35) + slotIndex,
            ContainerType.Retainer => ((ParseTrailingPageNumber(subKey, 1) - 1) * 25) + slotIndex,
            ContainerType.ArmouryChest when subKey is not null
                && subKey.StartsWith("Armory", StringComparison.Ordinal)
                && totalSlots is 25 or 35 or 50 => slotIndex,
            ContainerType.ArmouryChest => sequentialIndex,
            _ => slotIndex,
        };

        return linear >= 0 && linear < totalSlots
            ? linear
            : Math.Clamp(sequentialIndex, 0, maxIndex);
    }

    public static (string SubContainerKey, int SlotIndex) FromLinear(
        ContainerType type,
        int linearSlot,
        string selectedArmourySubKey = "Occupied")
    {
        return type switch
        {
            ContainerType.PlayerInventory => ($"Inventory{1 + (linearSlot / 35)}", linearSlot % 35),
            ContainerType.Saddlebag => ($"SaddleBag{1 + (linearSlot / 35)}", linearSlot % 35),
            ContainerType.PremiumSaddlebag => ($"PremiumSaddleBag{1 + (linearSlot / 35)}", linearSlot % 35),
            ContainerType.Retainer => ($"RetainerPage{1 + (linearSlot / 25)}", linearSlot % 25),
            ContainerType.ArmouryChest => (selectedArmourySubKey, linearSlot),
            ContainerType.Equipped => ("EquippedItems", linearSlot),
            ContainerType.RetainerMarket => ("RetainerMarket", linearSlot),
            _ => ("Page1", linearSlot),
        };
    }

    private static int ParseTrailingPageNumber(string? subKey, int fallback)
    {
        if (string.IsNullOrEmpty(subKey))
        {
            return fallback;
        }

        var end = subKey.Length - 1;
        while (end >= 0 && char.IsDigit(subKey[end]))
        {
            end--;
        }

        if (end < subKey.Length - 1 && int.TryParse(subKey.AsSpan(end + 1), out var num) && num >= 1)
        {
            return num;
        }

        return fallback;
    }
}
