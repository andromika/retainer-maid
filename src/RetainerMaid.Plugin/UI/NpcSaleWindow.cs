using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Execution;

namespace RetainerMaid.Plugin.UI;

public sealed class NpcSaleWindow : Window
{
    private static readonly Vector4 ColorRed = new(1.00f, 0.35f, 0.35f, 1.0f);
    private static readonly Vector4 ColorAmber = new(0.95f, 0.75f, 0.25f, 1.0f);
    private static readonly Vector4 ColorFresh = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 ColorGrey = new(0.70f, 0.70f, 0.70f, 1.0f);
    private static readonly Vector4 ColorStopBg = new(0.72f, 0.12f, 0.12f, 1.0f);

    private readonly NpcSaleSettings _settings;
    private readonly Action _onRebuildCandidates;
    private readonly Action<uint> _onExcludeItem;
    private readonly Action _onStartSales;
    private readonly Action _onResumeSales;
    private readonly Action _onEmergencyStop;
    private readonly Func<VendorStatusInfo> _getVendorStatus;

    private NpcSaleSession? _session;
    private NpcSaleExecutionState _state = NpcSaleExecutionState.Idle;
    private string _statusMessage = "Idle.";
    private int _completedCount;
    private int _totalApprovedCount;
    private long _verifiedGilEarned;
    private IReadOnlyList<NpcSaleAuditRecord> _auditHistory = [];

