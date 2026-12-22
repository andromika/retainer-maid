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
/// "The Maid's Recommendation Book" — concise, actionable Advisor.
/// Shows one consolidated card per actionable category (Market Board deals, NPC sales,
/// GC turn-ins, Doman Enclave deals, trash gear, Armoire, unregistered Triple Triad cards,
/// and duplicate weapon/armor coffers).
/// </summary>
public sealed class AdvisorWindow
{
    private enum AdvisorFilterTab
    {
        All = 0,
        SellAndValue = 1,
        GearAndTurnIns = 2,
        CollectiblesAndStorage = 3,
    }

    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadataService;
    private readonly OrganizerState _organizerState;
    private readonly Action<MaidNavSection> _onNavigate;
    private readonly AdvisoryAggregationService _aggregation = new();

    private CharacterInventoryState? _state;
    private IReadOnlyList<AdvisoryRecommendation> _advisories = [];

    private AdvisorFilterTab _selectedTab = AdvisorFilterTab.All;
    private string _searchQuery = string.Empty;
    private readonly HashSet<string> _expandedAffected = new(StringComparer.Ordinal);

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
        _ = plan;
        _ = dispositions;
        _state = state;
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
                "Scan your character's containers on the Dashboard to find actionable deals and cleanup wins.");
            return;
        }

        var cards = BuildRecommendationCards();
        var mood = cards.Count == 0 ? MaidMascotExpression.Happy : MaidMascotExpression.Thinking;
        var headline = cards.Count == 0
            ? "Nothing to act on — everything looks tidy!"
            : "The Maid's Recommendation Book";
        var sub = cards.Count == 0
            ? "No pending sales, turn-ins, Armoire moves, unregistered cards, or duplicate coffers."
            : $"{cards.Count} actionable {(cards.Count == 1 ? "card" : "cards")} covering {_advisories.Count} {( _advisories.Count == 1 ? "item" : "items")}. Expand any card to inspect items.";

        MaidPanel.DrawMascotCallout("##AdvisorMascotBanner", theme, _assets, mood, headline, sub);

        ImGui.Spacing();
        DrawFilterBar(theme);
        MaidPanel.DrawLaceSeparator(theme);

        var query = _searchQuery.Trim();
        var filtered = cards
            .Where(c => _selectedTab == AdvisorFilterTab.All || c.Tab == _selectedTab)
            .Where(c => string.IsNullOrEmpty(query) || MatchesSearch(c.Card, query))
            .ToList();

        using var scroll = ImRaii.Child("##AdvisorCardsScroll", new Vector2(0, 0), false);
        if (!scroll)
        {
            return;
        }

        if (filtered.Count == 0)
        {
            ImGui.Spacing();
            ImGui.TextColored(theme.Palette.TextMuted, "No actionable cards match the selected filter.");
            return;
        }

        foreach (var entry in filtered)
        {
            DrawCard(entry.Card, entry.OnAction, theme);
        }
    }

    private void DrawFilterBar(MaidTheme theme)
    {
        (AdvisorFilterTab Tab, string Label)[] tabs =
        [
            (AdvisorFilterTab.All, "All"),
            (AdvisorFilterTab.SellAndValue, "Sell & Value"),
            (AdvisorFilterTab.GearAndTurnIns, "Gear & Turn-Ins"),
            (AdvisorFilterTab.CollectiblesAndStorage, "Collectibles & Storage"),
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
        ImGui.SetNextItemWidth(MathF.Min(280f * theme.Style.Scale, ImGui.GetContentRegionAvail().X));
        ImGui.InputTextWithHint("##AdvSearch", "Filter items or containers...", ref _searchQuery, 128);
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
        {
            action?.Invoke();
        }
        if (toggle && !_expandedAffected.Remove(card.Id))
        {
            _expandedAffected.Add(card.Id);
        }
        ImGui.Spacing();
    }

    private static bool MatchesSearch(RecommendationCardModel card, string query)
        => card.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
            || card.ActionLabel.Contains(query, StringComparison.OrdinalIgnoreCase)
            || card.Description.Contains(query, StringComparison.OrdinalIgnoreCase)
            || card.SubjectText.Contains(query, StringComparison.OrdinalIgnoreCase)
            || card.SourceText.Contains(query, StringComparison.OrdinalIgnoreCase)
            || (card.DestinationText?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
            || card.AffectedStacks.Any(s =>
                s.ItemName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || s.SourceContainerName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || (s.Detail?.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false));

    private List<(AdvisorFilterTab Tab, RecommendationCardModel Card, Action? OnAction)> BuildRecommendationCards()
    {
        var list = new List<(AdvisorFilterTab, RecommendationCardModel, Action?)>();

        foreach (var group in _aggregation.Aggregate(_advisories))
        {
            var (tab, icon, badge, accent) = StyleFor(group.Category);
            var firstStack = group.AffectedStacks.FirstOrDefault();
            var targetSlotKey = firstStack?.SlotKey;

            string? actionLabel = null;
            Action? onAction = null;
            if (group.Category == AdvisoryCategory.NpcSale)
            {
                actionLabel = "Open Selling";
                onAction = () => _onNavigate(MaidNavSection.Selling);
            }
            else if (targetSlotKey is not null && SlotKeyReference.TryParse(targetSlotKey, out var referenceLocate))
            {
                actionLabel = "Locate";
                onAction = () =>
                {
                    _organizerState.FocusSlotKey(referenceLocate, null, OrganizerViewMode.Original);
                    _onNavigate(MaidNavSection.Organizer);
                };
            }

            list.Add((
                tab,
                new RecommendationCardModel
                {
                    Id = $"grp_{group.Id}",
                    Title = FormatAdvisoryTitle(group.Category),
                    ActionLabel = group.Action,
                    Description = group.Description,
                    CategoryBadge = badge,
                    CategoryIcon = icon,
                    AccentColor = accent,
                    IconId = firstStack?.IconId,
                    IsHq = firstStack?.IsHq ?? false,
                    SubjectText = BuildSubjectText(group),
                    SourceText = BuildSourceText(group),
                    DestinationText = group.SuggestedDestination,
                    QuantityText = BuildQuantityText(group),
                    SlotsImpactText = BuildImpactText(group),
                    Warning = group.Warnings.Count > 0 ? string.Join(" ", group.Warnings) : null,
                    ActionButtonLabel = actionLabel,
                    NavigationSlotKey = targetSlotKey,
                    AffectedStacks = group.AffectedStacks,
                },
                onAction));
        }

        return list;
    }

    private static string BuildSubjectText(AdvisoryGroup group)
    {
        var stacks = group.AffectedStacks;
        if (stacks.Count == 0)
        {
            return string.Empty;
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

    private static string BuildImpactText(AdvisoryGroup group)
    {
        var parts = new List<string>(2);
        if (group.EstimatedGil > 0)
        {
            parts.Add(group.Category == AdvisoryCategory.DomanEnclave
                ? $"Est. {group.EstimatedGil:N0}g / {AdvisoryService.DomanEnclaveWeeklyPayoutCapGil:N0}g wk cap"
                : $"Est. {group.EstimatedGil:N0}g");
        }

        if (group.IsSlotImpactKnown && group.SlotsFreed > 0)
        {
            parts.Add(group.SlotsFreed == 1 ? "Frees 1 slot" : $"Frees {group.SlotsFreed} slots");
        }

        return string.Join(" · ", parts);
    }

    private static string FormatAdvisoryTitle(AdvisoryCategory category) => category switch
    {
        AdvisoryCategory.MarketBoardDeal => "Sell on Market Board",
        AdvisoryCategory.NpcSale => "Sell to NPC",
        AdvisoryCategory.GrandCompanyExpertDelivery => "Grand Company Turn-In",
        AdvisoryCategory.DomanEnclave => "Doman Enclave Donations",
        AdvisoryCategory.Desynthesis => "Trash Gear — Desynth or Sell",
        AdvisoryCategory.Armoire => "Send to Armoire",
        AdvisoryCategory.UnregisteredTripleTriad => "Unregistered Triple Triad Cards",
        AdvisoryCategory.DuplicateCoffers => "Duplicate Weapon / Armor Coffers",
        _ => "Recommendation",
    };

    private static (AdvisorFilterTab Tab, FontAwesomeIcon Icon, string Badge, Vector4 Accent) StyleFor(AdvisoryCategory category) => category switch
    {
        AdvisoryCategory.MarketBoardDeal => (AdvisorFilterTab.SellAndValue, FontAwesomeIcon.ChartLine, "MARKET BOARD", MaidColors.Gold),
        AdvisoryCategory.NpcSale => (AdvisorFilterTab.SellAndValue, FontAwesomeIcon.Coins, "SELL TO NPC", MaidColors.SellingNpcCandidate),
        AdvisoryCategory.DomanEnclave => (AdvisorFilterTab.SellAndValue, FontAwesomeIcon.Gift, "DOMAN ENCLAVE", MaidColors.Gold),
        AdvisoryCategory.GrandCompanyExpertDelivery => (AdvisorFilterTab.GearAndTurnIns, FontAwesomeIcon.Medal, "GC TURN-IN", MaidColors.Rose),
        AdvisoryCategory.Desynthesis => (AdvisorFilterTab.GearAndTurnIns, FontAwesomeIcon.Hammer, "TRASH GEAR", MaidColors.Lavender),
        AdvisoryCategory.Armoire => (AdvisorFilterTab.CollectiblesAndStorage, FontAwesomeIcon.WandSparkles, "ARMOIRE", MaidColors.Lavender),
        AdvisoryCategory.UnregisteredTripleTriad => (AdvisorFilterTab.CollectiblesAndStorage, FontAwesomeIcon.IdCard, "TRIPLE TRIAD", MaidColors.Rose),
        AdvisoryCategory.DuplicateCoffers => (AdvisorFilterTab.CollectiblesAndStorage, FontAwesomeIcon.BoxOpen, "DUPLICATE COFFERS", MaidColors.StatusReview),
        _ => (AdvisorFilterTab.All, FontAwesomeIcon.Lightbulb, "ADVISOR", MaidColors.Lavender),
    };
}
