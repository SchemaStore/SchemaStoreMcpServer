using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using SchemaStoreMcpServer.Models;
using SchemaStoreMcpServer.Services;
using SchemaStoreMcpServer.Tools;

await SearchAndPaginationAsync();
await ConditionalRefreshAsync();
await StreamTimeoutAsync();
await ConcurrentCacheMissesAsync();
await FailedDownloadsAreNotCachedAsync();
await CancellationReleasesLocksAsync();
await CacheSizeIsBoundedAsync();
Console.WriteLine("All 7 regression checks passed.");

static async Task SearchAndPaginationAsync()
{
    var entries = Enumerable.Range(0, 2000).Select(i => new SchemaCatalogEntry
    {
        Name = i % 3 == 0 ? $"Docker {i}" : $"Config {i}",
        Description = i % 5 == 0 ? null : "Docker configuration file",
        FileMatch = i % 7 == 0 ? null : ["*.config", "docker*.json", "docker-compose.*"],
        Url = $"https://example.test/{i}.json"
    }).ToArray();
    using var handler = new StubHandler((_, _) => Task.FromResult(CatalogResponse(entries)));
    using var service = CreateService(handler);
    await service.RefreshAsync();
    foreach (var query in new[] { "docker", "config", "DOCKER config", " docker  docker ", "missing", "", "  ", "\t" })
        Check(service.Search(query).Select(entry => entry.Url).SequenceEqual(BaselineSearch(entries, query).Select(entry => entry.Url)), $"Search ranking changed for '{query}'");

    Check(service.FindByName("docker 0")?.Url == entries[0].Url, "Case-insensitive exact lookup");
    Check(service.FindByName("Docker")?.Url == entries[0].Url, "Partial lookup");
    Check(service.List(10, 1995).Select(entry => entry.Url).SequenceEqual(entries.Skip(1995).Select(entry => entry.Url)), "Final page");
    Check(service.List(10, 2000).Count == 0, "Offset past catalog");
    var page = SchemaTools.ListSchemas(500, -10, service);
    Check(page.Limit == 200 && page.Offset == 0 && page.TotalCount == 2000 && page.Schemas.Count == 200, "Tool pagination shape and clamping");

    Func<IReadOnlyList<SchemaCatalogEntry>> baseline = () => BaselineSearch(entries, "docker config");
    Func<IReadOnlyList<SchemaCatalogEntry>> optimized = () => service.Search("docker config");
    for (var i = 0; i < 20; i++)
    {
        baseline();
        optimized();
    }
    var before = Allocations(baseline);
    var after = Allocations(optimized);
    Check(after < before * 0.7, "Search must reduce allocated bytes by at least 30% on the regression fixture");
    Console.WriteLine($"PASS search/pagination: {before:N0} -> {after:N0} bytes/search ({1 - (double)after / before:P1} reduction; synthetic 2,000-entry catalog)");
}

static async Task ConditionalRefreshAsync()
{
    var entries = new[] { new SchemaCatalogEntry { Name = "test", Url = "https://example.test/schema" } };
    var modified = new DateTimeOffset(2026, 10, 1, 0, 0, 0, TimeSpan.Zero);
    var calls = 0;
    var content = new StreamingContent(JsonSerializer.Serialize(new { schemas = entries }));
    using var handler = new StubHandler((request, _) =>
    {
        calls++;
        if (calls == 1)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = content };
            response.Headers.ETag = new EntityTagHeaderValue("\"v1\"");
            response.Content.Headers.LastModified = modified;
            return Task.FromResult(response);
        }
        Check(request.Headers.IfNoneMatch.Single().Tag == "\"v1\"", "ETag conditional request");
        Check(request.Headers.IfModifiedSince == modified, "Last-Modified conditional request");
        return Task.FromResult(calls switch
        {
            2 => new HttpResponseMessage(HttpStatusCode.NotModified),
            3 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("invalid json") },
            5 => new HttpResponseMessage(HttpStatusCode.OK) { Content = new FailedStreamingContent() },
            _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable)
        });
    });
    using var service = CreateService(handler);
    await service.RefreshAsync();
    Check(!content.WasBuffered, "Catalog must be deserialized without full HTTP body buffering");
    for (var i = 0; i < 4; i++)
    {
        await service.RefreshAsync();
        Check(service.Count == 1 && service.FindByName("test") is not null, "304 or failed refresh must retain the previous catalog");
    }
    Console.WriteLine("PASS streamed conditional refresh and last-good catalog retention");
}

