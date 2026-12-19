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

        MaidBadge.Draw(model.CategoryIcon, model.CategoryBadge, model.AccentColor, theme);
        ImGui.SameLine(0, 8f * s.Scale);
        ImGui.TextColored(p.TextPrimary, model.Title);
        ImGui.Spacing();

        ImGui.TextColored(model.AccentColor, model.ActionLabel.ToUpperInvariant());
        using (ImRaii.TextWrapPos(0f))
        {
            ImGui.TextColored(p.TextPrimary, model.Description);
        }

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

        if (!string.IsNullOrWhiteSpace(model.QuantityText))
        {
            ImGui.TextColored(p.TextSecondary, model.QuantityText);
        }

        if (!string.IsNullOrWhiteSpace(model.SlotsImpactText))
        {
            ImGui.TextColored(model.AccentColor, model.SlotsImpactText.ToUpperInvariant());
        }

        if (!string.IsNullOrWhiteSpace(model.SlotDetailText))
        {
            using (ImRaii.TextWrapPos(0f))
            {
                ImGui.TextColored(p.TextMuted, model.SlotDetailText!);
            }
        }

        if (!string.IsNullOrWhiteSpace(model.Warning))
        {
            MaidIcon.DrawInline(FontAwesomeIcon.ExclamationTriangle, MaidColors.StatusReview, model.Warning);
        }

        if (model.AffectedStacks.Count > 0)
        {
            ImGui.Spacing();
            var label = affectedExpanded
                ? $"Hide affected items##aff_{model.Id}"
                : $"Show affected items ({model.AffectedStacks.Count})##aff_{model.Id}";
            if (MaidButton.Small(label, theme, active: affectedExpanded))
            {
                toggleAffected = true;
            }

            if (affectedExpanded)
            {
                using var child = ImRaii.Child($"##affchild_{model.Id}", new Vector2(0, MathF.Min(220f, 28f * model.AffectedStacks.Count + 8f) * s.Scale), true);
                if (child)
                {
                    const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp;
                    using var table = ImRaii.Table($"##afftbl_{model.Id}", 5, flags);
                    if (table)
                    {
                        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("Count", ImGuiTableColumnFlags.WidthFixed, 70f * s.Scale);
                        ImGui.TableSetupColumn("Current", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("Proposed", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 100f * s.Scale);

                        foreach (var stack in model.AffectedStacks)
                        {
                            ImGui.TableNextRow();
                            ImGui.TableNextColumn();
                            if (stack.IconId is > 0 && assets.TryGetItemIcon(stack.IconId.Value, stack.IsHq, out var stackTex) && stackTex is not null)
                            {
                                ImGui.Image(stackTex.Handle, new Vector2(s.InlineIconSize, s.InlineIconSize));
                                ImGui.SameLine(0, 4f * s.Scale);
                            }
                            ImGui.TextColored(p.TextPrimary, stack.IsHq ? $"{stack.ItemName} HQ" : stack.ItemName);

                            ImGui.TableNextColumn();
                            ImGui.TextColored(p.TextSecondary, $"×{stack.Quantity}");

                            ImGui.TableNextColumn();
                            ImGui.TextColored(p.TextSecondary, stack.SourceContainerName);

                            ImGui.TableNextColumn();
                            ImGui.TextColored(p.TextSecondary, stack.DestinationContainerName ?? "—");

                            ImGui.TableNextColumn();
                            ImGui.TextColored(p.TextMuted, stack.ProtectionState);
                        }
                    }
                }
            }
        }

        if (!string.IsNullOrWhiteSpace(model.ActionButtonLabel)
            && MaidButton.Small($"{model.ActionButtonLabel}##act_{model.Id}", theme, active: true))
        {
            clicked = true;
        }

        return clicked;
    }
}
