using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

public sealed class RecommendationCardModel
{
    public required string Id { get; init; }
    public required string Title { get; init; }
    public string GroupLabel { get; init; } = "Recommendations";
    public required string ActionLabel { get; init; }
    public required string Description { get; init; }
    public required string CategoryBadge { get; init; }
    public FontAwesomeIcon CategoryIcon { get; init; } = FontAwesomeIcon.None;
    public Vector4 AccentColor { get; init; } = MaidColors.Lavender;
    public ushort? IconId { get; init; }
    public bool IsHq { get; init; }
    public string SubjectText { get; init; } = string.Empty;
    public string SourceText { get; init; } = string.Empty;
    public string? DestinationText { get; init; }
    public string QuantityText { get; init; } = string.Empty;
    public string SlotsImpactText { get; init; } = string.Empty;
    public string? SlotDetailText { get; init; }
    public string? Warning { get; init; }
    public string? ActionButtonLabel { get; init; }
    public string? NavigationSlotKey { get; init; }
    public IReadOnlyList<AdvisoryAffectedStack> AffectedStacks { get; init; } = [];
}

/// <summary>
/// Player-facing recommendation card. The item, current location and proposed destination
/// are presented together on one horizontal row; technical evidence is never rendered here.
/// </summary>
public static class RecommendationCard
{
    public static bool Draw(
        RecommendationCardModel model,
        MaidTheme theme,
        MaidAssetProvider assets,
        bool affectedExpanded,
        out bool toggleAffected)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var clicked = false;
        toggleAffected = false;

