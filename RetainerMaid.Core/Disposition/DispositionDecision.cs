using RetainerMaid.Core.Classification;

namespace RetainerMaid.Core.Disposition;

public sealed class DispositionDecision
{
    public required uint ItemId { get; init; }
    public required string IdentityKey { get; init; }
    public required ItemDisposition Action { get; init; }
    public required string Reason { get; init; }
    public required float Confidence { get; init; }
    public IReadOnlyList<string> SupportingRules { get; init; } = [];
    public IReadOnlyList<string> SafetyRestrictions { get; init; } = [];
    public string? SuggestedDestination { get; init; }
    public required ClassificationResult Classification { get; init; }
}
