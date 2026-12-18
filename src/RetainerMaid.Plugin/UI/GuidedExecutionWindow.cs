using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Utility.Raii;
using Dalamud.Interface.Windowing;
using RetainerMaid.Core.Execution;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Planning;

namespace RetainerMaid.Plugin.UI;

public sealed class GuidedExecutionWindow : Window
{
    private static readonly Vector4 ColorFresh = new(0.35f, 0.85f, 0.45f, 1.0f);
    private static readonly Vector4 ColorCached = new(0.45f, 0.75f, 1.00f, 1.0f);
    private static readonly Vector4 ColorAmber = new(0.95f, 0.75f, 0.25f, 1.0f);
    private static readonly Vector4 ColorGrey = new(0.70f, 0.70f, 0.70f, 1.0f);
    private static readonly Vector4 ColorRed = new(1.00f, 0.42f, 0.42f, 1.0f);

    private readonly IMetadataService _metadataService;
    private readonly Action _onRefreshLiveScan;
    private readonly Action<string> _onVerifyStep;
    private readonly Action<string> _onSkipStep;
    private readonly Action _onReconcileRun;
    private readonly Action _onCancelRun;

    private CharacterInventoryState? _state;
    private ExecutionRunRecord? _run;
    private ReconciliationReport? _lastReconciliation;
    private string _feedbackMessage = string.Empty;
    private bool _feedbackIsError;

    public GuidedExecutionWindow(
        IMetadataService metadataService,
        Action onRefreshLiveScan,
        Action<string> onVerifyStep,
        Action<string> onSkipStep,
        Action onReconcileRun,
        Action onCancelRun)
        : base("Retainer Maid — Guided Manual Execution (M6)###RetainerMaidGuided")
    {
        _metadataService = metadataService ?? throw new ArgumentNullException(nameof(metadataService));
        _onRefreshLiveScan = onRefreshLiveScan ?? throw new ArgumentNullException(nameof(onRefreshLiveScan));
        _onVerifyStep = onVerifyStep ?? throw new ArgumentNullException(nameof(onVerifyStep));
        _onSkipStep = onSkipStep ?? throw new ArgumentNullException(nameof(onSkipStep));
        _onReconcileRun = onReconcileRun ?? throw new ArgumentNullException(nameof(onReconcileRun));
        _onCancelRun = onCancelRun ?? throw new ArgumentNullException(nameof(onCancelRun));

        Size = new Vector2(980, 660);
        SizeCondition = ImGuiCond.FirstUseEver;
    }

    public void UpdateSession(CharacterInventoryState? state, ExecutionRunRecord? run, ReconciliationReport? reconciliation = null)
    {
        _state = state;
        _run = run;
        if (reconciliation is not null)
        {
            _lastReconciliation = reconciliation;
        }
    }

    public void SetFeedback(string message, bool isError)
    {
        _feedbackMessage = message;
        _feedbackIsError = isError;
    }

    public override void Draw()
    {
        var run = _run;
        var state = _state;

        ImGui.TextColored(ColorCached, "Guided Manual Execution (M6): Follow each step in-game, then click Verify to validate against live inventory.");
        ImGui.Separator();

        if (run is null)
        {
            ImGui.TextUnformatted("No active Guided Execution run. Open Reorganization Planner -> Execution Summary -> Start Guided Mode.");
            return;
        }

        var containerNames = state?.Containers.ToDictionary(c => c.Snapshot.ContainerId, c => c.Snapshot.DisplayName, StringComparer.Ordinal)
            ?? new Dictionary<string, string>(StringComparer.Ordinal);

        var shortHash = run.PlanHash.Length >= 12 ? run.PlanHash[..12] : run.PlanHash;
        var completed = run.Entries.Count(e => e.Status is OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Skipped or OperationJournalStatus.Reconciled);
        var total = run.Entries.Count;
        var fraction = total > 0 ? (float)completed / total : 1.0f;

        ImGui.TextUnformatted($"Run: {run.ExecutionId[..Math.Min(8, run.ExecutionId.Length)]}   |   Plan Hash: {shortHash}   |   Status: {run.Status}   |   Progress: {completed}/{total}");
        ImGui.ProgressBar(fraction, new Vector2(-1, 18), $"{completed} / {total} operations completed");

        if (ImGui.Button("Refresh Live Scan"))
        {
            _onRefreshLiveScan();
        }
        ImGui.SameLine();
        if (ImGui.Button("Reconcile Against Live Inventory"))
        {
            _onReconcileRun();
        }
        ImGui.SameLine();
        using (ImRaii.Disabled(run.Status is ExecutionRunStatus.Completed or ExecutionRunStatus.Cancelled))
        {
            if (ImGui.Button("Emergency Stop / Cancel Run"))
            {
                _onCancelRun();
            }
        }

        if (_lastReconciliation is not null)
        {
            var recColor = _lastReconciliation.Status switch
            {
                ReconciliationStatus.Completed => ColorFresh,
                ReconciliationStatus.ReadyToResume => ColorCached,
                _ => ColorRed,
            };
            ImGui.TextColored(recColor, $"Reconciliation: {_lastReconciliation.Status} (Completed: {_lastReconciliation.CompletedCount}, Remaining: {_lastReconciliation.RemainingCount})");
            foreach (var finding in _lastReconciliation.Findings)
            {
                ImGui.TextColored(recColor, $"  • {finding}");
            }
        }

        if (!string.IsNullOrWhiteSpace(_feedbackMessage))
        {
            ImGui.TextColored(_feedbackIsError ? ColorRed : ColorFresh, _feedbackMessage);
        }

        ImGui.Separator();

        var nextEntry = run.Entries
            .OrderBy(e => e.SequenceOrder)
            .FirstOrDefault(e => e.Status is OperationJournalStatus.Pending or OperationJournalStatus.Failed or OperationJournalStatus.VerifiedBefore);

        if (nextEntry is not null && run.Status is not (ExecutionRunStatus.Completed or ExecutionRunStatus.Cancelled))
        {
            DrawCurrentStepCard(nextEntry, containerNames);
            ImGui.Separator();
        }
        else if (run.Status == ExecutionRunStatus.Completed)
        {
            ImGui.TextColored(ColorFresh, "All guided operations are verified and complete!");
            ImGui.Separator();
        }

        DrawChecklistTable(run, containerNames);
    }

