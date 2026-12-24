using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface;
using Dalamud.Interface.Utility.Raii;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Execution;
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
/// "Appraisal Counter" Selling interface separating Market Board staging (Lavender)
/// from irreversible double-confirmed ("SELL") NPC Vendor sale execution (Muted Rose) (Section 10).
/// </summary>
public sealed class SellingWindow
{
    private enum SellingTab
    {
        NpcVendorAppraisal = 0,
        MarketBoardStaging = 1,
        SaleAuditHistory = 2,
        DealAppraisal = 3,
    }

    private readonly ThemeManager _themeManager;
    private readonly MaidAssetProvider _assets;
    private readonly IMetadataService _metadataService;
    private readonly NpcSaleSettings _npcSettings;
    private readonly Action _onRebuildCandidates;
    private readonly Action<uint> _onExcludeItem;
    private readonly Action _onStartSales;
    private readonly Action _onResumeSales;
    private readonly Action _onEmergencyStop;

    private SellingTab _activeTab = SellingTab.NpcVendorAppraisal;
    private CharacterInventoryState? _inventoryState;
    private ReorganizationPlan? _plan;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();

    private NpcSaleSession? _session;
    private IReadOnlyList<NpcSaleAuditRecord> _auditHistory = [];
    private DealAppraisalResult _dealAppraisal = DealAppraisalResult.Empty;

