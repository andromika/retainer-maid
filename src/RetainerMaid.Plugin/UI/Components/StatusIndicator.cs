using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

public enum MaidSemanticStatus
{
    Fresh,
    Cached,
    Stale,
    Unknown,
    Error,
    Protected,
    Locked,
    Unavailable,
    Pending,
    Successful,
    Failed,
    RequiresReview,
}

/// <summary>
/// Accessible status indicator pairing semantic color with distinct symbol, label, and optional tooltip
/// (Section 3.2: never communicate important states through color alone).
/// </summary>
public static class StatusIndicator
{
    public static (Vector4 Color, string Symbol, string Label) Describe(MaidSemanticStatus status) => status switch
    {
        MaidSemanticStatus.Fresh => (MaidColors.StatusFresh, "●", "FRESH"),
        MaidSemanticStatus.Cached => (MaidColors.StatusCached, "◐", "CACHED"),
        MaidSemanticStatus.Stale => (MaidColors.StatusStale, "◔", "STALE"),
        MaidSemanticStatus.Error => (MaidColors.StatusError, "✖", "ERROR"),
        MaidSemanticStatus.Protected => (MaidColors.StatusProtected, "⛨", "PROTECTED"),
        MaidSemanticStatus.Locked => (MaidColors.StatusLocked, "🔒", "LOCKED"),
        MaidSemanticStatus.Unavailable => (MaidColors.StatusUnavailable, "⊘", "UNAVAILABLE"),
        MaidSemanticStatus.Pending => (MaidColors.StatusPending, "◌", "PENDING"),
        MaidSemanticStatus.Successful => (MaidColors.StatusSuccess, "✓", "VERIFIED"),
        MaidSemanticStatus.Failed => (MaidColors.StatusFailed, "✖", "FAILED"),
        MaidSemanticStatus.RequiresReview => (MaidColors.StatusReview, "⚠", "REVIEW"),
        _ => (MaidColors.StatusUnknown, "○", "UNKNOWN"),
    };

    public static MaidSemanticStatus FromFreshness(SnapshotFreshness freshness) => freshness switch
    {
        SnapshotFreshness.Fresh => MaidSemanticStatus.Fresh,
        SnapshotFreshness.Cached => MaidSemanticStatus.Cached,
        SnapshotFreshness.Stale => MaidSemanticStatus.Stale,
        _ => MaidSemanticStatus.Unknown,
    };

    public static void DrawBadge(MaidSemanticStatus status, MaidTheme theme, string? customLabel = null, string? tooltip = null)
    {
        var (color, symbol, defaultLabel) = Describe(status);
        var text = $"{symbol} {customLabel ?? defaultLabel}";
        MaidBadge.Draw(text, color, theme, tooltip);
    }

    public static void DrawInline(MaidSemanticStatus status, string? customLabel = null, string? tooltip = null)
    {
        var (color, symbol, defaultLabel) = Describe(status);
        ImGui.TextColored(color, $"{symbol} {customLabel ?? defaultLabel}");
        if (!string.IsNullOrWhiteSpace(tooltip) && ImGui.IsItemHovered())
        {
            using var tip = ImRaii.Tooltip();
            if (tip.Alive)
            {
                ImGui.TextUnformatted(tooltip);
            }
        }
    }
}
