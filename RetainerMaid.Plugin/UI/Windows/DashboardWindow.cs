using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Planning;
using RetainerMaid.Plugin.UI.Assets;
using RetainerMaid.Plugin.UI.Components;
using RetainerMaid.Plugin.UI.Theme;

namespace RetainerMaid.Plugin.UI.Windows;

/// <summary>
/// Gothic Maid Dashboard presenting an immediate, honest overview of the character's
/// inventory ecosystem, storage capacity bars, category distribution, valuation, and
/// Today's Organization Report (Section 5).
/// </summary>
public sealed class DashboardWindow
{
    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadataService;
    private readonly Action _onScanRequested;
    private readonly Action _onReloadFromDbRequested;
    private readonly Action _onFetchPricesRequested;
    private readonly Action<MaidNavSection> _onNavigate;

    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private OwnershipAnalysisResult? _ownership;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();
    private IReadOnlyList<AdvisoryRecommendation> _advisories = [];
    private PlanningSettings _planningSettings = new();
    private int _ambiguousOverrideCount;
    private bool _isFetchingPrices;
    private string _priceFetchStatus = "Not fetched";

    public DashboardWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadataService,
        Action onScanRequested,
        Action onReloadFromDbRequested,
        Action onFetchPricesRequested,
        Action<MaidNavSection> onNavigate)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadataService = metadataService;
        _onScanRequested = onScanRequested;
        _onReloadFromDbRequested = onReloadFromDbRequested;
        _onFetchPricesRequested = onFetchPricesRequested;
        _onNavigate = onNavigate;
    }

    public bool IsFetchingPrices => _isFetchingPrices;
    public string PriceFetchStatus => _priceFetchStatus;

    public void UpdateContext(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        OwnershipAnalysisResult? ownership,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyList<AdvisoryRecommendation> advisories,
        PlanningSettings planningSettings,
        int ambiguousOverrideCount)
    {
        _state = state;
        _plan = plan;
        _ownership = ownership;
        _prices = prices;
        _dispositions = dispositions;
        _advisories = advisories;
        _planningSettings = planningSettings;
        _ambiguousOverrideCount = ambiguousOverrideCount;
    }

    public void SetFetchingStatus(bool isFetching, string status)
    {
        _isFetchingPrices = isFetching;
        _priceFetchStatus = status;
    }

    public void Draw()
    {
        var theme = _themeManager.Current;
        var p = theme.Palette;
        var s = theme.Style;
        var state = _state;

        if (state is null || state.CharacterContentId == 0)
        {
            MaidPanel.DrawMascotCallout(
                "##DashNoChar",
                theme,
                _assets,
                MaidMascotExpression.Neutral,
                "Welcome, Master! No character snapshot is loaded yet.",
                "Log into Final Fantasy XIV and press Scan Accessible Containers, or reload a saved SQLite snapshot.");
            ImGui.Spacing();
            if (MaidButton.Primary("Scan Accessible Containers", theme))
            {
                _onScanRequested();
            }
            ImGui.SameLine();
            if (MaidButton.Neutral("Reload From SQLite", theme))
            {
                _onReloadFromDbRequested();
            }
            return;
        }

        using var scroll = ImRaii.Child("##DashboardScroll", new Vector2(0, 0), false);
        if (!scroll)
        {
            return;
        }

        var metrics = ComputeMetrics(state, _plan);

        // 1. Compact page context; reserve the mascot for empty states and important alerts.
        var (mood, headline, detail, headlineCol) = ChooseContextualGreeting(state, _plan, metrics);
        ImGui.TextColored(p.TextPrimary, "Storage dashboard");
        ImGui.SameLine(0, 10f * s.Scale);
        ImGui.TextColored(p.TextMuted, $"{state.CharacterName} @ {state.HomeWorld}");
        var hasCritical = _plan is not null && _plan.SpaceBudget is { IsFeasible: false };
        if (hasCritical || metrics.StaleContainers > 0 || metrics.UnavailableWithItems > 0 || _ambiguousOverrideCount > 0)
        {
            ImGui.Spacing();
            MaidPanel.DrawMascotCallout("##DashAlert", theme, _assets, mood, headline, detail, headlineCol);
        }

        // Quick operational actions bar
        if (MaidButton.Secondary("Scan Accessible Containers", theme))
        {
            _onScanRequested();
        }
        ImGui.SameLine();
        if (MaidButton.Neutral("Reload SQLite Cache", theme))
        {
            _onReloadFromDbRequested();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_isFetchingPrices))
        {
            if (MaidButton.Neutral(_isFetchingPrices ? "Fetching Universalis..." : "Refresh Market Prices", theme))
            {
                _onFetchPricesRequested();
            }
        }
        ImGui.SameLine();
        ImGui.TextColored(p.TextMuted, $"Last Scan: {state.EvaluatedAtUtc:yyyy-MM-dd HH:mm:ss} UTC  •  Market: {_priceFetchStatus}");

        ImGui.Spacing();

        // 2. Metric Cards Grid (3 columns x 2 rows)
        DrawMetricCardsGrid(metrics, theme);

        ImGui.Spacing();

        // 3. Two-column lower section: Storage Overview (left) & Today's Organization Report + Categories (right)
        if (ImGui.BeginTable("##DashMainSplit", 2, ImGuiTableFlags.SizingStretchProp))
        {
            ImGui.TableSetupColumn("Storage", ImGuiTableColumnFlags.WidthStretch, 0.56f);
            ImGui.TableSetupColumn("Report", ImGuiTableColumnFlags.WidthStretch, 0.44f);
            ImGui.TableNextRow();

            ImGui.TableNextColumn();
            DrawStorageOverviewPanel(state, theme);

            ImGui.TableNextColumn();
            DrawOrganizationReportPanel(metrics, theme);
            ImGui.Spacing();
            DrawCategoryBreakdownPanel(metrics, theme);

            ImGui.EndTable();
        }
    }

    private (MaidMascotExpression Mood, string Headline, string Detail, Vector4 Color) ChooseContextualGreeting(
        CharacterInventoryState state,
        ReorganizationPlan? plan,
        DashboardMetrics m)
    {
        var p = _themeManager.Palette;
        var greetPrefix = string.IsNullOrWhiteSpace(state.CharacterName)
            ? "Welcome back!"
            : $"Welcome back, {state.CharacterName}!";

        if (plan is not null && plan.SpaceBudget is { IsFeasible: false })
        {
            return (
                MaidMascotExpression.Surprised,
                $"{greetPrefix} Blocking layout conflicts require resolution.",
                plan.SpaceBudget.Issues.FirstOrDefault() ?? "Review the Organizer to resolve layout capacity conflicts.",
                MaidColors.StatusError);
        }

        if (m.StaleContainers > 0 || m.UnavailableWithItems > 0 || _ambiguousOverrideCount > 0)
        {
            return (
                MaidMascotExpression.Concerned,
                $"{greetPrefix} Your retainers need a little attention.",
                $"{m.StaleContainers} stale compartment(s), {m.UnavailableWithItems} unavailable retainer(s) with cached items, {_ambiguousOverrideCount} ambiguous override(s).",
                MaidColors.StatusReview);
        }

        if (m.MisplacedMoves > 0 || m.Consolidations > 0)
        {
            return (
                MaidMascotExpression.Neutral,
                $"{greetPrefix} Some items are waiting for a better home.",
                $"{m.MisplacedMoves} stack move(s) and {m.Consolidations} consolidation(s) prepared across your compartments.",
                p.TextPrimary);
        }

        if (m.RequiresReviewCount > 0)
        {
            return (
                MaidMascotExpression.Thinking,
                $"{greetPrefix} Storage layout is tidy, with {m.RequiresReviewCount} item(s) flagged for review.",
                "Inspect the Advisor ledger for ownership, duplicate, or unpriced tradable items.",
                p.TextPrimary);
        }

        return (
            MaidMascotExpression.Happy,
            $"{greetPrefix} Your storage is looking lovely!",
            "Everything is organized and all verified compartments satisfy your rules.",
            MaidColors.StatusFresh);
    }

    private void DrawMetricCardsGrid(DashboardMetrics m, MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var cardH = (s.Density == MaidUiDensity.Compact ? 62f : 72f) * s.Scale;

        if (!ImGui.BeginTable("##DashMetricsGrid", 3, ImGuiTableFlags.SizingStretchSame))
        {
            return;
        }

        // Row 1
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var pctStr = m.TotalWritableCapacity > 0
            ? $"{(float)m.WritableOccupiedSlots / m.TotalWritableCapacity:P0}"
            : "N/A";
        DrawMetricCard(
            "##mc1",
            "Indexed items",
            $"{m.TotalIndexedStacks:N0} stacks",
            $"{m.TotalQuantity:N0} total units indexed",
            p.AccentPrimary,
            cardH,
            theme);

        ImGui.TableNextColumn();
        DrawMetricCard(
            "##mc2",
            "Occupied storage",
            $"{pctStr} ({m.WritableOccupiedSlots}/{m.TotalWritableCapacity})",
            $"{m.AvailableWritableSlots:N0} free writable slots (+{m.ReadOnlyOccupiedSlots} armoury/eq)",
            m.AvailableWritableSlots < 15 ? MaidColors.StatusReview : MaidColors.StatusFresh,
            cardH,
            theme);

        ImGui.TableNextColumn();
        DrawMetricCard(
            "##mc3",
            "Items to organize",
            $"{m.MisplacedMoves + m.Consolidations:N0}",
            $"{m.MisplacedMoves} relocations • {m.Consolidations} consolidations (-{m.SlotsFreed} slots)",
            p.AccentSecondary,
            cardH,
            theme);

        // Row 2
        ImGui.TableNextRow();
        ImGui.TableNextColumn();
        var marketHeadline = m.PricedTradableStacks > 0
            ? $"{m.EstimatedMarketGil:N0}g"
            : (m.TradableStacks == 0 ? "No tradable items" : "Not fetched");
        var marketSub = m.TradableStacks > 0
            ? $"Market ({m.PricedTradableStacks}/{m.TradableStacks} priced) • Vendor: {m.EstimatedVendorGil:N0}g"
            : $"Vendor value: {m.EstimatedVendorGil:N0}g";
        DrawMetricCard(
            "##mc4",
            "Estimated valuation",
            marketHeadline,
            marketSub,
            m.UnpricedTradableStacks > 0 ? MaidColors.StatusCached : p.AccentGold,
            cardH,
            theme);

        ImGui.TableNextColumn();
        var attCount = m.RequiresReviewCount + m.DuplicateCandidates + _ambiguousOverrideCount;
        DrawMetricCard(
            "##mc5",
            "Requires attention",
            attCount.ToString("N0"),
            $"{m.DuplicateCandidates} duplicate(s) • {m.RequiresReviewCount} review/unknown",
            attCount > 0 ? MaidColors.StatusReview : MaidColors.StatusFresh,
            cardH,
            theme);

        ImGui.TableNextColumn();
        DrawMetricCard(
            "##mc6",
            "Snapshot freshness",
            $"{m.FreshContainers} Fresh / {m.CachedContainers} Cached",
            $"{m.StaleContainers} Stale • {m.UnknownContainers} Unscanned",
            m.StaleContainers > 0 ? MaidColors.StatusStale : MaidColors.StatusFresh,
            cardH,
            theme);

        ImGui.EndTable();
    }

    private static void DrawMetricCard(
        string id,
        string label,
        string primaryValue,
        string subText,
        Vector4 valueColor,
        float height,
        MaidTheme theme)
    {
        var p = theme.Palette;
        using var card = MaidPanel.BeginCard(id, theme, new Vector2(0, height), border: true);
        ImGui.TextColored(p.TextMuted, label);
        ImGui.TextColored(valueColor, primaryValue);
        ImGui.TextColored(p.TextSecondary, subText);
    }

    private void DrawStorageOverviewPanel(CharacterInventoryState state, MaidTheme theme)
    {
        var p = theme.Palette;
        var storageContainers = ContainerOrdering.OrderContainerEntries(
            state.Containers
                .Where(c => c.Snapshot.Type is ContainerType.PlayerInventory
                    or ContainerType.Saddlebag
                    or ContainerType.PremiumSaddlebag
                    or ContainerType.Retainer
                    or ContainerType.ArmouryChest)
                .Where(c => !(c.Snapshot.Type == ContainerType.PremiumSaddlebag && !c.Snapshot.CapturedAtUtc.HasValue && c.Snapshot.Items.Count == 0)));

        using var card = MaidPanel.BeginCard("##DashStorageCard", theme, Vector2.Zero, border: true);
        MaidPanel.DrawSectionHeader("STORAGE OVERVIEW", theme, $"{storageContainers.Count} compartments");
        MaidPanel.DrawLaceSeparator(theme);

        foreach (var entry in storageContainers)
        {
            var snap = entry.Snapshot;
            _planningSettings.RetainerRoles.TryGetValue(snap.ContainerId, out var role);
            var planSummary = _plan?.Layout.Containers.FirstOrDefault(c => string.Equals(c.ContainerId, snap.ContainerId, StringComparison.Ordinal));
            var descriptor = role is not null && !RetainerDescriptorService.IsGenericPlaceholderRoleName(role.RoleName, snap.DisplayName)
                ? role.RoleName
                : snap.Type == ContainerType.Retainer
                    ? planSummary?.SuggestedDescriptor
                    : null;
            ImGui.TextColored(snap.IsAvailable ? p.TextPrimary : MaidColors.StatusUnavailable, snap.DisplayName);

            if (!string.IsNullOrWhiteSpace(descriptor))
            {
                var descriptorColor = snap.IsAvailable ? p.TextMuted : MaidColors.StatusUnavailable;
                ImGui.SameLine(0, 6f * theme.Style.Scale);
                ImGui.TextColored(descriptorColor, "•");
                ImGui.SameLine(0, 6f * theme.Style.Scale);
                ImGui.TextColored(descriptorColor, descriptor);
            }

            if (!snap.IsAvailable)
            {
                ImGui.SameLine();
                StatusIndicator.DrawInline(MaidSemanticStatus.Unavailable);
            }
            else if (entry.Freshness is not (SnapshotFreshness.Fresh or SnapshotFreshness.Cached))
            {
                // Fresh/Cached pills are hidden to keep retainer names clean; only warn on stale or unknown snapshots.
                ImGui.SameLine();
                StatusIndicator.DrawInline(StatusIndicator.FromFreshness(entry.Freshness));
            }

            MaidProgressBar.DrawCapacityBar(snap.Items.Count, snap.Capacity, theme);
        }
    }

    private void DrawOrganizationReportPanel(DashboardMetrics m, MaidTheme theme)
    {
        var p = theme.Palette;

        using var card = MaidPanel.BeginCard("##DashOrgReport", theme, Vector2.Zero, border: true);
        MaidPanel.DrawSectionHeader("TODAY'S ORGANIZATION REPORT", theme);
        MaidPanel.DrawLaceSeparator(theme);

        ImGui.PushTextWrapPos(ImGui.GetCursorPosX() + MaidPanel.GetContentWidth(theme));
        ImGui.TextColored(p.TextPrimary, $"• {m.MisplacedMoves} item stack(s) could be relocated to optimal compartments");
        ImGui.TextColored(p.TextPrimary, $"• {m.Consolidations} split stack(s) could be consolidated (frees {m.SlotsFreed} slots)");
        ImGui.TextColored(
            m.RetainersNeedingAttention > 0 ? MaidColors.StatusReview : p.TextSecondary,
            $"• {m.RetainersNeedingAttention} retainer(s) require a Summoning Bell visit or status review");
        ImGui.TextColored(p.TextSecondary, $"• {_advisories.Count} manual recommendation(s) in the Maid's Book  •  {m.NpcSaleCandidates} NPC sale candidate(s)");
        ImGui.PopTextWrapPos();

        ImGui.Spacing();
        if (MaidButton.Primary("Open Organizer", theme))
        {
            _onNavigate(MaidNavSection.Organizer);
        }
        ImGui.SameLine();
        if (MaidButton.Secondary("Advisor Book", theme))
        {
            _onNavigate(MaidNavSection.Advisor);
        }
        ImGui.SameLine();
        if (MaidButton.Neutral("Selling Counter", theme))
        {
            _onNavigate(MaidNavSection.Selling);
        }
    }

    private static void DrawCategoryBreakdownPanel(DashboardMetrics m, MaidTheme theme)
    {
        var p = theme.Palette;

        using var card = MaidPanel.BeginCard("##DashCatBreakdown", theme, Vector2.Zero, border: true);
        MaidPanel.DrawSectionHeader("ITEMS BY CATEGORY", theme, $"Top {m.TopCategories.Count}");
        MaidPanel.DrawLaceSeparator(theme);

        if (m.TopCategories.Count == 0)
        {
            ImGui.TextColored(p.TextMuted, "No categorized items indexed.");
            return;
        }

        foreach (var (cat, items) in m.TopCategories)
        {
            var rowStartX = ImGui.GetCursorPosX();
            var rightEdge = rowStartX + MaidPanel.GetContentWidth(theme);
            ImGui.TextColored(p.TextPrimary, cat);
            var right = $"{items:N0} items";
            var rw = ImGui.CalcTextSize(right).X;
            ImGui.SameLine();
            if (rightEdge - rw > ImGui.GetCursorPosX() + 8f)
            {
                ImGui.SetCursorPosX(rightEdge - rw);
            }
            ImGui.TextColored(p.AccentSecondary, right);
        }
    }

    private DashboardMetrics ComputeMetrics(CharacterInventoryState state, ReorganizationPlan? plan)
    {
        var writableOccupied = 0;
        var writableCap = 0;
        var readOnlyOccupied = 0;
        var fresh = 0;
        var cached = 0;
        var stale = 0;
        var unknown = 0;
        var unavailWithItems = 0;
        var retainersAttention = 0;

        long vendorGil = 0;
        long marketGil = 0;
        var tradableStacks = 0;
        var pricedTradableStacks = 0;
        var categoryCounts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var entry in state.Containers)
        {
            var snap = entry.Snapshot;
            if (snap.ContainerId.StartsWith("unsupported:", StringComparison.Ordinal))
            {
                continue;
            }

            switch (entry.Freshness)
            {
                case SnapshotFreshness.Fresh: fresh++; break;
                case SnapshotFreshness.Cached: cached++; break;
                case SnapshotFreshness.Stale: stale++; break;
                default: unknown++; break;
            }

            if (!snap.IsAvailable && snap.Items.Count > 0)
            {
                unavailWithItems++;
            }

            if (snap.Type == ContainerType.Retainer && (!snap.IsAvailable || entry.Freshness is SnapshotFreshness.Stale or SnapshotFreshness.Unknown))
            {
                retainersAttention++;
            }

            if (DesiredLayoutService.IsWritableStorageType(snap.Type) && snap.IsAvailable)
            {
                if (!(snap.Type == ContainerType.PremiumSaddlebag && !snap.CapturedAtUtc.HasValue && snap.Items.Count == 0))
                {
                    writableOccupied += snap.Items.Count;
                    writableCap += Math.Max(0, snap.Capacity);
                }
            }
            else
            {
                readOnlyOccupied += snap.Items.Count;
            }

            foreach (var item in snap.Items)
            {
                var meta = _metadataService.GetItemMetadata(item.ItemId);
                var cat = !string.IsNullOrWhiteSpace(meta?.UiCategoryName) ? meta.UiCategoryName : "Uncategorized";
                categoryCounts[cat] = categoryCounts.GetValueOrDefault(cat) + item.Quantity;

                if (meta is not null)
                {
                    vendorGil += (long)meta.VendorSellPrice * item.Quantity;
                    if (!meta.IsUntradable)
                    {
                        tradableStacks++;
                        if (_prices.TryGetValue(item.ItemId, out var eval)
                            && eval.Record is { } rec
                            && rec.GetEstimatedUnitPrice(item.IsHq) is { } unitPrice)
                        {
                            pricedTradableStacks++;
                            marketGil += (long)unitPrice * item.Quantity;
                        }
                    }
                }
            }
        }

        var duplicates = 0;
        if (_ownership is not null)
        {
            duplicates = _ownership.AssessmentsBySlotKey.Values.Count(a =>
                a.Flags.HasFlag(OwnershipFlags.Redundant) || a.Flags.HasFlag(OwnershipFlags.TradableDuplicate));
        }
        else
        {
            duplicates = _dispositions.Values.Count(d =>
                d.Classification.HasTag(ClassificationTags.Redundant)
                || d.Classification.HasTag(ClassificationTags.TradableDuplicate)
                || d.Classification.HasTag(ClassificationTags.AlreadyOwned));
        }

        var reviewCount = _dispositions.Values.Count(d =>
            d.Action is ItemDisposition.Unknown or ItemDisposition.ReviewOwnership or ItemDisposition.ReviewManually);
        var npcSales = _dispositions.Values.Count(d => d.Action == ItemDisposition.PrepareForNpcSale);

        var topCats = categoryCounts
            .OrderByDescending(kvp => kvp.Value)
            .ThenBy(kvp => kvp.Key, StringComparer.OrdinalIgnoreCase)
            .Take(6)
            .Select(kvp => (kvp.Key, kvp.Value))
            .ToList();

        return new DashboardMetrics
        {
            TotalIndexedStacks = state.TotalIndexedStacks,
            TotalQuantity = state.TotalItemQuantity,
            WritableOccupiedSlots = writableOccupied,
            TotalWritableCapacity = writableCap,
            AvailableWritableSlots = Math.Max(0, writableCap - writableOccupied),
            ReadOnlyOccupiedSlots = readOnlyOccupied,
            EstimatedVendorGil = vendorGil,
            EstimatedMarketGil = marketGil,
            TradableStacks = tradableStacks,
            PricedTradableStacks = pricedTradableStacks,
            UnpricedTradableStacks = Math.Max(0, tradableStacks - pricedTradableStacks),
            DuplicateCandidates = duplicates,
            RequiresReviewCount = reviewCount,
            NpcSaleCandidates = npcSales,
            MisplacedMoves = plan?.Layout.PhysicalMoveCount ?? 0,
            Consolidations = plan?.Layout.ConsolidationCount ?? 0,
            SlotsFreed = plan?.Layout.SlotsFreedByConsolidation ?? 0,
            FreshContainers = fresh,
            CachedContainers = cached,
            StaleContainers = stale,
            UnknownContainers = unknown,
            UnavailableWithItems = unavailWithItems,
            RetainersNeedingAttention = retainersAttention,
            TopCategories = topCats,
        };
    }

    private sealed class DashboardMetrics
    {
        public int TotalIndexedStacks { get; init; }
        public long TotalQuantity { get; init; }
        public int WritableOccupiedSlots { get; init; }
        public int TotalWritableCapacity { get; init; }
        public int AvailableWritableSlots { get; init; }
        public int ReadOnlyOccupiedSlots { get; init; }
        public long EstimatedVendorGil { get; init; }
        public long EstimatedMarketGil { get; init; }
        public int TradableStacks { get; init; }
        public int PricedTradableStacks { get; init; }
        public int UnpricedTradableStacks { get; init; }
        public int DuplicateCandidates { get; init; }
        public int RequiresReviewCount { get; init; }
        public int NpcSaleCandidates { get; init; }
        public int MisplacedMoves { get; init; }
        public int Consolidations { get; init; }
        public int SlotsFreed { get; init; }
        public int FreshContainers { get; init; }
        public int CachedContainers { get; init; }
        public int StaleContainers { get; init; }
        public int UnknownContainers { get; init; }
        public int UnavailableWithItems { get; init; }
        public int RetainersNeedingAttention { get; init; }
        public IReadOnlyList<(string Category, int Items)> TopCategories { get; init; } = [];
    }
}
