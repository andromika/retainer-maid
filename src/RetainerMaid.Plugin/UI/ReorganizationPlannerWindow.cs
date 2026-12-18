using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.UI;

public sealed class ReorganizationPlannerWindow : Window
{
    private const string DragPayloadType = "RMAID_ITEM";

    private static readonly Vector4 ColorFresh = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 ColorCached = new(0.45f, 0.75f, 1.00f, 1.0f);
    private static readonly Vector4 ColorAmber = new(0.95f, 0.75f, 0.25f, 1.0f);
    private static readonly Vector4 ColorGrey = new(0.70f, 0.70f, 0.70f, 1.0f);
    private static readonly Vector4 ColorRed = new(1.00f, 0.42f, 0.42f, 1.0f);

    private readonly IMetadataService _metadataService;
    private readonly Action _onRecalculatePlan;
    private readonly Action<uint, string> _onPinItemToContainer;
    private readonly Action<uint> _onClearPin;
    private readonly Action _onResetAllPins;
    private readonly Action<uint> _onExcludeFromNpcSale;
    private readonly Action _onStartDryRun;
    private readonly Action _onStartGuidedMode;
    private readonly Action _onStartAutomatedMode;
    private readonly Action _onOpenNpcSaleWindow;

    private CharacterInventoryState? _state;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();
    private IReadOnlyDictionary<uint, UserItemOverride> _overrides = new Dictionary<uint, UserItemOverride>();
    private IReadOnlyList<AdvisoryRecommendation> _advisories = [];
    private ReorganizationPlan? _plan;

    private string _searchQuery = string.Empty;
    private uint _draggingItemId;
    private AdvisoryCategory? _selectedAdvisoryCategory;

