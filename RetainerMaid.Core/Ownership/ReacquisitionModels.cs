using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Core.Ownership;

public enum ReacquisitionDifficulty
{
    Unknown = 0,
    Easy = 1,
    NotEasy = 2,
}

public sealed class ReacquisitionSettings
{
    /// <summary>
    /// ItemIds verified as obtainable again through a repeatable, low-effort source
    /// (for example tomestone vendors or repeatable currency exchanges).
    /// </summary>
    public HashSet<uint> VerifiedEasyItemIds { get; init; } = [];

    /// <summary>
    /// ItemIds known to be difficult or impossible to reacquire (dungeon/raid/rare drops).
    /// </summary>
    public HashSet<uint> NotEasyItemIds { get; init; } = [];
}

public sealed record ReacquisitionAssessment(
    uint ItemId,
    ReacquisitionDifficulty Difficulty,
    bool IsVerified,
    string Explanation);

/// <summary>
/// Conservative reacquisition evaluation. Unknown acquisition methods always resolve to
/// Unknown, which blocks destructive recommendations until reviewed.
/// </summary>
public static class ReacquisitionAssessor
{
    public static ReacquisitionAssessment Assess(
        uint itemId,
        ItemMetadata? meta,
        ReacquisitionSettings? settings)
    {
        if (settings?.NotEasyItemIds.Contains(itemId) == true)
        {
            return new(itemId, ReacquisitionDifficulty.NotEasy, true, "Listed as difficult to reacquire.");
        }

        if (settings?.VerifiedEasyItemIds.Contains(itemId) == true)
        {
            return new(itemId, ReacquisitionDifficulty.Easy, true, "Verified repeatable, low-effort acquisition source.");
        }

        if (meta is null)
        {
            return new(itemId, ReacquisitionDifficulty.Unknown, false, "Item metadata is unavailable.");
        }

        // Explicitly known difficult sources.
        if (meta.IsCollectable || meta.IsUnique && meta.EquipLevel > 0)
        {
            return new(itemId, ReacquisitionDifficulty.NotEasy, false, "Unique or collectible item; reacquisition is not guaranteed.");
        }

        if (procNameContains(meta.Name, "Dungeon") || procNameContains(meta.Name, "Raid"))
        {
            return new(itemId, ReacquisitionDifficulty.NotEasy, false, "Raid/dungeon reward family.");
        }

        return new(itemId, ReacquisitionDifficulty.Unknown, false, "Reacquisition method is not verified.");
    }

    private static bool procNameContains(string name, string token)
        => name.Contains(token, StringComparison.OrdinalIgnoreCase);
}
