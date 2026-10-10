namespace SchemaStoreMcpServer.Services;

using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Caching.Memory;
using SchemaStoreMcpServer.Models;

/// <summary>
/// Singleton service that maintains an in-memory copy of the SchemaStore.org catalog.
/// Thread-safe: catalog reference is swapped atomically on refresh.
/// </summary>
public sealed class SchemaCatalogService : ISchemaCatalogService, IDisposable
{
    private static readonly Uri CatalogUri = new("https://www.schemastore.org/api/json/catalog.json");
    private const long SchemaCacheSizeLimit = 8 * 1024 * 1024;
    private const long MaxCachedSchemaSize = 1024 * 1024;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly ILogger<SchemaCatalogService> _logger;
    private readonly MemoryCache _schemaCache = new(new MemoryCacheOptions { SizeLimit = SchemaCacheSizeLimit });
    // Fixed stripes coalesce same-URL misses without retaining a lock for every URL.
    private readonly SemaphoreSlim[] _downloadLocks = Enumerable.Range(0, 16).Select(_ => new SemaphoreSlim(1, 1)).ToArray();
    private readonly SemaphoreSlim _refreshLock = new(1, 1);
    private volatile IReadOnlyList<SchemaCatalogEntry> _schemas = [];
    private EntityTagHeaderValue? _catalogETag;
    private DateTimeOffset? _catalogLastModified;

    public SchemaCatalogService(IHttpClientFactory httpClientFactory, ILogger<SchemaCatalogService> logger)
    {
        _httpClientFactory = httpClientFactory;
        _logger = logger;
    }

    /// <inheritdoc />
    public int Count => _schemas.Count;

    /// <inheritdoc />
    public async Task RefreshAsync(CancellationToken cancellationToken = default)
    {
        await _refreshLock.WaitAsync(cancellationToken);
        try
        {
            using var client = _httpClientFactory.CreateClient("SchemaStore");
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(client.Timeout);
            using var request = new HttpRequestMessage(HttpMethod.Get, CatalogUri);
            if (_catalogETag is not null)
                request.Headers.IfNoneMatch.Add(_catalogETag);
            if (_catalogLastModified is not null)
                request.Headers.IfModifiedSince = _catalogLastModified;

            using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                _logger.LogInformation("Schema catalog is unchanged: {Count} schemas retained", Count);
                return;
            }
            response.EnsureSuccessStatusCode();

            await using var stream = await response.Content.ReadAsStreamAsync(timeout.Token);
            var catalog = await JsonSerializer.DeserializeAsync<SchemaCatalog>(stream, cancellationToken: timeout.Token);

            if (catalog?.Schemas is { Length: > 0 } schemas)
            {
                _schemas = schemas;
                _catalogETag = response.Headers.ETag;
                _catalogLastModified = response.Content.Headers.LastModified;
                _logger.LogInformation("Schema catalog refreshed: {Count} schemas loaded", schemas.Length);
            }
            else
            {
                _logger.LogWarning("Schema catalog response contained no schemas");
            }
        }
        catch (HttpRequestException ex)
        {
            _logger.LogError(ex, "Failed to refresh schema catalog");
        }
        catch (IOException ex)
        {
            _logger.LogError(ex, "Failed to read schema catalog response");
        }
        catch (JsonException ex)
        {
            _logger.LogError(ex, "Failed to deserialize schema catalog");
        }
        catch (OperationCanceledException ex) when (!cancellationToken.IsCancellationRequested)
        {
            _logger.LogError(ex, "Schema catalog refresh timed out");
        }
        finally
        {
            _refreshLock.Release();
        }
    }

    /// <inheritdoc />
    public IReadOnlyList<SchemaCatalogEntry> Search(string query)
    {
        if (string.IsNullOrWhiteSpace(query))
            return [];

        var terms = query.Split(' ', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var schemas = _schemas;

        var matches = new List<(int Index, int Score)>();
        for (var i = 0; i < schemas.Count; i++)
        {
            var score = CalculateScore(schemas[i], terms);
            if (score > 0)
                matches.Add((i, score));
        }

        matches.Sort(static (a, b) =>
        {
            var scoreOrder = b.Score.CompareTo(a.Score);
            return scoreOrder != 0 ? scoreOrder : a.Index.CompareTo(b.Index);
        });

        var results = new SchemaCatalogEntry[matches.Count];
        for (var i = 0; i < matches.Count; i++)
            results[i] = schemas[matches[i].Index];
        return results;
    }

    /// <inheritdoc />
    public SchemaCatalogEntry? FindByName(string nameOrPartial)
    {
        if (string.IsNullOrWhiteSpace(nameOrPartial))
            return null;

        var schemas = _schemas;

        // Exact match first (case-insensitive)
        var exact = schemas.FirstOrDefault(s =>
            s.Name.Equals(nameOrPartial, StringComparison.OrdinalIgnoreCase));
        if (exact is not null)
            return exact;

        // Partial match (case-insensitive contains)
        return schemas.FirstOrDefault(s =>
            s.Name.Contains(nameOrPartial, StringComparison.OrdinalIgnoreCase));
    }

    /// <inheritdoc />
    public IReadOnlyList<SchemaCatalogEntry> List(int limit, int offset)
    {
        var schemas = _schemas;
        return schemas.Skip(offset).Take(limit).ToList();
    }

    /// <inheritdoc />
    public async Task<string> GetSchemaContentAsync(string url, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_schemaCache.TryGetValue(url, out string? cached) && cached is not null)
            return cached;

        var downloadLock = _downloadLocks[(uint)StringComparer.Ordinal.GetHashCode(url) % (uint)_downloadLocks.Length];
        await downloadLock.WaitAsync(cancellationToken);
        try
        {
            if (_schemaCache.TryGetValue(url, out cached) && cached is not null)
                return cached;

            using var client = _httpClientFactory.CreateClient("SchemaStore");
            var content = await client.GetStringAsync(url, cancellationToken);
            // Account for UTF-16 text, the key, and approximate per-entry overhead.
            var size = ((long)content.Length + url.Length) * sizeof(char) + 128;
            if (size <= MaxCachedSchemaSize)
            {
                _schemaCache.Set(url, content, new MemoryCacheEntryOptions
                {
                    Size = size,
                    AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(15)
                });
            }
            return content;
        }
        finally
        {
            downloadLock.Release();
        }
    }

    public void Dispose()
    {
        _schemaCache.Dispose();
        _refreshLock.Dispose();
        foreach (var downloadLock in _downloadLocks)
            downloadLock.Dispose();
    }

    private static int CalculateScore(SchemaCatalogEntry entry, string[] terms)
    {
        var score = 0;
        foreach (var term in terms)
        {
            if (entry.Name.Contains(term, StringComparison.OrdinalIgnoreCase))
                score += 10;
            if (entry.Description?.Contains(term, StringComparison.OrdinalIgnoreCase) == true)
                score += 5;
            if (entry.FileMatch is { } patterns)
            {
                foreach (var pattern in patterns)
                {
                    if (pattern.Contains(term, StringComparison.OrdinalIgnoreCase))
                    {
                        score += 3;
                        break;
                    }
                }
            }
        }
        return score;
    }
}