    public ReorganizationPlannerWindow(
        IMetadataService metadataService,
        Action onRecalculatePlan,
        Action<uint, string> onPinItemToContainer,
        Action<uint> onClearPin,
        Action onResetAllPins,
        Action<uint> onExcludeFromNpcSale,
        Action onStartDryRun,
        Action onStartGuidedMode,
        Action onStartAutomatedMode,
        Action onOpenNpcSaleWindow)
        : base("Retainer Maid — Reorganization Planner###RetainerMaidPlanner")
    {
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _onRecalculatePlan = onRecalculatePlan ?? throw new ArgumentNullException(nameof(onRecalculatePlan));
        _onPinItemToContainer = onPinItemToContainer ?? throw new ArgumentNullException(nameof(onPinItemToContainer));
        _onClearPin = onClearPin ?? throw new ArgumentNullException(nameof(onClearPin));
        _onResetAllPins = onResetAllPins ?? throw new ArgumentNullException(nameof(onResetAllPins));
        _onExcludeFromNpcSale = onExcludeFromNpcSale ?? throw new ArgumentNullException(nameof(onExcludeFromNpcSale));
        _onStartDryRun = onStartDryRun ?? throw new ArgumentNullException(nameof(onStartDryRun));
        _onStartGuidedMode = onStartGuidedMode ?? throw new ArgumentNullException(nameof(onStartGuidedMode));
        _onStartAutomatedMode = onStartAutomatedMode ?? throw new ArgumentNullException(nameof(onStartAutomatedMode));
        _onOpenNpcSaleWindow = onOpenNpcSaleWindow ?? throw new ArgumentNullException(nameof(onOpenNpcSaleWindow));

        Size = new Vector2(1280, 780);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void UpdatePlan(
        CharacterInventoryState state,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> overrides,
        ReorganizationPlan plan,
        IReadOnlyList<AdvisoryRecommendation>? advisories = null)
    {
        _state = state;
        _prices = prices;
        _dispositions = dispositions;
        _overrides = overrides;
        _plan = plan;
        _advisories = advisories ?? [];
    }

    public override void Draw()
    {
        var state = _state;
        var plan = _plan;

        if (state is null || state.CharacterContentId == 0 || plan is null)
        {
            ImGui.TextUnformatted("No inventory plan available yet. Scan containers from the Dashboard first.");
            if (ImGui.Button("Recalculate Plan"))
            {
                _onRecalculatePlan();
            }
            return;
        }

        DrawTopControlBar(state, plan);
        ImGui.Separator();

        using var tabBar = ImRaii.TabBar("##ReorgPlannerTabs");
        if (!tabBar)
        {
            return;
        }

        using (var tab1 = ImRaii.TabItem("Planned Layout"))
        {
            if (tab1)
            {
                DrawPlannedLayoutTab(plan);
            }
        }

        using (var tab2 = ImRaii.TabItem("Original Layout"))
        {
            if (tab2)
            {
                DrawOriginalLayoutTab(plan);
            }
        }

        using (var tab3 = ImRaii.TabItem($"Diff ({plan.Layout.PhysicalMoveCount + plan.Layout.ConsolidationCount})"))
        {
            if (tab3)
            {
                DrawDiffTab(plan);
            }
        }

        using (var tab4 = ImRaii.TabItem($"NPC Sale Review ({plan.Layout.PlannedNpcSaleCount})"))
        {
            if (tab4)
            {
                DrawNpcSaleReviewTab(plan);
            }
        }

        using (var tab5 = ImRaii.TabItem("Advisory Actions"))
        {
            if (tab5)
            {
                DrawAdvisoryActionsTab(state);
            }
        }

        using (var tab6 = ImRaii.TabItem("Execution Summary"))
        {
            if (tab6)
            {
                DrawExecutionSummaryTab(plan);
            }
        }
    }

    private void DrawTopControlBar(CharacterInventoryState state, ReorganizationPlan plan)
    {
        ImGui.TextUnformatted($"Character: {state.CharacterName} @ {state.HomeWorld}   |   Moves: {plan.Layout.PhysicalMoveCount}   |   Consolidations: {plan.Layout.ConsolidationCount} (Frees {plan.Layout.SlotsFreedByConsolidation} slot(s))   |   Retainers: {plan.MoveGraph.RetainersToVisit.Count}");

        if (ImGui.Button("Recalculate Plan"))
        {
            _onRecalculatePlan();
        }
        ImGui.SameLine();
        if (ImGui.Button("Reset Destination Pins"))
        {
            _onResetAllPins();
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(260);
        ImGui.InputText("Filter items##PlannerFilter", ref _searchQuery, 128);
        ImGui.SameLine();

        if (plan.Validation.IsValid)
        {
            ImGui.TextColored(ColorFresh, $"VALID PLAN ({plan.Validation.Warnings.Count} warning(s))");
        }
        else
        {
            ImGui.TextColored(ColorRed, $"INFEASIBLE / INVALID ({plan.Validation.Errors.Count} error(s), {plan.Validation.Warnings.Count} warning(s))");
        }
    }

    private void DrawPlannedLayoutTab(ReorganizationPlan plan)
    {
        ImGui.TextColored(ColorCached, "Drag any unlocked item onto a plannable container header below (or right-click an item) to pin its target container.");

        var containerNames = plan.Layout.Containers.ToDictionary(c => c.ContainerId, c => c.DisplayName, StringComparer.Ordinal);
        var plannableContainers = plan.Layout.Containers
            .Where(c => c.IsAvailable && c.Tier != StorageTier.Excluded)
            .ToList();

        var orderedContainers = plan.Layout.Containers
            .OrderBy(c => c.Tier == StorageTier.Excluded ? 1 : 0)
            .ThenBy(c => c.Tier)
            .ThenBy(c => c.DisplayName, StringComparer.Ordinal)
            .ToList();

        var query = _searchQuery.Trim();

        using var scroll = ImRaii.Child("##PlannedScroll", new Vector2(0, -1), false);
        if (!scroll)
        {
            return;
        }

        foreach (var container in orderedContainers)
        {
            var isDropTarget = container.IsAvailable && container.Tier != StorageTier.Excluded;
            var headerLabel = isDropTarget
                ? $"{container.DisplayName} [{container.Tier}] — {container.OriginalOccupiedSlots} -> {container.PlannedOccupiedSlots} / {container.Capacity} slots ({container.Freshness})###plan_{container.ContainerId}"
                : $"{container.DisplayName} [EXCLUDED / {container.Freshness}] — {container.OriginalOccupiedSlots} / {(container.Capacity > 0 ? container.Capacity.ToString() : "?")} slots###plan_{container.ContainerId}";

            var open = ImGui.CollapsingHeader(headerLabel, ImGuiTreeNodeFlags.DefaultOpen);

            if (isDropTarget && ImGui.BeginDragDropTarget())
            {
                try
                {
                    var payload = ImGui.AcceptDragDropPayload(DragPayloadType, ImGuiDragDropFlags.None);
                    if (!payload.IsNull && payload.Delivery && _draggingItemId != 0)
                    {
                        var droppedItemId = _draggingItemId;
                        _draggingItemId = 0;
                        _onPinItemToContainer(droppedItemId, container.ContainerId);
                    }
                }
                finally
                {
                    ImGui.EndDragDropTarget();
                }
            }

            if (container.Capacity > 0)
            {
                var fraction = Math.Clamp((float)container.PlannedOccupiedSlots / container.Capacity, 0f, 1f);
                var delta = container.PlannedOccupiedSlots - container.OriginalOccupiedSlots;
                var deltaText = delta == 0 ? "0" : (delta > 0 ? $"+{delta}" : delta.ToString());
                ImGui.ProgressBar(fraction, new Vector2(-1, 16), $"{container.PlannedOccupiedSlots} / {container.Capacity} (Δ {deltaText}, +{container.IncomingCount} / -{container.OutgoingCount})");
            }

            if (!open)
            {
                continue;
            }

            var assigned = plan.Layout.Placements
                .Where(p => string.Equals(p.TargetContainerId, container.ContainerId, StringComparison.Ordinal))
                .Where(p => MatchesQuery(p.OriginalStack, query))
                .ToList();

            if (assigned.Count == 0)
            {
                ImGui.TextColored(ColorGrey, "  (No matching items assigned)");
                continue;
            }

            const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable;
            using var table = ImRaii.Table($"##PlanTbl_{container.ContainerId}", 6, flags);
            if (!table)
            {
                continue;
            }

            ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
            ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 50);
            ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 105);
            ImGui.TableSetupColumn("From", ImGuiTableColumnFlags.WidthFixed, 145);
            ImGui.TableSetupColumn("Disposition", ImGuiTableColumnFlags.WidthFixed, 150);
            ImGui.TableSetupColumn("Pin / Reason", ImGuiTableColumnFlags.WidthFixed, 230);
            ImGui.TableHeadersRow();

            foreach (var p in assigned)
            {
                var item = p.OriginalStack;
                var name = _metadataService.GetItemMetadata(item.ItemId)?.Name ?? $"Item #{item.ItemId}";
                _overrides.TryGetValue(item.ItemId, out var userOverride);
                var isPinned = !string.IsNullOrWhiteSpace(userOverride?.PinnedContainerId);

                ImGui.TableNextRow();
                ImGui.TableNextColumn();

                var label = p.IsProtected
                    ? $"[LOCKED] {name}"
                    : (isPinned ? $"[PIN] {name}" : name);

                ImGui.Selectable($"{label}##p_{item.ContainerId}_{item.SubContainerKey}_{item.SlotIndex}", false);

                if (!p.IsProtected && ImGui.BeginDragDropSource())
                {
                    try
                    {
                        _draggingItemId = item.ItemId;
                        ReadOnlySpan<byte> payloadBytes = BitConverter.GetBytes(item.ItemId);
                        ImGui.SetDragDropPayload(DragPayloadType, payloadBytes, ImGuiCond.None);
                        ImGui.TextUnformatted($"Pin '{name}' to container...");
                    }
                    finally
                    {
                        ImGui.EndDragDropSource();
                    }
                }

                if (!p.IsProtected && ImGui.BeginPopupContextItem($"pctx_{item.ContainerId}_{item.SubContainerKey}_{item.SlotIndex}"))
                {
                    try
                    {
                        if (isPinned && ImGui.MenuItem("Clear Destination Pin"))
                        {
                            _onClearPin(item.ItemId);
                        }

                        foreach (var target in plannableContainers)
                        {
                            if (ImGui.MenuItem($"Pin to {target.DisplayName}"))
                            {
                                _onPinItemToContainer(item.ItemId, target.ContainerId);
                            }
                        }
                    }
                    finally
                    {
                        ImGui.EndPopup();
                    }
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.IsHq ? $"{item.Quantity} HQ" : item.Quantity.ToString());

                ImGui.TableNextColumn();
                ImGui.TextColored(GetChangeColor(p.ChangeKind), p.ChangeKind.ToString());

                ImGui.TableNextColumn();
                var srcName = containerNames.GetValueOrDefault(p.SourceContainerId, p.SourceContainerId);
                ImGui.TextUnformatted(string.Equals(p.SourceContainerId, p.TargetContainerId, StringComparison.Ordinal) ? "Same" : srcName);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(p.Disposition.ToString());

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(p.Reason);
            }
        }
    }

