using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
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
    public static (Vector4 Color, FontAwesomeIcon Icon, string Label) Describe(MaidSemanticStatus status) => status switch
    {
        MaidSemanticStatus.Fresh => (MaidColors.StatusFresh, FontAwesomeIcon.CheckCircle, "FRESH"),
        MaidSemanticStatus.Cached => (MaidColors.StatusCached, FontAwesomeIcon.Clock, "CACHED"),
        MaidSemanticStatus.Stale => (MaidColors.StatusStale, FontAwesomeIcon.ExclamationCircle, "STALE"),
        MaidSemanticStatus.Error => (MaidColors.StatusError, FontAwesomeIcon.TimesCircle, "ERROR"),
        MaidSemanticStatus.Protected => (MaidColors.StatusProtected, FontAwesomeIcon.ShieldAlt, "PROTECTED"),
        MaidSemanticStatus.Locked => (MaidColors.StatusLocked, FontAwesomeIcon.Lock, "LOCKED"),
        MaidSemanticStatus.Unavailable => (MaidColors.StatusUnavailable, FontAwesomeIcon.Ban, "UNAVAILABLE"),
        MaidSemanticStatus.Pending => (MaidColors.StatusPending, FontAwesomeIcon.Hourglass, "PENDING"),
        MaidSemanticStatus.Successful => (MaidColors.StatusSuccess, FontAwesomeIcon.CheckCircle, "VERIFIED"),
        MaidSemanticStatus.Failed => (MaidColors.StatusFailed, FontAwesomeIcon.TimesCircle, "FAILED"),
        MaidSemanticStatus.RequiresReview => (MaidColors.StatusReview, FontAwesomeIcon.ExclamationTriangle, "REVIEW"),
        _ => (MaidColors.StatusUnknown, FontAwesomeIcon.QuestionCircle, "UNKNOWN"),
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
        var (color, icon, defaultLabel) = Describe(status);
        MaidBadge.Draw(icon, customLabel ?? defaultLabel, color, theme, tooltip);
    }

    public static void DrawInline(MaidSemanticStatus status, string? customLabel = null, string? tooltip = null)
    {
        var (color, icon, defaultLabel) = Describe(status);
        MaidIcon.DrawInline(icon, color, customLabel ?? defaultLabel);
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
