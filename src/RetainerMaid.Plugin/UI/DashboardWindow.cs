using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Ownership;

namespace RetainerMaid.Plugin.UI;

public sealed class DashboardWindow : Window
{
    private static readonly Vector4 ColorFresh = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 ColorCached = new(0.45f, 0.75f, 1.00f, 1.0f);
    private static readonly Vector4 ColorStale = new(0.95f, 0.75f, 0.25f, 1.0f);
    private static readonly Vector4 ColorUnknown = new(0.70f, 0.70f, 0.70f, 1.0f);
    private static readonly Vector4 ColorWarning = new(0.95f, 0.55f, 0.25f, 1.0f);
    private static readonly Vector4 ColorProtected = new(0.65f, 0.80f, 1.00f, 1.0f);
    private static readonly Vector4 ColorDuplicate = new(1.00f, 0.80f, 0.35f, 1.0f);
    private static readonly Vector4 ColorNpcSale = new(1.00f, 0.45f, 0.45f, 1.0f);

    private readonly IMetadataService _metadataService;
    private readonly Action _onScanRequested;
    private readonly Action _onReloadFromDbRequested;
    private readonly Action _onFetchPricesRequested;
    private readonly Action _onOpenPlannerRequested;
    private readonly Action _onOpenGuidedRequested;
    private readonly Action _onOpenSettingsRequested;
    private readonly Action<uint, bool> _onToggleOffLimits;
    private readonly Action<uint> _onClearOverride;

    private CharacterInventoryState? _state;
    private OwnershipAnalysisResult? _ownership;
    private IReadOnlyDictionary<uint, MarketPriceEvaluation> _prices = new Dictionary<uint, MarketPriceEvaluation>();
    private IReadOnlyDictionary<string, DispositionDecision> _dispositions = new Dictionary<string, DispositionDecision>();
    private IReadOnlyDictionary<uint, UserItemOverride> _overrides = new Dictionary<uint, UserItemOverride>();
    private bool _isFetchingPrices;
    private string _priceFetchStatus = "Not fetched";

    private string? _selectedContainerId;
    private string _searchQuery = string.Empty;

