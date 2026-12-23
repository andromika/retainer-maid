using System.Collections.ObjectModel;

namespace RetainerMaid.Core.ExecutionPlanner;

public enum SyncSourceKind
{
    PlayerInventory = 0,
    SaddlebagStandardTab1 = 1,
    SaddlebagStandardTab2 = 2,
    SaddlebagPremiumTab1 = 3,
    SaddlebagPremiumTab2 = 4,
    RetainerBell = 5,
}

public sealed record FreshnessGateResult(
    bool IsReady,
    IReadOnlyList<string> MissingOrStaleSources,
    string StatusMessage);

/// <summary>
/// Phase 1: Pre-Flight Sync & Freshness Gate.
/// Blocks plan calculation until Player Inventory, all applicable Saddlebag tabs,
/// and the Retainer Bell (with all relevant retainers) have been opened and synced
/// in the current session after the planner finished. No skip or stale-cache overrides.
/// </summary>
public sealed class PreFlightSyncGate
{
    private DateTimeOffset? _plannerFinishedAtUtc;
    private DateTimeOffset? _playerInventorySyncedAtUtc;
    private readonly Dictionary<ContainerType, DateTimeOffset> _saddlebagTabSyncedAtUtc = new();
    private bool _retainerBellOpen;
    private DateTimeOffset? _retainerBellOpenedAtUtc;
    private bool _retainerBellInvalidated;
    private readonly Dictionary<string, DateTimeOffset> _retainerSyncedAtUtc = new(StringComparer.Ordinal);

    public void MarkPlannerFinished(DateTimeOffset timestampUtc)
    {
        _plannerFinishedAtUtc = timestampUtc;
    }

    public void RecordPlayerInventorySynced(DateTimeOffset timestampUtc)
    {
        _playerInventorySyncedAtUtc = timestampUtc;
    }

    public void RecordSaddlebagTabSynced(ContainerType tabType, DateTimeOffset timestampUtc)
    {
        if (!ContainerId.IsSaddlebagType(tabType))
        {
            throw new ArgumentException($"ContainerType {tabType} is not a saddlebag tab.", nameof(tabType));
        }

        _saddlebagTabSyncedAtUtc[tabType] = timestampUtc;
    }

    public void RecordRetainerBellOpened(DateTimeOffset timestampUtc)
    {
        _retainerBellOpen = true;
        _retainerBellOpenedAtUtc = timestampUtc;
        _retainerBellInvalidated = false;
    }

    public void RecordRetainerSynced(string retainerId, DateTimeOffset timestampUtc)
    {
        if (string.IsNullOrWhiteSpace(retainerId))
        {
            throw new ArgumentException("RetainerId must be non-empty.", nameof(retainerId));
        }

        _retainerSyncedAtUtc[retainerId] = timestampUtc;
    }

    public void NotifyPlayerInventoryMutated()
    {
        _playerInventorySyncedAtUtc = null;
    }

    public void NotifySaddlebagMutated(ContainerType? specificTab = null)
    {
        if (specificTab is { } tab)
        {
            if (!ContainerId.IsSaddlebagType(tab))
            {
                throw new ArgumentException($"ContainerType {tab} is not a saddlebag tab.", nameof(specificTab));
            }

            _saddlebagTabSyncedAtUtc.Remove(tab);
        }
        else
        {
            _saddlebagTabSyncedAtUtc.Clear();
        }
    }

    public void NotifyRetainerBellClosed()
    {
        _retainerBellOpen = false;
    }

    public void NotifyExternalChange()
    {
        if (!_retainerBellOpen)
        {
            _retainerBellInvalidated = true;
            _retainerSyncedAtUtc.Clear();
        }
    }

    public void Reset()
    {
        _plannerFinishedAtUtc = null;
        _playerInventorySyncedAtUtc = null;
        _saddlebagTabSyncedAtUtc.Clear();
        _retainerBellOpen = false;
        _retainerBellOpenedAtUtc = null;
        _retainerBellInvalidated = false;
        _retainerSyncedAtUtc.Clear();
    }

    public FreshnessGateResult Evaluate(bool hasPremiumSaddlebag, IReadOnlyList<string> requiredRetainerIds)
    {
        ArgumentNullException.ThrowIfNull(requiredRetainerIds);

        var missing = new List<string>();
        var minTimestamp = _plannerFinishedAtUtc;

        // 1. Player Inventory
        if (!IsFresh(_playerInventorySyncedAtUtc, minTimestamp))
        {
            missing.Add("Player Inventory");
        }

        // 2. Saddlebag tabs (Standard always required; Premium required if unlocked)
        ContainerType[] requiredTabs = hasPremiumSaddlebag
            ? [
                ContainerType.SaddlebagStandardTab1,
                ContainerType.SaddlebagStandardTab2,
                ContainerType.SaddlebagPremiumTab1,
                ContainerType.SaddlebagPremiumTab2,
              ]
            : [
                ContainerType.SaddlebagStandardTab1,
                ContainerType.SaddlebagStandardTab2,
              ];

        foreach (var tab in requiredTabs)
        {
            if (!_saddlebagTabSyncedAtUtc.TryGetValue(tab, out var tabTs) || !IsFresh(tabTs, minTimestamp))
            {
                missing.Add(tab.ToString());
            }
        }

        // 3. Retainer Bell & all relevant retainers
        if (_retainerBellInvalidated || !IsFresh(_retainerBellOpenedAtUtc, minTimestamp))
        {
            missing.Add("Retainer Bell");
        }

        foreach (var retainerId in requiredRetainerIds)
        {
            if (!_retainerSyncedAtUtc.TryGetValue(retainerId, out var retTs) || !IsFresh(retTs, minTimestamp))
            {
                missing.Add($"Retainer:{retainerId}");
            }
        }

        if (missing.Count == 0)
        {
            return new FreshnessGateResult(
                IsReady: true,
                MissingOrStaleSources: new ReadOnlyCollection<string>([]),
                StatusMessage: "All required inventories are synced and fresh.");
        }

        var list = new ReadOnlyCollection<string>(missing);
        var message = $"Planning blocked. Open and sync the following inventories first: {string.Join(", ", missing)}.";
        return new FreshnessGateResult(IsReady: false, MissingOrStaleSources: list, StatusMessage: message);
    }

    private static bool IsFresh(DateTimeOffset? syncedAt, DateTimeOffset? plannerFinishedAt)
    {
        if (syncedAt is null)
        {
            return false;
        }

        if (plannerFinishedAt is { } cutoff && syncedAt.Value < cutoff)
        {
            return false;
        }

        return true;
    }
}