    private void DrawOriginalLayoutTab(ReorganizationPlan plan)
    {
        ImGui.TextColored(ColorGrey, "Read-Only Original Snapshot — Amber: Moving Out | Blue: Consolidating | Red: Proposed NPC Sale | Grey: Unchanged/Protected");
        var containerNames = plan.Layout.Containers.ToDictionary(c => c.ContainerId, c => c.DisplayName, StringComparer.Ordinal);
        var query = _searchQuery.Trim();

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##OriginalLayoutTable", 6, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 55);
        ImGui.TableSetupColumn("Original Location", ImGuiTableColumnFlags.WidthFixed, 175);
        ImGui.TableSetupColumn("Planned State", ImGuiTableColumnFlags.WidthFixed, 115);
        ImGui.TableSetupColumn("Target Container", ImGuiTableColumnFlags.WidthFixed, 165);
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthFixed, 260);
        ImGui.TableHeadersRow();

        foreach (var p in plan.Layout.Placements)
        {
            if (!MatchesQuery(p.OriginalStack, query))
            {
                continue;
            }

            var item = p.OriginalStack;
            var name = _metadataService.GetItemMetadata(item.ItemId)?.Name ?? $"Item #{item.ItemId}";

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(name);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.IsHq ? $"{item.Quantity} HQ" : item.Quantity.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{containerNames.GetValueOrDefault(p.SourceContainerId, p.SourceContainerId)} ({item.SubContainerKey}:{item.SlotIndex})");

            ImGui.TableNextColumn();
            ImGui.TextColored(GetChangeColor(p.ChangeKind), p.ChangeKind.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(containerNames.GetValueOrDefault(p.TargetContainerId, p.TargetContainerId));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(p.Reason);
        }
    }

