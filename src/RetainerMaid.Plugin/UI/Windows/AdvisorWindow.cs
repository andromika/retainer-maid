using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>
/// "The Maid's Recommendation Book" — player-facing Advisor. Each card shows one action,
/// one plain-language description, affected item/stack counts and calculated slot impact.
/// Technical evidence is logged, never rendered in the normal Advisor UI.
/// </summary>
public sealed class AdvisorWindow
{
    private enum AdvisorFilterTab
    {
        All = 0,
        StorageAndConsolidation = 1,
        OwnershipAndDuplicates = 2,
        GlamourAndArmoire = 3,
        ValueAndTurnIns = 4,
        Snapshots = 5,
    }

    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadataService;
    private readonly OrganizerState _organizerState;
    private readonly Action<MaidNavSection> _onNavigate;
    private readonly AdvisoryAggregationService _aggregation = new();
    private readonly AdvisoryVisitGroupingService _visitGrouping = new();

    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();
    private IReadOnlyList<AdvisoryRecommendation> _advisories = [];

    private AdvisorFilterTab _selectedTab = AdvisorFilterTab.All;
    private string _searchQuery = string.Empty;
    private bool _bulkByRetainer = true;
    private readonly HashSet<string> _expandedAffected = new(StringComparer.Ordinal);
    private readonly HashSet<string> _collapsedGroups = new(StringComparer.Ordinal);

