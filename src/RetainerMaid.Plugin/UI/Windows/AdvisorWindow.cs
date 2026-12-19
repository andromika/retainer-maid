using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>
/// "The Maid's Recommendation Book" — fantasy-ledger Advisor presenting explainable
/// storage, consolidation, snapshot freshness, ownership, market, and manual migration cards (Section 8).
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

    private const int CompactGroupThreshold = 5;

    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadataService;
    private readonly OrganizerState _organizerState;
    private readonly Action<MaidNavSection> _onNavigate;

    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();
    private IReadOnlyList<AdvisoryRecommendation> _advisories = [];

    private AdvisorFilterTab _selectedTab = AdvisorFilterTab.All;
    private string _searchQuery = string.Empty;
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
        var s = theme.Style;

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

        // Contextual Maid Mascot header
        var hasConcerns = cards.Any(c => !string.IsNullOrWhiteSpace(c.Card.Warning));
        var mood = cards.Count == 0
            ? MaidMascotExpression.Happy
            : (hasConcerns ? MaidMascotExpression.Concerned : MaidMascotExpression.Thinking);

        var headline = cards.Count == 0
            ? "No pending recommendations — every compartment is accounted for!"
            : $"The Maid's Recommendation Book ({cards.Count} entry/entries)";
        var sub = cards.Count == 0
            ? "All items have clear dispositions and fresh snapshots."
            : "Advisory entries explain the evidence and rule trace behind each suggestion. Manual advisories are never auto-executed.";

        MaidPanel.DrawMascotCallout("##AdvisorMascotBanner", theme, _assets, mood, headline, sub);

        ImGui.Spacing();

        // Filter strip + search
        DrawFilterBar(theme);
        MaidPanel.DrawLaceSeparator(theme);

        var query = _searchQuery.Trim();
        var filtered = cards
            .Where(c => MatchesTab(c.Tab, _selectedTab))
            .Where(c => string.IsNullOrEmpty(query)
                || c.Card.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                || c.Card.SubjectLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
                || c.Card.Explanation.Contains(query, StringComparison.OrdinalIgnoreCase)
                || c.Card.CategoryBadge.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        using var scroll = ImRaii.Child("##AdvisorCardsScroll", new Vector2(0, 0), false);
        if (!scroll)
        {
            return;
        }

        if (filtered.Count == 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(theme.Palette.TextMuted, "No recommendation cards match the selected filter.");
            return;
        }

        // Group recommendations by kind (e.g. "Armoire storage"). Small groups keep the original
        // full card design; larger groups switch to compact rows under the same collapsible header.
        var groups = filtered
            .GroupBy(e => string.IsNullOrWhiteSpace(e.Card.GroupLabel) ? e.Card.Title : e.Card.GroupLabel, StringComparer.Ordinal)
            .ToList();

        for (var gIdx = 0; gIdx < groups.Count; gIdx++)
        {
            var group = groups[gIdx];
            var groupKey = group.Key;
            var groupCount = group.Count();
            using var groupId = ImRaii.PushId($"advgrp_{groupKey}");

            var collapsed = _collapsedGroups.Contains(groupKey);
            var warningCount = group.Count(e => !string.IsNullOrWhiteSpace(e.Card.Warning));
            var summary = warningCount > 0
                ? $"{groupCount} entries · {warningCount} warning(s)"
                : $"{groupCount} entries";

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

            ImGui.SameLine(0, 6f * s.Scale);
            MaidPanel.DrawSectionHeader(groupKey, theme, summary, goldHighlight: warningCount > 0);

            if (!collapsed)
            {
                if (groupCount < CompactGroupThreshold)
                {
                    foreach (var entry in group)
                    {
                        if (RecommendationCard.Draw(entry.Card, theme, _assets))
                        {
                            entry.OnAction?.Invoke();
                        }
                        ImGui.Spacing();
                    }
                }
                else
                {
                    const ImGuiTableFlags flags = ImGuiTableFlags.RowBg | ImGuiTableFlags.SizingStretchProp;
                    using var table = ImRaii.Table("##rows", 3, flags, new Vector2(0, 0));
                    if (table)
                    {
                        ImGui.TableSetupColumn("Icon", ImGuiTableColumnFlags.WidthFixed, MathF.Max(22f, s.InlineIconSize + 4f));
                        ImGui.TableSetupColumn("Recommendation", ImGuiTableColumnFlags.WidthStretch);
                        ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 92f * s.Scale);

                        foreach (var entry in group)
                        {
                            RecommendationRow.Draw(entry.Card, theme, _assets, entry.OnAction);
                        }
                    }
                }
            }

            if (gIdx < groups.Count - 1)
            {
                ImGui.Spacing();
            }
        }

        _ = s;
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
            if (MaidButton.Small($"{label}##advt_{tab}", theme, active: _selectedTab == tab))
            {
                _selectedTab = tab;
            }
            ImGui.SameLine();
        }

        ImGui.SetNextItemWidth(210f * theme.Style.Scale);
        ImGui.InputTextWithHint("##AdvSearch", "Filter ledger...", ref _searchQuery, 128);
    }

    private static bool MatchesTab(AdvisorFilterTab itemTab, AdvisorFilterTab activeTab)
        => activeTab == AdvisorFilterTab.All || itemTab == activeTab;

    private List<(AdvisorFilterTab Tab, RecommendationCardModel Card, Action? OnAction)> BuildRecommendationCards(
        CharacterInventoryState state,
        ReorganizationPlan? plan)
    {
        var list = new List<(AdvisorFilterTab, RecommendationCardModel, Action?)>();

        // 1. Stale or unscanned retainer snapshots
        foreach (var entry in state.Containers)
        {
            var snap = entry.Snapshot;
            if (snap.Type == ContainerType.Retainer && snap.IsAvailable && entry.Freshness is SnapshotFreshness.Stale or SnapshotFreshness.Unknown)
            {
                var ageNote = snap.CapturedAtUtc.HasValue
                    ? $"Last scanned {snap.CapturedAtUtc.Value:yyyy-MM-dd HH:mm} UTC."
                    : "Retainer has not yet been opened at a Summoning Bell.";

                list.Add((
                    AdvisorFilterTab.Snapshots,
                    new RecommendationCardModel
                    {
                        Id = $"stale_{snap.ContainerId}",
                        Title = "Stale retainer snapshot",
                        GroupLabel = "Retainer snapshots",
                        CategoryIcon = FontAwesomeIcon.Clock,
                        CategoryBadge = entry.Freshness.ToString().ToUpperInvariant(),
                        SubjectLabel = snap.DisplayName,
                        Explanation = $"{ageNote} Cached data is shown for awareness, but live verification is required before moving items.",
                        Confidence = 1.0f,
                        Evidence = $"Container freshness state = {entry.Freshness}",
                        RequiredUserAction = "Visit a Summoning Bell and open this retainer to refresh its inventory snapshot.",
                        Warning = "Stale snapshots are never treated as live execution authority.",
                        SuggestedDestinationOrDisposition = "Summoning Bell Refresh",
                        AccentColor = MaidColors.StatusStale,
                    },
                    null));
            }
        }

        // 2. High-level layout consolidation & misplaced opportunities from Planning
        if (plan is not null)
        {
            if (plan.Layout.ConsolidationCount > 0)
            {
                list.Add((
                    AdvisorFilterTab.StorageAndConsolidation,
                    new RecommendationCardModel
                    {
                        Id = "plan_consolidations",
                        Title = "Split stacks ready for consolidation",
                        GroupLabel = "Storage & consolidation",
                        CategoryIcon = FontAwesomeIcon.Compress,
                        CategoryBadge = "CONSOLIDATION",
                        SubjectLabel = $"{plan.Layout.ConsolidationCount} partial stack(s)",
                        Explanation = $"Merging compatible split stacks across compartments will reclaim {plan.Layout.SlotsFreedByConsolidation} storage slot(s).",
                        Confidence = 0.98f,
                        Evidence = "InventoryIdentityService stack-compatibility & max-stack check",
                        RequiredUserAction = "Inspect the Diff view in the Organizer and approve execution when ready.",
                        SuggestedDestinationOrDisposition = $"Frees {plan.Layout.SlotsFreedByConsolidation} slot(s)",
                        AccentColor = MaidColors.DiffConsolidation,
                        ActionButtonLabel = "Inspect in Organizer Diff",
                    },
                    () =>
                    {
                        _organizerState.ViewMode = OrganizerViewMode.Diff;
                        _organizerState.Filters.MovementFilter = OrganizerMovementFilter.ConsolidatingOnly;
                        _organizerState.MarkDirty();
                        _onNavigate(MaidNavSection.Organizer);
                    }));
            }

            if (plan.Layout.PhysicalMoveCount > 0)
            {
                list.Add((
                    AdvisorFilterTab.StorageAndConsolidation,
                    new RecommendationCardModel
                    {
                        Id = "plan_relocations",
                        Title = "Misplaced stacks across compartments",
                        GroupLabel = "Storage & consolidation",
                        CategoryIcon = FontAwesomeIcon.ArrowRight,
                        CategoryBadge = "RELOCATION",
                        SubjectLabel = $"{plan.Layout.PhysicalMoveCount} stack(s) across {plan.MoveGraph.RetainersToVisit.Count} retainer(s)",
                        Explanation = "Items are distributed outside their preferred tier or configured retainer role compartments.",
                        Confidence = 0.92f,
                        Evidence = "DispositionService P1–P9 rules + LayoutOptimizationService inertia solver",
                        RequiredUserAction = "Review or customize placements via drag-and-drop in the Organizer.",
                        Warning = !plan.Validation.IsValid ? plan.Validation.Errors.FirstOrDefault() : null,
                        SuggestedDestinationOrDisposition = "Configured Role Compartments",
                        AccentColor = MaidColors.Rose,
                        ActionButtonLabel = "Open Organizer Cabinet",
                    },
                    () =>
                    {
                        _organizerState.ViewMode = OrganizerViewMode.Planned;
                        _organizerState.MarkDirty();
                        _onNavigate(MaidNavSection.Organizer);
                    }));
            }

            if (plan.Layout.PlannedNpcSaleCount > 0)
            {
                list.Add((
                    AdvisorFilterTab.ValueAndTurnIns,
                    new RecommendationCardModel
                    {
                        Id = "plan_npcsale_opps",
                        Title = "Vendor value opportunity",
                        GroupLabel = "Value & turn-ins",
                        CategoryIcon = FontAwesomeIcon.Coins,
                        CategoryBadge = "APPRAISAL",
                        SubjectLabel = $"{plan.Layout.PlannedNpcSaleCount} low-liquidity / vendor commodity stack(s)",
                        Explanation = "Certain non-protected items meet P7 vendor sale thresholds and may be converted into gil after review.",
                        Confidence = 0.85f,
                        Evidence = "P7 NPC Trash / Commodity evaluation + ownership & market checks",
                        RequiredUserAction = "Review every candidate at the Appraisal Counter (requires double confirmation).",
                        Warning = "NPC sales are irreversible; review rarity and market freshness before confirming.",
                        SuggestedDestinationOrDisposition = "Selling — Appraisal Counter",
                        AccentColor = MaidColors.SellingNpcCandidate,
                        ActionButtonLabel = "Open Appraisal Counter",
                    },
                    () => _onNavigate(MaidNavSection.Selling)));
            }
        }

        // 3. Individual item recommendations from AdvisoryService
        foreach (var adv in _advisories)
        {
            var meta = _metadataService.GetItemMetadata(adv.ItemId);
            _dispositions.TryGetValue(adv.SlotKey, out var disp);
            var confidence = disp?.Confidence ?? 0.85f;

            var (tab, icon, badge, accent, warning) = adv.Category switch
            {
                AdvisoryCategory.Armoire => (
                    AdvisorFilterTab.GlamourAndArmoire,
                    FontAwesomeIcon.WandSparkles,
                    "ARMOIRE",
                    MaidColors.Lavender,
                    (string?)null),
                AdvisoryCategory.GlamourDresser => (
                    AdvisorFilterTab.GlamourAndArmoire,
                    FontAwesomeIcon.Tshirt,
                    "GLAMOUR DRESSER",
                    MaidColors.Lavender,
                    null),
                AdvisoryCategory.OwnershipReview => (
                    AdvisorFilterTab.OwnershipAndDuplicates,
                    FontAwesomeIcon.QuestionCircle,
                    "OWNERSHIP / DUPLICATE",
                    MaidColors.StatusReview,
                    "Verify tradability and reclaimability before discarding or selling."),
                AdvisoryCategory.DomanEnclave => (
                    AdvisorFilterTab.ValueAndTurnIns,
                    FontAwesomeIcon.Gift,
                    "DOMAN ENCLAVE",
                    MaidColors.Gold,
                    null),
                AdvisoryCategory.GrandCompanyExpertDelivery => (
                    AdvisorFilterTab.ValueAndTurnIns,
                    FontAwesomeIcon.Coins,
                    "GC EXPERT DELIVERY",
                    MaidColors.Gold,
                    "Manual turn-in only; verify glamour value before trading for seals."),
                AdvisoryCategory.Desynthesis => (
                    AdvisorFilterTab.ValueAndTurnIns,
                    FontAwesomeIcon.Hammer,
                    "DESYNTHESIS",
                    MaidColors.Lavender,
                    null),
                AdvisoryCategory.CalamitySalvager => (
                    AdvisorFilterTab.OwnershipAndDuplicates,
                    FontAwesomeIcon.Recycle,
                    "SALVAGER RECLAIMABLE",
                    MaidColors.StatusCached,
                    "Confirm Calamity Salvager availability in-game before freeing the slot."),
                _ => (
                    AdvisorFilterTab.OwnershipAndDuplicates,
                    FontAwesomeIcon.WandSparkles,
                    "ADVISORY",
                    MaidColors.Lavender,
                    null),
            };

            var itemName = adv.ItemName;
            list.Add((
                tab,
                new RecommendationCardModel
                {
                    Id = $"adv_{adv.Category}_{adv.SlotKey}",
                    Title = FormatAdvisoryTitle(adv.Category),
                    GroupLabel = FormatAdvisoryGroup(adv.Category),
                    CategoryIcon = icon,
                    CategoryBadge = badge,
                    SubjectLabel = adv.Quantity > 1 ? $"{adv.ItemName} ×{adv.Quantity} ({adv.ContainerName})" : $"{adv.ItemName} ({adv.ContainerName})",
                    IconId = meta?.IconId,
                    IsHq = false,
                    Explanation = adv.Reason,
                    Confidence = confidence,
                    Evidence = $"Benefit: {adv.EstimatedBenefit}",
                    RequiredUserAction = $"{adv.SuggestedAction} (manual in-game action).",
                    Warning = warning,
                    SuggestedDestinationOrDisposition = adv.SuggestedAction,
                    AccentColor = accent,
                    ActionButtonLabel = "Locate in Organizer",
                },
                () =>
                {
                    _organizerState.Filters.Clear();
                    _organizerState.Filters.SearchQuery = itemName;
                    _organizerState.MarkDirty();
                    _onNavigate(MaidNavSection.Organizer);
                }));
        }

        return list;
    }

    private static string FormatAdvisoryGroup(AdvisoryCategory category) => category switch
    {
        AdvisoryCategory.Armoire => "Armoire storage",
        AdvisoryCategory.GlamourDresser => "Glamour Dresser",
        AdvisoryCategory.OwnershipReview => "Ownership & duplicates",
        AdvisoryCategory.DomanEnclave => "Doman Enclave",
        AdvisoryCategory.GrandCompanyExpertDelivery => "GC Expert Delivery",
        AdvisoryCategory.Desynthesis => "Desynthesis",
        AdvisoryCategory.CalamitySalvager => "Salvager reclaimables",
        _ => "Manual advisories",
    };

    private static string FormatAdvisoryTitle(AdvisoryCategory category) => category switch
    {
        AdvisoryCategory.Armoire => "Armoire storage migration eligible",
        AdvisoryCategory.GlamourDresser => "Glamour Dresser consolidation candidate",
        AdvisoryCategory.GrandCompanyExpertDelivery => "Grand Company Expert Delivery candidate",
        AdvisoryCategory.DomanEnclave => "Doman Enclave donation commodity",
        AdvisoryCategory.CalamitySalvager => "Reclaimable via Calamity Salvager",
        AdvisoryCategory.Desynthesis => "Desynthesis skill/material opportunity",
        AdvisoryCategory.OwnershipReview => "Potential duplicate ownership — review required",
        _ => "Manual storage recommendation",
    };
}

internal static class AdvisorColorHelper
{
    public static Vector4 AccentOrSecondary() => MaidColors.Lavender;
}

