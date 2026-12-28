using System.Text;
using Aiursoft.Canon;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services.Agents;
using Aiursoft.WebTools;
using Microsoft.EntityFrameworkCore;
using Newtonsoft.Json;

namespace Aiursoft.DocsViewer.Services.BackgroundJobs;

/// <summary>
/// Generates embedding vectors for documents using the configured Ollama embedding model.
/// Processes documents whose FileLastModified is newer than LastEmbeddedAt.
/// Uses cursor-based batching (10 per batch), head+tail truncation, binary-search fallback,
/// and RetryEngine for transient failures.
/// </summary>
public class GenerateEmbeddingsJob(
    DocsViewerDbContext db,
    GlobalSettingsService settingsService,
    IHttpClientFactory httpClientFactory,
    RetryEngine retryEngine,
    ILogger<GenerateEmbeddingsJob> logger) : IBackgroundJob
{
    internal const int MaxDocumentsPerRun = 50;
    public const int MaxInputCharacters = 8192;
    private static readonly SemaphoreSlim RunLock = new(1, 1);

    public string Name => "Generate Document Embeddings";

    public string Description =>
        "Generates 1024-dimension embedding vectors for documents using the configured Ollama embedding model.";

    public async Task ExecuteAsync()
    {
        if (!await RunLock.WaitAsync(0))
        {
            logger.LogInformation("GenerateEmbeddingsJob: previous run is still active. Skipping.");
            return;
        }

        try
        {
            await ExecuteCoreAsync();
        }
        finally
        {
            RunLock.Release();
        }
    }

    private async Task ExecuteCoreAsync()
    {
        if (!await settingsService.IsAiSearchEnabledAsync())
        {
            logger.LogInformation("GenerateEmbeddingsJob: Embedding endpoint not configured. Skipping.");
            return;
        }

        var useAiSearch = await settingsService.GetBoolSettingAsync(SettingsMap.EnableEmbeddingBasedSearch);
        if (!useAiSearch)
        {
            logger.LogInformation("GenerateEmbeddingsJob: EnableEmbeddingBasedSearch is disabled. Skipping.");
            return;
        }

        var model = await settingsService.GetSettingValueAsync(SettingsMap.EmbeddingModel);
        if (string.IsNullOrWhiteSpace(model))
        {
            logger.LogInformation("GenerateEmbeddingsJob: EmbeddingModel not configured. Skipping.");
            return;
        }

        var instance = await settingsService.GetEmbeddingEndpointAsync();
        var token = await settingsService.GetEmbeddingTokenAsync();

        var lastId = 0;
        var attempted = 0;
        var succeeded = 0;
        while (true)
        {
            if (attempted >= MaxDocumentsPerRun)
            {
                logger.LogInformation(
                    "GenerateEmbeddingsJob: attempted {Count} documents, stopping until next run.",
                    attempted);
                break;
            }

            var currentLastId = lastId;
            var take = Math.Min(10, MaxDocumentsPerRun - attempted);
            var pendingDocs = await db.Documents
                .Where(d => d.Id > currentLastId && d.LastEmbeddedAt < d.FileLastModified)
                .OrderBy(d => d.Id)
                .Take(take)
                .ToListAsync();

            if (pendingDocs.Count == 0) break;

            foreach (var doc in pendingDocs)
            {
                attempted++;
                try
                {
                    var sourceFileLastModified = doc.FileLastModified;
                    float[]? embedding = null;
                    await retryEngine.RunWithRetry(async _ =>
                    {
                        embedding = await CallEmbedApiAsync(instance, model, token, doc);
                    });

                    if (await TrySaveEmbeddingIfDocumentUnchangedAsync(db, doc, sourceFileLastModified, embedding!))
                    {
                        succeeded++;
                    }
                    else
                    {
                        logger.LogInformation(
                            "GenerateEmbeddingsJob: document '{Title}' (id={Id}) changed while embedding was running. Skipping stale result.",
                            doc.Title, doc.Id);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex,
                        "GenerateEmbeddingsJob: failed for '{Title}' (id={Id}).",
                        doc.Title, doc.Id);
                }
            }

            lastId = pendingDocs.Max(d => d.Id);
        }

        logger.LogInformation(
            "GenerateEmbeddingsJob: done. {Succeeded}/{Attempted} documents processed.",
            succeeded, attempted);
    }

    private async Task<float[]> CallEmbedApiAsync(string instance, string model, string token, Document doc)
    {
        var text = BuildDocumentText(doc);
        var http = httpClientFactory.CreateClient();

        var baseUri = new Uri(instance);
        var embedEndpoint = $"{baseUri.Scheme}://{baseUri.Authority}/api/embed?keep_alive=-1";

        // Apply the client budget before sending; character and token counts differ.
        var maxChars = MaxInputCharacters;
        while (true)
        {
            var input = TruncateForEmbedding(text, maxChars);

            var requestBody = new { model, input, truncate = false };
            var content = new StringContent(JsonConvert.SerializeObject(requestBody), Encoding.UTF8, "application/json");

            var request = new HttpRequestMessage(HttpMethod.Post, embedEndpoint) { Content = content };
            if (!string.IsNullOrWhiteSpace(token))
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }

            using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(120));
            var response = await http.SendAsync(request, timeoutCts.Token);

            if (response.IsSuccessStatusCode)
            {
                var result = await response.Content.ReadFromJsonAsync<OllamaEmbedResponse>(timeoutCts.Token);
                if (result?.Embeddings == null || result.Embeddings.Length == 0)
                {
                    throw new InvalidOperationException($"Ollama returned no embeddings for document '{doc.Title}'.");
                }

                var vector = result.Embeddings[0];
                EmbeddingHelper.Normalize(vector);
                return vector;
            }

            // If the input is too long, halve the limit and retry. Otherwise fail.
            var errorBody = await response.Content.ReadAsStringAsync();
            var isContextError = EmbeddingHelper.IsContextLengthError(response.StatusCode, errorBody);
            if (!isContextError || maxChars <= 512)
            {
                throw new HttpRequestException(
                    $"Ollama embedding request failed for '{doc.Title}' (HTTP {(int)response.StatusCode}): {errorBody}");
            }

            var prev = maxChars;
            maxChars /= 2;
            logger.LogWarning(
                "Embedding input for '{Title}' still too long at {Prev} chars, retrying with {Current} chars (binary fallback).",
                doc.Title, prev, maxChars);
        }
    }

    public static string TruncateForEmbedding(string text, int maxChars)
    {
        if (text.Length <= maxChars) return text;

        const string separator = "\n...\n";
        var contentBudget = maxChars - separator.Length;
        var head = contentBudget * 4 / 5;
        var tailStart = text.Length - (contentBudget - head);

        // Do not split a UTF-16 surrogate pair at either retained boundary.
        if (char.IsHighSurrogate(text[head - 1]) && char.IsLowSurrogate(text[head])) head--;
        if (char.IsLowSurrogate(text[tailStart]) && char.IsHighSurrogate(text[tailStart - 1])) tailStart++;

        return string.Concat(text.AsSpan(0, head), separator, text.AsSpan(tailStart));
    }

    public static string BuildDocumentText(string title, string? content)
    {
        var sb = new StringBuilder();
        sb.AppendLine(title);
        if (!string.IsNullOrWhiteSpace(content))
        {
            // Long documents get head+tail truncated at MaxInputCharacters, which would otherwise
            // drop middle section headings from the embedding vector. Prepend a bounded outline
            // only when truncation will occur so short documents stay unchanged.
            if (content.Length > MaxInputCharacters)
            {
                var headings = CurrentDocumentContextProvider.ExtractOutlineHeadings(
                    content,
                    maxHeadings: 32,
                    prioritizeTopLevel: true);
                if (headings.Count > 0)
                {
                    var outline = string.Join(" | ", headings.Select(h => h.TrimStart('#', ' ')));
                    if (outline.Length > 1000)
                    {
                        outline = outline[..1000];
                    }
                    sb.Append("Sections: ");
                    sb.AppendLine(outline);
                }
            }
            sb.Append(content);
        }
        return sb.ToString();
    }

    private static string BuildDocumentText(Document doc) => BuildDocumentText(doc.Title, doc.Content);

    internal static async Task<bool> TrySaveEmbeddingIfDocumentUnchangedAsync(
        DocsViewerDbContext db,
        Document doc,
        DateTime sourceFileLastModified,
        float[] embedding)
    {
        var serialized = EmbeddingHelper.Serialize(embedding);
        if (db.Database.IsRelational())
        {
            var updated = await db.Documents
                .Where(d => d.Id == doc.Id && d.FileLastModified == sourceFileLastModified)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(d => d.Embedding, serialized)
                    .SetProperty(d => d.LastEmbeddedAt, sourceFileLastModified));
            return updated == 1;
        }

        await db.Entry(doc).ReloadAsync();
        if (db.Entry(doc).State == EntityState.Detached || doc.FileLastModified != sourceFileLastModified)
        {
            return false;
        }

        doc.Embedding = serialized;
        doc.LastEmbeddedAt = sourceFileLastModified;
        await db.SaveChangesAsync();
        return true;
    }

    private class OllamaEmbedResponse
    {
        [JsonProperty("embeddings")]
        public float[][]? Embeddings { get; set; }
    }
}