    public AdvisorWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadataService,
        OrganizerState organizerState,
        Action<MaidNavSection> onNavigate)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadataService = metadataService;
        _organizerState = organizerState;
        _onNavigate = onNavigate;
    }

    public void UpdateContext(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyList<AdvisoryRecommendation> advisories)
    {
        _state = state;
        _plan = plan;
        _dispositions = dispositions;
        _advisories = advisories;
    }

    public void Draw()
    {
        var theme = _themeManager.Current;

        if (_state is null || _state.CharacterContentId == 0)
        {
            MaidPanel.DrawMascotCallout(
                "##AdvEmptyChar",
                theme,
                _assets,
                MaidMascotExpression.Neutral,
                "The Maid's Recommendation Book is currently blank.",
                "Scan your character's containers on the Dashboard to compile tailored storage recommendations.");
            return;
        }

        var cards = BuildRecommendationCards(_state, _plan);
        var hasConcerns = cards.Count > 0 && cards.Any(c => !string.IsNullOrWhiteSpace(c.Card.Warning));

        var mood = cards.Count == 0
            ? MaidMascotExpression.Happy
            : (hasConcerns ? MaidMascotExpression.Concerned : MaidMascotExpression.Thinking);
        var headline = cards.Count == 0
            ? "No pending recommendations — every compartment is accounted for!"
            : "The Maid's Recommendation Book";
        var sub = cards.Count == 0
            ? "All items have clear dispositions and fresh snapshots."
            : "Each card shows the item, its current location and the proposed destination. Manual actions are never auto-executed.";

        MaidPanel.DrawMascotCallout("##AdvisorMascotBanner", theme, _assets, mood, headline, sub);

        ImGui.Spacing();
        DrawFilterBar(theme);
        MaidPanel.DrawLaceSeparator(theme);

        var query = _searchQuery.Trim();
        var filtered = cards
            .Where(c => MatchesTab(c.Tab, _selectedTab))
            .Where(c => string.IsNullOrEmpty(query) || MatchesSearch(c.Card, query))
            .ToList();

        using var scroll = ImRaii.Child("##AdvisorCardsScroll", new Vector2(0, 0), false);
        if (!scroll)
        {
            return;
        }

        if (_bulkByRetainer)
        {
            DrawBulkVisits(_state, theme);
            foreach (var entry in filtered.Where(c => !c.Card.Id.StartsWith("grp_", StringComparison.Ordinal)))
                DrawCard(entry.Card, entry.OnAction, theme);
            return;
        }

        if (filtered.Count == 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(theme.Palette.TextMuted, "No recommendation cards match the selected filter.");
            return;
        }

        var groups = filtered
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Card.GroupLabel) ? e.Card.Title : e.Card.GroupLabel, StringComparer.Ordinal)
            .ToList();

        for (var gIdx = 0; gIdx < groups.Count; gIdx++)
        {
            var group = groups[gIdx];
            var groupKey = group.Key;
            using var groupId = ImRaii.PushId($"advgrp_{groupKey}");

            var collapsed = _collapsedGroups.Contains(groupKey);
            var warningCount = group.Count(e => !string.IsNullOrWhiteSpace(e.Card.Warning));
            var summary = warningCount > 0 ? "Review details" : "Grouped suggestions";

            if (MaidButton.Icon(
                    collapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronDown,
                    theme,
                    "toggle",
                    collapsed ? "Expand group" : "Collapse group"))
            {
                if (!_collapsedGroups.Remove(groupKey))
                {
                    _collapsedGroups.Add(groupKey);
                }
                collapsed = _collapsedGroups.Contains(groupKey);
            }

            ImGui.SameLine(0, 6f * theme.Style.Scale);
            MaidPanel.DrawSectionHeader(groupKey, theme, summary, goldHighlight: warningCount > 0);

            if (!collapsed)
            {
                foreach (var entry in group)
                {
                    DrawCard(entry.Card, entry.OnAction, theme);
                }
            }

            if (gIdx < groups.Count - 1)
            {
                ImGui.Spacing();
            }
        }
    }

    private void DrawFilterBar(MaidTheme theme)
    {
        (AdvisorFilterTab Tab, string Label)[] tabs =
        [
            (AdvisorFilterTab.All, "All Notes"),
            (AdvisorFilterTab.StorageAndConsolidation, "Storage & Consolidation"),
            (AdvisorFilterTab.Snapshots, "Snapshots"),
            (AdvisorFilterTab.OwnershipAndDuplicates, "Ownership & Duplicates"),
            (AdvisorFilterTab.GlamourAndArmoire, "Glamour & Armoire"),
            (AdvisorFilterTab.ValueAndTurnIns, "Value & Turn-Ins"),
        ];

        foreach (var (tab, label) in tabs)
        {
            var estimatedWidth = ImGui.CalcTextSize(label).X + (28f * theme.Style.Scale);
            if (ImGui.GetCursorPosX() > 0f
                && ImGui.GetCursorPosX() + estimatedWidth > ImGui.GetWindowContentRegionMax().X - (6f * theme.Style.Scale))
            {
                ImGui.NewLine();
            }
            if (MaidButton.Small($"{label}##advt_{tab}", theme, active: _selectedTab == tab))
            {
                _selectedTab = tab;
            }
            ImGui.SameLine(0, 4f * theme.Style.Scale);
        }

        ImGui.NewLine();
        ImGui.Checkbox("Bulk by retainer visit", ref _bulkByRetainer);
        ImGui.SetNextItemWidth(MathF.Min(280f * theme.Style.Scale, ImGui.GetContentRegionAvail().X));
        ImGui.InputTextWithHint("##AdvSearch", "Filter ledger...", ref _searchQuery, 128);
        if (!string.IsNullOrWhiteSpace(_searchQuery))
        {
            ImGui.SameLine(0, 6f * theme.Style.Scale);
            if (MaidButton.Small("Clear##clearAdvSearch", theme))
            {
                _searchQuery = string.Empty;
            }
        }
    }

    private void DrawCard(RecommendationCardModel card, Action? action, MaidTheme theme)
    {
        if (RecommendationCard.Draw(card, theme, _assets, _expandedAffected.Contains(card.Id), out var toggle))
            action?.Invoke();
        if (toggle && !_expandedAffected.Remove(card.Id)) _expandedAffected.Add(card.Id);
        ImGui.Spacing();
    }

    private void DrawBulkVisits(CharacterInventoryState state, MaidTheme theme)
    {
        var query = _searchQuery.Trim();
        var recommendations = _advisories.Where(r => MatchesTab(StyleFor(r.Category).Tab, _selectedTab))
            .Where(r => query.Length == 0 || new[] { r.ItemName, r.ContainerName, r.SuggestedAction,
                    r.Reason, r.DestinationContainerName ?? "", FormatAdvisoryTitle(r.Category), FormatAdvisoryGroup(r.Category) }
                .Any(s => s.Contains(query, StringComparison.OrdinalIgnoreCase))
                || r.AffectedStacks.Any(s => s.ItemName.Contains(query, StringComparison.OrdinalIgnoreCase)
                    || s.SourceContainerName.Contains(query, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        var visits = _visitGrouping.Group(state, recommendations);
        if (visits.Count == 0 && _selectedTab != AdvisorFilterTab.Snapshots)
            ImGui.TextColored(theme.Palette.TextMuted, "No bulk actions match the selected filter.");
        foreach (var visit in visits)
        {
            var key = "visit_" + (visit.ContainerId ?? "other");
            using var id = ImRaii.PushId(key);
            var collapsed = _collapsedGroups.Contains(key);
            if (MaidButton.Icon(collapsed ? FontAwesomeIcon.ChevronRight : FontAwesomeIcon.ChevronDown,
                    theme, "toggle", collapsed ? "Expand visit" : "Collapse visit"))
            {
                if (!_collapsedGroups.Remove(key)) _collapsedGroups.Add(key);
                collapsed = _collapsedGroups.Contains(key);
            }
            ImGui.SameLine(0, 6f * theme.Style.Scale);
            MaidPanel.DrawSectionHeader(visit.ContainerId is null ? visit.Name : $"Visit: {visit.Name}",
                theme, $"{visit.Actions.Count} action groups");
            if (collapsed) continue;
            for (var i = 0; i < visit.Actions.Count; i++)
            {
                var action = visit.Actions[i];
                var first = action.Stacks[0];
                var (_, icon, badge, accent) = StyleFor(action.Category);
                var step = action.Step switch
                {
                    AdvisoryVisitStep.Withdraw => "Withdraw",
                    AdvisoryVisitStep.Deposit => "Deposit",
                    AdvisoryVisitStep.AtRetainer => "At retainer",
                    _ => action.Action,
                };
                var destination = first.DestinationContainerName ?? action.Destination;
                var card = new RecommendationCardModel
                {
                    Id = $"{key}_{i}",
                    Title = $"{step} · {FormatAdvisoryTitle(action.Category)}",
                    ActionLabel = action.Action,
                    Description = (action.Step == AdvisoryVisitStep.Deposit
                        ? "Deposit after the items have been collected from their source."
                        : action.Step == AdvisoryVisitStep.Withdraw
                            ? "Collect these items during this retainer visit before continuing the suggested action."
                            : "Review the suggested action and affected stacks.")
                        + " " + string.Join(" ", action.Reasons),
                    CategoryBadge = badge, CategoryIcon = icon, AccentColor = accent,
                    IconId = first.IconId, IsHq = first.IsHq,
                    SubjectText = first.ItemName + (action.Stacks.Count > 1 ? $" +{action.Stacks.Count - 1} more" : ""),
                    SourceText = visit.ContainerId is null ? first.SourceContainerName : visit.Name, DestinationText = destination,
                    QuantityText = $"{action.Stacks.Count} stacks · {action.Stacks.Sum(s => s.Quantity)} items",
                    Warning = string.Join(" ", action.Warnings
                        .Concat(action.IsDeferred ? ["Deferred recommendation."] : [])
                        .Concat(action.SafetyStatus == AdvisorySafetyStatus.Protected ? ["Protected item."] : [])),
                    AffectedStacks = action.Stacks, ActionButtonLabel = "Locate",
                };
                DrawCard(card, () => NavigateBulkAction(action), theme);
            }
            ImGui.Spacing();
        }
    }

    private void NavigateBulkAction(AdvisoryVisitAction action)
    {
        if (action.Category == AdvisoryCategory.NpcSale)
        {
            _onNavigate(MaidNavSection.Selling);
            return;
        }
        if (!SlotKeyReference.TryParse(action.Stacks[0].SlotKey, out var reference)) return;
        _organizerState.FocusSlotKey(reference, action.Stacks[0].DestinationContainerId,
            action.Category is AdvisoryCategory.Relocation or AdvisoryCategory.Consolidation
                ? OrganizerViewMode.Planned : OrganizerViewMode.Original);
        _onNavigate(MaidNavSection.Organizer);
    }

    private static bool MatchesTab(AdvisorFilterTab itemTab, AdvisorFilterTab activeTab)
        => activeTab == AdvisorFilterTab.All || itemTab == activeTab;

    private static bool MatchesSearch(RecommendationCardModel card, string query)
        => card.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || card.ActionLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
            || card.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
            || card.SubjectText.Contains(query, StringComparison.OrdinalIgnoreCase)
            || card.SourceText.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (card.DestinationText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || card.AffectedStacks.Any(s => s.ItemName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || s.SourceContainerName.Contains(query, StringComparison.OrdinalIgnoreCase));

    private List<(AdvisorFilterTab Tab, RecommendationCardModel Card, Action? OnAction)> BuildRecommendationCards(
        CharacterInventoryState state,
        ReorganizationPlan? plan)
    {
        var list = new List<(AdvisorFilterTab, RecommendationCardModel, Action?)>();

        // Retainer snapshot freshness cards.
        foreach (var entry in ContainerOrdering.OrderContainerEntries(state.Containers))
        {
            var snap = entry.Snapshot;
            if (snap.Type == ContainerType.Retainer && snap.IsAvailable && entry.Freshness is SnapshotFreshness.Stale or SnapshotFreshness.Unknown)
            {
                var description = snap.CapturedAtUtc.HasValue
                    ? "This retainer snapshot is old. Visit a Summoning Bell to refresh it."
                    : "This retainer has not been scanned yet. Open it at a Summoning Bell.";
                list.Add((
                    AdvisorFilterTab.Snapshots,
                    new RecommendationCardModel
                    {
                        Id = $"stale_{snap.ContainerId}",
                        Title = "Stale retainer snapshot",
                        GroupLabel = "Retainer snapshots",
                        ActionLabel = "Review",
                        Description = description,
                        CategoryBadge = entry.Freshness.ToString().ToUpperInvariant(),
                        CategoryIcon = FontAwesomeIcon.Clock,
                        AccentColor = MaidColors.StatusStale,
                        SubjectText = snap.DisplayName,
                        SourceText = "Retainer snapshot",
                        DestinationText = "Summoning Bell refresh",
                        SlotsImpactText = "Slot impact unavailable",
                        Warning = "Cached data is shown for awareness only.",
                    },
                    null));
            }
        }

        // Aggregated recommendation cards from AdvisoryService.
        _ = plan;
        foreach (var group in _aggregation.Aggregate(_advisories))
        {
            var (tab, icon, badge, accent) = StyleFor(group.Category);
            var firstStack = group.AffectedStacks.FirstOrDefault();
            if (group.Category == AdvisoryCategory.Consolidation && _plan is not null)
            {
                // Target the visible consolidation anchor, never an absorbed ghost stack.
                var absorbed = _plan.Layout.Placements
                    .Where(p => !string.IsNullOrWhiteSpace(p.ConsolidateIntoSlotKey))
                    .Select(p => OwnershipAssessment.MakeSlotKey(
                        p.OriginalStack.ContainerId,
                        p.OriginalStack.SubContainerKey,
                        p.OriginalStack.SlotIndex))
                    .ToHashSet(StringComparer.Ordinal);
                firstStack = group.AffectedStacks.FirstOrDefault(s => !absorbed.Contains(s.SlotKey)) ?? firstStack;
            }
            var targetSlotKey = firstStack?.SlotKey;

            string? actionLabel = null;
            Action? onAction = null;
            if (group.Category is AdvisoryCategory.Relocation or AdvisoryCategory.Consolidation)
            {
                actionLabel = "Open Organizer Cabinet";
                if (targetSlotKey is not null && SlotKeyReference.TryParse(targetSlotKey, out var referenceStorage))
                {
                    var destinationId = firstStack?.DestinationContainerId
                        ?? group.Recommendations.FirstOrDefault()?.DestinationContainerId;
                    var viewMode = group.Category == AdvisoryCategory.Consolidation
                        ? OrganizerViewMode.Diff
                        : OrganizerViewMode.Planned;
                    var movementFilter = group.Category == AdvisoryCategory.Consolidation
                        ? OrganizerMovementFilter.ConsolidatingOnly
                        : (OrganizerMovementFilter?)null;
                    onAction = () =>
                    {
                        _organizerState.FocusSlotKey(
                            referenceStorage,
                            destinationId,
                            viewMode,
                            movementFilter);
                        _onNavigate(MaidNavSection.Organizer);
                    };
                }
            }
            else if (group.Category == AdvisoryCategory.NpcSale)
            {
                actionLabel = "Open Appraisal Counter";
                onAction = () => _onNavigate(MaidNavSection.Selling);
            }
            else if (targetSlotKey is not null && SlotKeyReference.TryParse(targetSlotKey, out var referenceLocate))
            {
                actionLabel = "Locate";
                var destinationId = firstStack?.DestinationContainerId;
                onAction = () =>
                {
                    _organizerState.FocusSlotKey(
                        referenceLocate,
                        destinationId,
                        OrganizerViewMode.Original);
                    _onNavigate(MaidNavSection.Organizer);
                };
            }

            list.Add((
                tab,
                new RecommendationCardModel
                {
                    Id = $"grp_{group.Id}",
                    Title = FormatAdvisoryTitle(group.Category),
                    GroupLabel = FormatAdvisoryGroup(group.Category),
                    ActionLabel = group.Action,
                    Description = group.Description,
                    CategoryBadge = badge,
                    CategoryIcon = icon,
                    AccentColor = accent,
                    IconId = firstStack?.IconId,
                    IsHq = firstStack?.IsHq ?? false,
                    SubjectText = BuildSubjectText(group),
                    SourceText = BuildSourceText(group),
                    DestinationText = group.SuggestedDestination ?? group.Action,
                    QuantityText = BuildQuantityText(group),
                    SlotsImpactText = BuildSlotsImpactText(group),
                    SlotDetailText = BuildSlotDetailText(group),
                    Warning = group.Warnings.Count > 0 ? string.Join(" ", group.Warnings) : null,
                    ActionButtonLabel = actionLabel,
                    NavigationSlotKey = targetSlotKey,
                    AffectedStacks = group.AffectedStacks,
                },
                onAction));
        }

        // Deferred categories stay visible as clearly marked placeholders, without misleading recommendations.
        list.Add((
            AdvisorFilterTab.ValueAndTurnIns,
            new RecommendationCardModel
            {
                Id = "deferred_gc",
                Title = FormatAdvisoryTitle(AdvisoryCategory.GrandCompanyExpertDelivery),
                GroupLabel = FormatAdvisoryGroup(AdvisoryCategory.GrandCompanyExpertDelivery),
                ActionLabel = "Deferred",
                Description = "This recommendation is not active yet. It waits for a verified ItemId catalog.",
                CategoryBadge = "GC EXPERT DELIVERY",
                CategoryIcon = FontAwesomeIcon.Coins,
                AccentColor = MaidColors.StatusCached,
                SlotsImpactText = "Slot impact unavailable",
            },
            null));
        if (!_advisories.Any(a => a.Category == AdvisoryCategory.Desynthesis))
        {
            list.Add((
                AdvisorFilterTab.ValueAndTurnIns,
                new RecommendationCardModel
                {
                    Id = "deferred_desynth",
                    Title = FormatAdvisoryTitle(AdvisoryCategory.Desynthesis),
                    GroupLabel = FormatAdvisoryGroup(AdvisoryCategory.Desynthesis),
                    ActionLabel = "Deferred",
                    Description = "This recommendation is not active yet. It waits for a verified ItemId catalog.",
                    CategoryBadge = "DESYNTHESIS",
                    CategoryIcon = FontAwesomeIcon.Hammer,
                    AccentColor = MaidColors.StatusCached,
                    SlotsImpactText = "Slot impact unavailable",
                },
                null));
        }

        return list;
    }

    private static string BuildSubjectText(AdvisoryGroup group)
    {
        var stacks = group.AffectedStacks;
        if (stacks.Count == 0)
        {
            return StorageGroupResolver.DisplayName(group.StorageGroup);
        }

        return stacks.Count == 1
            ? stacks[0].ItemName
            : $"{stacks[0].ItemName} +{stacks.Count - 1} more";
    }

    private static string BuildSourceText(AdvisoryGroup group)
    {
        var sources = group.SourceContainerNames;
        if (sources.Count == 0)
        {
            return string.Empty;
        }

        return sources.Count == 1
            ? sources[0]
            : $"{sources[0]} +{sources.Count - 1} more";
    }

    private static string FormatAdvisoryGroup(AdvisoryCategory category) => category switch
    {
        AdvisoryCategory.Relocation => "Storage & consolidation",
        AdvisoryCategory.Consolidation => "Storage & consolidation",
        AdvisoryCategory.Armoire => "Armoire storage",
        AdvisoryCategory.GlamourDresser => "Glamour Dresser",
        AdvisoryCategory.OwnershipReview => "Ownership & duplicates",
        AdvisoryCategory.DomanEnclave => "Doman Enclave",
        AdvisoryCategory.NpcSale => "Value & turn-ins",
        AdvisoryCategory.CalamitySalvager => "Salvager reclaimables",
        AdvisoryCategory.GrandCompanyExpertDelivery => "GC Expert Delivery",
        AdvisoryCategory.Desynthesis => "Desynthesis",
        AdvisoryCategory.CuratedReview => "Curated reviews",
        _ => "Manual advisories",
    };

    private static string FormatAdvisoryTitle(AdvisoryCategory category) => category switch
    {
        AdvisoryCategory.Relocation => "Misplaced stacks across compartments",
        AdvisoryCategory.Consolidation => "Split stacks ready for consolidation",
        AdvisoryCategory.Armoire => "Armoire storage migration eligible",
        AdvisoryCategory.GlamourDresser => "Glamour Dresser consolidation candidate",
        AdvisoryCategory.GrandCompanyExpertDelivery => "Grand Company Expert Delivery candidate",
        AdvisoryCategory.DomanEnclave => "Doman Enclave donation commodity",
        AdvisoryCategory.NpcSale => "Vendor value opportunity",
        AdvisoryCategory.CalamitySalvager => "Reclaimable via Calamity Salvager",
        AdvisoryCategory.Desynthesis => "Desynthesis skill/material opportunity",
        AdvisoryCategory.CuratedReview => "Curated arrangement review",
        AdvisoryCategory.OwnershipReview => "Potential duplicate ownership — review required",
        _ => "Manual storage recommendation",
    };

    private static string BuildQuantityText(AdvisoryGroup group)
    {
        if (group.TotalQuantity <= 0 || group.StackCount <= 0)
        {
            return string.Empty;
        }

        var stacks = group.StackCount == 1 ? "1 stack" : $"{group.StackCount} stacks";
        var items = group.TotalQuantity == 1 ? "1 item" : $"{group.TotalQuantity} items";
        return $"{items} · {stacks}";
    }

    private static string BuildSlotsImpactText(AdvisoryGroup group)
    {
        if (!group.IsSlotImpactKnown)
        {
            return "Slot impact unavailable";
        }

        if (group.SlotsFreed <= 0)
        {
            return "No slot change";
        }

        if (group.Category == AdvisoryCategory.Relocation)
        {
            if (group.PlayerInventorySlotsFreed > 0)
            {
                return $"{group.PlayerInventorySlotsFreed} player inventory slots freed";
            }

            if (group.RetainerSlotsFreed > 0)
            {
                return $"{group.RetainerSlotsFreed} retainer slots freed";
            }
        }

        return $"Frees {group.SlotsFreed} slots";
    }

    private static string? BuildSlotDetailText(AdvisoryGroup group)
    {
        if (!group.IsSlotImpactKnown)
        {
            return null;
        }

        if (group.Category == AdvisoryCategory.Relocation && group.SlotsConsumedAtDestination > 0)
        {
            return $"Uses {group.SlotsConsumedAtDestination} slot(s) in the destination. Total storage capacity is unchanged.";
        }

        if (group.Category == AdvisoryCategory.Consolidation && !string.IsNullOrWhiteSpace(group.SlotImpactNote))
        {
            return group.SlotImpactNote;
        }

        return null;
    }

    private static (AdvisorFilterTab Tab, FontAwesomeIcon Icon, string Badge, Vector4 Accent) StyleFor(AdvisoryCategory category) => category switch
    {
        AdvisoryCategory.Relocation => (AdvisorFilterTab.StorageAndConsolidation, FontAwesomeIcon.ArrowRight, "RELOCATION", MaidColors.Rose),
        AdvisoryCategory.Consolidation => (AdvisorFilterTab.StorageAndConsolidation, FontAwesomeIcon.Compress, "CONSOLIDATION", MaidColors.DiffConsolidation),
        AdvisoryCategory.Armoire => (AdvisorFilterTab.GlamourAndArmoire, FontAwesomeIcon.WandSparkles, "ARMOIRE", MaidColors.Lavender),
        AdvisoryCategory.GlamourDresser => (AdvisorFilterTab.GlamourAndArmoire, FontAwesomeIcon.Tshirt, "GLAMOUR DRESSER", MaidColors.Lavender),
        AdvisoryCategory.DomanEnclave => (AdvisorFilterTab.ValueAndTurnIns, FontAwesomeIcon.Gift, "DOMAN ENCLAVE", MaidColors.Gold),
        AdvisoryCategory.NpcSale => (AdvisorFilterTab.ValueAndTurnIns, FontAwesomeIcon.Coins, "APPRAISAL", MaidColors.SellingNpcCandidate),
        AdvisoryCategory.GrandCompanyExpertDelivery => (AdvisorFilterTab.ValueAndTurnIns, FontAwesomeIcon.Coins, "GC EXPERT DELIVERY", MaidColors.Gold),
        AdvisoryCategory.Desynthesis => (AdvisorFilterTab.ValueAndTurnIns, FontAwesomeIcon.Hammer, "DESYNTHESIS", MaidColors.Lavender),
        AdvisoryCategory.CuratedReview => (AdvisorFilterTab.ValueAndTurnIns, FontAwesomeIcon.ExclamationTriangle, "CURATED REVIEW", MaidColors.StatusReview),
        AdvisoryCategory.CalamitySalvager => (AdvisorFilterTab.OwnershipAndDuplicates, FontAwesomeIcon.Recycle, "SALVAGER RECLAIMABLE", MaidColors.StatusCached),
        _ => (AdvisorFilterTab.OwnershipAndDuplicates, FontAwesomeIcon.QuestionCircle, "OWNERSHIP / DUPLICATE", MaidColors.StatusReview),
    };
}