    private void DrawDiffTab(ReorganizationPlan plan)
    {
        var containerNames = plan.Layout.Containers.ToDictionary(c => c.ContainerId, c => c.DisplayName, StringComparer.Ordinal);
        var query = _searchQuery.Trim();

        ImGui.TextUnformatted("Container Capacity Diff:");
        const ImGuiTableFlags capFlags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable;
        using (var capTable = ImRaii.Table("##DiffContainerTable", 7, capFlags, new Vector2(0, 175)))
        {
            if (capTable)
            {
                ImGui.TableSetupColumn("Container", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Original", ImGuiTableColumnFlags.WidthFixed, 75);
                ImGui.TableSetupColumn("Planned", ImGuiTableColumnFlags.WidthFixed, 75);
                ImGui.TableSetupColumn("Delta", ImGuiTableColumnFlags.WidthFixed, 65);
                ImGui.TableSetupColumn("In", ImGuiTableColumnFlags.WidthFixed, 55);
                ImGui.TableSetupColumn("Out", ImGuiTableColumnFlags.WidthFixed, 55);
                ImGui.TableSetupColumn("Freshness", ImGuiTableColumnFlags.WidthFixed, 85);
                ImGui.TableHeadersRow();

                foreach (var c in plan.Layout.Containers)
                {
                    var delta = c.PlannedOccupiedSlots - c.OriginalOccupiedSlots;
                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.DisplayName);
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{c.OriginalOccupiedSlots}/{c.Capacity}");
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{c.PlannedOccupiedSlots}/{c.Capacity}");
                    ImGui.TableNextColumn();
                    ImGui.TextColored(delta < 0 ? ColorFresh : (delta > 0 ? ColorAmber : ColorGrey), delta.ToString("+#;-#;0"));
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.IncomingCount.ToString());
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.OutgoingCount.ToString());
                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(c.Freshness.ToString());
                }
            }
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Changed Items:");

