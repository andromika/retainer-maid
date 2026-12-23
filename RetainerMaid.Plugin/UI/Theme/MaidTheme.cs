using System.Numerics;
using Dalamud.Interface;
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
    public bool ShowSidebarMascot => Settings.ShowSidebarMascot;
    public float SidebarMascotOpacity => Settings.SidebarMascotOpacity;
    public bool ShowAdvancedTooltip => Settings.ShowAdvancedTooltip;

    /// <summary>
    /// Returns color, compact symbol, and explicit label so freshness is never communicated by color alone.
    /// </summary>
    public static (Vector4 Color, FontAwesomeIcon Icon, string Label) DescribeFreshness(SnapshotFreshness freshness) => freshness switch
    {
        SnapshotFreshness.Fresh => (MaidColors.StatusFresh, FontAwesomeIcon.CheckCircle, "FRESH"),
        SnapshotFreshness.Cached => (MaidColors.StatusCached, FontAwesomeIcon.Clock, "CACHED"),
        SnapshotFreshness.Stale => (MaidColors.StatusStale, FontAwesomeIcon.ExclamationCircle, "STALE"),
        _ => (MaidColors.StatusUnknown, FontAwesomeIcon.QuestionCircle, "UNKNOWN"),
    };

    /// <summary>
    /// Returns color, compact symbol, and explicit label for planned movement / diff states (Section 7.3).
    /// </summary>
    public static (Vector4 Color, FontAwesomeIcon Icon, string Label) DescribeChangeKind(PlannedChangeKind kind, bool isUserSelected = false)
    {
        if (isUserSelected && kind is not PlannedChangeKind.Protected)
        {
            return (MaidColors.DiffUserSelected, FontAwesomeIcon.Heart, "USER PINNED");
        }

        return kind switch
        {
            PlannedChangeKind.Moved => (MaidColors.DiffMovingOut, FontAwesomeIcon.ArrowRight, "MOVING"),
            PlannedChangeKind.Consolidated => (MaidColors.DiffConsolidation, FontAwesomeIcon.Compress, "CONSOLIDATE"),
            PlannedChangeKind.PlannedNpcSale => (MaidColors.DiffNpcSale, FontAwesomeIcon.Coins, "NPC SALE"),
            PlannedChangeKind.Protected => (MaidColors.StatusProtected, FontAwesomeIcon.ShieldAlt, "PROTECTED"),
            _ => (MaidColors.DiffUnchanged, FontAwesomeIcon.Check, "UNCHANGED"),
        };
    }

    public static (Vector4 Color, FontAwesomeIcon Icon, string Label) DescribeDisposition(ItemDisposition action) => action switch
    {
        ItemDisposition.OffLimits => (MaidColors.StatusProtected, FontAwesomeIcon.ShieldAlt, "Off-Limits"),
        ItemDisposition.Keep => (MaidColors.StatusFresh, FontAwesomeIcon.CheckCircle, "Keep"),
        ItemDisposition.KeepAccessible => (MaidColors.StatusFresh, FontAwesomeIcon.Star, "Keep Accessible"),
        ItemDisposition.MoveToFreeRetainer => (MaidColors.Lavender, FontAwesomeIcon.ArrowRight, "Free Retainer"),
        ItemDisposition.MoveToPaidRetainer => (MaidColors.Lavender, FontAwesomeIcon.ArrowUpRightFromSquare, "Paid Retainer"),
        ItemDisposition.MoveToSaddlebag => (MaidColors.Lavender, FontAwesomeIcon.Warehouse, "Saddlebag"),
        ItemDisposition.Consolidate => (MaidColors.DiffConsolidation, FontAwesomeIcon.Compress, "Consolidate"),
        ItemDisposition.PrepareForMarketBoard => (MaidColors.SellingMarketCandidate, FontAwesomeIcon.Gem, "Market Board"),
        ItemDisposition.PrepareForNpcSale => (MaidColors.SellingNpcCandidate, FontAwesomeIcon.Coins, "NPC Sale Review"),
        ItemDisposition.ReviewOwnership => (MaidColors.StatusReview, FontAwesomeIcon.QuestionCircle, "Review Ownership"),
        ItemDisposition.ReviewManually => (MaidColors.StatusReview, FontAwesomeIcon.ExclamationCircle, "Review Manually"),
        ItemDisposition.AdvisoryOnly => (MaidColors.Gold, FontAwesomeIcon.WandSparkles, "Advisory"),
        _ => (MaidColors.StatusUnknown, FontAwesomeIcon.QuestionCircle, "Unknown"),
    };
}
