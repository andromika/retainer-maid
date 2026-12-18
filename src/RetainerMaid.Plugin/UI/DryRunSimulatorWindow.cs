using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Metadata;

namespace RetainerMaid.Plugin.UI;

public sealed class DryRunSimulatorWindow : Window
{
    private static readonly Vector4 ColorFresh = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 ColorCached = new(0.45f, 0.75f, 1.00f, 1.0f);
    private static readonly Vector4 ColorAmber = new(0.95f, 0.75f, 0.25f, 1.0f);
    private static readonly Vector4 ColorGrey = new(0.70f, 0.70f, 0.70f, 1.0f);
    private static readonly Vector4 ColorRed = new(1.00f, 0.42f, 0.42f, 1.0f);

    private readonly IMetadataService _metadataService;
    private readonly Action _onStartNewDryRunFromCurrentPlan;

    private DryRunSimulationSession? _session;

    public DryRunSimulatorWindow(
        IMetadataService metadataService,
        Action onStartNewDryRunFromCurrentPlan)
        : base("Retainer Maid — Dry-Run Execution Simulator###RetainerMaidDryRun")
    {
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _onStartNewDryRunFromCurrentPlan = onStartNewDryRunFromCurrentPlan ?? throw new ArgumentNullException(nameof(onStartNewDryRunFromCurrentPlan));

        Size = new Vector2(1080, 700);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void SetSession(DryRunSimulationSession? session)
    {
        _session = session;
    }

    public override void Draw()
    {
        ImGui.TextColored(ColorCached, "DRY-RUN SIMULATOR — Runs 100% in-memory on a cloned snapshot. Zero in-game items are modified.");
        ImGui.Separator();

        var session = _session;
        if (session is null)
        {
            ImGui.TextUnformatted("No dry-run simulation loaded. Generate a valid plan in Reorganization Planner and click 'Dry-Run Simulate Plan'.");
            if (ImGui.Button("Load Current Plan into Simulator"))
            {
                _onStartNewDryRunFromCurrentPlan();
            }
            return;
        }

        var run = session.Run;
        var completed = run.Entries.Count(e => e.Status == OperationJournalStatus.VerifiedAfter);
        var total = run.Entries.Count;
        var fraction = total > 0 ? (float)completed / total : 1.0f;
        var shortHash = run.PlanHash.Length >= 12 ? run.PlanHash[..12] : run.PlanHash;
        var activeBell = session.SimulatedActiveRetainerId.HasValue
            ? $"Retainer {session.SimulatedActiveRetainerId.Value}"
            : "None (Closed)";

        ImGui.TextUnformatted($"Plan Hash: {shortHash}   |   Status: {run.Status}   |   Simulated Bell: {activeBell}   |   Progress: {completed}/{total}");
        ImGui.ProgressBar(fraction, new Vector2(-1, 18), $"{completed} / {total} simulated");

        using (ImRaii.Disabled(session.IsFinished))
        {
            if (ImGui.Button("Step Next Operation"))
            {
                session.StepNext(DateTimeOffset.UtcNow);
            }
            ImGui.SameLine();
            if (ImGui.Button("Run Full Dry-Run"))
            {
                session.RunAllRemaining(DateTimeOffset.UtcNow);
            }
            ImGui.SameLine();
            if (ImGui.Button("Emergency Stop"))
            {
                session.Cancel(DateTimeOffset.UtcNow);
            }
        }
        ImGui.SameLine();
        if (ImGui.Button("Reset Simulator"))
        {
            session.Reset(DateTimeOffset.UtcNow);
        }
        ImGui.SameLine();
        if (ImGui.Button("Reload Current Plan"))
        {
            _onStartNewDryRunFromCurrentPlan();
        }

        if (session.InvariantViolations.Count == 0)
        {
            ImGui.TextColored(ColorFresh, "Invariants: PASSED (0 violations — no duplication, no loss, no capacity or protected-item violations)");
        }
        else
        {
            ImGui.TextColored(ColorRed, $"Invariants: FAILED ({session.InvariantViolations.Count} violation(s)):");
            foreach (var v in session.InvariantViolations)
            {
                ImGui.TextColored(ColorRed, $"  [VIOLATION] {v}");
            }
        }

        ImGui.TextColored(run.Status == ExecutionRunStatus.Failed ? ColorRed : ColorAmber, $"Log: {session.LastStepFeedback}");
        ImGui.Separator();

        using var tabBar = ImRaii.TabBar("##DryRunTabs");
        if (!tabBar)
        {
            return;
        }

        using (var tab1 = ImRaii.TabItem("Operations Log"))
        {
            if (tab1)
            {
                DrawOperationsTable(session);
            }
        }

        using (var tab2 = ImRaii.TabItem("Simulated Containers"))
        {
            if (tab2)
            {
                DrawContainersComparisonTable(session);
            }
        }
    }

    private void DrawOperationsTable(DryRunSimulationSession session)
    {
        var containerNames = session.InitialState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal);
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##DryRunOpsTable", 7, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Op", ImGuiTableColumnFlags.WidthFixed, 68);
        ImGui.TableSetupColumn("Wave", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("Kind", ImGuiTableColumnFlags.WidthFixed, 120);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Route", ImGuiTableColumnFlags.WidthFixed, 230);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableSetupColumn("Before / After", ImGuiTableColumnFlags.WidthFixed, 270);
        ImGui.TableHeadersRow();

        foreach (var entry in session.Run.Entries.OrderBy(e => e.SequenceOrder))
        {
            var itemName = _metadataService.GetItemMetadata(entry.ItemId)?.Name ?? $"Item #{entry.ItemId}";
            var srcName = containerNames.GetValueOrDefault(entry.SourceContainerId, entry.SourceContainerId);
            var dstName = containerNames.GetValueOrDefault(entry.DestinationContainerId, entry.DestinationContainerId);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.OperationId);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.WaveIndex.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Kind.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{itemName} x{entry.Quantity}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{srcName} -> {dstName}");
            ImGui.TableNextColumn();
            var color = entry.Status switch
            {
                OperationJournalStatus.VerifiedAfter => ColorFresh,
                OperationJournalStatus.Failed => ColorRed,
                _ => ColorGrey,
            };
            ImGui.TextColored(color, entry.Status.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.ErrorMessage ?? (string.IsNullOrEmpty(entry.AfterState) ? "-" : $"{entry.BeforeState} => {entry.AfterState}"));
        }
    }