        var changes = plan.Layout.Placements
            .Where(p => p.ChangeKind is PlannedChangeKind.Moved or PlannedChangeKind.Consolidated or PlannedChangeKind.PlannedNpcSale)
            .Where(p => MatchesQuery(p.OriginalStack, query))
            .ToList();

        const ImGuiTableFlags diffFlags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var diffTable = ImRaii.Table("##DiffItemsTable", 6, diffFlags, new Vector2(0, -1));
        if (!diffTable)
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 55);
        ImGui.TableSetupColumn("Change", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableSetupColumn("From", ImGuiTableColumnFlags.WidthFixed, 150);
        ImGui.TableSetupColumn("To", ImGuiTableColumnFlags.WidthFixed, 150);
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthFixed, 260);
        ImGui.TableHeadersRow();

        foreach (var p in changes)
        {
            var item = p.OriginalStack;
            var name = _metadataService.GetItemMetadata(item.ItemId)?.Name ?? $"Item #{item.ItemId}";
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.Quantity.ToString());
            ImGui.TableNextColumn();
            ImGui.TextColored(GetChangeColor(p.ChangeKind), p.ChangeKind.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(containerNames.GetValueOrDefault(p.SourceContainerId, p.SourceContainerId));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(p.ChangeKind == PlannedChangeKind.PlannedNpcSale
                ? "NPC Vendor (Review)"
                : containerNames.GetValueOrDefault(p.TargetContainerId, p.TargetContainerId));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(p.Reason);
        }
    }

    private void DrawNpcSaleReviewTab(ReorganizationPlan plan)
    {
        ImGui.TextColored(ColorAmber, "SAFETY NOTICE: NPC selling is handled in a dedicated workflow requiring live verification and double confirmation (SELL).");
        ImGui.SameLine();
        if (ImGui.SmallButton("Open NPC Sale Workflow"))
        {
            _onOpenNpcSaleWindow();
        }
        var containerNames = plan.Layout.Containers.ToDictionary(c => c.ContainerId, c => c.DisplayName, StringComparer.Ordinal);
        var query = _searchQuery.Trim();

        var candidates = plan.Layout.Placements
            .Where(p => p.ChangeKind == PlannedChangeKind.PlannedNpcSale)
            .Where(p => MatchesQuery(p.OriginalStack, query))
            .ToList();

        var totalQty = candidates.Sum(c => c.OriginalStack.Quantity);
        long totalGil = 0;
        foreach (var c in candidates)
        {
            var unitVendor = _metadataService.GetItemMetadata(c.OriginalStack.ItemId)?.VendorSellPrice ?? 0;
            totalGil += (long)unitVendor * c.OriginalStack.Quantity;
        }

        ImGui.TextUnformatted($"Sale Candidates: {candidates.Count} stack(s)   |   Total Quantity: {totalQty}   |   Estimated Vendor Gil: {totalGil:N0}g");
        ImGui.Separator();

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##NpcSaleReviewTable", 8, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthFixed, 145);
        ImGui.TableSetupColumn("Unit Vendor", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("Total Vendor", ImGuiTableColumnFlags.WidthFixed, 85);
        ImGui.TableSetupColumn("Market", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthFixed, 230);
        ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableHeadersRow();

        foreach (var p in candidates)
        {
            var item = p.OriginalStack;
            var meta = _metadataService.GetItemMetadata(item.ItemId);
            var name = meta?.Name ?? $"Item #{item.ItemId}";
            var unitVendor = meta?.VendorSellPrice ?? 0;
            _prices.TryGetValue(item.ItemId, out var priceEval);
            var marketPrice = priceEval?.Record?.GetPreferredUnitPrice(item.IsHq);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(name);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(item.Quantity.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(containerNames.GetValueOrDefault(p.SourceContainerId, p.SourceContainerId));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{unitVendor:N0}g");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{(long)unitVendor * item.Quantity:N0}g");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(meta?.IsUntradable == true
                ? "Untradable"
                : (marketPrice.HasValue ? $"{marketPrice.Value:N0}g" : "Missing"));

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(p.Reason);

            ImGui.TableNextColumn();
            if (ImGui.SmallButton($"Exclude##ex_{item.ContainerId}_{item.SubContainerKey}_{item.SlotIndex}"))
            {
                _onExcludeFromNpcSale(item.ItemId);
            }
        }
    }

    private void DrawAdvisoryActionsTab(CharacterInventoryState state)
    {
        ImGui.TextColored(ColorCached, "Advisory Actions are manual recommendations (Armoire, Glamour Dresser, GC Expert Delivery, Doman Enclave, Calamity Salvager, Desynthesis, Ownership Review) and are never auto-executed.");

        if (ImGui.SmallButton(_selectedAdvisoryCategory is null ? "[All]" : "All"))
        {
            _selectedAdvisoryCategory = null;
        }
        foreach (var cat in Enum.GetValues<AdvisoryCategory>())
        {
            ImGui.SameLine();
            var label = _selectedAdvisoryCategory == cat ? $"[{cat}]" : cat.ToString();
            if (ImGui.SmallButton($"{label}##advcat_{cat}"))
            {
                _selectedAdvisoryCategory = cat;
            }
        }

        var query = _searchQuery.Trim();
        var filtered = _advisories
            .Where(a => _selectedAdvisoryCategory is null || a.Category == _selectedAdvisoryCategory.Value)
            .Where(a => string.IsNullOrEmpty(query)
                || a.ItemName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || a.ContainerName.Contains(query, StringComparison.OrdinalIgnoreCase)
                || a.SuggestedAction.Contains(query, StringComparison.OrdinalIgnoreCase)
                || a.Reason.Contains(query, StringComparison.OrdinalIgnoreCase))
            .ToList();

        ImGui.TextUnformatted($"Showing {filtered.Count} advisory recommendation(s) out of {_advisories.Count} total.");

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##AdvisoryTable", 6, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthFixed, 175);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthFixed, 140);
        ImGui.TableSetupColumn("Suggested Action", ImGuiTableColumnFlags.WidthFixed, 175);
        ImGui.TableSetupColumn("Est. Benefit", ImGuiTableColumnFlags.WidthFixed, 175);
        ImGui.TableSetupColumn("Reason", ImGuiTableColumnFlags.WidthFixed, 290);
        ImGui.TableHeadersRow();

        foreach (var adv in filtered)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(ColorAmber, adv.Category.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(adv.Quantity > 1 ? $"{adv.ItemName} x{adv.Quantity}" : adv.ItemName);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(adv.ContainerName);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(adv.SuggestedAction);
            ImGui.TableNextColumn();
            ImGui.TextColored(ColorFresh, adv.EstimatedBenefit);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(adv.Reason);
        }
    }

    private void DrawExecutionSummaryTab(ReorganizationPlan plan)
    {
        var validation = plan.Validation;
        var graph = plan.MoveGraph;

        if (validation.IsValid)
        {
            ImGui.TextColored(ColorFresh, "Validation Status: PASSED — MoveGraph is feasible and passes all safety invariants.");
        }
        else
        {
            ImGui.TextColored(ColorRed, "Validation Status: FAILED — Execution blocked due to errors below:");
            foreach (var err in validation.Errors)
            {
                ImGui.TextColored(ColorRed, $"  [ERROR] {err}");
            }
        }

        if (validation.Warnings.Count > 0)
        {
            foreach (var warn in validation.Warnings)
            {
                ImGui.TextColored(ColorAmber, $"  [WARN] {warn}");
            }
        }

        ImGui.Separator();
        ImGui.TextUnformatted($"Retainers to Visit: {graph.RetainersToVisit.Count}   |   Planned Operations: {graph.Operations.Count}   |   Initial Free Player Slots: {graph.InitialFreePlayerSlots}   |   Peak Staging Slots Used: {graph.PeakStagingSlotsUsed}");

        if (ImGui.Button("Recalculate Plan##ExecTab"))
        {
            _onRecalculatePlan();
        }
        ImGui.SameLine();
        if (ImGui.Button("Reset Destination Pins##ExecTab"))
        {
            _onResetAllPins();
        }
        ImGui.SameLine();
        var canStartGuided = validation.IsValid && graph.IsFeasible && graph.Operations.Count > 0;
        using (ImRaii.Disabled(!canStartGuided))
        {
            if (ImGui.Button("Dry-Run Simulate Plan"))
            {
                _onStartDryRun();
            }
            ImGui.SameLine();
            if (ImGui.Button("Start Guided Mode"))
            {
                _onStartGuidedMode();
            }
            ImGui.SameLine();
            if (ImGui.Button("Open Automated Mode"))
            {
                _onStartAutomatedMode();
            }
        }

        ImGui.Separator();
        ImGui.TextUnformatted("Execution MoveGraph Operations (Preview Only):");

        var containerNames = plan.Layout.Containers.ToDictionary(c => c.ContainerId, c => c.DisplayName, StringComparer.Ordinal);
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##MoveGraphOpsTable", 8, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Wave", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("Op ID", ImGuiTableColumnFlags.WidthFixed, 75);
        ImGui.TableSetupColumn("Kind", ImGuiTableColumnFlags.WidthFixed, 125);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("Source", ImGuiTableColumnFlags.WidthFixed, 145);
        ImGui.TableSetupColumn("Destination", ImGuiTableColumnFlags.WidthFixed, 145);
        ImGui.TableSetupColumn("Depends On", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableHeadersRow();

        foreach (var op in graph.Operations)
        {
            var name = _metadataService.GetItemMetadata(op.ItemId)?.Name ?? $"Item #{op.ItemId}";
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(op.WaveIndex.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(op.OperationId);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(op.Kind.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(name);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(op.Quantity.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(containerNames.GetValueOrDefault(op.SourceContainerId, op.SourceContainerId));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(containerNames.GetValueOrDefault(op.DestinationContainerId, op.DestinationContainerId));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(op.DependsOnOperationIds.Count > 0 ? string.Join(", ", op.DependsOnOperationIds) : "-");
        }
    }

    private bool MatchesQuery(ItemStack item, string query)
    {
        if (string.IsNullOrEmpty(query))
        {
            return true;
        }

        var name = _metadataService.GetItemMetadata(item.ItemId)?.Name ?? $"Item #{item.ItemId}";
        return name.Contains(query, StringComparison.OrdinalIgnoreCase)
            || item.ItemId.ToString().Contains(query, StringComparison.Ordinal);
    }

    private static Vector4 GetChangeColor(PlannedChangeKind kind)
    {
        return kind switch
        {
            PlannedChangeKind.Moved => ColorAmber,
            PlannedChangeKind.Consolidated => ColorCached,
            PlannedChangeKind.PlannedNpcSale => ColorRed,
            _ => ColorGrey,
        };
    }
}