    public NpcSaleWindow(
        NpcSaleSettings settings,
        Action onRebuildCandidates,
        Action<uint> onExcludeItem,
        Action onStartSales,
        Action onResumeSales,
        Action onEmergencyStop,
        Func<VendorStatusInfo> getVendorStatus)
        : base("Retainer Maid — NPC Sale Review & Execution (M8)###RetainerMaidNpcSale")
    {
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _onRebuildCandidates = onRebuildCandidates ?? throw new ArgumentNullException(nameof(onRebuildCandidates));
        _onExcludeItem = onExcludeItem ?? throw new ArgumentNullException(nameof(onExcludeItem));
        _onStartSales = onStartSales ?? throw new ArgumentNullException(nameof(onStartSales));
        _onResumeSales = onResumeSales ?? throw new ArgumentNullException(nameof(onResumeSales));
        _onEmergencyStop = onEmergencyStop ?? throw new ArgumentNullException(nameof(onEmergencyStop));
        _getVendorStatus = getVendorStatus ?? throw new ArgumentNullException(nameof(getVendorStatus));

        Size = new Vector2(1180, 740);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void UpdateView(
        NpcSaleSession? session,
        NpcSaleExecutionState state,
        string statusMessage,
        int completedCount,
        int totalApprovedCount,
        long verifiedGilEarned,
        IReadOnlyList<NpcSaleAuditRecord> auditHistory)
    {
        _session = session;
        _state = state;
        _statusMessage = statusMessage;
        _completedCount = completedCount;
        _totalApprovedCount = totalApprovedCount;
        _verifiedGilEarned = verifiedGilEarned;
        _auditHistory = auditHistory;
    }

    public override void Draw()
    {
        ImGui.TextColored(ColorRed, "IRREVERSIBLE ACTION WARNING: Items sold to an NPC vendor cannot be automatically recovered by the plugin. Player Inventory and Vendor Shop windows must be open.");

        var vendor = _getVendorStatus();
        ImGui.TextColored(
            vendor.IsVendorOpen ? ColorFresh : ColorAmber,
            vendor.IsVendorOpen
                ? $"Vendor Open: {vendor.VendorName}   |   Current Gil: {vendor.CurrentPlayerGil:N0}g"
                : "Vendor Closed: Talk to any NPC vendor (Shop addon) before starting.");

        var isRunning = _state is NpcSaleExecutionState.Running or NpcSaleExecutionState.WaitingForAck;

        using (ImRaii.Disabled(isRunning))
        {
            var allowHq = _settings.AllowHqItems;
            if (ImGui.Checkbox("Allow HQ Items (blocked by default)", ref allowHq))
            {
                _settings.AllowHqItems = allowHq;
                _onRebuildCandidates();
            }

            ImGui.SameLine();
            var allowRare = _settings.AllowRareItems;
            if (ImGui.Checkbox("Allow Rare Items (blocked by default)", ref allowRare))
            {
                _settings.AllowRareItems = allowRare;
                _onRebuildCandidates();
            }

            ImGui.SameLine();
            if (ImGui.Button("Refresh Candidates"))
            {
                _onRebuildCandidates();
            }
        }

        ImGui.Separator();

        using (ImRaii.PushColor(ImGuiCol.Button, ColorStopBg))
        {
            if (ImGui.Button("EMERGENCY STOP"))
            {
                _onEmergencyStop();
            }
        }

        ImGui.SameLine();
        var stateColor = _state switch
        {
            NpcSaleExecutionState.Completed => ColorFresh,
            NpcSaleExecutionState.Running or NpcSaleExecutionState.WaitingForAck => ColorAmber,
            NpcSaleExecutionState.HaltedDiverged or NpcSaleExecutionState.HaltedError or NpcSaleExecutionState.HaltedUncertain or NpcSaleExecutionState.EmergencyStopped => ColorRed,
            _ => ColorGrey,
        };
        ImGui.TextColored(stateColor, $"State: {_state} | {_completedCount}/{_totalApprovedCount} sold (+{_verifiedGilEarned:N0}g) | {_statusMessage}");

        if (_state == NpcSaleExecutionState.Paused)
        {
            ImGui.SameLine();
            if (ImGui.Button("Resume Sale Batch"))
            {
                _onResumeSales();
            }
        }

        ImGui.Separator();

        using var tabBar = ImRaii.TabBar("##NpcSaleTabs");
        if (!tabBar)
        {
            return;
        }

        using (var reviewTab = ImRaii.TabItem("Sale Review & Double Confirmation"))
        {
            if (reviewTab)
            {
                DrawReviewTab(isRunning, vendor);
            }
        }

        using (var auditTab = ImRaii.TabItem($"Immutable Audit Log ({_auditHistory.Count})"))
        {
            if (auditTab)
            {
                DrawAuditTab();
            }
        }
    }

    private void DrawReviewTab(bool isRunning, VendorStatusInfo vendor)
    {
        var session = _session;
        if (session is null || session.Items.Count == 0)
        {
            ImGui.TextColored(ColorGrey, "No NPC sale candidates found (or all excluded). Force NPC Sale or run classification from Dashboard/Planner first.");
            return;
        }

        using (ImRaii.Disabled(isRunning))
        {
            if (ImGui.Button("Select All Eligible"))
            {
                session.SelectAllEligible();
            }

            ImGui.SameLine();
            if (ImGui.Button("Clear Selection"))
            {
                session.ClearSelection();
            }

            ImGui.SameLine();
            ImGui.TextUnformatted($"Candidates: {session.Items.Count} | Eligible: {session.EligibleCount} | Selected: {session.SelectedItems.Count}");
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using (var table = ImRaii.Table("##NpcSaleCandidateTable", 9, flags, new Vector2(0, -165)))
        {
            if (table)
            {
                ImGui.TableSetupColumn("Sell", ImGuiTableColumnFlags.WidthFixed, 42);
                ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
                ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 48);
                ImGui.TableSetupColumn("Location", ImGuiTableColumnFlags.WidthFixed, 150);
                ImGui.TableSetupColumn("Unit Gil", ImGuiTableColumnFlags.WidthFixed, 72);
                ImGui.TableSetupColumn("Total Gil", ImGuiTableColumnFlags.WidthFixed, 82);
                ImGui.TableSetupColumn("Market", ImGuiTableColumnFlags.WidthFixed, 85);
                ImGui.TableSetupColumn("Warnings / Block Reason", ImGuiTableColumnFlags.WidthFixed, 290);
                ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthFixed, 78);
                ImGui.TableHeadersRow();

                for (var idx = 0; idx < session.Items.Count; idx++)
                {
                    var item = session.Items[idx];

                    ImGui.TableNextRow();
                    ImGui.TableNextColumn();

                    using (ImRaii.Disabled(isRunning || item.IsBlocked))
                    {
                        var selected = item.IsSelected;
                        if (ImGui.Checkbox($"##sell_{idx}", ref selected))
                        {
                            session.SetItemSelected(idx, selected);
                        }
                    }

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(item.IsHq ? $"{item.ItemName} (HQ)" : item.ItemName);

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(item.Quantity.ToString());

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{item.SourceContainerName} ({item.SourceSubContainerKey}:{item.SourceSlotIndex})");

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{item.UnitVendorGil:N0}g");

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted($"{item.TotalVendorGil:N0}g");

                    ImGui.TableNextColumn();
                    ImGui.TextUnformatted(item.IsUntradable
                        ? "Untradable"
                        : (item.MarketUnitGil.HasValue ? $"{item.MarketUnitGil.Value:N0}g" : "Missing"));

                    ImGui.TableNextColumn();
                    if (item.IsBlocked)
                    {
                        ImGui.TextColored(ColorRed, $"BLOCKED: {item.BlockReason}");
                    }
                    else if (item.Warnings != NpcSaleWarningFlags.None)
                    {
                        ImGui.TextColored(ColorAmber, item.Warnings.ToString());
                    }
                    else
                    {
                        ImGui.TextColored(ColorFresh, "Eligible");
                    }

                    ImGui.TableNextColumn();
                    using (ImRaii.Disabled(isRunning))
                    {
                        if (ImGui.SmallButton($"Exclude##nx_{idx}"))
                        {
                            session.RemoveItem(item.ItemId);
                            _onExcludeItem(item.ItemId);
                            break;
                        }
                    }
                }
            }
        }

        ImGui.Separator();

        // Confirmation 1 — Review Summary & Explicit Approval
        ImGui.TextUnformatted(
            $"Stage 1 Review: Selected Stacks = {session.SelectedItems.Count}   |   Total Qty = {session.SelectedQuantity}   |   Expected Vendor Gil = {session.ExpectedTotalVendorGil:N0}g");
        ImGui.TextColored(
            session.SelectedHqCount + session.SelectedRareCount + session.SelectedUntradableCount + session.SelectedHighValueCount > 0 ? ColorAmber : ColorGrey,
            $"Warnings in selection — HQ: {session.SelectedHqCount} | Rare: {session.SelectedRareCount} | Untradable: {session.SelectedUntradableCount} | High-Value: {session.SelectedHighValueCount}");

        using (ImRaii.Disabled(isRunning || session.SelectedItems.Count == 0))
        {
            var stage1 = session.IsReviewConfirmed;
            if (ImGui.Checkbox("Confirmation 1: I have reviewed all selected items, warnings, and total gil above (any list edit resets confirmation).", ref stage1))
            {
                session.SetReviewConfirmed(stage1);
            }
        }

        // Confirmation 2 — Typed "SELL"
        using (ImRaii.Disabled(isRunning || !session.IsReviewConfirmed))
        {
            var typed = session.TypedConfirmation;
            ImGui.SetNextItemWidth(180);
            if (ImGui.InputText("Confirmation 2: Type SELL to unlock execution", ref typed, 16))
            {
                session.SetTypedConfirmation(typed);
            }
        }

        ImGui.SameLine();
        var canExecute = !isRunning && session.IsDoubleConfirmed && vendor.IsVendorOpen;
        using (ImRaii.Disabled(!canExecute))
        {
            if (ImGui.Button("Execute Approved NPC Sales"))
            {
                _onStartSales();
            }
        }
    }