        using var card = MaidPanel.BeginCard($"##rec_{model.Id}", theme, Vector2.Zero, border: true);
        // A little more room keeps the book-like recommendation cards readable while
        // preserving the item route as the visual centerpiece.
        MaidBadge.Draw(model.CategoryIcon, model.CategoryBadge, model.AccentColor, theme);
        ImGui.SameLine(0, 8f * s.Scale);
        ImGui.TextColored(p.TextPrimary, model.Title);
        var actionWidth = ImGui.CalcTextSize(model.ActionLabel).X;
        var remain = MaidPanel.GetContentWidth(theme);
        if (remain > actionWidth + 12f * s.Scale)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + remain - actionWidth);
        }
        ImGui.TextColored(model.AccentColor, model.ActionLabel);
        ImGui.Spacing();

        // [Item] [Location] -> [Destination], kept on one horizontal row.
        var hasMoved = false;
        if (model.IconId is > 0 && assets.TryGetItemIcon(model.IconId.Value, model.IsHq, out var tex) && tex is not null)
        {
            ImGui.Image(tex.Handle, new Vector2(s.InlineIconSize, s.InlineIconSize));
            hasMoved = true;
        }

        if (!string.IsNullOrWhiteSpace(model.SubjectText))
        {
            if (hasMoved)
            {
                ImGui.SameLine(0, 6f * s.Scale);
            }

            ImGui.TextColored(p.AccentPrimary, model.SubjectText);
            hasMoved = true;
        }

        if (!string.IsNullOrWhiteSpace(model.SourceText))
        {
            if (hasMoved)
            {
                ImGui.SameLine(0, 8f * s.Scale);
            }

            ImGui.TextColored(p.TextSecondary, model.SourceText);
            hasMoved = true;
        }

        if (!string.IsNullOrWhiteSpace(model.DestinationText))
        {
            if (hasMoved)
            {
                ImGui.SameLine(0, 8f * s.Scale);
            }

            MaidIcon.DrawInline(FontAwesomeIcon.ArrowRight, p.TextSecondary, model.DestinationText);
        }

        ImGui.Spacing();
        // Metrics form their own quiet ledger row rather than crowding the item route.
        if (!string.IsNullOrWhiteSpace(model.QuantityText))
        {
            ImGui.SameLine(0, 18f * s.Scale);
            ImGui.TextColored(p.TextSecondary, model.QuantityText);
        }
        if (!string.IsNullOrWhiteSpace(model.SlotsImpactText))
        {
            ImGui.SameLine(0, 16f * s.Scale);
            ImGui.TextColored(model.AccentColor, model.SlotsImpactText);
        }
        if (!string.IsNullOrWhiteSpace(model.SlotDetailText))
        {
            ImGui.SameLine(0, 16f * s.Scale);
            ImGui.TextColored(p.TextMuted, model.SlotDetailText!);
        }

        using (ImRaii.TextWrapPos(0f))
        {
            ImGui.Spacing();
            ImGui.TextColored(p.TextSecondary, model.Description);
        }

        if (!string.IsNullOrWhiteSpace(model.Warning))
        {
            MaidIcon.DrawInline(FontAwesomeIcon.ExclamationTriangle, MaidColors.StatusReview, model.Warning);
        }

        if (model.AffectedStacks.Count > 0)
        {
            ImGui.Spacing();
            if (model.AffectedStacks.Count == 1)
            {
                DrawAffectedStackRoute(model.AffectedStacks[0], assets, theme);
            }
            else
            {
                var label = affectedExpanded
                    ? $"Hide affected items##aff_{model.Id}"
                    : $"Show affected items ({model.AffectedStacks.Count})##aff_{model.Id}";
                if (MaidButton.Small(label, theme, active: affectedExpanded))
                {
                    toggleAffected = true;
                }

                if (affectedExpanded)
                {
                    using var child = ImRaii.Child($"##affchild_{model.Id}", new Vector2(0, MathF.Min(220f, 26f * model.AffectedStacks.Count + 8f) * s.Scale), true);
                    if (child)
                    {
                        foreach (var stack in model.AffectedStacks)
                        {
                            DrawAffectedStackRoute(stack, assets, theme);
                        }
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(model.ActionButtonLabel))
        {
            var label = model.ActionButtonLabel!;
            var width = ImGui.CalcTextSize(label).X + 20f * s.Scale;
            var avail = MaidPanel.GetContentWidth(theme);
            ImGui.Spacing();
            if (avail > width + 12f * s.Scale) ImGui.SameLine(ImGui.GetCursorPosX() + avail - width);
            if (MaidButton.Small($"{label}##act_{model.Id}", theme, active: true)) clicked = true;
        }

        return clicked;
    }

    private static void DrawAffectedStackRoute(AdvisoryAffectedStack stack, MaidAssetProvider assets, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var hasPrevious = false;
        if (stack.IconId is > 0 && assets.TryGetItemIcon(stack.IconId.Value, stack.IsHq, out var texture) && texture is not null)
        {
            ImGui.Image(texture.Handle, new Vector2(s.InlineIconSize, s.InlineIconSize));
            hasPrevious = true;
        }

        if (hasPrevious)
        {
            ImGui.SameLine(0, 5f * s.Scale);
        }

        var displayName = stack.IsHq ? $"{stack.ItemName} HQ" : stack.ItemName;
        if (stack.Quantity > 1 && (stack.Detail is null || !stack.Detail.Contains($"x{stack.Quantity}", StringComparison.Ordinal)))
        {
            displayName = $"{displayName} x{stack.Quantity}";
        }

        ImGui.TextColored(p.AccentPrimary, displayName);
        ImGui.SameLine(0, 8f * s.Scale);
        ImGui.TextColored(p.TextSecondary, stack.SourceContainerName);
        if (!string.IsNullOrWhiteSpace(stack.Detail))
        {
            ImGui.SameLine(0, 8f * s.Scale);
            ImGui.TextColored(p.TextMuted, $"· {stack.Detail}");
        }
        else if (!string.IsNullOrWhiteSpace(stack.DestinationContainerName))
        {
            ImGui.SameLine(0, 6f * s.Scale);
            MaidIcon.DrawInline(FontAwesomeIcon.ArrowRight, p.TextSecondary, stack.DestinationContainerName);
        }
    }
}
