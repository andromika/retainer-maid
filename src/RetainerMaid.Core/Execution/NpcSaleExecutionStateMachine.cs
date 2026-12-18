using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Ownership;
using RetainerMaid.Core.Persistence;

namespace RetainerMaid.Core.Execution;

public enum NpcSaleExecutionState
{
    Idle = 0,
    Running = 1,
    WaitingForAck = 2,
    Paused = 3,
    Completed = 4,
    EmergencyStopped = 5,
    HaltedDiverged = 6,
    HaltedError = 7,
    HaltedUncertain = 8,
}

public sealed class NpcSaleExecutionStateMachine
{
    private readonly INpcVendorDriver _vendorDriver;
    private readonly INpcSaleAuditRepository _auditRepository;
    private readonly NpcSaleSettings _settings;
    private readonly ILogSink _log;

    private readonly Queue<NpcSaleLineItem> _pending = new();
    private ulong _characterContentId;
    private string _saleBatchId = string.Empty;
    private HashSet<string> _protectedSlotKeys = new(StringComparer.Ordinal);
    private NpcSaleLineItem? _inFlightItem;
    private ulong _baselineGil;
    private int _baselineSlotQty;
    private string _activeVendorName = "NPC Vendor";
    private DateTimeOffset _ackDeadlineUtc;
    private DateTimeOffset _nextAllowedOpUtc = DateTimeOffset.MinValue;
    private bool _emergencyStopRequested;

    public NpcSaleExecutionState State { get; private set; } = NpcSaleExecutionState.Idle;
    public string StatusMessage { get; private set; } = "Idle.";
    public int TotalApprovedCount { get; private set; }
    public int CompletedCount { get; private set; }
    public long VerifiedGilEarned { get; private set; }
    public NpcSaleLineItem? CurrentItem => _inFlightItem;

    public bool IsActive => State is NpcSaleExecutionState.Running or NpcSaleExecutionState.WaitingForAck;

    public NpcSaleExecutionStateMachine(
        INpcVendorDriver vendorDriver,
        INpcSaleAuditRepository auditRepository,
        NpcSaleSettings settings,
        ILogSink? log = null)
    {
        _vendorDriver = vendorDriver ?? throw new ArgumentNullException(nameof(vendorDriver));
        _auditRepository = auditRepository ?? throw new ArgumentNullException(nameof(auditRepository));
        _settings = settings ?? throw new ArgumentNullException(nameof(settings));
        _log = log ?? NullLogSink.Instance;
    }

    public bool Start(
        ulong characterContentId,
        NpcSaleSession session,
        IReadOnlyDictionary<string, DispositionDecision> dispositions,
        DateTimeOffset nowUtc)
    {
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(dispositions);

        if (!session.IsDoubleConfirmed)
        {
            StatusMessage = "Cannot start NPC sale: double confirmation (Stage 1 checkbox + typed 'SELL') is required.";
            return false;
        }

        var selected = session.SelectedItems;
        if (selected.Count == 0)
        {
            StatusMessage = "Cannot start NPC sale: no eligible items selected.";
            return false;
        }

        var pre = _vendorDriver.CheckPreconditions();
        if (!pre.CanExecute)
        {
            StatusMessage = $"Preconditions blocked: {string.Join("; ", pre.BlockingReasons)}";
            return false;
        }

        var vendor = _vendorDriver.GetVendorStatus();
        if (!vendor.IsVendorOpen)
        {
            StatusMessage = "Open an NPC vendor Shop window first.";
            return false;
        }

        _protectedSlotKeys = dispositions
            .Where(kvp => kvp.Value.Action == ItemDisposition.OffLimits || kvp.Value.Classification.HasTag(ClassificationTags.Protected))
            .Select(kvp => kvp.Key)
            .ToHashSet(StringComparer.Ordinal);

        _characterContentId = characterContentId;
        _saleBatchId = Guid.NewGuid().ToString("N");
        _pending.Clear();
        foreach (var item in selected)
        {
            _pending.Enqueue(item);
        }

        TotalApprovedCount = selected.Count;
        CompletedCount = 0;
        VerifiedGilEarned = 0;
        _inFlightItem = null;
        _emergencyStopRequested = false;
        _nextAllowedOpUtc = nowUtc;
        State = NpcSaleExecutionState.Running;
        StatusMessage = $"Started verified NPC sale batch ({TotalApprovedCount} stack(s)) at '{vendor.VendorName}'.";

        // Consume confirmation so it cannot be re-triggered accidentally.
        session.ResetConfirmations();
        return true;
    }

    public bool ResumePaused(DateTimeOffset nowUtc)
    {
        if (State != NpcSaleExecutionState.Paused || _pending.Count == 0)
        {
            return false;
        }

        var pre = _vendorDriver.CheckPreconditions();
        if (!pre.CanExecute)
        {
            StatusMessage = $"Cannot resume: {string.Join("; ", pre.BlockingReasons)}";
            return false;
        }

        var vendor = _vendorDriver.GetVendorStatus();
        if (!vendor.IsVendorOpen)
        {
            StatusMessage = "NPC vendor Shop window must be open before resuming.";
            return false;
        }

        _emergencyStopRequested = false;
        State = NpcSaleExecutionState.Running;
        StatusMessage = $"Resumed NPC sale batch ({_pending.Count} remaining).";
        return true;
    }