static async Task StreamTimeoutAsync()
{
    using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
    {
        Content = new DelayedStreamingContent()
    }));
    using var service = new SchemaCatalogService(new StubClientFactory(handler, TimeSpan.FromMilliseconds(100)), NullLogger<SchemaCatalogService>.Instance);
    await service.RefreshAsync().WaitAsync(TimeSpan.FromSeconds(5));
    Check(service.Count == 0, "Streaming timeout must not replace catalog data");
    Console.WriteLine("PASS timeout covers catalog body reading after response headers");
}

static async Task ConcurrentCacheMissesAsync()
{
    var calls = 0;
    using var handler = new StubHandler(async (_, token) =>
    {
        Interlocked.Increment(ref calls);
        await Task.Delay(30, token);
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"type\":\"object\"}") };
    });
    using var service = CreateService(handler);
    var results = await Task.WhenAll(Enumerable.Range(0, 50).Select(_ => service.GetSchemaContentAsync("https://example.test/schema")));
    Check(calls == 1 && results.All(value => value == results[0]), "Concurrent same-URL misses must result in one upstream request");
    Check(await service.GetSchemaContentAsync("https://example.test/schema") == results[0] && calls == 1, "Warm cache hit");
    await service.GetSchemaContentAsync("https://example.test/Schema");
    Check(calls == 2, "URL paths must remain case-sensitive");
    using var canceled = new CancellationTokenSource();
    canceled.Cancel();
    await ExpectCancellationAsync(() => service.GetSchemaContentAsync("https://example.test/schema", canceled.Token));
    Console.WriteLine("PASS schema cache: 50 concurrent requests -> 1 download; cache hits and URL casing preserved");
}

static async Task FailedDownloadsAreNotCachedAsync()
{
    var calls = 0;
    using var handler = new StubHandler((_, _) => Task.FromResult(new HttpResponseMessage(
        ++calls == 1 ? HttpStatusCode.ServiceUnavailable : HttpStatusCode.OK) { Content = new StringContent("schema") }));
    using var service = CreateService(handler);
    try
    {
        await service.GetSchemaContentAsync("https://example.test/schema");
        throw new InvalidOperationException("Failed download did not surface an error");
    }
    catch (HttpRequestException)
    {
    }
    Check(await service.GetSchemaContentAsync("https://example.test/schema") == "schema" && calls == 2, "Retry after failed download");
    Console.WriteLine("PASS errors propagate and failed downloads are not cached");
}

static async Task CancellationReleasesLocksAsync()
{
    var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
    var calls = 0;
    using var handler = new StubHandler(async (_, token) =>
    {
        if (Interlocked.Increment(ref calls) == 1)
        {
            started.SetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("schema") };
    });
    using var service = CreateService(handler);
    using var canceled = new CancellationTokenSource();
    var pending = service.GetSchemaContentAsync("https://example.test/schema", canceled.Token);
    await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
    using var waitingCancellation = new CancellationTokenSource();
    var waiting = service.GetSchemaContentAsync("https://example.test/schema", waitingCancellation.Token);
    waitingCancellation.Cancel();
    await ExpectCancellationAsync(() => waiting);
    canceled.Cancel();
    await ExpectCancellationAsync(() => pending);
    Check(await service.GetSchemaContentAsync("https://example.test/schema").WaitAsync(TimeSpan.FromSeconds(5)) == "schema", "Canceled download must release its lock");
    await ExpectCancellationAsync(() => service.RefreshAsync(canceled.Token));
    Console.WriteLine("PASS waiting/active download cancellation and catalog shutdown cancellation");
}

