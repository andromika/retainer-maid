namespace RetainerMaid.Core.Configuration;

/// <summary>
/// Configurable protection catalog additions. Built-in catalog entries live in
/// <see cref="RetainerMaid.Core.Ownership.ProtectionCatalog"/> and use conservative
/// name-family matching because ItemIds must be verified against game data before
/// they are hard-coded. Users can add exact ItemIds here.
/// </summary>
public sealed class ProtectedItemSettings
{
    /// <summary>User-defined protected ItemIds. Always preserved from destructive actions.</summary>
    public HashSet<uint> UserProtectedItemIds { get; init; } = [];

    /// <summary>Additional special accessory ItemIds to preserve.</summary>
    public HashSet<uint> AdditionalSpecialAccessoryItemIds { get; init; } = [];

    /// <summary>Additional Field Operation equipment ItemIds to preserve.</summary>
    public HashSet<uint> AdditionalFieldOperationItemIds { get; init; } = [];

    public bool ProtectSpecialAccessories { get; set; } = true;
    public bool ProtectFieldOperationGear { get; set; } = true;
}