    public void EmergencyStop(DateTimeOffset nowUtc)
    {
        _emergencyStopRequested = true;
        _pending.Clear();

        if (State != NpcSaleExecutionState.Completed)
        {
            _inFlightItem = null;
            State = NpcSaleExecutionState.EmergencyStopped;
            StatusMessage = $"EMERGENCY STOP triggered at {nowUtc:HH:mm:ss} UTC. Pending NPC sales cancelled.";
        }
    }

    public void Tick(DateTimeOffset nowUtc)
    {
        if (!IsActive)
        {
            return;
        }

        if (_emergencyStopRequested)
        {
            EmergencyStop(nowUtc);
            return;
        }

        if (State == NpcSaleExecutionState.WaitingForAck && _inFlightItem is not null)
        {
            HandleWaitingForAck(nowUtc);
            return;
        }

        if (nowUtc < _nextAllowedOpUtc)
        {
            return;
        }

        var pre = _vendorDriver.CheckPreconditions();
        if (!pre.CanExecute)
        {
            State = NpcSaleExecutionState.Paused;
            StatusMessage = $"Paused (precondition blocked): {string.Join("; ", pre.BlockingReasons)}";
            return;
        }

        var vendor = _vendorDriver.GetVendorStatus();
        if (!vendor.IsVendorOpen)
        {
            State = NpcSaleExecutionState.Paused;
            StatusMessage = "Paused: NPC vendor Shop window closed. Open vendor and click Resume.";
            return;
        }

        if (_pending.Count == 0)
        {
            State = NpcSaleExecutionState.Completed;
            StatusMessage = $"Completed {CompletedCount}/{TotalApprovedCount} NPC sale(s). Verified gil earned: {VerifiedGilEarned:N0}g.";
            return;
        }

        var next = _pending.Dequeue();

        // 1. Live protected-slot safeguard
        if (_protectedSlotKeys.Contains(next.SlotKey))
        {
            RecordRejectionAndHalt(next, vendor.VendorName, NpcSaleAuditStatus.RejectedPrecheck, NpcSaleExecutionState.HaltedDiverged,
                $"Safety violation: slot {next.SlotKey} is protected/Off-Limits.", nowUtc);
            return;
        }

        // 2. Live inventory verification before issuing vendor sell
        var livePlayer = _vendorDriver.ReadLivePlayerInventory(nowUtc);
        if (livePlayer is null)
        {
            RecordRejectionAndHalt(next, vendor.VendorName, NpcSaleAuditStatus.RejectedPrecheck, NpcSaleExecutionState.HaltedError,
                "Live Player Inventory snapshot unavailable.", nowUtc);
            return;
        }

        var liveSlot = livePlayer.Items.FirstOrDefault(i =>
            string.Equals(i.SubContainerKey, next.SourceSubContainerKey, StringComparison.Ordinal)
            && i.SlotIndex == next.SourceSlotIndex);

        if (liveSlot is null
            || liveSlot.ItemId != next.ItemId
            || liveSlot.Quantity != next.Quantity
            || liveSlot.IsHq != next.IsHq
            || !string.Equals(NormalizeIdentity(liveSlot), next.IdentityKey, StringComparison.Ordinal))
        {
            RecordRejectionAndHalt(next, vendor.VendorName, NpcSaleAuditStatus.RejectedPrecheck, NpcSaleExecutionState.HaltedDiverged,
                $"Live inventory diverged for {next.ItemName} at {next.SourceSubContainerKey}:{next.SourceSlotIndex} (expected x{next.Quantity}). Aborting without selling.",
                nowUtc);
            return;
        }

        _baselineGil = vendor.CurrentPlayerGil;
        _baselineSlotQty = liveSlot.Quantity;
        _activeVendorName = vendor.VendorName;

        var cmd = new NpcSaleCommand
        {
            SourceSubContainerKey = next.SourceSubContainerKey,
            SourceSlotIndex = next.SourceSlotIndex,
            ExpectedItemId = next.ItemId,
            ExpectedIdentityKey = next.IdentityKey,
            ExpectedQuantity = next.Quantity,
            ExpectedIsHq = next.IsHq,
        };

        if (!_vendorDriver.TrySellSlot(cmd, out var error))
        {
            RecordRejectionAndHalt(next, vendor.VendorName, NpcSaleAuditStatus.FailedDriver, NpcSaleExecutionState.HaltedError,
                error ?? $"Vendor driver rejected sale of {next.ItemName}.", nowUtc);
            return;
        }

        _inFlightItem = next;
        _ackDeadlineUtc = nowUtc + _settings.AckTimeout;
        State = NpcSaleExecutionState.WaitingForAck;
        StatusMessage = $"Selling {next.ItemName} x{next.Quantity}; awaiting server confirmation...";
    }

