using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

public sealed class RecommendationCardModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public required string CategoryBadge { get; init; }
    public required string SubjectLabel { get; init; }
    public ushort? IconId { get; init; }
    public bool IsHq { get; init; }
    public required string Explanation { get; init; }
    public float Confidence { get; init; } = 1.0f;
    public required string Evidence { get; init; }
    public required string RequiredUserAction { get; init; }
    public string? Warning { get; init; }
    public required string SuggestedDestinationOrDisposition { get; init; }
    public Vector4 AccentColor { get; init; } = MaidColors.Lavender;
    public string? ActionButtonLabel { get; init; }
}

/// <summary>
/// Fantasy-ledger style recommendation card for the Advisor ("The Maid's Recommendation Book").
/// </summary>
public static class RecommendationCard
{
    /// <summary>
    /// Draws a single recommendation card. Returns true if the optional quick-action button was clicked.
    /// </summary>
    public static bool Draw(
        RecommendationCardModel model,
        MaidTheme theme,
        MaidAssetProvider assets)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var clicked = false;

        var hasWarning = !string.IsNullOrWhiteSpace(model.Warning);
        var hasButton = !string.IsNullOrWhiteSpace(model.ActionButtonLabel);
        var baseHeight = (s.Density == MaidUiDensity.Compact ? 128f : 148f) * s.Scale;
        if (hasWarning) baseHeight += 20f * s.Scale;
        if (hasButton) baseHeight += 24f * s.Scale;

        using var card = MaidPanel.BeginCard($"##rec_{model.Id}", theme, new Vector2(0, baseHeight), border: true);

        // Top row: Category badge + Title + Confidence pill
        MaidBadge.Draw(model.CategoryBadge, model.AccentColor, theme);
        ImGui.SameLine(0, 8f * s.Scale);
        ImGui.TextColored(p.TextPrimary, model.Title);

        var confText = $"Confidence {model.Confidence:P0}";
        var confW = ImGui.CalcTextSize(confText).X + (16f * s.Scale);
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > confW + 12f)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + avail - confW);
            var confCol = model.Confidence >= 0.80f
                ? MaidColors.StatusFresh
                : model.Confidence >= 0.55f
                    ? MaidColors.StatusCached
                    : MaidColors.StatusReview;
            MaidBadge.Draw(confText, confCol, theme);
        }

        // Subject row with optional real FFXIV item icon
        if (model.IconId is > 0 && assets.TryGetItemIcon(model.IconId.Value, model.IsHq, out var tex) && tex is not null)
        {
            ImGui.Image(tex.Handle, new Vector2(s.InlineIconSize, s.InlineIconSize));
            ImGui.SameLine(0, 6f * s.Scale);
        }

        ImGui.TextColored(p.AccentPrimary, model.SubjectLabel);
        ImGui.SameLine(0, 10f * s.Scale);
        ImGui.TextColored(p.TextSecondary, $"→ {model.SuggestedDestinationOrDisposition}");

        // Explanation & Evidence
        using (ImRaii.TextWrapPos(0f))
        {
            ImGui.TextColored(p.TextPrimary, model.Explanation);
            ImGui.TextColored(p.TextMuted, $"Evidence: {model.Evidence}   |   Action: {model.RequiredUserAction}");

            if (hasWarning)
            {
                ImGui.TextColored(MaidColors.StatusReview, $"⚠ {model.Warning}");
            }
        }

        if (hasButton)
        {
            if (MaidButton.Small($"{model.ActionButtonLabel}##act_{model.Id}", theme, active: true))
            {
                clicked = true;
            }
        }

        return clicked;
    }
}
