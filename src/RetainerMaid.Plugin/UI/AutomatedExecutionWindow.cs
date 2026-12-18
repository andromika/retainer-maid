using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.UI;

public sealed class AutomatedExecutionWindow : Window
{
    private static readonly Vector4 ColorFresh = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 ColorCached = new(0.45f, 0.75f, 1.00f, 1.0f);
    private static readonly Vector4 ColorAmber = new(0.95f, 0.75f, 0.25f, 1.0f);
    private static readonly Vector4 ColorGrey = new(0.70f, 0.70f, 0.70f, 1.0f);
    private static readonly Vector4 ColorRed = new(1.00f, 0.42f, 0.42f, 1.0f);

    private readonly IMetadataService _metadataService;
    private readonly AutomatedExecutionSettings _settings;
    private readonly Action _onStartAutomated;
    private readonly Action _onResumePaused;
    private readonly Action _onEmergencyStop;
    private readonly Action _onReconcile;

    private CharacterInventoryState? _state;
    private ReorganizationPlan? _plan;
    private AutomatedExecutionState _machineState;
    private ExecutionRunRecord? _run;
    private string _statusMessage = "Idle.";
    private ulong? _waitingRetainerId;
    private ReconciliationReport? _reconciliationReport;

    public AutomatedExecutionWindow(
        IMetadataService metadataService,
        AutomatedExecutionSettings settings,
        Action onStartAutomated,
        Action onResumePaused,
        Action onEmergencyStop,
        Action onReconcile)
        : base("Retainer Maid — Automated Movement Execution (M7)###RetainerMaidAutomated")
    {
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _onStartAutomated = onStartAutomated ?? throw new ArgumentNullException(nameof(onStartAutomated));
        _onResumePaused = onResumePaused ?? throw new ArgumentNullException(nameof(onResumePaused));
        _onEmergencyStop = onEmergencyStop ?? throw new ArgumentNullException(nameof(onEmergencyStop));
        _onReconcile = onReconcile ?? throw new ArgumentNullException(nameof(onReconcile));

        Size = new Vector2(1020, 680);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void UpdateView(
        CharacterInventoryState? state,
        ReorganizationPlan? plan,
        AutomatedExecutionState machineState,
        ExecutionRunRecord? run,
        string statusMessage,
        ulong? waitingRetainerId,
        ReconciliationReport? reconciliation = null)
    {
        _state = state;
        _plan = plan;
        _machineState = machineState;
        _run = run;
        _statusMessage = statusMessage;
        _waitingRetainerId = waitingRetainerId;
        if (reconciliation is not null)
        {
            _reconciliationReport = reconciliation;
        }
    }

    public override void Draw()
    {
        ImGui.TextColored(ColorAmber, "AUTOMATED MOVEMENT MODE (M7): Executes one verified slot move at a time with pre/post live verification.");
        ImGui.Separator();

        var optIn = _settings.EnableAutomatedMode;
        if (ImGui.Checkbox("Enable Automated Movement Mode (I have reviewed the plan & Dry-Run simulation)", ref optIn))
        {
            _settings.EnableAutomatedMode = optIn;
        }

        var plan = _plan;
        var run = _run;
        var isRunning = _machineState is AutomatedExecutionState.Running
            or AutomatedExecutionState.WaitingForRetainer
            or AutomatedExecutionState.WaitingForAck;

        var canStart = _settings.EnableAutomatedMode
            && !isRunning
            && plan is not null
            && plan.Validation.IsValid
            && plan.MoveGraph.IsFeasible
            && plan.MoveGraph.Operations.Count > 0;

        using (ImRaii.Disabled(!canStart))
        {
            if (ImGui.Button("Begin Automated Execution"))
            {
                _reconciliationReport = null;
                _onStartAutomated();
            }
        }

        ImGui.SameLine();
        using (ImRaii.Disabled(_machineState != AutomatedExecutionState.Paused))
        {
            if (ImGui.Button("Resume Paused Run"))
            {
                _onResumePaused();
            }
        }

        ImGui.SameLine();
        using (ImRaii.PushColor(ImGuiCol.Button, new Vector4(0.75f, 0.15f, 0.15f, 1.0f)))
        {
            if (ImGui.Button("EMERGENCY STOP"))
            {
                _onEmergencyStop();
            }
        }

        if (run is not null && _machineState is AutomatedExecutionState.HaltedUncertain or AutomatedExecutionState.HaltedError or AutomatedExecutionState.Paused)
        {
            ImGui.SameLine();
            if (ImGui.Button("Reconcile Against Live Inventory"))
            {
                _onReconcile();
            }
        }

        var stateColor = _machineState switch
        {
            AutomatedExecutionState.Completed => ColorFresh,
            AutomatedExecutionState.WaitingForRetainer or AutomatedExecutionState.Paused => ColorAmber,
            AutomatedExecutionState.EmergencyStopped or AutomatedExecutionState.HaltedError or AutomatedExecutionState.HaltedUncertain => ColorRed,
            AutomatedExecutionState.Running or AutomatedExecutionState.WaitingForAck => ColorCached,
            _ => ColorGrey,
        };

        ImGui.TextColored(stateColor, $"State: {_machineState} — {_statusMessage}");
        if (_waitingRetainerId.HasValue)
        {
            var containerName = _state?.Containers
                .FirstOrDefault(c => c.Snapshot.RetainerId == _waitingRetainerId.Value)
                ?.Snapshot.DisplayName ?? $"Retainer {_waitingRetainerId.Value}";
            ImGui.TextColored(ColorAmber, $"Switching Summoning Bell to '{containerName}' (ID: {_waitingRetainerId.Value})...");
        }

        if (_reconciliationReport is not null)
        {
            ImGui.TextColored(ColorCached, $"Reconciliation: {_reconciliationReport.Status} (Completed: {_reconciliationReport.CompletedCount}, Remaining: {_reconciliationReport.RemainingCount})");
            foreach (var f in _reconciliationReport.Findings)
            {
                ImGui.TextUnformatted($"  • {f}");
            }
        }

        if (run is not null)
        {
            var done = run.Entries.Count(e => e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled);
            var total = run.Entries.Count;
            var fraction = total > 0 ? (float)done / total : 1.0f;
            ImGui.ProgressBar(fraction, new Vector2(-1, 18), $"{done} / {total} verified");
        }

        ImGui.Separator();

        if (run is null)
        {
            ImGui.TextUnformatted("No automated run started yet.");
            return;
        }

        DrawJournalTable(run);
    }

    private void DrawJournalTable(ExecutionRunRecord run)
    {
        var containerNames = _state?.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##AutoExecJournalTable", 7, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Op", ImGuiTableColumnFlags.WidthFixed, 68);
        ImGui.TableSetupColumn("Wave", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("Kind", ImGuiTableColumnFlags.WidthFixed, 120);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Route", ImGuiTableColumnFlags.WidthFixed, 225);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 105);
        ImGui.TableSetupColumn("Verification / Error", ImGuiTableColumnFlags.WidthFixed, 240);
        ImGui.TableHeadersRow();

        foreach (var entry in run.Entries.OrderBy(e => e.SequenceOrder))
        {
            var name = _metadataService.GetItemMetadata(entry.ItemId)?.Name ?? $"Item #{entry.ItemId}";
            var src = containerNames.GetValueOrDefault(entry.SourceContainerId, entry.SourceContainerId);
            var dst = containerNames.GetValueOrDefault(entry.DestinationContainerId, entry.DestinationContainerId);

            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.OperationId);
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.WaveIndex.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.Kind.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{name} x{entry.Quantity}");
            ImGui.TableNextColumn();
            ImGui.TextUnformatted($"{src} -> {dst}");
            ImGui.TableNextColumn();
            var color = entry.Status switch
            {
                OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Reconciled => ColorFresh,
                OperationJournalStatus.Failed => ColorRed,
                OperationJournalStatus.VerifiedBefore or OperationJournalStatus.Executed => ColorAmber,
                _ => ColorGrey,
            };
            ImGui.TextColored(color, entry.Status.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.ErrorMessage ?? entry.AfterState);
        }
    }
}
