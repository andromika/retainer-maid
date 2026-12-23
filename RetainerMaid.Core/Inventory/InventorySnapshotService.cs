using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Logging;
using RetainerMaid.Core.Persistence;

namespace RetainerMaid.Core.Inventory;

public sealed class ContainerStateEntry
{
    public required ContainerSnapshot Snapshot { get; init; }
    public required SnapshotFreshness Freshness { get; init; }
}

public sealed class CharacterInventoryState
{
    public required ulong CharacterContentId { get; init; }
    public required string CharacterName { get; init; }
    public required string HomeWorld { get; init; }
    public string DataCenter { get; init; } = string.Empty;
    public required DateTimeOffset EvaluatedAtUtc { get; init; }
    public IReadOnlyList<ContainerStateEntry> Containers { get; init; } = [];

    public int TotalIndexedStacks => Containers.Sum(c => c.Snapshot.Items.Count);
    public int TotalItemQuantity => Containers.Sum(c => c.Snapshot.Items.Sum(i => i.Quantity));
    public int TotalKnownCapacity => Containers.Where(c => c.Snapshot.Capacity > 0).Sum(c => c.Snapshot.Capacity);
}

public interface IInventorySnapshotService
{
    CharacterInventoryState ScanAndPersist(DateTimeOffset nowUtc);
    CharacterInventoryState LoadFromCache(ulong characterContentId, string characterName, string homeWorld, string dataCenter, DateTimeOffset nowUtc);
}

public sealed class InventorySnapshotService : IInventorySnapshotService
{
    private readonly IInventoryDiscoveryService _discovery;
    private readonly ISnapshotRepository _repository;
    private readonly FreshnessSettings _freshnessSettings;
    private readonly ILogSink _log;

    /// <summary>When true, retainer display names are replaced with numeric placeholders on every result.</summary>
    public bool AnonymizeRetainerNames { get; set; }

    public InventorySnapshotService(
        IInventoryDiscoveryService discovery,
        ISnapshotRepository repository,
        FreshnessSettings freshnessSettings,
        ILogSink? log = null)
    {
        _discovery = discovery ?? throw new ArgumentNullException(nameof(discovery));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _freshnessSettings = freshnessSettings ?? throw new ArgumentNullException(nameof(freshnessSettings));
        _log = log ?? NullLogSink.Instance;
    }

