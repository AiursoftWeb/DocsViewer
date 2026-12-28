using System.Collections.Concurrent;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Aiursoft.DocsViewer.Services.BackgroundJobs;
using Aiursoft.WebTools;

namespace Aiursoft.DocsViewer.AgentExam;

public sealed record ExamEmbeddingOptions(
    string Endpoint,
    string Model,
    string? Credential = null,
    string? CacheFilePath = null,
    int MaxConcurrency = 4);

public sealed record ExamEmbeddingSyncStats(int TotalUniqueDocuments, int CacheHits, int Generated);

public sealed record ExamEmbeddingContext(
    ExamEmbeddingOptions Options,
    ExamEmbeddingStore Store,
    HttpClient? HttpClient = null);

/// <summary>
/// Manages content-hashed local embedding vectors for exam documents so ExamRunner can
/// match production vector search without re-embedding unchanged documents on every run.
/// </summary>
public sealed class ExamEmbeddingStore
{
    private static readonly JsonSerializerOptions CacheJsonOptions = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = false
    };

    private readonly ExamEmbeddingOptions options;
    private readonly ConcurrentDictionary<string, byte[]> entries = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim ioGate = new(1, 1);
    private bool cacheLoaded;

    public ExamEmbeddingStore(ExamEmbeddingOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (string.IsNullOrWhiteSpace(options.Endpoint) ||
            !Uri.TryCreate(options.Endpoint, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
            throw new ArgumentException("A valid HTTP(S) embedding endpoint is required.", nameof(options));
        if (string.IsNullOrWhiteSpace(options.Model))
            throw new ArgumentException("An embedding model name is required.", nameof(options));
        if (options.MaxConcurrency is < 1 or > 16)
            throw new ArgumentOutOfRangeException(nameof(options), "MaxConcurrency must be between 1 and 16.");

        this.options = options;
    }

    public ExamEmbeddingOptions Options => options;

    public int CachedEntryCount => entries.Count;

    public static string ComputeCacheKey(string model, string title, string content)
    {
        var text = GenerateEmbeddingsJob.BuildDocumentText(title, content);
        return ComputeCacheKeyFromDocumentText(model, text);
    }

    public byte[]? TryGetSerializedEmbedding(ExamDocument document)
    {
        ArgumentNullException.ThrowIfNull(document);
        var key = ComputeCacheKey(options.Model, document.Title, document.Content);
        return entries.GetValueOrDefault(key);
    }

    public async Task<ExamEmbeddingSyncStats> EnsureEmbeddingsAsync(
        IReadOnlyList<ExamDocument> documents,
        HttpClient? httpClient = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(documents);
        cancellationToken.ThrowIfCancellationRequested();

        await LoadCacheIfNeededAsync(cancellationToken);

        var uniqueTexts = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var document in documents)
        {
            var text = GenerateEmbeddingsJob.BuildDocumentText(document.Title, document.Content);
            var key = ComputeCacheKeyFromDocumentText(options.Model, text);
            uniqueTexts.TryAdd(key, text);
        }

        var missing = new List<KeyValuePair<string, string>>();
        foreach (var pair in uniqueTexts)
        {
            if (!entries.ContainsKey(pair.Key))
            {
                missing.Add(pair);
            }
        }

        var cacheHits = uniqueTexts.Count - missing.Count;
        if (missing.Count == 0)
        {
            return new ExamEmbeddingSyncStats(uniqueTexts.Count, cacheHits, 0);
        }

        var ownsClient = httpClient is null;
        var client = httpClient ?? new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
        var generated = 0;
        try
        {
            var baseUri = new Uri(options.Endpoint, UriKind.Absolute);
            var embedEndpoint = $"{baseUri.Scheme}://{baseUri.Authority}/api/embed?keep_alive=-1";
            using var semaphore = new SemaphoreSlim(options.MaxConcurrency, options.MaxConcurrency);

            var tasks = missing.Select(async item =>
            {
                await semaphore.WaitAsync(cancellationToken);
                try
                {
                    var vector = await EmbedDocumentTextAsync(client, embedEndpoint, item.Value, cancellationToken);
                    var serialized = EmbeddingHelper.Serialize(vector);
                    entries[item.Key] = serialized;
                    Interlocked.Increment(ref generated);
                }
                finally
                {
                    semaphore.Release();
                }
            }).ToArray();

            await Task.WhenAll(tasks);
        }
        finally
        {
            if (ownsClient)
            {
                client.Dispose();
            }
        }

        if (generated > 0 && !string.IsNullOrWhiteSpace(options.CacheFilePath))
        {
            await SaveCacheAsync(cancellationToken);
        }

        return new ExamEmbeddingSyncStats(uniqueTexts.Count, cacheHits, generated);
    }

    private async Task LoadCacheIfNeededAsync(CancellationToken cancellationToken)
    {
        if (cacheLoaded) return;
        await ioGate.WaitAsync(cancellationToken);
        try
        {
            if (cacheLoaded) return;
            cacheLoaded = true;
            if (string.IsNullOrWhiteSpace(options.CacheFilePath) || !File.Exists(options.CacheFilePath))
                return;

            try
            {
                var raw = await File.ReadAllTextAsync(options.CacheFilePath, cancellationToken);
                var payload = JsonSerializer.Deserialize<EmbeddingCacheFile>(raw, CacheJsonOptions);
                if (payload is not { SchemaVersion: "1.0", Entries: not null })
                    return;

                foreach (var (key, base64) in payload.Entries)
                {
                    if (string.IsNullOrWhiteSpace(key) || string.IsNullOrWhiteSpace(base64))
                        continue;
                    byte[] bytes;
                    try
                    {
                        bytes = Convert.FromBase64String(base64);
                    }
                    catch (FormatException)
                    {
                        continue;
                    }

                    if (EmbeddingHelper.Deserialize(bytes) is { Length: > 0 })
                    {
                        entries[key] = bytes;
                    }
                }
            }
            catch (Exception ex) when (ex is JsonException or IOException)
            {
                // Ignore a corrupt or unreadable cache file and rebuild cleanly.
            }
        }
        finally
        {
            ioGate.Release();
        }
    }

    private async Task SaveCacheAsync(CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(options.CacheFilePath)) return;
        await ioGate.WaitAsync(cancellationToken);
        try
        {
            var fullPath = Path.GetFullPath(options.CacheFilePath);
            var directory = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            var ordered = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var (key, value) in entries)
            {
                ordered[key] = Convert.ToBase64String(value);
            }

            var payload = new EmbeddingCacheFile("1.0", ordered);
            var tempPath = $"{fullPath}.{Guid.NewGuid():N}.tmp";
            try
            {
                await File.WriteAllTextAsync(tempPath, JsonSerializer.Serialize(payload, CacheJsonOptions), cancellationToken);
                File.Move(tempPath, fullPath, overwrite: true);
            }
            finally
            {
                if (File.Exists(tempPath))
                {
                    File.Delete(tempPath);
                }
            }
        }
        finally
        {
            ioGate.Release();
        }
    }

    private async Task<float[]> EmbedDocumentTextAsync(
        HttpClient client,
        string embedEndpoint,
        string text,
        CancellationToken cancellationToken)
    {
        var maxChars = GenerateEmbeddingsJob.MaxInputCharacters;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var input = GenerateEmbeddingsJob.TruncateForEmbedding(text, maxChars);
            var body = JsonSerializer.Serialize(new OllamaEmbedRequest(options.Model, input, false), CacheJsonOptions);

            using var request = new HttpRequestMessage(HttpMethod.Post, embedEndpoint);
            request.Content = new StringContent(body, Encoding.UTF8, "application/json");
            if (!string.IsNullOrWhiteSpace(options.Credential))
            {
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.Credential);
            }

            using var response = await client.SendAsync(request, cancellationToken);
            if (response.IsSuccessStatusCode)
            {
                var parsed = await response.Content.ReadFromJsonAsync<OllamaEmbedResponse>(CacheJsonOptions, cancellationToken);
                if (parsed?.Embeddings is not { Length: > 0 } || parsed.Embeddings[0].Length == 0)
                {
                    throw new InvalidOperationException("Embedding service returned an empty embedding vector.");
                }

                var vector = parsed.Embeddings[0];
                EmbeddingHelper.Normalize(vector);
                return vector;
            }

            var errorBody = await response.Content.ReadAsStringAsync(cancellationToken);
            if (maxChars > 512 && EmbeddingHelper.IsContextLengthError(response.StatusCode, errorBody))
            {
                maxChars /= 2;
                continue;
            }

            throw new HttpRequestException($"Embedding request failed with HTTP {(int)response.StatusCode}.");
        }
    }

    private static string ComputeCacheKeyFromDocumentText(string model, string documentText)
    {
        var raw = Encoding.UTF8.GetBytes($"{model.Trim()}\0{documentText}");
        return Convert.ToHexString(SHA256.HashData(raw)).ToLowerInvariant();
    }

    private sealed record EmbeddingCacheFile(
        string SchemaVersion,
        SortedDictionary<string, string> Entries);

    // ReSharper disable NotAccessedPositionalProperty.Local
    private sealed record OllamaEmbedRequest(
        [property: JsonPropertyName("model")] string Model,
        [property: JsonPropertyName("input")] string Input,
        [property: JsonPropertyName("truncate")] bool Truncate);
    // ReSharper restore NotAccessedPositionalProperty.Local

    private sealed class OllamaEmbedResponse
    {
        [JsonPropertyName("embeddings")]
        public float[][]? Embeddings { get; init; }
    }
}