    private void HandleWaitingForAck(DateTimeOffset nowUtc)
    {
        var item = _inFlightItem!;
        var livePlayer = _vendorDriver.ReadLivePlayerInventory(nowUtc);
        if (livePlayer is not null)
        {
            var currentSlot = livePlayer.Items.FirstOrDefault(i =>
                string.Equals(i.SubContainerKey, item.SourceSubContainerKey, StringComparison.Ordinal)
                && i.SlotIndex == item.SourceSlotIndex);

            var slotRemovedOrReduced = currentSlot is null
                || currentSlot.ItemId != item.ItemId
                || currentSlot.Quantity <= _baselineSlotQty - item.Quantity;

            if (slotRemovedOrReduced)
            {
                var currentVendor = _vendorDriver.GetVendorStatus();
                var gilDelta = currentVendor.CurrentPlayerGil >= _baselineGil
                    ? (long)(currentVendor.CurrentPlayerGil - _baselineGil)
                    : 0L;

                _auditRepository.AppendSaleAudit(new NpcSaleAuditRecord
                {
                    AuditId = Guid.NewGuid().ToString("N"),
                    SaleBatchId = _saleBatchId,
                    CharacterContentId = _characterContentId,
                    VendorName = _activeVendorName,
                    ItemId = item.ItemId,
                    ItemName = item.ItemName,
                    IdentityKey = item.IdentityKey,
                    Quantity = item.Quantity,
                    IsHq = item.IsHq,
                    SourceContainerId = item.SourceContainerId,
                    SourceSubContainerKey = item.SourceSubContainerKey,
                    SourceSlotIndex = item.SourceSlotIndex,
                    ExpectedUnitVendorGil = item.UnitVendorGil,
                    ExpectedTotalVendorGil = item.TotalVendorGil,
                    ActualGilDelta = gilDelta,
                    Status = NpcSaleAuditStatus.VerifiedSold,
                    TimestampUtc = nowUtc,
                });

                CompletedCount++;
                VerifiedGilEarned += gilDelta;
                _inFlightItem = null;
                _nextAllowedOpUtc = nowUtc + _settings.OperationCooldown;
                State = NpcSaleExecutionState.Running;
                StatusMessage = $"Sold {item.ItemName} x{item.Quantity} (+{gilDelta:N0}g).";
                return;
            }
        }

        if (nowUtc >= _ackDeadlineUtc)
        {
            _auditRepository.AppendSaleAudit(new NpcSaleAuditRecord
            {
                AuditId = Guid.NewGuid().ToString("N"),
                SaleBatchId = _saleBatchId,
                CharacterContentId = _characterContentId,
                VendorName = _activeVendorName,
                ItemId = item.ItemId,
                ItemName = item.ItemName,
                IdentityKey = item.IdentityKey,
                Quantity = item.Quantity,
                IsHq = item.IsHq,
                SourceContainerId = item.SourceContainerId,
                SourceSubContainerKey = item.SourceSubContainerKey,
                SourceSlotIndex = item.SourceSlotIndex,
                ExpectedUnitVendorGil = item.UnitVendorGil,
                ExpectedTotalVendorGil = item.TotalVendorGil,
                ActualGilDelta = null,
                Status = NpcSaleAuditStatus.HaltedUncertain,
                ErrorMessage = "Sale acknowledgement timed out; result uncertain. Re-scan inventory before taking further action.",
                TimestampUtc = nowUtc,
            });

            _pending.Clear();
            _inFlightItem = null;
            State = NpcSaleExecutionState.HaltedUncertain;
            StatusMessage = $"HALTED (Uncertain): {item.ItemName} timed out awaiting vendor confirmation. Do not retry blindly.";
            _log.Warning(StatusMessage);
        }
    }

    private void RecordRejectionAndHalt(
        NpcSaleLineItem item,
        string vendorName,
        NpcSaleAuditStatus auditStatus,
        NpcSaleExecutionState targetState,
        string message,
        DateTimeOffset nowUtc)
    {
        _auditRepository.AppendSaleAudit(new NpcSaleAuditRecord
        {
            AuditId = Guid.NewGuid().ToString("N"),
            SaleBatchId = _saleBatchId,
            CharacterContentId = _characterContentId,
            VendorName = vendorName,
            ItemId = item.ItemId,
            ItemName = item.ItemName,
            IdentityKey = item.IdentityKey,
            Quantity = item.Quantity,
            IsHq = item.IsHq,
            SourceContainerId = item.SourceContainerId,
            SourceSubContainerKey = item.SourceSubContainerKey,
            SourceSlotIndex = item.SourceSlotIndex,
            ExpectedUnitVendorGil = item.UnitVendorGil,
            ExpectedTotalVendorGil = item.TotalVendorGil,
            ActualGilDelta = null,
            Status = auditStatus,
            ErrorMessage = message,
            TimestampUtc = nowUtc,
        });

        _pending.Clear();
        _inFlightItem = null;
        State = targetState;
        StatusMessage = $"HALTED: {message}";
        _log.Warning(StatusMessage);
    }

    private static string NormalizeIdentity(ItemStack item)
        => string.IsNullOrEmpty(item.IdentityKey) ? $"item:{item.ItemId}:{(item.IsHq ? 1 : 0)}" : item.IdentityKey;
}