    private void DrawAuditTab()
    {
        if (_auditHistory.Count == 0)
        {
            ImGui.TextColored(ColorGrey, "No NPC sale audit records recorded for this character yet.");
            return;
        }

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##NpcSaleAuditTable", 8, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Timestamp (UTC)", ImGuiTableColumnFlags.WidthFixed, 145);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 115);
        ImGui.TableSetupColumn("Vendor", ImGuiTableColumnFlags.WidthFixed, 130);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("Expected", ImGuiTableColumnFlags.WidthFixed, 85);
        ImGui.TableSetupColumn("Actual Delta", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("Note", ImGuiTableColumnFlags.WidthFixed, 220);
        ImGui.TableHeadersRow();

        foreach (var entry in _auditHistory)
        {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.TimestampUtc.ToString("yyyy-MM-dd HH:mm:ss"));

            ImGui.TableNextColumn();
            var color = entry.Status == NpcSaleAuditStatus.VerifiedSold ? ColorFresh : ColorRed;
            ImGui.TextColored(color, entry.Status.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.VendorName);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.IsHq ? $"{entry.ItemName} (HQ)" : entry.ItemName);

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Quantity.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{entry.ExpectedTotalVendorGil:N0}g");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.ActualGilDelta.HasValue ? $"+{entry.ActualGilDelta.Value:N0}g" : "-");

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.ErrorMessage ?? "-");
        }
    }
}
