using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Planning;

/// <summary>Describes one Armoury Chest section shown in the planner grid.</summary>
public sealed record ArmouryCategoryInfo(string SubContainerKey, string DisplayName, int Capacity, int RowIndex);

/// <summary>
/// Shared linear-slot mapping used by the planner, manual ordering, navigation scrolling
/// and the Organizer grid so every layer agrees on slot positions.
/// </summary>
public static class SlotLinearMapper
{
    public const string ArmouryMainHandKey = "ArmoryMainHand";
    public const string ArmouryOffHandKey = "ArmoryOffHand";
    public const string ArmouryHeadKey = "ArmoryHead";
    public const string ArmouryBodyKey = "ArmoryBody";
    public const string ArmouryHandsKey = "ArmoryHands";
    public const string ArmouryLegsKey = "ArmoryLegs";
    public const string ArmouryFeetsKey = "ArmoryFeets";
    public const string ArmouryEarKey = "ArmoryEar";
    public const string ArmouryNeckKey = "ArmoryNeck";
    public const string ArmouryWristKey = "ArmoryWrist";
    public const string ArmouryRingsKey = "ArmoryRings";
    public const string ArmourySoulCrystalKey = "ArmorySoulCrystal";

    /// <summary>
    /// Armoury sections in display order. Row 0 = weapon and secondary,
    /// row 1 = armor, row 2 = accessories. Soul crystals are not shown.
    /// </summary>
    public static IReadOnlyList<ArmouryCategoryInfo> ArmouryCategories { get; } =
    [
        new(ArmouryMainHandKey, "Weapon", 50, 0),
        new(ArmouryOffHandKey, "Secondary", 35, 0),
        new(ArmouryHeadKey, "Head", 35, 1),
        new(ArmouryBodyKey, "Body", 35, 1),
        new(ArmouryHandsKey, "Hands", 35, 1),
        new(ArmouryLegsKey, "Legs", 35, 1),
        new(ArmouryFeetsKey, "Feet", 35, 1),
        new(ArmouryEarKey, "Earrings", 35, 2),
        new(ArmouryNeckKey, "Necklace", 35, 2),
        new(ArmouryWristKey, "Bracelets", 35, 2),
        new(ArmouryRingsKey, "Rings", 50, 2),
    ];

    public static int ArmouryTotalSlots { get; } = ArmouryCategories.Sum(c => c.Capacity);

    public static int ArmouryOffset(string? subKey)
    {
        if (string.IsNullOrEmpty(subKey))
        {
            return -1;
        }

        var offset = 0;
        foreach (var category in ArmouryCategories)
        {
            if (string.Equals(category.SubContainerKey, subKey, StringComparison.Ordinal))
            {
                return offset;
            }

            offset += category.Capacity;
        }

        return -1;
    }

    public static int ArmouryCapacity(string? subKey)
    {
        foreach (var category in ArmouryCategories)
        {
            if (string.Equals(category.SubContainerKey, subKey, StringComparison.Ordinal))
            {
                return category.Capacity;
            }
        }

        return 0;
    }

    public static string ArmouryDisplayName(string? subKey)
    {
        foreach (var category in ArmouryCategories)
        {
            if (string.Equals(category.SubContainerKey, subKey, StringComparison.Ordinal))
            {
                return category.DisplayName;
            }
        }

        return subKey ?? "Armoury";
    }

    public static bool TryGetArmouryCategoryAt(int linearSlot, out ArmouryCategoryInfo category, out int localSlot)
    {
        var offset = 0;
        foreach (var candidate in ArmouryCategories)
        {
            if (linearSlot >= offset && linearSlot < offset + candidate.Capacity)
            {
                category = candidate;
                localSlot = linearSlot - offset;
                return true;
            }

            offset += candidate.Capacity;
        }

        category = null!;
        localSlot = -1;
        return false;
    }

    /// <summary>Maps an equippable item to the Armoury Chest section it belongs in.</summary>
    public static string? ArmourySubKeyForItem(ItemMetadata? meta)
    {
        if (meta is null || !meta.IsEquippable)
        {
            return null;
        }

        var ui = meta.UiCategoryName.Trim();
        if (ui.Length == 0)
        {
            return null;
        }

        bool Is(string value) => string.Equals(ui, value, StringComparison.OrdinalIgnoreCase);
        bool Has(string value) => ui.Contains(value, StringComparison.OrdinalIgnoreCase);

        if (Is("Soul Crystal"))
        {
            return null;
        }

        if (Is("Head") || Is("Hat")) return ArmouryHeadKey;
        if (Is("Body")) return ArmouryBodyKey;
        if (Is("Hands") || Is("Hand")) return ArmouryHandsKey;
        if (Is("Legs") || Is("Leg")) return ArmouryLegsKey;
        if (Is("Feet") || Is("Feets") || Is("Foot")) return ArmouryFeetsKey;
        if (Has("Earring")) return ArmouryEarKey;
        if (Has("Necklace") || Is("Neck")) return ArmouryNeckKey;
        if (Has("Bracelet") || Has("Wrist")) return ArmouryWristKey;
        if (Is("Ring") || Is("Rings")) return ArmouryRingsKey;
        if (Has("Shield") || Has("Secondary Tool") || Has("Off-Hand") || Has("Offhand")) return ArmouryOffHandKey;
        if (Has("Weapon") || Has("Primary Tool") || ui.EndsWith("'s Arm", StringComparison.OrdinalIgnoreCase)
            || ui.EndsWith("Arm", StringComparison.OrdinalIgnoreCase))
        {
            return ArmouryMainHandKey;
        }

        return null;
    }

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

        if (type == ContainerType.ArmouryChest)
        {
            var offset = ArmouryOffset(subKey);
            var capacity = ArmouryCapacity(subKey);
            return offset >= 0 && slotIndex < capacity ? offset + slotIndex : -1;
        }

        var linear = type switch
        {
            ContainerType.PlayerInventory => ((ParseTrailingPageNumber(subKey, 1) - 1) * 35) + slotIndex,
            ContainerType.Saddlebag or ContainerType.PremiumSaddlebag => ((ParseTrailingPageNumber(subKey, 1) - 1) * 35) + slotIndex,
            ContainerType.Retainer => ((ParseTrailingPageNumber(subKey, 1) - 1) * 25) + slotIndex,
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
        if (type == ContainerType.ArmouryChest)
        {
            return TryGetArmouryCategoryAt(linearSlot, out var category, out var localSlot)
                ? (category.SubContainerKey, localSlot)
                : (selectedArmourySubKey, Math.Max(0, linearSlot));
        }

        return type switch
        {
            ContainerType.PlayerInventory => ($"Inventory{1 + (linearSlot / 35)}", linearSlot % 35),
            ContainerType.Saddlebag => ($"SaddleBag{1 + (linearSlot / 35)}", linearSlot % 35),
            ContainerType.PremiumSaddlebag => ($"PremiumSaddleBag{1 + (linearSlot / 35)}", linearSlot % 35),
            ContainerType.Retainer => ($"RetainerPage{1 + (linearSlot / 25)}", linearSlot % 25),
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
        while (end >= 0 && !char.IsDigit(subKey[end]))
        {
            end--;
        }

        if (end >= 0)
        {
            var start = end;
            while (start > 0 && char.IsDigit(subKey[start - 1]))
            {
                start--;
            }

            if (int.TryParse(subKey.AsSpan(start, end - start + 1), out var num) && num >= 1)
            {
                return num;
            }
        }

        return fallback;
    }
}
