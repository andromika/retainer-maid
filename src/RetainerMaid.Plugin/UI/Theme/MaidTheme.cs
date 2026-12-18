using System.Numerics;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.UI.Theme;

/// <summary>
/// Central Gothic Maid theme descriptor combining palette, scaled style metrics,
/// and accessible multi-modal (color + icon + label) status mappings.
/// </summary>
public sealed class MaidTheme
{
    public required MaidThemeSettings Settings { get; init; }
    public required MaidThemePalette Palette { get; init; }
    public required MaidStyle Style { get; init; }

    public bool ShowDecorations => Settings.ShowDecorativeElements;
    public bool ShowMascot => Settings.ShowMascot;

    /// <summary>
    /// Returns color, compact symbol, and explicit label so freshness is never communicated by color alone.
    /// </summary>
    public static (Vector4 Color, string Symbol, string Label) DescribeFreshness(SnapshotFreshness freshness) => freshness switch
    {
        SnapshotFreshness.Fresh => (MaidColors.StatusFresh, "●", "FRESH"),
        SnapshotFreshness.Cached => (MaidColors.StatusCached, "◐", "CACHED"),
        SnapshotFreshness.Stale => (MaidColors.StatusStale, "◔", "STALE"),
        _ => (MaidColors.StatusUnknown, "○", "UNKNOWN"),
    };

    /// <summary>
    /// Returns color, compact symbol, and explicit label for planned movement / diff states (Section 7.3).
    /// </summary>
    public static (Vector4 Color, string Symbol, string Label) DescribeChangeKind(PlannedChangeKind kind, bool isUserSelected = false)
    {
        if (isUserSelected && kind is not PlannedChangeKind.Protected)
        {
            return (MaidColors.DiffUserSelected, "♥", "USER PINNED");
        }

        return kind switch
        {
            PlannedChangeKind.Moved => (MaidColors.DiffMovingOut, "↗", "MOVING"),
            PlannedChangeKind.Consolidated => (MaidColors.DiffConsolidation, "⊕", "CONSOLIDATE"),
            PlannedChangeKind.PlannedNpcSale => (MaidColors.DiffNpcSale, "¤", "NPC SALE"),
            PlannedChangeKind.Protected => (MaidColors.StatusProtected, "⛨", "PROTECTED"),
            _ => (MaidColors.DiffUnchanged, "·", "UNCHANGED"),
        };
    }

    public static (Vector4 Color, string Symbol, string Label) DescribeDisposition(ItemDisposition action) => action switch
    {
        ItemDisposition.OffLimits => (MaidColors.StatusProtected, "⛨", "Off-Limits"),
        ItemDisposition.Keep => (MaidColors.StatusFresh, "✓", "Keep"),
        ItemDisposition.KeepAccessible => (MaidColors.StatusFresh, "✦", "Keep Accessible"),
        ItemDisposition.MoveToFreeRetainer => (MaidColors.Lavender, "→", "Free Retainer"),
        ItemDisposition.MoveToPaidRetainer => (MaidColors.Lavender, "⇒", "Paid Retainer"),
        ItemDisposition.MoveToSaddlebag => (MaidColors.Lavender, "◈", "Saddlebag"),
        ItemDisposition.Consolidate => (MaidColors.DiffConsolidation, "⊕", "Consolidate"),
        ItemDisposition.PrepareForMarketBoard => (MaidColors.SellingMarketCandidate, "❖", "Market Board"),
        ItemDisposition.PrepareForNpcSale => (MaidColors.SellingNpcCandidate, "¤", "NPC Sale Review"),
        ItemDisposition.ReviewOwnership => (MaidColors.StatusReview, "?", "Review Ownership"),
        ItemDisposition.ReviewManually => (MaidColors.StatusReview, "!", "Review Manually"),
        ItemDisposition.AdvisoryOnly => (MaidColors.Gold, "✧", "Advisory"),
        _ => (MaidColors.StatusUnknown, "○", "Unknown"),
    };
}