    public DashboardWindow(
        IMetadataService metadataService,
        Action onScanRequested,
        Action onReloadFromDbRequested,
        Action onFetchPricesRequested,
        Action onOpenPlannerRequested,
        Action onOpenGuidedRequested,
        Action onOpenSettingsRequested,
        Action<uint, bool> onToggleOffLimits,
        Action<uint> onClearOverride)
        : base("Retainer Maid — Inventory & Execution Dashboard###RetainerMaidDashboard")
    {
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _onScanRequested = onScanRequested ?? throw new ArgumentNullException(nameof(onScanRequested));
        _onReloadFromDbRequested = onReloadFromDbRequested ?? throw new ArgumentNullException(nameof(onReloadFromDbRequested));
        _onFetchPricesRequested = onFetchPricesRequested ?? throw new ArgumentNullException(nameof(onFetchPricesRequested));
        _onOpenPlannerRequested = onOpenPlannerRequested ?? throw new ArgumentNullException(nameof(onOpenPlannerRequested));
        _onOpenGuidedRequested = onOpenGuidedRequested ?? throw new ArgumentNullException(nameof(onOpenGuidedRequested));
        _onOpenSettingsRequested = onOpenSettingsRequested ?? throw new ArgumentNullException(nameof(onOpenSettingsRequested));
        _onToggleOffLimits = onToggleOffLimits ?? throw new ArgumentNullException(nameof(onToggleOffLimits));
        _onClearOverride = onClearOverride ?? throw new ArgumentNullException(nameof(onClearOverride));

        Size = new Vector2(1280, 760);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void UpdateIntelligence(
        CharacterInventoryState state,
        OwnershipAnalysisResult? ownership,
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        IReadOnlyDictionary<uint, UserItemOverride> overrides)
    {
        _state = state;
        _ownership = ownership;
        _prices = prices;
        _dispositions = dispositions;
        _overrides = overrides;
    }

    public void UpdatePrices(
        IReadOnlyDictionary<uint, MarketPriceEvaluation> prices,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        bool isFetching,
        string status)
    {
        _prices = prices;
        _dispositions = dispositions;
        _isFetchingPrices = isFetching;
        _priceFetchStatus = status;
    }

    public void SetFetchingStatus(bool isFetching, string status)
    {
        _isFetchingPrices = isFetching;
        _priceFetchStatus = status;
    }

    public override void Draw()
    {
        ImGui.TextColored(ColorCached, "Commands: `/rmaid`, `/rmaid plan`, `/rmaid dryrun`, `/rmaid guided`, `/rmaid auto`, `/rmaid sell`, `/rmaid settings`.");
        ImGui.Separator();

        if (_state is null || _state.CharacterContentId == 0)
        {
            ImGui.TextUnformatted("No character loaded. Log into a character and press Scan.");
            if (ImGui.Button("Scan Accessible Containers"))
            {
                _onScanRequested();
            }
            return;
        }

        DrawHeaderBar(_state);
        ImGui.Spacing();
        DrawSummaryMetrics(_state);
        ImGui.Separator();
        DrawContainerTable(_state);
        ImGui.Separator();
        DrawItemsSection(_state);
    }

    private void DrawHeaderBar(CharacterInventoryState state)
    {
        var dcLabel = string.IsNullOrWhiteSpace(state.DataCenter) ? "Unknown DC" : state.DataCenter;
        ImGui.TextUnformatted($"Character: {state.CharacterName} @ {state.HomeWorld} ({dcLabel}) | ContentId: {state.CharacterContentId} | Evaluated (UTC): {state.EvaluatedAtUtc:yyyy-MM-dd HH:mm:ss}");

        if (ImGui.Button("Scan Accessible Containers"))
        {
            _onScanRequested();
        }
        ImGui.SameLine();
        if (ImGui.Button("Reload From SQLite"))
        {
            _onReloadFromDbRequested();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(_isFetchingPrices))
        {
            if (ImGui.Button(_isFetchingPrices ? "Fetching Prices..." : "Fetch Market Prices"))
            {
                _onFetchPricesRequested();
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Open Reorganization Planner"))
        {
            _onOpenPlannerRequested();
        }
        ImGui.SameLine();
        if (ImGui.Button("Guided Execution"))
        {
            _onOpenGuidedRequested();
        }
        ImGui.SameLine();
        if (ImGui.Button("Settings & Templates"))
        {
            _onOpenSettingsRequested();
        }
        ImGui.SameLine();
        ImGui.TextColored(ColorUnknown, $"Market: {_priceFetchStatus}");

        if (_selectedContainerId is not null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Show All Containers"))
            {
                _selectedContainerId = null;
            }
        }
    }

    private void DrawSummaryMetrics(CharacterInventoryState state)
    {
        var fresh = state.Containers.Count(c => c.Freshness == SnapshotFreshness.Fresh);
        var cached = state.Containers.Count(c => c.Freshness == SnapshotFreshness.Cached);
        var stale = state.Containers.Count(c => c.Freshness == SnapshotFreshness.Stale);
        var unknown = state.Containers.Count(c => c.Freshness == SnapshotFreshness.Unknown);

        ImGui.TextUnformatted($"Indexed Stacks: {state.TotalIndexedStacks}   |   Total Quantity: {state.TotalItemQuantity}   |   Known Capacity: {state.TotalKnownCapacity} slots");
        ImGui.TextColored(ColorFresh, $"Fresh: {fresh}");
        ImGui.SameLine();
        ImGui.TextColored(ColorCached, $"Cached: {cached}");
        ImGui.SameLine();
        ImGui.TextColored(ColorStale, $"Stale: {stale}");
        ImGui.SameLine();
        ImGui.TextColored(ColorUnknown, $"Unknown/Pending: {unknown}");

        if (_ownership is not null)
        {
            ImGui.SameLine();
            ImGui.TextUnformatted("   |   Probes:");
            ImGui.SameLine();
            ImGui.TextColored(_ownership.GearsetsLoaded ? ColorFresh : ColorStale, $"Gearsets={(_ownership.GearsetsLoaded ? "Live" : "Unavail")}");
            ImGui.SameLine();
            ImGui.TextColored(_ownership.ArmoireLoaded ? ColorFresh : ColorUnknown, $"Armoire={(_ownership.ArmoireLoaded ? "Live" : "Unloaded")}");
            ImGui.SameLine();
            var dresserLabel = _ownership.GlamourDresserLive
                ? "Live"
                : (_ownership.GlamourDresserCachedAtUtc.HasValue ? "Cached" : "Unscanned");
            var dresserColor = _ownership.GlamourDresserLive
                ? ColorFresh
                : (_ownership.GlamourDresserCachedAtUtc.HasValue ? ColorCached : ColorUnknown);
            ImGui.TextColored(dresserColor, $"Dresser={dresserLabel}");
        }

        if (_dispositions.Count > 0)
        {
            var offLimits = _dispositions.Values.Count(d => d.Action == ItemDisposition.OffLimits);
            var market = _dispositions.Values.Count(d => d.Action == ItemDisposition.PrepareForMarketBoard);
            var npcSale = _dispositions.Values.Count(d => d.Action == ItemDisposition.PrepareForNpcSale);
            var consolidate = _dispositions.Values.Count(d => d.Action == ItemDisposition.Consolidate);
            var unknownDisp = _dispositions.Values.Count(d => d.Action is ItemDisposition.Unknown or ItemDisposition.ReviewOwnership or ItemDisposition.ReviewManually);

            ImGui.TextColored(ColorProtected, $"Protected/Off-Limits: {offLimits}");
            ImGui.SameLine();
            ImGui.TextColored(ColorFresh, $"Market Board: {market}");
            ImGui.SameLine();
            ImGui.TextColored(ColorNpcSale, $"NPC Sale Review: {npcSale}");
            ImGui.SameLine();
            ImGui.TextColored(ColorCached, $"Consolidate: {consolidate}");
            ImGui.SameLine();
            ImGui.TextColored(ColorStale, $"Review/Unknown: {unknownDisp}");
        }
    }

    private void DrawContainerTable(CharacterInventoryState state)
    {
        ImGui.TextUnformatted("Containers (click a row to filter items):");

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##ContainersTable", 6, flags, new Vector2(0, 170));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Container", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 130);
        ImGui.TableSetupColumn("Access", ImGuiTableColumnFlags.WidthFixed, 115);
        ImGui.TableSetupColumn("Slots", ImGuiTableColumnFlags.WidthFixed, 90);
        ImGui.TableSetupColumn("Freshness", ImGuiTableColumnFlags.WidthFixed, 85);
        ImGui.TableSetupColumn("Captured (UTC)", ImGuiTableColumnFlags.WidthFixed, 155);
        ImGui.TableHeadersRow();

        foreach (var entry in state.Containers)
        {
            var snap = entry.Snapshot;
            ImGui.TableNextRow();
            ImGui.TableNextColumn();

            var isSelected = string.Equals(_selectedContainerId, snap.ContainerId, StringComparison.Ordinal);
            if (ImGui.Selectable($"{snap.DisplayName}##{snap.ContainerId}", isSelected, ImGuiSelectableFlags.SpanAllColumns))
            {
                _selectedContainerId = isSelected ? null : snap.ContainerId;
            }

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(snap.Type.ToString());

            ImGui.TableNextColumn();
            if (!snap.IsAvailable)
            {
                ImGui.TextColored(ColorWarning, $"{snap.Access} (Unavail)");
            }
            else
            {
                ImGui.TextUnformatted(snap.Access.ToString());
            }

            ImGui.TableNextColumn();
            var capText = snap.Capacity > 0 ? $"{snap.Items.Count} / {snap.Capacity}" : $"{snap.Items.Count} / ?";
            ImGui.TextUnformatted(capText);

            ImGui.TableNextColumn();
            ImGui.TextColored(GetFreshnessColor(entry.Freshness), entry.Freshness.ToString());

            ImGui.TableNextColumn();
            ImGui.TextUnformatted(snap.CapturedAtUtc?.ToString("yyyy-MM-dd HH:mm:ss") ?? "Never");
        }
    }

    private void DrawItemsSection(CharacterInventoryState state)
    {
        ImGui.SetNextItemWidth(340);
        ImGui.InputText("Filter items (name, category, disposition, ownership, or ID)", ref _searchQuery, 128);

        var containers = state.Containers
            .Where(c => _selectedContainerId is null || string.Equals(c.Snapshot.ContainerId, _selectedContainerId, StringComparison.Ordinal))
            .ToList();

        var containerLookup = state.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c, StringComparer.Ordinal);
        var query = _searchQuery.Trim();

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##ItemsTable", 10, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Category", ImGuiTableColumnFlags.WidthFixed, 110);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 42);
        ImGui.TableSetupColumn("HQ", ImGuiTableColumnFlags.WidthFixed, 30);
        ImGui.TableSetupColumn("Container", ImGuiTableColumnFlags.WidthFixed, 135);
        ImGui.TableSetupColumn("Vendor", ImGuiTableColumnFlags.WidthFixed, 64);
        ImGui.TableSetupColumn("Market (Scope / State)", ImGuiTableColumnFlags.WidthFixed, 165);
        ImGui.TableSetupColumn("Vel/d", ImGuiTableColumnFlags.WidthFixed, 50);
        ImGui.TableSetupColumn("Ownership", ImGuiTableColumnFlags.WidthFixed, 145);
        ImGui.TableSetupColumn("Disposition", ImGuiTableColumnFlags.WidthFixed, 155);
        ImGui.TableHeadersRow();

        foreach (var containerEntry in containers)
        {
            var snap = containerEntry.Snapshot;
            foreach (var item in snap.Items)
            {
                var meta = _metadataService.GetItemMetadata(item.ItemId);
                var name = meta?.Name ?? $"Item #{item.ItemId}";
                var category = meta?.UiCategoryName ?? "Unknown";

                var slotKey = OwnershipAssessment.MakeSlotKey(item.ContainerId, item.SubContainerKey, item.SlotIndex);
                OwnershipAssessment? ownership = null;
                _ownership?.AssessmentsBySlotKey.TryGetValue(slotKey, out ownership);
                _dispositions.TryGetValue(slotKey, out var disposition);
                _overrides.TryGetValue(item.ItemId, out var userOverride);

                if (query.Length > 0
                    && !name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !category.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !(ownership?.Summary.Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                    && !(disposition?.Action.ToString().Contains(query, StringComparison.OrdinalIgnoreCase) ?? false)
                    && !item.ItemId.ToString().Contains(query, StringComparison.Ordinal))
                {
                    continue;
                }

                _prices.TryGetValue(item.ItemId, out var priceEval);

                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(name);
                if (ImGui.IsItemHovered())
                {
                    DrawItemTooltip(item, meta, priceEval, ownership, disposition);
                }

                if (ImGui.BeginPopupContextItem($"ctx_{slotKey}"))
                {
                    try
                    {
                        var isOffLimits = userOverride?.IsOffLimits == true;
                        if (ImGui.MenuItem(isOffLimits ? "Remove Off-Limits" : "Mark Off-Limits"))
                        {
                            _onToggleOffLimits(item.ItemId, !isOffLimits);
                        }

                        if (userOverride is not null && ImGui.MenuItem("Clear User Override"))
                        {
                            _onClearOverride(item.ItemId);
                        }
                    }
                    finally
                    {
                        ImGui.EndPopup();
                    }
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(category);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.Quantity.ToString());

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.IsHq ? "HQ" : string.Empty);

                ImGui.TableNextColumn();
                var fresh = containerLookup.TryGetValue(item.ContainerId, out var cEntry) ? cEntry.Freshness : SnapshotFreshness.Unknown;
                ImGui.TextColored(GetFreshnessColor(fresh), snap.DisplayName);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(meta is not null ? $"{meta.VendorSellPrice:N0}g" : "?");

                ImGui.TableNextColumn();
                DrawMarketCell(item, priceEval);

                ImGui.TableNextColumn();
                var vel = priceEval?.Record?.EffectiveVelocity;
                ImGui.TextUnformatted(vel.HasValue ? $"{vel.Value:0.0}" : "-");

                ImGui.TableNextColumn();
                DrawOwnershipCell(ownership);

                ImGui.TableNextColumn();
                DrawDispositionCell(disposition);
            }
        }
    }

    private static void DrawMarketCell(ItemStack item, MarketPriceEvaluation? priceEval)
    {
        if (priceEval is null)
        {
            ImGui.TextColored(ColorUnknown, "Missing (Not Fetched)");
            return;
        }

        if (priceEval.Reliability == MarketDataReliability.NonTradable)
        {
            ImGui.TextColored(ColorUnknown, "Untradable");
            return;
        }

        if (priceEval.Reliability == MarketDataReliability.Missing || priceEval.Record is null)
        {
            ImGui.TextColored(ColorStale, "Missing");
            return;
        }

        var unitPrice = priceEval.Record.GetPreferredUnitPrice(item.IsHq);
        if (!unitPrice.HasValue)
        {
            ImGui.TextColored(ColorStale, "Missing");
            return;
        }

        var scopeShort = priceEval.Scope == MarketScope.HomeWorld ? "World" : "DC";
        var color = priceEval.Reliability switch
        {
            MarketDataReliability.Fresh => ColorFresh,
            MarketDataReliability.Cached => ColorCached,
            MarketDataReliability.Stale => ColorStale,
            _ => ColorUnknown,
        };

        ImGui.TextColored(color, $"{unitPrice.Value:N0}g ({scopeShort}/{priceEval.Reliability})");
    }

    private static void DrawOwnershipCell(OwnershipAssessment? ownership)
    {
        if (ownership is null)
        {
            ImGui.TextColored(ColorUnknown, "Unverified");
            return;
        }

        var color = ownership.Flags.HasFlag(OwnershipFlags.Protected)
            ? ColorProtected
            : (ownership.Flags.HasFlag(OwnershipFlags.Redundant)
                ? ColorDuplicate
                : (ownership.OverallStatus == OwnershipStatus.Unknown ? ColorUnknown : ColorFresh));

        ImGui.TextColored(color, ownership.Summary);
    }

    private static void DrawDispositionCell(DispositionDecision? disposition)
    {
        if (disposition is null)
        {
            ImGui.TextColored(ColorUnknown, "Pending");
            return;
        }

        var color = disposition.Action switch
        {
            ItemDisposition.OffLimits => ColorProtected,
            ItemDisposition.Keep or ItemDisposition.KeepAccessible => ColorFresh,
            ItemDisposition.PrepareForMarketBoard => ColorFresh,
            ItemDisposition.PrepareForNpcSale => ColorNpcSale,
            ItemDisposition.Consolidate or ItemDisposition.MoveToFreeRetainer or ItemDisposition.MoveToPaidRetainer or ItemDisposition.MoveToSaddlebag => ColorCached,
            ItemDisposition.ReviewOwnership or ItemDisposition.ReviewManually or ItemDisposition.Unknown => ColorStale,
            _ => ColorUnknown,
        };

        ImGui.TextColored(color, disposition.Action.ToString());
    }

    private static void DrawItemTooltip(
        ItemStack item,
        ItemMetadata? meta,
        MarketPriceEvaluation? priceEval,
        OwnershipAssessment? ownership,
        DispositionDecision? disposition)
    {
        using var tip = ImRaii.Tooltip();
        if (!tip.Alive)
        {
            return;
        }

        ImGui.TextUnformatted($"Item ID: {item.ItemId} | Slot: {item.SubContainerKey}:{item.SlotIndex}");
        ImGui.TextUnformatted($"IdentityKey: {item.IdentityKey}");
        ImGui.TextUnformatted($"Captured UTC: {item.CapturedAtUtc:yyyy-MM-dd HH:mm:ss}");

        if (meta is not null)
        {
            ImGui.Separator();
            ImGui.TextUnformatted($"iLvl: {meta.ItemLevel} | Equip Lv: {meta.EquipLevel} | Rarity: {meta.Rarity} | Stack: {meta.StackSize}");
            ImGui.TextUnformatted($"Unique: {meta.IsUnique} | Untradable: {meta.IsUntradable} | CraftIng: {meta.IsCraftingIngredient} | ArmoireElig: {meta.IsArmoireEligible}");
        }

        if (priceEval is not null)
        {
            ImGui.Separator();
            ImGui.TextUnformatted($"Market: {priceEval.Reliability} ({priceEval.Reason})");
            if (priceEval.Record is { } r)
            {
                ImGui.TextUnformatted($"Min NQ: {(r.MinPriceNq.HasValue ? $"{r.MinPriceNq.Value:N0}g" : "Missing")} | Min HQ: {(r.MinPriceHq.HasValue ? $"{r.MinPriceHq.Value:N0}g" : "Missing")} | Avg: {(r.CurrentAveragePrice.HasValue ? $"{r.CurrentAveragePrice.Value:N0}g" : "Missing")}");
                ImGui.TextUnformatted($"Velocity: {r.EffectiveVelocity:0.0}/day | Fetched UTC: {r.FetchedAtUtc:yyyy-MM-dd HH:mm:ss}");
            }
        }

        if (ownership is not null && ownership.Evidences.Count > 0)
        {
            ImGui.Separator();
            ImGui.TextUnformatted($"Ownership: {ownership.OverallStatus} (Max Confidence: {ownership.HighestConfidence})");
            foreach (var ev in ownership.Evidences)
            {
                ImGui.TextUnformatted($"  [{ev.Source} | {ev.Confidence}] {ev.Detail}");
            }
        }

        if (disposition is not null)
        {
            ImGui.Separator();
            ImGui.TextUnformatted($"Disposition: {disposition.Action} (Conf: {disposition.Confidence:0.00})");
            ImGui.TextUnformatted($"Reason: {disposition.Reason}");
            if (!string.IsNullOrWhiteSpace(disposition.SuggestedDestination))
            {
                ImGui.TextUnformatted($"Suggested Destination: {disposition.SuggestedDestination}");
            }
            foreach (var restriction in disposition.SafetyRestrictions)
            {
                ImGui.TextColored(ColorWarning, $"  Safety: {restriction}");
            }

            if (disposition.Classification.Evaluations.Count > 0)
            {
                ImGui.TextUnformatted("Rule Trace:");
                foreach (var rule in disposition.Classification.Evaluations)
                {
                    ImGui.TextUnformatted($"  [{rule.RuleId} | P{rule.Priority} | {rule.Confidence:0.00}] [{string.Join(", ", rule.Tags)}] {rule.Explanation}");
                }
            }
        }
    }

    private static Vector4 GetFreshnessColor(SnapshotFreshness freshness)
    {
        return freshness switch
        {
            SnapshotFreshness.Fresh => ColorFresh,
            SnapshotFreshness.Cached => ColorCached,
            SnapshotFreshness.Stale => ColorStale,
            _ => ColorUnknown,
        };
    }
}
