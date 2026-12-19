using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Compact one-line Advisor entry used inside collapsible kind groups.
/// Full explanation/evidence remain available on hover so no advisory detail is lost.
/// </summary>
public static class RecommendationRow
{
    public static void Draw(
        RecommendationCardModel model,
        MaidTheme theme,
        MaidAssetProvider assets,
        Action? onAction)
    {
        var p = theme.Palette;
        var s = theme.Style;

        ImGui.TableNextRow();

        ImGui.TableNextColumn();
        if (model.IconId is > 0 && assets.TryGetItemIcon(model.IconId.Value, model.IsHq, out var tex) && tex is not null)
        {
            ImGui.Image(tex.Handle, new Vector2(s.InlineIconSize, s.InlineIconSize));
        }
        else
        {
            MaidIcon.Draw(FontAwesomeIcon.Box, p.TextMuted);
        }

        ImGui.TableNextColumn();
        ImGui.TextColored(model.AccentColor, model.SubjectLabel);
        var hovered = ImGui.IsItemHovered();
        if (!string.IsNullOrWhiteSpace(model.SuggestedDestinationOrDisposition))
        {
            ImGui.SameLine(0, 6f * s.Scale);
            MaidIcon.DrawInline(FontAwesomeIcon.ArrowRight, p.TextSecondary, model.SuggestedDestinationOrDisposition);
            hovered |= ImGui.IsItemHovered();
        }

        if (hovered)
        {
            var tooltip = $"{model.Explanation}\nEvidence: {model.Evidence}\nAction: {model.RequiredUserAction}";
            if (!string.IsNullOrWhiteSpace(model.Warning))
            {
                tooltip += $"\nWarning: {model.Warning}";
            }
            ImGui.SetTooltip(tooltip);
        }

        ImGui.TableNextColumn();
        if (string.IsNullOrWhiteSpace(model.ActionButtonLabel))
        {
            MaidIcon.Draw(FontAwesomeIcon.Times, p.TextMuted);
        }
        else if (MaidButton.Small(
                     FontAwesomeIcon.ArrowRight,
                     ShortActionLabel(model.ActionButtonLabel),
                     theme,
                     active: true,
                     id: $"act_{model.Id}"))
        {
            onAction?.Invoke();
        }
    }

    private static string ShortActionLabel(string label)
    {
        if (label.Contains("Appraisal", StringComparison.OrdinalIgnoreCase)
            || label.Contains("Selling", StringComparison.OrdinalIgnoreCase))
        {
            return "Review";
        }

        if (label.Contains("Organizer", StringComparison.OrdinalIgnoreCase))
        {
            return "Open";
        }

        return "Go";
    }
}
