using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Plugin.Services;

namespace RetainerMaid.Plugin.UI;

public sealed class DashboardWindow : Window
{
    private static readonly Vector4 ColorFresh = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 ColorCached = new(0.45f, 0.75f, 1.00f, 1.0f);
    private static readonly Vector4 ColorStale = new(0.95f, 0.75f, 0.25f, 1.0f);
    private static readonly Vector4 ColorUnknown = new(0.70f, 0.70f, 0.70f, 1.0f);
    private static readonly Vector4 ColorWarning = new(0.95f, 0.55f, 0.25f, 1.0f);

    private readonly LuminaItemNameResolver _itemResolver;
    private readonly Action _onScanRequested;
    private readonly Action _onReloadFromDbRequested;

    private CharacterInventoryState? _state;
    private string? _selectedContainerId;
    private string _searchQuery = string.Empty;

    public DashboardWindow(
        LuminaItemNameResolver itemResolver,
        Action onScanRequested,
        Action onReloadFromDbRequested)
        : base("Retainer Maid — Inventory Dashboard (Read-Only M1)###RetainerMaidDashboard")
    {
        _itemResolver = itemResolver ?? throw new ArgumentNullException(nameof(itemResolver));
        _onScanRequested = onScanRequested ?? throw new ArgumentNullException(nameof(onScanRequested));
        _onReloadFromDbRequested = onReloadFromDbRequested ?? throw new ArgumentNullException(nameof(onReloadFromDbRequested));

        Size = new Vector2(960, 640);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void UpdateState(CharacterInventoryState state)
    {
        _state = state;
    }

    public override void Draw()
    {
        ImGui.TextColored(ColorCached, "Read-Only Mode (M1): Scanning and SQLite snapshot inspection only. Automated movement and NPC selling are disabled.");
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
        ImGui.TextUnformatted($"Character: {state.CharacterName} @ {state.HomeWorld} (ContentId: {state.CharacterContentId})");
        ImGui.SameLine();
        ImGui.TextUnformatted($"| Evaluated (UTC): {state.EvaluatedAtUtc:yyyy-MM-dd HH:mm:ss}");

        if (ImGui.Button("Scan Accessible Containers"))
        {
            _onScanRequested();
        }
        ImGui.SameLine();
        if (ImGui.Button("Reload From SQLite"))
        {
            _onReloadFromDbRequested();
        }
        if (_selectedContainerId is not null)
        {
            ImGui.SameLine();
            if (ImGui.Button("Show All Containers"))
            {
                _selectedContainerId = null;
            }
        }
    }

    private static void DrawSummaryMetrics(CharacterInventoryState state)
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
    }

    private void DrawContainerTable(CharacterInventoryState state)
    {
        ImGui.TextUnformatted("Containers (click a row to filter items):");

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##ContainersTable", 6, flags, new Vector2(0, 190));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Container", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Type", ImGuiTableColumnFlags.WidthFixed, 130);
        ImGui.TableSetupColumn("Access", ImGuiTableColumnFlags.WidthFixed, 110);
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
        ImGui.SetNextItemWidth(280);
        ImGui.InputText("Filter items (name or ID)", ref _searchQuery, 128);

        var containers = state.Containers
            .Where(c => _selectedContainerId is null || string.Equals(c.Snapshot.ContainerId, _selectedContainerId, StringComparison.Ordinal))
            .ToList();

        var containerLookup = state.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c, StringComparer.Ordinal);
        var query = _searchQuery.Trim();

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##ItemsTable", 7, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("ID", ImGuiTableColumnFlags.WidthFixed, 65);
        ImGui.TableSetupColumn("Qty", ImGuiTableColumnFlags.WidthFixed, 55);
        ImGui.TableSetupColumn("HQ", ImGuiTableColumnFlags.WidthFixed, 35);
        ImGui.TableSetupColumn("Container", ImGuiTableColumnFlags.WidthFixed, 165);
        ImGui.TableSetupColumn("Slot", ImGuiTableColumnFlags.WidthFixed, 145);
        ImGui.TableSetupColumn("State", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableHeadersRow();

        foreach (var containerEntry in containers)
        {
            var snap = containerEntry.Snapshot;
            foreach (var item in snap.Items)
            {
                var info = _itemResolver.Resolve(item.ItemId);
                if (query.Length > 0
                    && !info.Name.Contains(query, StringComparison.OrdinalIgnoreCase)
                    && !item.ItemId.ToString().Contains(query, StringComparison.Ordinal))
                {
                    continue;
                }

                ImGui.TableNextRow();
                ImGui.TableNextColumn();
                ImGui.TextUnformatted(info.Name);
                if (ImGui.IsItemHovered())
                {
                    using var tip = ImRaii.Tooltip();
                    if (tip.Alive)
                    {
                        ImGui.TextUnformatted($"IdentityKey: {item.IdentityKey}");
                        ImGui.TextUnformatted($"Captured UTC: {item.CapturedAtUtc:yyyy-MM-dd HH:mm:ss}");
                        if (item.GlamourId != 0)
                        {
                            ImGui.TextUnformatted($"Glamour Item ID: {item.GlamourId}");
                        }
                        if (item.MateriaIds.Any(m => m != 0))
                        {
                            ImGui.TextUnformatted($"Materia slots melded: {item.MateriaIds.Count(m => m != 0)}");
                        }
                    }
                }

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.ItemId.ToString());

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.Quantity.ToString());

                ImGui.TableNextColumn();
                ImGui.TextUnformatted(item.IsHq ? "HQ" : string.Empty);

                ImGui.TableNextColumn();
                var fresh = containerLookup.TryGetValue(item.ContainerId, out var cEntry) ? cEntry.Freshness : SnapshotFreshness.Unknown;
                ImGui.TextColored(GetFreshnessColor(fresh), snap.DisplayName);

                ImGui.TableNextColumn();
                ImGui.TextUnformatted($"{item.SubContainerKey}:{item.SlotIndex}");

                ImGui.TableNextColumn();
                var materiaCount = item.MateriaIds.Count(m => m != 0);
                var stainCount = item.StainIds.Count(s => s != 0);
                var stateNote = materiaCount > 0 || stainCount > 0 || item.GlamourId != 0
                    ? $"M:{materiaCount} D:{stainCount}"
                    : (item.Flags.HasFlag(ItemFlags.Collectable) ? "Collectable" : "-");
                ImGui.TextUnformatted(stateNote);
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
