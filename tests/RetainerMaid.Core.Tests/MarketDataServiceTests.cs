using RetainerMaid.Core.MarketData;
using RetainerMaid.Core.Metadata;
using RetainerMaid.Core.Persistence;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class MarketDataServiceTests : IDisposable
{
    private readonly string _dbPath;
    private readonly SqliteSnapshotRepository _repository;

    public MarketDataServiceTests()
    {
        _dbPath = Path.Combine(Path.GetTempPath(), $"retainer-maid-mkt-{Guid.NewGuid():N}.db");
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
    public async Task RefreshPricesAsync_SkipsUntradable_FallsBackToDataCenter_AndLeavesUnknownAsMissing()
    {
        var now = new DateTimeOffset(2026, 12, 18, 12, 0, 0, TimeSpan.Zero);
        var metadata = new FakeMetadataService(new Dictionary<uint, ItemMetadata>
        {
            [1] = new() { ItemId = 1, Name = "Untradable Token", IsUntradable = true },
            [2] = new() { ItemId = 2, Name = "World Item", IsUntradable = false },
            [3] = new() { ItemId = 3, Name = "DC Fallback Item", IsUntradable = false },
            [4] = new() { ItemId = 4, Name = "Unlisted Item", IsUntradable = false },
        });

        var client = new FakeUniversalisClient
        {
            WorldPrices =
            {
                [2] = new MarketPriceRecord
                {
                    ItemId = 2,
                    Scope = MarketScope.HomeWorld,
                    ScopeName = "Gilgamesh",
                    MinPriceNq = 850,
                    RegularSaleVelocity = 12.0,
                    FetchedAtUtc = now,
                },
            },
            DcPrices =
            {
                [3] = new MarketPriceRecord
                {
                    ItemId = 3,
                    Scope = MarketScope.DataCenter,
                    ScopeName = "Aether",
                    MinPriceNq = 1500,
                    RegularSaleVelocity = 2.0,
                    FetchedAtUtc = now,
                },
            },
        };

        var service = new MarketDataService(client, _repository, new MarketDataSettings());
        var results = await service.RefreshPricesAsync([1, 2, 3, 4], metadata, "Gilgamesh", "Aether", now);

        Assert.DoesNotContain(1u, client.RequestedWorldIds);
        Assert.Equal(MarketDataReliability.NonTradable, results[1].Reliability);

        Assert.Equal(MarketDataReliability.Fresh, results[2].Reliability);
        Assert.Equal(MarketScope.HomeWorld, results[2].Scope);
        Assert.Equal(850, results[2].Record?.MinPriceNq);

        Assert.Equal(MarketDataReliability.Cached, results[3].Reliability);
        Assert.Equal(MarketScope.DataCenter, results[3].Scope);
        Assert.Equal(1500, results[3].Record?.MinPriceNq);

        Assert.Equal(MarketDataReliability.Missing, results[4].Reliability);
        Assert.Null(results[4].Record);
    }

    [Fact]
    public void EvaluatePrice_DefaultCacheTtl_Is30Minutes()
    {
        var fetchedAt = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        _repository.UpsertMarketPrices([
            new MarketPriceRecord
            {
                ItemId = 10,
                Scope = MarketScope.HomeWorld,
                ScopeName = "Cactuar",
                MinPriceNq = 500,
                RegularSaleVelocity = 15.0,
                FetchedAtUtc = fetchedAt,
            },
            new MarketPriceRecord
            {
                ItemId = 11,
                Scope = MarketScope.HomeWorld,
                ScopeName = "Cactuar",
                MinPriceNq = 500,
                RegularSaleVelocity = 1.0,
                FetchedAtUtc = fetchedAt,
            },
        ]);

        var service = new MarketDataService(new FakeUniversalisClient(), _repository, new MarketDataSettings());

        var at29MinFast = service.EvaluatePrice(10, new ItemMetadata { ItemId = 10, Name = "Fast" }, "Cactuar", "Aether", fetchedAt.AddMinutes(29));
        var at29MinSlow = service.EvaluatePrice(11, new ItemMetadata { ItemId = 11, Name = "Slow" }, "Cactuar", "Aether", fetchedAt.AddMinutes(29));
        Assert.Equal(MarketDataReliability.Fresh, at29MinFast.Reliability);
        Assert.Equal(MarketDataReliability.Fresh, at29MinSlow.Reliability);

        var at31MinFast = service.EvaluatePrice(10, new ItemMetadata { ItemId = 10, Name = "Fast" }, "Cactuar", "Aether", fetchedAt.AddMinutes(31));
        var at31MinSlow = service.EvaluatePrice(11, new ItemMetadata { ItemId = 11, Name = "Slow" }, "Cactuar", "Aether", fetchedAt.AddMinutes(31));
        Assert.Equal(MarketDataReliability.Stale, at31MinFast.Reliability);
        Assert.Equal(MarketDataReliability.Stale, at31MinSlow.Reliability);
    }

    [Fact]
    public void EvaluatePrice_UsesVelocityAwareCacheTtl()
    {
        var fetchedAt = new DateTimeOffset(2026, 12, 18, 0, 0, 0, TimeSpan.Zero);
        _repository.UpsertMarketPrices([
            new MarketPriceRecord
            {
                ItemId = 10,
                Scope = MarketScope.HomeWorld,
                ScopeName = "Cactuar",
                MinPriceNq = 500,
                RegularSaleVelocity = 15.0, // High velocity -> 6h TTL
                FetchedAtUtc = fetchedAt,
            },
            new MarketPriceRecord
            {
                ItemId = 11,
                Scope = MarketScope.HomeWorld,
                ScopeName = "Cactuar",
                MinPriceNq = 500,
                RegularSaleVelocity = 1.0, // Low velocity -> 24h TTL
                FetchedAtUtc = fetchedAt,
            },
        ]);

        var settings = new MarketDataSettings
        {
            HighVelocityCacheTtl = TimeSpan.FromHours(6),
            LowVelocityCacheTtl = TimeSpan.FromHours(24),
        };
        var service = new MarketDataService(new FakeUniversalisClient(), _repository, settings);
        var checkAt8Hours = fetchedAt.AddHours(8);

        var highVel = service.EvaluatePrice(10, new ItemMetadata { ItemId = 10, Name = "Fast" }, "Cactuar", "Aether", checkAt8Hours);
        var lowVel = service.EvaluatePrice(11, new ItemMetadata { ItemId = 11, Name = "Slow" }, "Cactuar", "Aether", checkAt8Hours);

        Assert.Equal(MarketDataReliability.Stale, highVel.Reliability);
        Assert.Equal(MarketDataReliability.Fresh, lowVel.Reliability);
    }

    [Fact]
    public void Repository_RoundTrips3DayPurchaseAveragesAndLastPurchaseTimestamp()
    {
        var fetchedAt = new DateTimeOffset(2026, 12, 22, 12, 0, 0, TimeSpan.Zero);
        var lastPurchase = fetchedAt.AddHours(-18);

        _repository.UpsertMarketPrices([
            new MarketPriceRecord
            {
                ItemId = 9001,
                Scope = MarketScope.HomeWorld,
                ScopeName = "Cactuar",
                MinPriceNq = 999_999,
                MinPriceHq = 1_500_000,
                CurrentAveragePrice = 1200.5,
                AveragePurchasePrice3DaysNq = 1150.25,
                AveragePurchasePrice3DaysHq = 2400.75,
                AveragePurchasePrice3Days = 1400.0,
                LastPurchaseTimeUtc = lastPurchase,
                RegularSaleVelocity = 8.5,
                FetchedAtUtc = fetchedAt,
            },
        ]);

        var loaded = _repository.GetMarketPrice(MarketScope.HomeWorld, "Cactuar", 9001);
        Assert.NotNull(loaded);
        Assert.Equal(1150.25, loaded.AveragePurchasePrice3DaysNq);
        Assert.Equal(2400.75, loaded.AveragePurchasePrice3DaysHq);
        Assert.Equal(1400.0, loaded.AveragePurchasePrice3Days);
        Assert.Equal(lastPurchase, loaded.LastPurchaseTimeUtc);
        Assert.Equal(1150, loaded.GetEstimatedUnitPrice(preferHq: false));
        Assert.Equal(2401, loaded.GetEstimatedUnitPrice(preferHq: true));
        Assert.True(loaded.WasPurchasedWithin(TimeSpan.FromDays(7), fetchedAt));
    }

    private sealed class FakeMetadataService(Dictionary<uint, ItemMetadata> items) : IMetadataService
    {
        public ItemMetadata? GetItemMetadata(uint itemId) => items.GetValueOrDefault(itemId);
        public IReadOnlyDictionary<uint, ItemMetadata> GetItemMetadataBatch(IEnumerable<uint> itemIds)
            => itemIds.Distinct().Where(items.ContainsKey).ToDictionary(id => id, id => items[id]);
    }

    private sealed class FakeUniversalisClient : IUniversalisClient
    {
        public List<uint> RequestedWorldIds { get; } = [];
        public Dictionary<uint, MarketPriceRecord> WorldPrices { get; } = [];
        public Dictionary<uint, MarketPriceRecord> DcPrices { get; } = [];

        public Task<IReadOnlyDictionary<uint, MarketPriceRecord>> FetchPricesAsync(
            string worldOrDc,
            MarketScope scope,
            IReadOnlyCollection<uint> itemIds,
            DateTimeOffset nowUtc,
            CancellationToken cancellationToken = default)
        {
            if (scope == MarketScope.HomeWorld)
            {
                RequestedWorldIds.AddRange(itemIds);
                IReadOnlyDictionary<uint, MarketPriceRecord> res = itemIds
                    .Where(WorldPrices.ContainsKey)
                    .ToDictionary(id => id, id => WorldPrices[id]);
                return Task.FromResult(res);
            }

            IReadOnlyDictionary<uint, MarketPriceRecord> dcRes = itemIds
                .Where(DcPrices.ContainsKey)
                .ToDictionary(id => id, id => DcPrices[id]);
            return Task.FromResult(dcRes);
        }
    }
}
