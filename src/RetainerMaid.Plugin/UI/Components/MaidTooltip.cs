using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Components;

/// <summary>
/// Rich, legible Gothic Maid item tooltip presenting FFXIV icon, metadata, market price &amp; velocity,
/// ownership evidence, protection/pin state, planned movement reason, and rule trace.
/// </summary>
public static class MaidTooltip
{
    public static void DrawItemTooltip(
        MaidTheme theme,
        MaidAssetProvider assets,
        ItemStack item,
        ItemMetadata? meta,
        string currentContainerName,
        string? plannedContainerName = null,
        PlannedItemPlacement? placement = null,
        StackLayoutOverride? stackOverride = null,
        UserItemOverride? itemOverride = null,
        MarketPriceEvaluation? priceEval = null,
        OwnershipAssessment? ownership = null,
        DispositionDecision? disposition = null,
        int? consolidatedDisplayQuantity = null,
        string? signerName = null,
        bool isGearsetLocked = false)
    {
        using var tip = ImRaii.Tooltip();
        if (!tip.Alive)
        {
            return;
        }

        var p = theme.Palette;
        var s = theme.Style;
        using var wrap = ImRaii.TextWrapPos(380f * s.Scale);

        var itemName = meta?.Name ?? $"Item #{item.ItemId}";
        var rarityColor = meta is not null ? MaidColors.GetRarityColor(meta.Rarity) : p.TextPrimary;
        var displayQty = consolidatedDisplayQuantity ?? item.Quantity;

        // Header: real FFXIV item icon + Name + HQ + Quantity
        if (meta is not null && assets.TryGetItemIcon(meta.IconId, item.IsHq, out var tex) && tex is not null)
        {
            var iconSz = 32f * s.Scale;
            ImGui.Image(tex.Handle, new Vector2(iconSz, iconSz));
            ImGui.SameLine(0, 8f * s.Scale);
        }

        using (ImRaii.Group())
        {
            var hqSuffix = item.IsHq ? " [HQ]" : string.Empty;
            ImGui.TextColored(rarityColor, $"{itemName}{hqSuffix}");
            var catName = !string.IsNullOrWhiteSpace(meta?.UiCategoryName) ? meta.UiCategoryName : "Uncategorized";
            var qtyDetail = consolidatedDisplayQuantity.HasValue && consolidatedDisplayQuantity.Value != item.Quantity
                ? $"Qty: {displayQty:N0} (merged from {item.Quantity:N0})"
                : $"Qty: {item.Quantity:N0}";
            ImGui.TextColored(p.TextSecondary, $"{catName}  •  {qtyDetail}  •  ID #{item.ItemId}");
        }

        MaidPanel.DrawLaceSeparator(theme);

        if (meta?.ItemId == CuratedArrangementRules.CeremonyInvitationItemId)
        {
            if (CuratedArrangementRules.TryGetCeremonyDate(item, out var ceremonyDate))
            {
                var expired = ceremonyDate.Date < DateTimeOffset.UtcNow.UtcDateTime.Date;
                ImGui.TextColored(expired ? MaidColors.StatusReview : MaidColors.StatusFresh,
                    $"Ceremony date: {ceremonyDate:yyyy-MM-dd} ({(expired ? "expired" : "upcoming")})");
            }
            else
            {
                ImGui.TextColored(p.TextMuted, "Ceremony date: not found in item data");
            }

            if (!string.IsNullOrWhiteSpace(signerName))
                ImGui.TextColored(p.TextSecondary, $"Signed by: {signerName}");
            else if (item.CrafterContentId != 0)
                ImGui.TextColored(p.TextMuted, $"Signed by: Unknown (Content ID {item.CrafterContentId})");
        }

        // Location & Planned Destination
        ImGui.TextColored(p.TextSecondary, $"Current: {currentContainerName} ({item.SubContainerKey}:{item.SlotIndex})");
        if (!string.IsNullOrWhiteSpace(plannedContainerName))
        {
            var isUserPinned = !string.IsNullOrWhiteSpace(stackOverride?.TargetContainerId)
                || !string.IsNullOrWhiteSpace(itemOverride?.PinnedContainerId);
            var (chgColor, chgIcon, chgLabel) = MaidTheme.DescribeChangeKind(
                placement?.ChangeKind ?? PlannedChangeKind.Unchanged,
                isUserPinned);
            MaidIcon.DrawInline(chgIcon, chgColor, $"{chgLabel}: {plannedContainerName}");
            if (!string.IsNullOrWhiteSpace(placement?.Reason))
            {
                ImGui.TextColored(p.TextMuted, $"Why: {placement.Reason}");
            }
        }

        // Protection & User Override notices
        var gearsetEvidence = ownership?.Evidences
            .FirstOrDefault(e => e.Source == OwnershipSource.Gearset && e.Status == OwnershipStatus.Owned);
        if (isGearsetLocked && gearsetEvidence is not null)
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.Lock,
                MaidColors.StatusLocked,
                FormatGearsetNotice(gearsetEvidence.Detail));
        }

        var isUserProtected = !isGearsetLocked
            && ((placement?.IsProtected == true)
                || (stackOverride?.IsProtectedOverride == true));
        if (isUserProtected)
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.ShieldAlt,
                MaidColors.StatusProtected,
                "User protected — excluded from manual and automatic movement.");
        }

        var isSystemProtected = itemOverride?.IsOffLimits == true
            || disposition?.Action == ItemDisposition.OffLimits
            || disposition?.Classification.HasTag(RetainerMaid.Core.Classification.ClassificationTags.Protected) == true;
        if (isSystemProtected)
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.ShieldAlt,
                MaidColors.StatusReview,
                "Safety protected — blocked from destructive actions only; movement stays available.");
        }

        if (stackOverride?.MarkedForGcTurnIn == true)
        {
            MaidIcon.DrawInline(FontAwesomeIcon.Gift, MaidColors.Gold, "Marked for GC Turn in");
        }
        if (stackOverride?.MarkedForNpcSale == true)
        {
            MaidIcon.DrawInline(FontAwesomeIcon.Coins, MaidColors.DiffNpcSale, "Marked for NPC sale");
        }
        if (stackOverride?.MarkedForDesynth == true)
        {
            MaidIcon.DrawInline(FontAwesomeIcon.Hammer, MaidColors.Lavender, "Marked for Desynthesis");
        }

        if (stackOverride?.IsAmbiguous == true)
        {
            MaidIcon.DrawInline(
                FontAwesomeIcon.ExclamationTriangle,
                MaidColors.StatusReview,
                $"Ambiguous Override: {stackOverride.AmbiguityReason}");
        }

        // Metadata attributes
        if (meta is not null)
        {
            var flags = new List<string>();
            if (meta.ItemLevel > 0) flags.Add($"iLvl {meta.ItemLevel}");
            if (meta.EquipLevel > 1) flags.Add($"Lv {meta.EquipLevel}");
            if (meta.IsUnique) flags.Add("Unique");
            if (meta.IsUntradable) flags.Add("Untradable");
            if (meta.IsCraftingIngredient) flags.Add("Crafting Mat");
            if (meta.IsArmoireEligible) flags.Add("Armoire Eligible");
            if (flags.Count > 0)
            {
                ImGui.TextColored(p.TextMuted, string.Join("  |  ", flags));
            }
        }

        // Market & Vendor intelligence
        ImGui.Spacing();
        var vendorUnit = meta?.VendorSellPrice ?? 0;
        var vendorTotal = (long)vendorUnit * displayQty;
        ImGui.TextColored(p.TextSecondary, $"Vendor: {vendorUnit:N0}g each ({vendorTotal:N0}g total)");

        if (meta?.IsUntradable == true || priceEval?.Reliability == MarketDataReliability.NonTradable)
        {
            ImGui.TextColored(p.TextMuted, "Market: Untradable");
        }
        else if (ItemTradeability.IsBound(item, meta))
        {
            ImGui.TextColored(p.TextMuted, "Market: Untradable (Bound)");
        }
        else if (priceEval?.Record is { } rec && rec.GetEstimatedUnitPrice(item.IsHq) is { } unitMarket)
        {
            var scopeLabel = priceEval.Scope == MarketScope.HomeWorld ? "Home World" : "Data Center";
            var relColor = priceEval.Reliability switch
            {
                MarketDataReliability.Fresh => MaidColors.StatusFresh,
                MarketDataReliability.Cached => MaidColors.StatusCached,
                _ => MaidColors.StatusStale,
            };
            var priceBasis = rec.AveragePurchasePrice3Days.HasValue
                || rec.AveragePurchasePrice3DaysNq.HasValue
                || rec.AveragePurchasePrice3DaysHq.HasValue
                ? "3d avg"
                : "est";
            ImGui.TextColored(relColor, $"Market ({scopeLabel}, {priceEval.Reliability}): {unitMarket:N0}g ({priceBasis})  •  Velocity: {rec.EffectiveVelocity:0.0}/day");
        }
        else
        {
            ImGui.TextColored(MaidColors.StatusStale, "Market: Not fetched / Missing (never treated as 0 gil)");
        }

        // Ownership evidence
        if (ownership is not null && (ownership.OverallStatus != OwnershipStatus.Unknown || ownership.Evidences.Count > 0))
        {
            ImGui.Spacing();
            var ownColor = ownership.Flags.HasFlag(OwnershipFlags.Protected)
                ? MaidColors.StatusProtected
                : ownership.Flags.HasFlag(OwnershipFlags.Redundant)
                    ? MaidColors.StatusReview
                    : MaidColors.StatusFresh;
            ImGui.TextColored(ownColor, $"Ownership: {ownership.Summary} ({ownership.HighestConfidence})");
            foreach (var ev in ownership.Evidences.Take(3))
            {
                ImGui.TextColored(p.TextMuted, $"  • [{ev.Source}] {ev.Detail}");
            }
        }

        // Classification tags, Disposition & Rule Trace
        if (disposition is not null)
        {
            ImGui.Spacing();
            var (dCol, dIcon, dLbl) = MaidTheme.DescribeDisposition(disposition.Action);
            ImGui.TextColored(p.TextSecondary, "Disposition:");
            ImGui.SameLine(0, 6f * s.Scale);
            MaidIcon.DrawInline(dIcon, dCol, $"{dLbl} ({disposition.Confidence:P0} confidence)");
            ImGui.TextColored(p.TextSecondary, disposition.Reason);

            if (disposition.Classification.Tags.Count > 0)
            {
                ImGui.TextColored(p.AccentSecondary, $"Tags: {string.Join(", ", disposition.Classification.Tags)}");
            }

            foreach (var safety in disposition.SafetyRestrictions)
            {
                MaidIcon.DrawInline(FontAwesomeIcon.ShieldAlt, MaidColors.StatusReview, safety);
            }

            if (disposition.Classification.Evaluations.Count > 0)
            {
                ImGui.TextColored(p.TextMuted, "Rule Trace:");
                foreach (var rule in disposition.Classification.Evaluations.Take(4))
                {
                    ImGui.TextColored(p.TextMuted, $"  [{rule.RuleId}] {rule.Explanation}");
                }
            }
        }
    }

    private static string FormatGearsetNotice(string detail)
    {
        const string prefix = "Member of gearset(s): ";
        var names = detail.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
            ? detail[prefix.Length..].TrimEnd('.')
            : detail.TrimEnd('.');
        return string.IsNullOrWhiteSpace(names)
            ? "Assigned to a gearset."
            : $"Gearset: {names}";
    }
}
