using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Ownership;

public enum ProtectionKind
{
    None = 0,
    SpecialAccessory = 1,
    FieldOperationEquipment = 2,
    UserProtected = 3,
}

/// <summary>
/// Authoritative protection catalog for special accessories and Field Operation gear.
/// Curated by item-name family instead of unverified hard-coded ItemIds; exact ItemIds
/// can be supplied through <see cref="ProtectedItemSettings"/>.
/// </summary>
public static class ProtectionCatalog
{
    private static readonly string[] SpecialAccessoryNamePatterns =
    [
        "Cassie's Earring",
        "Cassie Earring",
        "Bozjan Earring",
        "Neophyte Ring",
        "Neophyte's Ring",
        "Brand-new Ring",
        // Pre-order / promotional XP earrings.
        "Aetheryte Earring",
        "Ala Mhigan Earring",
        "Menphina's Earring",
        "Menphina's Earrings",
        "Azeyma's Earring",
        "Azeyma's Earrings",
        "Nophica's Earring",
        "Nophica's Earrings",
        "Althyk's Earring",
        "Althyk's Earrings",
        "Nymeia's Earring",
        "Nymeia's Earrings",
    ];

    private static readonly string[] FieldOperationNamePatterns =
    [
        "Elemental ",
        "Eureka ",
        "Bozjan ",
        "Bozja ",
        "Law's Order",
        "Augmented Law's Order",
        "Occult Crescent",
        "Occult ",
        "Phantom ",
    ];

    public static ProtectionKind Evaluate(
        uint itemId,
        ItemMetadata? meta,
        ProtectedItemSettings? settings,
        bool isGearsetOrEquipped = false)
    {
        if (isGearsetOrEquipped)
        {
            return ProtectionKind.None;
        }

        if (settings is not null)
        {
            if (settings.UserProtectedItemIds.Contains(itemId))
            {
                return ProtectionKind.UserProtected;
            }

            if (settings.ProtectSpecialAccessories && settings.AdditionalSpecialAccessoryItemIds.Contains(itemId))
            {
                return ProtectionKind.SpecialAccessory;
            }

            if (settings.ProtectFieldOperationGear && settings.AdditionalFieldOperationItemIds.Contains(itemId))
            {
                return ProtectionKind.FieldOperationEquipment;
            }
        }

        if (meta is null)
        {
            return ProtectionKind.None;
        }

        if (settings?.ProtectSpecialAccessories != false && IsSpecialAccessoryByName(meta.Name))
        {
            return ProtectionKind.SpecialAccessory;
        }

        if (settings?.ProtectFieldOperationGear != false && IsFieldOperationEquipment(meta))
        {
            return ProtectionKind.FieldOperationEquipment;
        }

        return ProtectionKind.None;
    }

    public static bool IsSpecialAccessoryByName(string itemName)
        => SpecialAccessoryNamePatterns.Any(p => itemName.Contains(p, StringComparison.OrdinalIgnoreCase));

    public static bool IsFieldOperationEquipment(ItemMetadata meta)
    {
        if (!meta.IsEquippable)
        {
            return false;
        }

        return FieldOperationNamePatterns.Any(p => meta.Name.Contains(p, StringComparison.OrdinalIgnoreCase));
    }

    public static string Describe(ProtectionKind kind) => kind switch
    {
        ProtectionKind.SpecialAccessory => "Special accessory (preserved)",
        ProtectionKind.FieldOperationEquipment => "Field Operation equipment (preserved)",
        ProtectionKind.UserProtected => "Protected by user",
        _ => "None",
    };
}