    private void DrawCurrentStepCard(ExecutionJournalEntry entry, Dictionary<string, string> containerNames)
    {
        var itemName = _metadataService.GetItemMetadata(entry.ItemId)?.Name ?? $"Item #{entry.ItemId}";
        var srcName = containerNames.GetValueOrDefault(entry.SourceContainerId, entry.SourceContainerId);
        var dstName = containerNames.GetValueOrDefault(entry.DestinationContainerId, entry.DestinationContainerId);

        var verb = entry.Kind switch
        {
            MoveOperationKind.StageToPlayer => "Withdraw to Player Inventory (Staging)",
            MoveOperationKind.DepositFromPlayer => "Deposit from Player Inventory",
            MoveOperationKind.ConsolidateMerge => "Consolidate / Merge Stack",
            _ => "Move Stack",
        };

        ImGui.TextColored(ColorAmber, $"Next Step [{entry.OperationId} | Wave {entry.WaveIndex}]: {verb}");
        ImGui.TextUnformatted($"  Item: {itemName} x{entry.Quantity} (#{entry.ItemId})");
        ImGui.TextUnformatted($"  From: {srcName} ({entry.SourceSubContainerKey}:{entry.SourceSlotIndex})   ->   To: {dstName}");
        if (entry.RequiredRetainerId.HasValue)
        {
            ImGui.TextUnformatted($"  Required Retainer ID at Summoning Bell: {entry.RequiredRetainerId.Value}");
        }

        if (ImGui.Button("Verify & Complete Step"))
        {
            _onVerifyStep(entry.OperationId);
        }
        ImGui.SameLine();
        if (ImGui.Button("Skip Step"))
        {
            _onSkipStep(entry.OperationId);
        }
    }

    private void DrawChecklistTable(ExecutionRunRecord run, Dictionary<string, string> containerNames)
    {
        const ImGuiTableFlags flags = ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.Resizable | ImGuiTableFlags.ScrollY;
        using var table = ImRaii.Table("##GuidedChecklistTable", 7, flags, new Vector2(0, -1));
        if (!table)
        {
            return;
        }

        ImGui.TableSetupColumn("Op", ImGuiTableColumnFlags.WidthFixed, 70);
        ImGui.TableSetupColumn("Wave", ImGuiTableColumnFlags.WidthFixed, 45);
        ImGui.TableSetupColumn("Kind", ImGuiTableColumnFlags.WidthFixed, 120);
        ImGui.TableSetupColumn("Item", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Route", ImGuiTableColumnFlags.WidthFixed, 250);
        ImGui.TableSetupColumn("Status", ImGuiTableColumnFlags.WidthFixed, 105);
        ImGui.TableSetupColumn("Notes", ImGuiTableColumnFlags.WidthFixed, 200);
        ImGui.TableHeadersRow();

        foreach (var entry in run.Entries.OrderBy(e => e.SequenceOrder))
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
            ImGui.TextColored(GetStatusColor(entry.Status), entry.Status.ToString());
            ImGui.TableNextColumn();
            ImGui.TextUnformatted(entry.ErrorMessage ?? entry.AfterState);
        }
    }

    private static Vector4 GetStatusColor(OperationJournalStatus status) => status switch
    {
        OperationJournalStatus.VerifiedAfter or OperationJournalStatus.Reconciled => ColorFresh,
        OperationJournalStatus.Skipped => ColorCached,
        OperationJournalStatus.Failed => ColorRed,
        OperationJournalStatus.VerifiedBefore => ColorAmber,
        _ => ColorGrey,
    };
}
