namespace RetainerMaid.Core.Intelligence;

public enum AdvisoryCategory
{
    Armoire = 0,
    GlamourDresser = 1,
    GrandCompanyExpertDelivery = 2,
    DomanEnclave = 3,
    CalamitySalvager = 4,
    Desynthesis = 5,
    OwnershipReview = 6,
}

public sealed class AdvisoryRecommendation
{
    public required AdvisoryCategory Category { get; init; }
    public required string SlotKey { get; init; }
    public required uint ItemId { get; init; }
    public required string ItemName { get; init; }
    public required int Quantity { get; init; }
    public required string ContainerId { get; init; }
    public required string ContainerName { get; init; }
    public required string SuggestedAction { get; init; }
    public required string Reason { get; init; }
    public string EstimatedBenefit { get; init; } = "-";
}
