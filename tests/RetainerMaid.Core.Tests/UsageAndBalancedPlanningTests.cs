using RetainerMaid.Core.Classification;
using RetainerMaid.Core.Configuration;
using RetainerMaid.Core.Disposition;
using RetainerMaid.Core.Intelligence;
using RetainerMaid.Core.Inventory;
using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Persistence;
using RetainerMaid.Core.Planning;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class UsageAndBalancedPlanningTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public UsageAndBalancedPlanningTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-ub-{Guid.NewGuid():N}.db");
        _repository = new SqliteSnapshotRepository(_dbPath);
        _repository.Initialize();
    }

    public void Dispose()
    {
        _repository.Dispose();
        foreach (var suffix in new[] { "", "-wal", "-shm" })
        {
            var path = _dbPath + suffix;
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public void UsageTracking_RecordsRollups_IgnoresPluginMovesAndDisabled_PrunesAndClears()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var settings = new UsageTrackingSettings { Enabled = true, RetentionDays = 30 };
        var svc = new UsageTrackingService(_repository, settings);

        // Plugin-automated move must be ignored
        svc.RecordEvents([new ItemUsageEvent
        {
            CharacterContentId = 100,
            ItemId = 999,
            EventType = UsageEventType.Withdrawn,
            Quantity = 5,
            ContainerId = "retainer:1",
            TimestampUtc = now,
        }], isPluginAutomatedMove: true);

        Assert.Equal(0.0, svc.GetUsageScore(100, 999, TimeSpan.FromDays(30), now));

        // Disabled tracking must ignore events
        settings.Enabled = false;
        svc.RecordEvents([new ItemUsageEvent
        {
            CharacterContentId = 100,
            ItemId = 998,
            EventType = UsageEventType.Consumed,
            Quantity = 2,
            ContainerId = "player:inventory",
            TimestampUtc = now,
        }]);
        Assert.Equal(0.0, svc.GetUsageScore(100, 998, TimeSpan.FromDays(30), now));

        // Re-enable and record 6 recent events + 1 old event (45 days ago)
        settings.Enabled = true;
        var events = new List<ItemUsageEvent>
        {
            new() { CharacterContentId = 100, ItemId = 50, EventType = UsageEventType.Consumed, Quantity = 1, ContainerId = "player:inventory", TimestampUtc = now.AddDays(-45) },
        };
        for (var i = 0; i < 6; i++)
        {
            events.Add(new ItemUsageEvent
            {
                CharacterContentId = 100,
                ItemId = 10,
                EventType = i % 2 == 0 ? UsageEventType.Consumed : UsageEventType.Withdrawn,
                Quantity = 2,
                ContainerId = "player:inventory",
                TimestampUtc = now.AddDays(-i),
            });
        }
        svc.RecordEvents(events);

        var profile = svc.GetUsageProfile(100, 10, TimeSpan.FromDays(30), now);
        Assert.True(profile.UsageScore >= 0.70);
        Assert.True(profile.Confidence >= 0.99f);
        Assert.True(profile.UsesPerWeek > 1.0);
        Assert.Equal(now, profile.LastUsedUtc);
        Assert.Equal(ItemUsageTier.Frequent, profile.Tier);

        // Prune older than 30 days -> removes item 50's 45-day-old event/rollup
        var pruned = svc.PruneOldData(100, now);
        Assert.True(pruned >= 2);
        Assert.Equal(0, svc.GetUsageProfile(100, 50, TimeSpan.FromDays(90), now).TotalEvents);

        // Clear removes everything for character 100
        svc.ClearAllData(100);
        Assert.Equal(0, svc.GetUsageProfile(100, 10, TimeSpan.FromDays(30), now).TotalEvents);
    }

    [Fact]
    public void UsageProfiles_DriveP1AndP9DispositionsWithEvidence_AndFallBackWhenThin()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Raid Potion", UiCategoryName = "Miscellany", StackSize = 999 },
            [2] = new() { ItemId = 2, Name = "Old Token", UiCategoryName = "Miscellany", StackSize = 999 },
            [3] = new() { ItemId = 3, Name = "Thin Data Item", UiCategoryName = "Miscellany", StackSize = 999 },
        });

        var state = new CharacterInventoryState
        {
            CharacterContentId = 200,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 20, now, [
                    MakeStack("retainer:1", "RetainerPage1", 0, 1, 10, now),
                    MakeStack("retainer:1", "RetainerPage1", 1, 2, 10, now),
                    MakeStack("retainer:1", "RetainerPage1", 2, 3, 10, now),
                ]),
            ],
        };

        var profiles = new Dictionary<uint, ItemUsageProfile>
        {
            [1] = new() { ItemId = 1, UsageScore = 0.85, Confidence = 0.90f, UsesPerWeek = 6.0, TotalEvents = 12, Tier = ItemUsageTier.Frequent, LastUsedUtc = now, EvidenceSummary = "Usage: 6.0/wk (12 events)." },
            [2] = new() { ItemId = 2, UsageScore = 0.0, Confidence = 0.75f, UsesPerWeek = 0.0, TotalEvents = 0, Tier = ItemUsageTier.Dormant, LastUsedUtc = now.AddDays(-60), EvidenceSummary = "Dormant: 0 usage events over 60d." },
            [3] = new() { ItemId = 3, UsageScore = 0.95, Confidence = 0.10f, UsesPerWeek = 1.0, TotalEvents = 1, Tier = ItemUsageTier.Occasional, LastUsedUtc = now, EvidenceSummary = "Thin usage history." },
        };

        var dispositionService = new DispositionService(new ClassificationService());
        var decisions = dispositionService.EvaluateInventory(
            state,
            metadata,
            new Dictionary<uint, MarketPriceEvaluation>(),
            ownership: null,
            new Dictionary<uint, UserItemOverride>(),
            new RuleSettings(),
            profiles);

        // Frequent item -> P1 KeepAccessible with usage evidence in Reason
        var d1 = decisions["retainer:1|RetainerPage1|0"];
        Assert.Equal(ItemDisposition.KeepAccessible, d1.Action);
        Assert.Contains("6.0/wk", d1.Reason);

        // Dormant item -> P9 MoveToPaidRetainer with dormancy evidence in Reason
        var d2 = decisions["retainer:1|RetainerPage1|1"];
        Assert.Equal(ItemDisposition.MoveToPaidRetainer, d2.Action);
        Assert.Contains("Dormant", d2.Reason);

        // Thin-data item (low confidence 0.10) -> does NOT trigger P1 KeepAccessible
        var d3 = decisions["retainer:1|RetainerPage1|2"];
        Assert.NotEqual(ItemDisposition.KeepAccessible, d3.Action);
    }

    [Fact]
    public void BalancedRetainer_RespectsMaxCategoryShare_ReservesSecondary_WarnsOnInfeasible_AndPinsOverride()
    {
        var now = DateTimeOffset.UtcNow;
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [101] = new() { ItemId = 101, Name = "Iron Ingot", UiCategoryName = "Metal", StackSize = 1 },
            [201] = new() { ItemId = 201, Name = "Oak Lumber", UiCategoryName = "Lumber", StackSize = 1 },
            [301] = new() { ItemId = 301, Name = "Pinned Ingot", UiCategoryName = "Metal", StackSize = 1 },
        });

        // 8 Metal stacks + 2 Lumber stacks in Player Inventory; Retainer 1 (cap 10, MaxCategoryShare 0.5 -> max 5 Metal, MinSecondaryShare 0.2 -> 2 reserved for Lumber), Retainer 2 (cap 10, MaxCategoryShare 1.0)
        var playerItems = new List<ItemStack>();
        for (var i = 0; i < 8; i++)
        {
            playerItems.Add(MakeStack("player:inventory", "Inventory1", i, 101, 1, now));
        }
        playerItems.Add(MakeStack("player:inventory", "Inventory1", 8, 201, 1, now));
        playerItems.Add(MakeStack("player:inventory", "Inventory1", 9, 201, 1, now));
        playerItems.Add(MakeStack("player:inventory", "Inventory1", 10, 301, 1, now));

        var state = new CharacterInventoryState
        {
            CharacterContentId = 300,
            CharacterName = "WoL",
            HomeWorld = "Gilgamesh",
            EvaluatedAtUtc = now,
            Containers =
            [
                MakeContainer("player:inventory", "Player Inventory", ContainerType.PlayerInventory, 20, now, playerItems),
                MakeContainer("retainer:1", "Retainer 1", ContainerType.Retainer, 10, now, []),
                MakeContainer("retainer:2", "Retainer 2", ContainerType.Retainer, 10, now, []),
            ],
        };

        var dispositions = playerItems.ToDictionary(
            s => $"player:inventory|Inventory1|{s.SlotIndex}",
            s => MakeDecision(s.ItemId, ItemDisposition.MoveToFreeRetainer),
            StringComparer.Ordinal);

        var overrides = new Dictionary<uint, UserItemOverride>
        {
            [301] = new() { ItemId = 301, PinnedContainerId = "retainer:1", UpdatedAtUtc = now },
        };

        var settings = new PlanningSettings
        {
            PlayerInventoryFreeSlotReserve = 5,
            DefaultMaxUtilization = 1.0,
            RetainerRoles =
            {
                ["retainer:1"] = new RetainerRoleConfig
                {
                    ContainerId = "retainer:1",
                    RoleName = "Metals + Lumber",
                    Tier = StorageTier.Tier1_FreeRetainer,
                    Priority = 10,
                    MaxUtilization = 1.0,
                    MaxCategoryShare = 0.50,
                    MinSecondaryShare = 0.20,
                    PreferredUiCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Metal" },
                    SecondaryCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Lumber" },
                },
                ["retainer:2"] = new RetainerRoleConfig
                {
                    ContainerId = "retainer:2",
                    RoleName = "Overflow",
                    Tier = StorageTier.Tier1_FreeRetainer,
                    Priority = 20,
                    MaxUtilization = 1.0,
                    MaxCategoryShare = 1.0,
                },
            },
        };

        var optimizer = new LayoutOptimizationService();
        var layout1 = optimizer.GenerateLayout(state, metadata, dispositions, overrides, settings, now);
        var layout2 = optimizer.GenerateLayout(state, metadata, dispositions, overrides, settings, now);

        // Determinism: two runs produce identical target assignments
        Assert.Equal(
            layout1.Placements.Select(p => p.TargetContainerId),
            layout2.Placements.Select(p => p.TargetContainerId));

        // Pin overrides cap: item 301 is placed in retainer:1
        Assert.Equal("retainer:1", layout1.Placements.First(p => p.OriginalStack.ItemId == 301).TargetContainerId);

        // Retainer 1 has at most 5 Metal items (1 pinned + 4 unpinned = 5 <= 50% of 10), and remaining 4 Metal spilled to retainer:2
        var r1Metals = layout1.Placements.Count(p => p.TargetContainerId == "retainer:1" && p.OriginalStack.ItemId is 101 or 301);
        var r2Metals = layout1.Placements.Count(p => p.TargetContainerId == "retainer:2" && p.OriginalStack.ItemId == 101);
        var r1Lumber = layout1.Placements.Count(p => p.TargetContainerId == "retainer:1" && p.OriginalStack.ItemId == 201);

        Assert.Equal(5, r1Metals);
        Assert.Equal(4, r2Metals);
        Assert.Equal(2, r1Lumber);

        // Infeasible cap test: tighten retainer:2 cap to 0.20 so 9 Metal items cannot satisfy both caps -> soft-cap warning emitted
        settings.RetainerRoles["retainer:2"].MaxCategoryShare = 0.20;
        var infeasibleLayout = optimizer.GenerateLayout(state, metadata, dispositions, overrides, settings, now);
        Assert.Contains(infeasibleLayout.Warnings, w => w.Contains("soft-cap fallback", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void RetainerRoles_PersistPerCharacterInSqlite_AndRoundTripInJsonBundle()
    {
        var now = DateTimeOffset.UtcNow;
        var roles = new Dictionary<string, RetainerRoleConfig>(StringComparer.Ordinal)
        {
            ["player:saddlebag"] = new()
            {
                ContainerId = "player:saddlebag",
                RoleName = "Combat & Food",
                Tier = StorageTier.Tier0_5_Saddlebag,
                Priority = 50,
                MaxCategoryShare = 0.65,
                MinSecondaryShare = 0.15,
                PreferredUiCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Medicine", "Meal" },
                SecondaryCategories = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Materia" },
            },
        };

        _repository.SaveRetainerRoles(401, roles, now);
        var loaded401 = _repository.LoadRetainerRoles(401);
        var loaded402 = _repository.LoadRetainerRoles(402);

        Assert.Single(loaded401);
        Assert.Empty(loaded402);
        Assert.Equal(0.65, loaded401["player:saddlebag"].MaxCategoryShare);
        Assert.Equal(0.15, loaded401["player:saddlebag"].MinSecondaryShare);
        Assert.Contains("Materia", loaded401["player:saddlebag"].SecondaryCategories);

        var planning = new PlanningSettings();
        planning.RetainerRoles["player:saddlebag"] = loaded401["player:saddlebag"];

        var templateSvc = new RetainerTemplateService();
        var json = templateSvc.ExportBundleJson(new RuleSettings(), planning, new Dictionary<uint, UserItemOverride>());
        var imported = templateSvc.ImportBundleJson(json);

        Assert.True(imported.Planning.RetainerRoles.ContainsKey("player:saddlebag"));
        Assert.Equal(0.65, imported.Planning.RetainerRoles["player:saddlebag"].MaxCategoryShare);
        Assert.Equal(0.15, imported.Planning.RetainerRoles["player:saddlebag"].MinSecondaryShare);
        Assert.Contains("Materia", imported.Planning.RetainerRoles["player:saddlebag"].SecondaryCategories);
    }

    private static ContainerStateEntry MakeContainer(string id, string name, ContainerType type, int capacity, DateTimeOffset now, List<ItemStack> items) => new()
    {
        Freshness = SnapshotFreshness.Fresh,
        Snapshot = new ContainerSnapshot
        {
            ContainerId = id,
            DisplayName = name,
            Type = type,
            Capacity = capacity,
            IsAvailable = true,
            Access = ContainerAccess.Live,
            Capabilities = ContainerCapabilities.ReadLive,
            CapturedAtUtc = now,
            IsLiveCapture = true,
            Items = items,
        },
    };

    private static ItemStack MakeStack(string containerId, string subKey, int slot, uint itemId, int qty, DateTimeOffset now) => new()
    {
        ContainerId = containerId,
        SubContainerKey = subKey,
        SlotIndex = slot,
        ItemId = itemId,
        Quantity = qty,
        CapturedAtUtc = now,
        IdentityKey = $"inst:{itemId}:0:{slot}",
    };

    private static DispositionDecision MakeDecision(uint itemId, ItemDisposition action) => new()
    {
        ItemId = itemId,
        IdentityKey = $"inst:{itemId}:0",
        Action = action,
        Reason = "Test",
        Confidence = 1.0f,
        Classification = new ClassificationResult { ItemId = itemId, IdentityKey = $"inst:{itemId}:0", Tags = new HashSet<string>(), Evaluations = [] },
    };

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }
}
