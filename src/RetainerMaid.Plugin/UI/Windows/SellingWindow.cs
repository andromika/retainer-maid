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
    private readonly Func<VendorStatusInfo> _getVendorStatus;

    private SellingTab _activeTab = SellingTab.NpcVendorAppraisal;
    private CharacterInventoryState? _inventoryState;
    private ReorganizationPlan? _plan;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();

    private NpcSaleSession? _session;
    private NpcSaleExecutionState _saleState = NpcSaleExecutionState.Idle;
    private string _statusMessage = "Idle.";
    private int _completedCount;
    private int _totalApprovedCount;
    private long _verifiedGilEarned;
    private IReadOnlyList<NpcSaleAuditRecord> _auditHistory = [];

    public SellingWindow(
        ThemeManager themeManager,
        MaidAssetProvider assets,
        IMetadataService metadataService,
        NpcSaleSettings npcSettings,
        Action onRebuildCandidates,
        Action<uint> onExcludeItem,
        Action onStartSales,
        Action onResumeSales,
        Action onEmergencyStop,
        Func<VendorStatusInfo> getVendorStatus)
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
        _getVendorStatus = getVendorStatus;
    }

    public bool IsNpcSaleRunning => _saleState is NpcSaleExecutionState.Running or NpcSaleExecutionState.WaitingForAck;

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
        NpcSaleExecutionState state,
        string statusMessage,
        int completedCount,
        int totalApprovedCount,
        long verifiedGilEarned,
        IReadOnlyList<NpcSaleAuditRecord> auditHistory)
    {
        _session = session;
        _saleState = state;
        _statusMessage = statusMessage;
        _completedCount = completedCount;
        _totalApprovedCount = totalApprovedCount;
        _verifiedGilEarned = verifiedGilEarned;
        _auditHistory = auditHistory;
    }

    public void Draw()
    {
        var theme = _themeManager.Current;
        var s = theme.Style;

        // Top Appraisal Sub-Navigation + Emergency Stop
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

        if (_activeTab == SellingTab.SaleAuditHistory
            ? MaidButton.Primary($"Audit Ledger ({_auditHistory.Count})", theme)
            : MaidButton.Neutral($"Audit Ledger ({_auditHistory.Count})", theme))
        {
            _activeTab = SellingTab.SaleAuditHistory;
        }

        var stopLabel = "EMERGENCY STOP";
        var stopW = ImGui.CalcTextSize(stopLabel).X + MaidIcon.CalcSize(FontAwesomeIcon.Stop).X + (48f * s.Scale);
        var avail = ImGui.GetContentRegionAvail().X;
        if (avail > stopW + 10f)
        {
            ImGui.SameLine(ImGui.GetCursorPosX() + avail - stopW);
        }
        else
        {
            ImGui.SameLine();
        }
        if (MaidButton.Danger(FontAwesomeIcon.Stop, stopLabel, theme, id: "emergencyStop"))
        {
            _onEmergencyStop();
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
        }
    }

    private void DrawNpcVendorAppraisal(MaidTheme theme)
    {
        var p = theme.Palette;
        var s = theme.Style;
        var isRunning = IsNpcSaleRunning;
        var vendor = _getVendorStatus();

        // Explicit irreversibility warning banner (Section 10)
        MaidIcon.DrawInline(
            FontAwesomeIcon.ExclamationTriangle,
            MaidColors.StatusError,
            "IRREVERSIBLE ACTION: Items sold to an NPC vendor cannot be recovered by the plugin. Every candidate is live-verified immediately before sale.");

        StatusIndicator.DrawInline(
            vendor.IsVendorOpen ? MaidSemanticStatus.Fresh : MaidSemanticStatus.RequiresReview,
            vendor.IsVendorOpen
                ? $"Vendor Open: {vendor.VendorName}  •  Current Gil: {vendor.CurrentPlayerGil:N0}g"
                : "Vendor Closed: Open an NPC Shop and Player Inventory before committing sales.");

        ImGui.SameLine(0, 14f * s.Scale);
        var stateSem = _saleState switch
        {
            NpcSaleExecutionState.Completed => MaidSemanticStatus.Successful,
            NpcSaleExecutionState.Running or NpcSaleExecutionState.WaitingForAck => MaidSemanticStatus.Pending,
            NpcSaleExecutionState.HaltedDiverged or NpcSaleExecutionState.HaltedError or NpcSaleExecutionState.HaltedUncertain or NpcSaleExecutionState.EmergencyStopped => MaidSemanticStatus.Error,
            _ => MaidSemanticStatus.Unknown,
        };
        StatusIndicator.DrawInline(stateSem, $"{_saleState} ({_completedCount}/{_totalApprovedCount}, +{_verifiedGilEarned:N0}g) — {_statusMessage}");

        if (_saleState == NpcSaleExecutionState.Paused)
        {
            ImGui.SameLine();
            if (MaidButton.Secondary("Resume Batch", theme))
            {
                _onResumeSales();
            }
        }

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

        using (ImRaii.Disabled(isRunning))
        {
            if (MaidButton.Small("Select All Eligible", theme))
            {
                session.SelectAllEligible();
            }
            ImGui.SameLine();
            if (MaidButton.Small("Clear Selection", theme))
            {
                session.ClearSelection();
            }
            ImGui.SameLine();
            ImGui.TextColored(p.TextSecondary, $"Candidates: {session.Items.Count}  •  Eligible: {session.EligibleCount}  •  Selected: {session.SelectedItems.Count}");
        }

        var confirmFooterH = (s.Density == MaidUiDensity.Compact ? 115f : 132f) * s.Scale;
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
                    using (ImRaii.Disabled(isRunning || item.IsBlocked))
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

        // Double Confirmation Panel (Confirmation 1: Review + Confirmation 2: Typed SELL)
        using var confirmCard = MaidPanel.BeginCard("##NpcDoubleConfirmCard", theme, new Vector2(0, 0), border: true);
        ImGui.TextColored(
            p.TextPrimary,
            $"Confirmation 1 — Review: {session.SelectedItems.Count} stack(s) ({session.SelectedQuantity} units)  •  Expected Gil: {session.ExpectedTotalVendorGil:N0}g");
        ImGui.SameLine(0, 12f * s.Scale);
        var warnSum = session.SelectedHqCount + session.SelectedRareCount + session.SelectedUntradableCount + session.SelectedHighValueCount;
        ImGui.TextColored(
            warnSum > 0 ? MaidColors.SellingHighValueWarning : p.TextMuted,
            $"Warnings — HQ: {session.SelectedHqCount} | Rare: {session.SelectedRareCount} | Untradable: {session.SelectedUntradableCount} | High-Value: {session.SelectedHighValueCount}");

        using (ImRaii.Disabled(isRunning || session.SelectedItems.Count == 0))
        {
            var stage1 = session.IsReviewConfirmed;
            if (ImGui.Checkbox("Stage 1: I have reviewed every selected item, warning, and expected gil total (any list edit resets both stages).", ref stage1))
            {
                session.SetReviewConfirmed(stage1);
            }
        }

        using (ImRaii.Disabled(isRunning || !session.IsReviewConfirmed))
        {
            var typed = session.TypedConfirmation;
            ImGui.SetNextItemWidth(160f * s.Scale);
            if (ImGui.InputTextWithHint("##Stage2SellInput", "Type SELL", ref typed, 16))
            {
                session.SetTypedConfirmation(typed);
            }
        }

        ImGui.SameLine();
        ImGui.TextColored(p.TextSecondary, "Stage 2: Type SELL to unlock commit");
        ImGui.SameLine(0, 12f * s.Scale);

        var canCommit = !isRunning && session.IsDoubleConfirmed && vendor.IsVendorOpen;
        using (ImRaii.Disabled(!canCommit))
        {
            if (MaidButton.Danger("Commit Approved NPC Sales", theme))
            {
                _onStartSales();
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
            "MARKET BOARD STAGING — Tradable items meeting P5 liquidity & price thresholds. Staged to your Market Retainer compartment for manual listing (never sold to NPC vendors).");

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
                "Refresh Universalis prices on the Dashboard or adjust P5 price/velocity thresholds in Settings.");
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
            ImGui.TextColored(p.TextMuted, "No NPC vendor sale audit entries recorded for this character.");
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