    private static void DrawContainersComparisonTable(DryRunSimulationSession session)
    {
        var simById = session.CurrentSimulatedState.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot, StringComparer.Ordinal);
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##DryRunContainersTable", 6, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Container", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Initial Slots", ImGuiTableColumnFlags.WidthFixed, 95);
        ImGui.TableSetupColumn("Simulated Slots", ImGuiTableColumnFlags.WidthFixed, 105);
        ImGui.TableSetupColumn("Delta", ImGuiTableColumnFlags.WidthFixed, 65);
        ImGui.TableSetupColumn("Capacity", ImGuiTableColumnFlags.WidthFixed, 80);
        ImGui.TableSetupColumn("Available", ImGuiTableColumnFlags.WidthFixed, 85);
        ImGui.TableHeadersRow();

        foreach (var origEntry in session.InitialState.Containers)
        {
            var orig = origEntry.Snapshot;
            simById.TryGetValue(orig.ContainerId, out var sim);
            var origCount = orig.Items.Count;
            var simCount = sim?.Items.Count ?? origCount;
            var delta = simCount - origCount;

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(orig.DisplayName);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(origCount.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(simCount.ToString());
            ImGui.TableNextColumn();
            ImGui.TextColored(delta < 0 ? ColorFresh : (delta > 0 ? ColorAmber : ColorGrey), delta.ToString("+#;-#;0"));
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(orig.Capacity > 0 ? orig.Capacity.ToString() : "?");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(orig.IsAvailable ? "Yes" : "No (Locked)");
        }
    }
}
