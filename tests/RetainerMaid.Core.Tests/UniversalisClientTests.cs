using System.Net;
using System.Text;
using RetainerMaid.Core.MarketData;
using Xunit;

namespace RetainerMaid.Core.Tests;

public sealed class UniversalisClientTests
{
    [Fact]
    public async Task FetchPricesAsync_ParsesSingleAndMultiResponses_AndTreatsZeroPricesAsMissing()
    {
        var handler = new StubHttpMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsolutePath;
            if (url.EndsWith("/5333", StringComparison.Ordinal))
            {
                return JsonResponse("""
                    {
                      "itemID": 5333,
                      "minPriceNQ": 420,
                      "minPriceHQ": 0,
                      "currentAveragePrice": 512.5,
                      "regularSaleVelocity": 18.4,
                      "lastUploadTime": 1766016000000
                    }
                    """);
            }

            return JsonResponse("""
                {
                  "items": {
                    "100": {
                      "minPriceNQ": 0,
                      "minPriceHQ": 0,
                      "currentAveragePrice": 0,
                      "regularSaleVelocity": 0
                    },
                    "200": {
                      "minPriceNQ": 1200,
                      "minPriceHQ": 2500,
                      "currentAveragePrice": 1500.0,
                      "regularSaleVelocity": 5.0
                    }
                  }
                }
                """);
        });

        using var http = new HttpClient(handler);
        var client = new UniversalisClient(
            http,
            new MarketDataSettings { MaxRequestsPerSecond = 1000 },
            delayAsync: (_, _) => Task.CompletedTask);

        var now = DateTimeOffset.UtcNow;
        var single = await client.FetchPricesAsync("Gilgamesh", MarketScope.HomeWorld, [5333], now);
        Assert.True(single.TryGetValue(5333, out var s));
        Assert.Equal(420, s.MinPriceNq);
        Assert.Null(s.MinPriceHq);
        Assert.Equal(512.5, s.CurrentAveragePrice);
        Assert.Equal(18.4, s.RegularSaleVelocity);
        Assert.True(s.HasAnyPrice);

        var multi = await client.FetchPricesAsync("Gilgamesh", MarketScope.HomeWorld, [100, 200], now);
        Assert.False(multi[100].HasAnyPrice);
        Assert.Null(multi[100].MinPriceNq);
        Assert.Equal(1200, multi[200].MinPriceNq);
        Assert.Equal(2500, multi[200].MinPriceHq);
    }

    [Fact]
    public async Task FetchPricesAsync_Batches250IdsIntoChunksOf100()
    {
        var requestedPaths = new List<string>();
        var requestedQueries = new List<string>();
        var handler = new StubHttpMessageHandler(req =>
        {
            requestedPaths.Add(req.RequestUri!.AbsolutePath);
            requestedQueries.Add(req.RequestUri!.Query);
            return JsonResponse("""{"items":{}}""");
        });

        using var http = new HttpClient(handler);
        var client = new UniversalisClient(
            http,
            new MarketDataSettings { MaxBatchSize = 100, MaxRequestsPerSecond = 1000 },
            delayAsync: (_, _) => Task.CompletedTask);

        var ids = Enumerable.Range(1, 250).Select(i => (uint)i).ToList();
        await client.FetchPricesAsync("Aether", MarketScope.DataCenter, ids, DateTimeOffset.UtcNow);

        Assert.Equal(3, requestedPaths.Count);
        Assert.Equal(100, requestedPaths[0].Split(',').Length);
        Assert.Equal(100, requestedPaths[1].Split(',').Length);
        Assert.Equal(50, requestedPaths[2].Split(',').Length);
        Assert.All(requestedPaths, p => Assert.StartsWith("/api/v2/aggregated/", p, StringComparison.Ordinal));
        Assert.All(requestedQueries, q => Assert.Equal(string.Empty, q));
    }

    [Fact]
    public async Task FetchPricesAsync_RetriesOn429WithBackoff()
    {
        var attempts = 0;
        var delays = new List<TimeSpan>();
        var handler = new StubHttpMessageHandler(_ =>
        {
            attempts++;
            if (attempts < 3)
            {
                return new HttpResponseMessage(HttpStatusCode.TooManyRequests);
            }

            return JsonResponse("""{"itemID":77,"minPriceNQ":999,"regularSaleVelocity":1.0}""");
        });

        using var http = new HttpClient(handler);
        var client = new UniversalisClient(
            http,
            new MarketDataSettings { MaxRetryAttempts = 3, BaseRetryDelay = TimeSpan.FromMilliseconds(100), MaxRequestsPerSecond = 1000 },
            delayAsync: (d, _) =>
            {
                delays.Add(d);
                return Task.CompletedTask;
            });

        var result = await client.FetchPricesAsync("Cactuar", MarketScope.HomeWorld, [77], DateTimeOffset.UtcNow);

        Assert.Equal(3, attempts);
        Assert.Contains(TimeSpan.FromMilliseconds(100), delays);
        Assert.Contains(TimeSpan.FromMilliseconds(200), delays);
        Assert.Equal(999, result[77].MinPriceNq);
    }

    [Fact]
    public async Task FetchPricesAsync_ParsesAggregatedEndpointForWorldAndDataCenterScopes()
    {
        var requestedUris = new List<Uri>();
        var handler = new StubHttpMessageHandler(req =>
        {
            requestedUris.Add(req.RequestUri!);
            return JsonResponse("""
                {
                  "results": [
                    {
                      "itemId": 5333,
                      "nq": {
                        "minListing": { "world": { "price": 10 }, "dc": { "price": 1, "worldId": 54 } },
                        "averageSalePrice": { "world": { "price": 21.25 }, "dc": { "price": 21.95 } },
                        "dailySaleVelocity": { "world": { "quantity": 30.4 }, "dc": { "quantity": 126.7 } }
                      },
                      "hq": {
                        "minListing": { "world": { "price": 49 }, "dc": { "price": 2, "worldId": 63 } },
                        "averageSalePrice": { "world": { "price": 2.0 }, "dc": { "price": 18.5 } },
                        "dailySaleVelocity": { "world": { "quantity": 3.2 }, "dc": { "quantity": 53.3 } }
                      },
                      "worldUploadTimes": [
                        { "worldId": 79, "timestamp": 1766016000000 }
                      ]
                    },
                    {
                      "itemId": 5112,
                      "nq": {
                        "minListing": {},
                        "averageSalePrice": {},
                        "dailySaleVelocity": {}
                      },
                      "hq": {
                        "minListing": {},
                        "averageSalePrice": {},
                        "dailySaleVelocity": {}
                      },
                      "worldUploadTimes": []
                    }
                  ],
                  "failedItems": []
                }
                """);
        });

        using var http = new HttpClient(handler);
        var client = new UniversalisClient(
            http,
            new MarketDataSettings { MaxRequestsPerSecond = 1000 },
            delayAsync: (_, _) => Task.CompletedTask);

        var now = DateTimeOffset.UtcNow;
        var world = await client.FetchPricesAsync("Cactuar", MarketScope.HomeWorld, [5333, 5112], now);
        var dc = await client.FetchPricesAsync("Aether", MarketScope.DataCenter, [5333, 5112], now);

        Assert.Equal(2, requestedUris.Count);
        Assert.Equal("/api/v2/aggregated/Cactuar/5333,5112", requestedUris[0].AbsolutePath);
        Assert.Equal("/api/v2/aggregated/Aether/5333,5112", requestedUris[1].AbsolutePath);
        Assert.Equal(string.Empty, requestedUris[0].Query);

        Assert.Equal(10, world[5333].MinPriceNq);
        Assert.Equal(49, world[5333].MinPriceHq);
        Assert.Equal(21.25, world[5333].CurrentAveragePrice);
        Assert.Equal(30.4, world[5333].NqSaleVelocity);
        Assert.Equal(3.2, world[5333].HqSaleVelocity);
        Assert.Equal(33.6, world[5333].EffectiveVelocity, precision: 5);
        Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(1766016000000), world[5333].LastUploadTimeUtc);

        Assert.False(world[5112].HasAnyPrice);
        Assert.Null(world[5112].RegularSaleVelocity);
        Assert.Equal(0.0, world[5112].EffectiveVelocity);

        Assert.Equal(1, dc[5333].MinPriceNq);
        Assert.Equal(2, dc[5333].MinPriceHq);
        Assert.Equal(21.95, dc[5333].CurrentAveragePrice);
        Assert.Equal(180.0, dc[5333].EffectiveVelocity, precision: 5);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