    public SellingWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadataService,
        NpcSaleSettings npcSettings,
        Action onRebuildCandidates,
        Action<uint> onExcludeItem,
        Action onStartSales,
        Action onResumeSales,
        Action onEmergencyStop)
    {
        _themeManager = themeManager;
        _assets = assets;
        _metadataService = metadataService;
        _npcSettings = npcSettings;
        _onRebuildCandidates = onRebuildCandidates;
        _onExcludeItem = onExcludeItem;
        _onStartSales = onStartSales;
        _onResumeSales = onResumeSales;
        _onEmergencyStop = onEmergencyStop;
    }

    public bool IsNpcSaleRunning => false;

    public void UpdateDealAppraisal(DealAppraisalResult result)
    {
        _dealAppraisal = result ?? DealAppraisalResult.Empty;
    }

    public void UpdateMarketContext(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions)
    {
        _inventoryState = state;
        _plan = plan;
        _prices = prices;
        _dispositions = dispositions;
    }

    public void UpdateNpcSaleView(
        NpcSaleSession? session,
        IReadOnlyList<NpcSaleAuditRecord> auditHistory)
    {
        _session = session;
        _auditHistory = auditHistory;
    }

    public void Draw()
    {
        var theme = _themeManager.Current;
        var s = theme.Style;

        // Top Appraisal Sub-Navigation + Stop
        var npcCount = _session?.Items.Count ?? 0;
        var mbCount = _dispositions.Values.Count(d => d.Action == ItemDisposition.PrepareForMarketBoard);

        if (_activeTab == SellingTab.NpcVendorAppraisal
            ? MaidButton.Primary(FontAwesomeIcon.Coins, $"NPC Vendor Appraisal ({npcCount})", theme, id: "tabNpc")
            : MaidButton.Neutral(FontAwesomeIcon.Coins, $"NPC Vendor Appraisal ({npcCount})", theme, id: "tabNpc"))
        {
            _activeTab = SellingTab.NpcVendorAppraisal;
        }
        ImGui.SameLine(0, 6f * s.Scale);

        if (_activeTab == SellingTab.MarketBoardStaging
            ? MaidButton.Secondary(FontAwesomeIcon.Gem, $"Market Board Staging ({mbCount})", theme, id: "tabMarket")
            : MaidButton.Neutral(FontAwesomeIcon.Gem, $"Market Board Staging ({mbCount})", theme, id: "tabMarket"))
        {
            _activeTab = SellingTab.MarketBoardStaging;
        }
        ImGui.SameLine(0, 6f * s.Scale);

        var dealCount = _dealAppraisal.MarketDeals.Count + _dealAppraisal.NpcDeals.Count;
        if (_activeTab == SellingTab.DealAppraisal
            ? MaidButton.Secondary(FontAwesomeIcon.Star, $"Deal Appraisal ({dealCount})", theme, id: "tabDeals")
            : MaidButton.Neutral(FontAwesomeIcon.Star, $"Deal Appraisal ({dealCount})", theme, id: "tabDeals"))
        {
            _activeTab = SellingTab.DealAppraisal;
        }
        ImGui.SameLine(0, 6f * s.Scale);

        if (_activeTab == SellingTab.SaleAuditHistory
            ? MaidButton.Primary($"Audit Ledger ({_auditHistory.Count})", theme)
            : MaidButton.Neutral($"Audit Ledger ({_auditHistory.Count})", theme))
        {
            _activeTab = SellingTab.SaleAuditHistory;
        }

        MaidPanel.DrawLaceSeparator(theme);

        switch (_activeTab)
        {
            case SellingTab.NpcVendorAppraisal:
                DrawNpcVendorAppraisal(theme);
                break;
            case SellingTab.MarketBoardStaging:
                DrawMarketBoardStaging(theme);
                break;
            case SellingTab.SaleAuditHistory:
                DrawAuditHistory(theme);
                break;
            case SellingTab.DealAppraisal:
                DrawDealAppraisal(theme);
                break;
        }
    }

    private void DrawDealAppraisal(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        MaidIcon.DrawInline(
            FontAwesomeIcon.Star,
            MaidColors.SellingMarketCandidate,
            "DEAL APPRAISAL — Scans the whole available inventory for outstandingly good deals. Staples, useful items, and unregistered rare items are excluded.");

        var result = _dealAppraisal;
        if (result.MarketDeals.Count == 0 && result.NpcDeals.Count == 0)
        {
            ImGui.Spacing();
            MaidPanel.DrawMascotCallout(
                "##DealsEmpty",
                theme,
                _assets,
                MaidMascotExpression.Thinking,
                "No outstanding deals found in the current inventory.",
                $"Scanned {result.ScannedStacks} stack(s). Market deals need fresh prices, real sales in the last 7 days, and high value. NPC deals need a very high vendor price that the market does not beat.");
            return;
        }

        var availH = ImGui.GetContentRegionAvail().Y;
        var marketH = result.NpcDeals.Count == 0
            ? availH
            : MathF.Max(140f * s.Scale, availH * 0.45f);

        ImGui.TextColored(
            MaidColors.SellingMarketCandidate,
            $"Market Deals ({result.MarketDeals.Count}) — unit >= {DealAppraisalService.MinMarketNetUnitGil:N0}g, velocity >= {DealAppraisalService.MinMarketVelocityPerDay:0.0}/day, net >= {DealAppraisalService.MinMarketNetTotalOrUnitGil:N0}g (unit or stack), net >= {DealAppraisalService.MinMarketToVendorRatio:0.#}x vendor");
        DrawDealTable("##DealMarketTable", result.MarketDeals, theme, marketH, isMarket: true,
            "No market deals match the outstanding-deal thresholds.");

        if (result.NpcDeals.Count > 0 || result.MarketDeals.Count > 0)
        {
            ImGui.Spacing();
        }

        ImGui.TextColored(
            MaidColors.SellingNpcCandidate,
            $"NPC Deals ({result.NpcDeals.Count}) — vendor >= {DealAppraisalService.MinNpcUnitGil:N0}g each and >= {DealAppraisalService.MinNpcTotalGil:N0}g total, market does not beat it");
        DrawDealTable("##DealNpcTable", result.NpcDeals, theme, 0, isMarket: false,
            "No NPC deals match the outstanding-deal thresholds.");
    }

    private void DrawDealTable(
        string id,
        IReadOnlyList<DealAppraisalCandidate> deals,
        MaidTheme theme,
        float height,
        bool isMarket,
        string emptyText)
    {
        var p = theme.Palette;
        var s = theme.Style;
        if (deals.Count == 0)
        {
            ImGui.TextColored(p.TextMuted, emptyText);
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table(id, 6, flags, new Vector2(0, height));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 44f * s.Scale);
        ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthFixed, 135f * s.Scale);
        ImGui.TableSetupColumn(isMarket ? "Unit Market" : "Unit Vendor", ImGuiTableColumnFlags.WidthFixed, 85f * s.Scale);
        ImGui.TableSetupColumn(isMarket ? "Net Total" : "Total", ImGuiTableColumnFlags.WidthFixed, 90f * s.Scale);
        ImGui.TableSetupColumn("Demand & Notes", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableHeadersRow();

        foreach (var deal in deals)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (_assets.TryGetItemIcon(deal.IconId, deal.IsHq, out var tex) && tex is not null)
            {
                ImGui.Image(tex.Handle, new Vector2(s.SmallIconSize, s.SmallIconSize));
                ImGui.SameLine(0, 5f * s.Scale);
            }
            ImGui.TextColored(
                isMarket ? MaidColors.SellingMarketCandidate : MaidColors.SellingNpcCandidate,
                deal.IsHq ? $"{deal.ItemName} [HQ]" : deal.ItemName);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(deal.Quantity.ToString());

            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextSecondary, $"{deal.SourceContainerName} ({deal.SourceSlotIndex})");

            ImGui.TableNextColumn();
            ImGui.TextColored(MaidColors.Gold, $"{deal.UnitGil:N0}g");

            ImGui.TableNextColumn();
            ImGui.TextColored(MaidColors.Gold, $"{deal.TotalGil:N0}g");

            ImGui.TableNextColumn();
            var demand = deal.VelocityPerDay.HasValue
                ? $"{deal.VelocityPerDay.Value:0.0}/day ({deal.Reliability})  •  "
                : string.Empty;
            ImGui.TextColored(p.TextMuted, $"{demand}{deal.Detail}");
        }
    }

    private void DrawNpcVendorAppraisal(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var isRunning = IsNpcSaleRunning;

        MaidIcon.DrawInline(
            FontAwesomeIcon.InfoCircle,
            p.AccentSecondary,
            "Manual Appraisal Mode — Review NPC vendor sale candidates below and sell them manually at any NPC vendor.");

        using (ImRaii.Disabled(isRunning))
        {
            var allowHq = _npcSettings.AllowHqItems;
            if (ImGui.Checkbox("Allow HQ Items (blocked by default)", ref allowHq))
            {
                _npcSettings.AllowHqItems = allowHq;
                _onRebuildCandidates();
            }
            ImGui.SameLine();
            var allowRare = _npcSettings.AllowRareItems;
            if (ImGui.Checkbox("Allow Rare Items (blocked by default)", ref allowRare))
            {
                _npcSettings.AllowRareItems = allowRare;
                _onRebuildCandidates();
            }
            ImGui.SameLine();
            if (MaidButton.Small("Refresh Appraisal List", theme))
            {
                _onRebuildCandidates();
            }
        }

        var session = _session;
        if (session is null || session.Items.Count == 0)
        {
            ImGui.Spacing();
            MaidPanel.DrawMascotCallout(
                "##SellNoNpc",
                theme,
                _assets,
                MaidMascotExpression.Happy,
                "No NPC vendor sale candidates are queued.",
                "Protected, high-value, unpriced tradable, and uncertain-ownership items are automatically withheld from the vendor counter.");
            return;
        }

        ImGui.TextColored(p.TextSecondary, $"Candidates: {session.Items.Count}  •  Eligible: {session.EligibleCount}");

        var confirmFooterH = 1f;
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;

        using (var table = ImRaii.Table("##AppraisalNpcTable", 11, flags, new Vector2(0, -confirmFooterH)))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Sell", ImGuiTableColumnFlags.WidthFixed, 38f * s.Scale);
                ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 44f * s.Scale);
                ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthFixed, 130f * s.Scale);
                ImGui.TableSetupColumn("Unit Gil", ImGuiTableColumnFlags.WidthFixed, 68f * s.Scale);
                ImGui.TableSetupColumn("Total Gil", ImGuiTableColumnFlags.WidthFixed, 76f * s.Scale);
                ImGui.TableSetupColumn("Market & Vel", ImGuiTableColumnFlags.WidthFixed, 125f * s.Scale);
                ImGui.TableSetupColumn("Freshness", ImGuiTableColumnFlags.WidthFixed, 78f * s.Scale);
                ImGui.TableSetupColumn("Rarity", ImGuiTableColumnFlags.WidthFixed, 62f * s.Scale);
                ImGui.TableSetupColumn("Protection / Appraisal Note", ImGuiTableColumnFlags.WidthFixed, 235f * s.Scale);
                ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 68f * s.Scale);
                ImGui.TableHeadersRow();

                for (var idx = 0; idx < session.Items.Count; idx++)
                {
                    var item = session.Items[idx];
                    var meta = _metadataService.GetItemMetadata(item.ItemId);
                    _prices.TryGetValue(item.ItemId, out var priceEval);

                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();
                    using (ImRaii.Disabled(true))
                    {
                        var selected = item.IsSelected;
                        if (ImGui.Checkbox($"##nps_{idx}", ref selected))
                        {
                            session.SetItemSelected(idx, selected);
                        }
                    }

                    ImGui.TableNextColumn();
                    if (meta is not null && _assets.TryGetItemIcon(meta.IconId, item.IsHq, out var tex) && tex is not null)
                    {
                        ImGui.Image(tex.Handle, new Vector2(s.SmallIconSize, s.SmallIconSize));
                        ImGui.SameLine(0, 5f * s.Scale);
                    }
                    var nameCol = item.IsBlocked ? MaidColors.StatusLocked : MaidColors.SellingNpcCandidate;
                    ImGui.TextColored(nameCol, item.IsHq ? $"{item.ItemName} [HQ]" : item.ItemName);
                    if (meta is { IsEquippable: true, EquipLevel: 1 })
                    {
                        ImGui.SameLine(0, 7f * s.Scale);
                        ImGui.TextColored(p.AccentSecondary, "Lv 1 Glamour");
                    }
                    else if (meta is { IsEquippable: true, EquipLevel: > 1 })
                    {
                        ImGui.SameLine(0, 7f * s.Scale);
                        ImGui.TextColored(p.TextMuted, $"Lv {meta.EquipLevel} · iLvl {meta.ItemLevel}");
                    }

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(item.Quantity.ToString());

                    ImGui.TableNextColumn();
                    ImGui.TextColored(p.TextSecondary, $"{item.SourceContainerName} ({item.SourceSlotIndex})");

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{item.UnitVendorGil:N0}g");

                    ImGui.TableNextColumn();
                    var highVal = item.Warnings.HasFlag(NpcSaleWarningFlags.HighValue);
                    ImGui.TextColored(highVal ? MaidColors.SellingHighValueWarning : p.TextPrimary, $"{item.TotalVendorGil:N0}g");

                    ImGui.TableNextColumn();
                    if (item.IsUntradable)
                    {
                        ImGui.TextColored(p.TextMuted, "Untradable");
                    }
                    else if (item.MarketUnitGil.HasValue)
                    {
                        var vel = priceEval?.Record?.EffectiveVelocity ?? 0.0;
                        ImGui.TextUnformatted($"{item.MarketUnitGil.Value:N0}g ({vel:0.0}/d)");
                    }
                    else
                    {
                        MaidIcon.Draw(FontAwesomeIcon.ExclamationTriangle, MaidColors.SellingUncertainPrice);
                        ImGui.SameLine(0, 4f * s.Scale);
                        ImGui.TextColored(MaidColors.SellingUncertainPrice, "Missing");
                    }

                    ImGui.TableNextColumn();
                    var rel = priceEval?.Reliability ?? (item.IsUntradable ? MarketDataReliability.NonTradable : MarketDataReliability.Missing);
                    var relCol = rel switch
                    {
                        MarketDataReliability.Fresh => MaidColors.StatusFresh,
                        MarketDataReliability.Cached => MaidColors.StatusCached,
                        MarketDataReliability.NonTradable => p.TextMuted,
                        _ => MaidColors.SellingUncertainPrice,
                    };
                    ImGui.TextColored(relCol, rel.ToString());

                    ImGui.TableNextColumn();
                    ImGui.TextColored(MaidColors.GetRarityColor(item.Rarity), $"R{item.Rarity}");

                    ImGui.TableNextColumn();
                    if (item.IsBlocked)
                    {
                        MaidIcon.DrawInline(FontAwesomeIcon.Lock, MaidColors.StatusLocked, item.BlockReason!);
                    }
                    else if (highVal)
                    {
                        MaidIcon.DrawInline(
                            FontAwesomeIcon.Gem,
                            MaidColors.SellingHighValueWarning,
                            $"High Value ({item.Warnings})");
                    }
                    else if (item.Warnings != NpcSaleWarningFlags.None)
                    {
                        MaidIcon.DrawInline(FontAwesomeIcon.ExclamationTriangle, MaidColors.SellingUncertainPrice, item.Warnings.ToString());
                    }
                    else
                    {
                        MaidIcon.DrawInline(FontAwesomeIcon.CheckCircle, MaidColors.StatusFresh, item.Reason!);
                    }

                    ImGui.TableNextColumn();
                    using (ImRaii.Disabled(isRunning))
                    {
                        if (MaidButton.Small($"Exclude##ex_{idx}", theme))
                        {
                            session.RemoveItem(item.ItemId);
                            _onExcludeItem(item.ItemId);
                            break;
                        }
                    }
                }
            }
        }

    }

    private void DrawMarketBoardStaging(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        MaidIcon.DrawInline(
            FontAwesomeIcon.Gem,
            MaidColors.SellingMarketCandidate,
            "MARKET BOARD STAGING — Tradable items meeting market liquidity & price thresholds. Staged to your Market Retainer compartment for manual listing (never sold to NPC vendors).");

        if (_inventoryState is null)
        {
            ImGui.TextColored(p.TextMuted, "No inventory snapshot loaded.");
            return;
        }

        var containerNames = _inventoryState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal);
        var placementsByKey = _plan?.Layout.Placements.ToDictionary(
            pl => OwnershipAssessment.MakeSlotKey(pl.OriginalStack.ContainerId, pl.OriginalStack.SubContainerKey, pl.OriginalStack.SlotIndex),
            pl => pl,
            StringComparer.Ordinal) ?? new Dictionary<string, PlannedItemPlacement>(StringComparer.Ordinal);

        var mbItems = new List<(ItemStack Stack, ItemMetadata? Meta, DispositionDecision Disp, MarketPriceEvaluation? Price, PlannedItemPlacement? Placement)>();
        foreach (var entry in _inventoryState.Containers)
        {
            foreach (var item in entry.Snapshot.Items)
            {
                var key = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
                if (_dispositions.TryGetValue(key, out var disp) && disp.Action == ItemDisposition.PrepareForMarketBoard)
                {
                    var meta = _metadataService.GetItemMetadata(item.ItemId);
                    _prices.TryGetValue(item.ItemId, out var price);
                    placementsByKey.TryGetValue(key, out var pl);
                    mbItems.Add((item, meta, disp, price, pl));
                }
            }
        }

        if (mbItems.Count == 0)
        {
            ImGui.Spacing();
            MaidPanel.DrawMascotCallout(
                "##MbEmpty",
                theme,
                _assets,
                MaidMascotExpression.Thinking,
                "No Market Board staging candidates identified yet.",
                "Refresh Universalis prices on the Dashboard or adjust market price/velocity thresholds in Settings.");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##MarketStagingTable", 8, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 48f * s.Scale);
        ImGui.TableSetupColumn("Current Location", ImGuiTableColumnFlags.WidthFixed, 135f * s.Scale);
        ImGui.TableSetupColumn("Planned Staging", ImGuiTableColumnFlags.WidthFixed, 145f * s.Scale);
        ImGui.TableSetupColumn("Unit Market", ImGuiTableColumnFlags.WidthFixed, 95f * s.Scale);
        ImGui.TableSetupColumn("Est. Total", ImGuiTableColumnFlags.WidthFixed, 100f * s.Scale);
        ImGui.TableSetupColumn("Velocity & Freshness", ImGuiTableColumnFlags.WidthFixed, 140f * s.Scale);
        ImGui.TableSetupColumn("Recommendation Explanation", ImGuiTableColumnFlags.WidthFixed, 250f * s.Scale);
        ImGui.TableHeadersRow();

        foreach (var row in mbItems)
        {
            var name = row.Meta?.Name ?? $"Item #{row.Stack.ItemId}";
            var unitPrice = row.Price?.Record?.GetPreferredUnitPrice(row.Stack.IsHq);
            var totalMarket = unitPrice.HasValue ? (long)unitPrice.Value * row.Stack.Quantity : (long?)null;

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            if (row.Meta is not null && _assets.TryGetItemIcon(row.Meta.IconId, row.Stack.IsHq, out var tex) && tex is not null)
            {
                ImGui.Image(tex.Handle, new Vector2(s.SmallIconSize, s.SmallIconSize));
                ImGui.SameLine(0, 5f * s.Scale);
            }
            ImGui.TextColored(MaidColors.SellingMarketCandidate, row.Stack.IsHq ? $"{name} [HQ]" : name);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(row.Stack.Quantity.ToString());

            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextSecondary, containerNames.GetValueOrDefault(row.Stack.ContainerId, row.Stack.ContainerId));

            ImGui.TableNextColumn();
            var targetId = row.Placement?.TargetContainerId ?? row.Stack.ContainerId;
            ImGui.TextColored(MaidColors.SellingMarketCandidate, containerNames.GetValueOrDefault(targetId, targetId));

            ImGui.TableNextColumn();
            if (unitPrice.HasValue)
            {
                ImGui.TextColored(p.TextPrimary, $"{unitPrice.Value:N0}g");
            }
            else
            {
                MaidIcon.DrawInline(FontAwesomeIcon.ExclamationTriangle, MaidColors.SellingUncertainPrice, "Uncertain");
            }

            ImGui.TableNextColumn();
            ImGui.TextColored(
                totalMarket >= 50_000 ? MaidColors.SellingHighValueWarning : p.TextPrimary,
                totalMarket.HasValue ? $"{totalMarket.Value:N0}g" : "-");

            ImGui.TableNextColumn();
            var vel = row.Price?.Record?.EffectiveVelocity;
            var rel = row.Price?.Reliability ?? MarketDataReliability.Missing;
            ImGui.TextColored(p.TextSecondary, vel.HasValue ? $"{vel.Value:0.0}/d ({rel})" : rel.ToString());

            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextMuted, row.Disp.Reason);
        }
    }

    private void DrawAuditHistory(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;

        if (_auditHistory.Count == 0)
        {
            MaidPanel.DrawMascotCallout(
                "##AuditEmpty",
                theme,
                _assets,
                MaidMascotExpression.Thinking,
                "No NPC vendor sale audit entries recorded.",
                "Completed or failed NPC vendor sale batches will appear here for this character.");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##NpcAuditLedgerTbl", 8, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Timestamp (UTC)", ImGuiTableColumnFlags.WidthFixed, 145f * s.Scale);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 115f * s.Scale);
        ImGui.TableSetupColumn("Vendor", ImGuiTableColumnFlags.WidthFixed, 130f * s.Scale);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 45f * s.Scale);
        ImGui.TableSetupColumn("Expected", ImGuiTableColumnFlags.WidthFixed, 85f * s.Scale);
        ImGui.TableSetupColumn("Verified Delta", ImGuiTableColumnFlags.WidthFixed, 95f * s.Scale);
        ImGui.TableSetupColumn("Note", ImGuiTableColumnFlags.WidthFixed, 210f * s.Scale);
        ImGui.TableHeadersRow();

        foreach (var entry in _auditHistory)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextMuted, entry.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss"));

            ImGui.TableNextColumn();
            StatusIndicator.DrawInline(
                entry.Status == NpcSaleAuditStatus.VerifiedSold ? MaidSemanticStatus.Successful : MaidSemanticStatus.Error,
                entry.Status.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.VendorName);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.IsHq ? $"{entry.ItemName} [HQ]" : entry.ItemName);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Quantity.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{entry.ExpectedTotalVendorGil:N0}g");

            ImGui.TableNextColumn();
            ImGui.TextColored(MaidColors.StatusFresh, entry.ActualGilDelta.HasValue ? $"+{entry.ActualGilDelta.Value:N0}g" : "-");

            ImGui.TableNextColumn();
            ImGui.TextColored(p.TextMuted, entry.ErrorMessage ?? "-");
        }
    }
}
