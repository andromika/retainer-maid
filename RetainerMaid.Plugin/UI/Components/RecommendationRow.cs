using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>Compact one-line recommendation row (kept for dense lists).</summary>
public static class RecommendationRow
{
    public static void Draw(
        RecommendationCardModel model,
        MaidTheme theme,
        MaidAssetProvider assets,
        Action? onAction)
    {
        _ = assets;
        var p = theme.Palette;

        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        MaidIcon.Draw(FontAwesomeIcon.Box, p.TextMuted);

        ImGui.TableNextColumn();
        ImGui.TextColored(model.AccentColor, model.ActionLabel);
        ImGui.SameLine(0, 6f);
        ImGui.TextColored(p.TextPrimary, model.Description);

        ImGui.TableNextColumn();
        if (string.IsNullOrWhiteSpace(model.ActionButtonLabel))
        {
            MaidIcon.Draw(FontAwesomeIcon.Times, p.TextMuted);
        }
        else if (MaidButton.Small($"{model.ActionButtonLabel}##rowact_{model.Id}", theme, active: true))
        {
            onAction?.Invoke();
        }
    }
}