    public CharacterInventoryState ScanAndPersist(DateTimeOffset nowUtc)
    {
        if (!_discovery.IsCharacterLoaded || _discovery.CurrentCharacterContentId == 0)
        {
            return new CharacterInventoryState
            {
                CharacterContentId = 0,
                CharacterName = string.Empty,
                HomeWorld = string.Empty,
                EvaluatedAtUtc = nowUtc,
                Containers = [],
            };
        }

        var charId = _discovery.CurrentCharacterContentId;
        var charName = _discovery.CurrentCharacterName;
        var homeWorld = _discovery.CurrentHomeWorld;
        var dataCenter = _discovery.CurrentDataCenter;

        var cachedById = _repository
            .LoadCharacterSnapshots(charId)
            .ToDictionary(s => s.ContainerId, StringComparer.Ordinal);

        var discovered = _discovery.DiscoverContainers();
        var liveIds = new HashSet<string>(StringComparer.Ordinal);
        var entries = new List<ContainerStateEntry>(discovered.Count);

        foreach (var descriptor in discovered)
        {
            liveIds.Add(descriptor.ContainerId);

            if (descriptor.CanReadLive)
            {
                var liveSnapshot = _discovery.CaptureLiveSnapshot(descriptor.ContainerId, nowUtc);
                if (liveSnapshot is not null)
                {
                    _repository.SaveContainerSnapshot(charId, charName, homeWorld, liveSnapshot);
                    cachedById[descriptor.ContainerId] = liveSnapshot;
                    entries.Add(new ContainerStateEntry
                    {
                        Snapshot = liveSnapshot,
                        Freshness = SnapshotFreshnessCalculator.ComputeFreshness(liveSnapshot, nowUtc, _freshnessSettings),
                    });
                    continue;
                }
            }

            var gameCached = _discovery.CaptureGameCachedSnapshot(descriptor.ContainerId, nowUtc);
            if (gameCached is not null)
            {
                var toSave = cachedById.TryGetValue(descriptor.ContainerId, out var existingCached)
                    && HasSameItemSummary(existingCached.Items, gameCached.Items)
                    ? new ContainerSnapshot
                    {
                        ContainerId = gameCached.ContainerId,
                        DisplayName = gameCached.DisplayName,
                        Type = gameCached.Type,
                        Capacity = gameCached.Capacity,
                        IsAvailable = gameCached.IsAvailable,
                        Access = gameCached.Access,
                        Capabilities = gameCached.Capabilities,
                        RetainerId = gameCached.RetainerId,
                        RetainerOrder = gameCached.RetainerOrder ?? existingCached.RetainerOrder,
                        IsPaidRetainer = gameCached.IsPaidRetainer,
                        CapturedAtUtc = nowUtc,
                        IsLiveCapture = false,
                        Items = existingCached.Items,
                    }
                    : gameCached;

                _repository.SaveContainerSnapshot(charId, charName, homeWorld, toSave);
                cachedById[descriptor.ContainerId] = toSave;
                entries.Add(new ContainerStateEntry
                {
                    Snapshot = toSave,
                    Freshness = SnapshotFreshnessCalculator.ComputeFreshness(toSave, nowUtc, _freshnessSettings),
                });
                continue;
            }

            // CRITICAL INVARIANT: Never wipe cached items for closed, unloaded, or lapsed containers.
            _repository.UpdateContainerAvailability(charId, charName, homeWorld, descriptor);

            if (cachedById.TryGetValue(descriptor.ContainerId, out var cached))
            {
                var merged = new ContainerSnapshot
                {
                    ContainerId = descriptor.ContainerId,
                    DisplayName = descriptor.DisplayName,
                    Type = descriptor.Type,
                    Capacity = descriptor.Capacity,
                    IsAvailable = descriptor.IsAvailable,
                    Access = descriptor.Access,
                    Capabilities = descriptor.Capabilities,
                    RetainerId = descriptor.RetainerId,
                    RetainerOrder = descriptor.RetainerOrder ?? cached.RetainerOrder,
                    IsPaidRetainer = descriptor.IsPaidRetainer,
                    CapturedAtUtc = cached.CapturedAtUtc,
                    IsLiveCapture = false,
                    Items = cached.Items,
                };

                entries.Add(new ContainerStateEntry
                {
                    Snapshot = merged,
                    Freshness = SnapshotFreshnessCalculator.ComputeFreshness(merged, nowUtc, _freshnessSettings),
                });
            }
            else
            {
                var placeholder = new ContainerSnapshot
                {
                    ContainerId = descriptor.ContainerId,
                    DisplayName = descriptor.DisplayName,
                    Type = descriptor.Type,
                    Capacity = descriptor.Capacity,
                    IsAvailable = descriptor.IsAvailable,
                    Access = descriptor.Access,
                    Capabilities = descriptor.Capabilities,
                    RetainerId = descriptor.RetainerId,
                    RetainerOrder = descriptor.RetainerOrder,
                    IsPaidRetainer = descriptor.IsPaidRetainer,
                    CapturedAtUtc = null,
                    IsLiveCapture = false,
                    Items = [],
                };

                entries.Add(new ContainerStateEntry
                {
                    Snapshot = placeholder,
                    Freshness = SnapshotFreshness.Unknown,
                });
            }
        }

        // Preserve any previously persisted containers (e.g. historical retainers not returned by discovery)
        foreach (var leftover in cachedById.Values)
        {
            if (liveIds.Contains(leftover.ContainerId))
            {
                continue;
            }

            entries.Add(new ContainerStateEntry
            {
                Snapshot = leftover,
                Freshness = SnapshotFreshnessCalculator.ComputeFreshness(leftover, nowUtc, _freshnessSettings),
            });
        }

        _log.Debug($"Scanned character {charName}@{homeWorld} ({charId}): {entries.Count} containers.");

        var result = new CharacterInventoryState
        {
            CharacterContentId = charId,
            CharacterName = charName,
            HomeWorld = homeWorld,
            DataCenter = dataCenter,
            EvaluatedAtUtc = nowUtc,
            Containers = ContainerOrdering.OrderContainerEntries(entries),
        };
        return AnonymizeRetainerNames ? RetainerNameAnonymizer.Apply(result) : result;
    }

    public CharacterInventoryState LoadFromCache(ulong characterContentId, string characterName, string homeWorld, string dataCenter, DateTimeOffset nowUtc)
    {
        if (characterContentId == 0)
        {
            return new CharacterInventoryState
            {
                CharacterContentId = 0,
                CharacterName = string.Empty,
                HomeWorld = string.Empty,
                DataCenter = string.Empty,
                EvaluatedAtUtc = nowUtc,
                Containers = [],
            };
        }

        var cached = _repository.LoadCharacterSnapshots(characterContentId);
        var entries = cached
            .Select(s => new ContainerStateEntry
            {
                Snapshot = s,
                Freshness = SnapshotFreshnessCalculator.ComputeFreshness(s, nowUtc, _freshnessSettings),
            })
            .ToList();

        var result = new CharacterInventoryState
        {
            CharacterContentId = characterContentId,
            CharacterName = characterName,
            HomeWorld = homeWorld,
            DataCenter = dataCenter,
            EvaluatedAtUtc = nowUtc,
            Containers = ContainerOrdering.OrderContainerEntries(entries),
        };
        return AnonymizeRetainerNames ? RetainerNameAnonymizer.Apply(result) : result;
    }

    private static bool HasSameItemSummary(IReadOnlyList<ItemStack> a, IReadOnlyList<ItemStack> b)
    {
        if (a.Count != b.Count)
        {
            return false;
        }

        var mapA = a.GroupBy(i => (i.ItemId, i.IsHq))
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));
        var mapB = b.GroupBy(i => (i.ItemId, i.IsHq))
            .ToDictionary(g => g.Key, g => g.Sum(x => x.Quantity));

        return mapA.Count == mapB.Count && mapA.All(kvp => mapB.TryGetValue(kvp.Key, out var qty) && qty == kvp.Value);
    }
}