static async Task CacheSizeIsBoundedAsync()
{
    var calls = 0;
    using var handler = new StubHandler((request, _) =>
    {
        calls++;
        var length = request.RequestUri!.AbsolutePath == "/large" ? 600_000 : 450_000;
        return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(new string('x', length)) });
    });
    using var service = CreateService(handler);
    for (var i = 0; i < 2; i++)
        Check((await service.GetSchemaContentAsync("https://example.test/large")).Length == 600_000, "Large schema still returned intact");
    Check(calls == 2, "Schemas larger than 1 MiB accounted size must bypass the cache");
    for (var pass = 0; pass < 2; pass++)
        for (var i = 0; i < 32; i++)
            await service.GetSchemaContentAsync($"https://example.test/{i}");
    Check(calls > 34, "8 MiB cache must not retain all 32 roughly 900 KB entries");
    Console.WriteLine("PASS cache budget and oversized-schema bypass");
}

static SchemaCatalogService CreateService(StubHandler handler) => new(new StubClientFactory(handler), NullLogger<SchemaCatalogService>.Instance);

static void Check(bool condition, string message)
{
    if (!condition)
        throw new InvalidOperationException(message);
}

static async Task ExpectCancellationAsync(Func<Task> action)
{
    try
    {
        await action();
        throw new InvalidOperationException("Expected cancellation");
    }
    catch (OperationCanceledException)
    {
    }
}

static HttpResponseMessage CatalogResponse(SchemaCatalogEntry[] entries) => new(HttpStatusCode.OK)
{
    Content = new StringContent(JsonSerializer.Serialize(new { schemas = entries }))
};

static long Allocations(Func<IReadOnlyList<SchemaCatalogEntry>> search)
{
    var start = GC.GetAllocatedBytesForCurrentThread();
    for (var i = 0; i < 50; i++)
        GC.KeepAlive(search());
    return (GC.GetAllocatedBytesForCurrentThread() - start) / 50;
}

static IReadOnlyList<SchemaCatalogEntry> BaselineSearch(SchemaCatalogEntry[] entries, string query)
{
    if (string.IsNullOrWhiteSpace(query))
        return [];
    var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    return entries.Select(entry => new { Entry = entry, Score = BaselineScore(entry, terms) })
        .Where(match => match.Score > 0).OrderByDescending(match => match.Score).Select(match => match.Entry).ToList();
}

static int BaselineScore(SchemaCatalogEntry entry, string[] terms)
{
    var score = 0;
    foreach (var term in terms)
    {
        if (entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
            score += 10;
        if (entry.Description?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
            score += 5;
        if (entry.FileMatch?.Any(pattern => pattern.Contains(term, StringComparison.OrdinalIgnoreCase)) == true)
            score += 3;
    }
    return score;
}

sealed class StubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
}

sealed class StubClientFactory(StubHandler handler, TimeSpan? timeout = null) : IHttpClientFactory
{
    public HttpClient CreateClient(string name) => new(handler, disposeHandler: false) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };
}

sealed class StreamingContent(string json) : HttpContent
{
    public bool WasBuffered { get; private set; }

    protected override async Task SerializeToStreamAsync(Stream stream, TransportContext? context)
    {
        WasBuffered = true;
        await stream.WriteAsync(Encoding.UTF8.GetBytes(json));
    }

    protected override Task<Stream> CreateContentReadStreamAsync() => Task.FromResult<Stream>(new MemoryStream(Encoding.UTF8.GetBytes(json)));

    protected override bool TryComputeLength(out long length)
    {
        length = Encoding.UTF8.GetByteCount(json);
        return true;
    }
}

sealed class FailedStreamingContent : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new IOException("Simulated upstream disconnect");

    protected override Task<Stream> CreateContentReadStreamAsync() => throw new IOException("Simulated upstream disconnect");

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}

sealed class DelayedStreamingContent : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, TransportContext? context) => throw new InvalidOperationException("Unexpected buffering");

    protected override async Task<Stream> CreateContentReadStreamAsync(CancellationToken cancellationToken)
    {
        await Task.Delay(Timeout.InfiniteTimeSpan, cancellationToken);
        throw new InvalidOperationException("Expected cancellation");
    }

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
