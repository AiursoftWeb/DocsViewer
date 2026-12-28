using Microsoft.AspNetCore.DataProtection;
using System.Diagnostics;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.AgentKit.Messages;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.InMemory;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.Agents;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DocsViewer.AgentExam;

public sealed record ExamStepDiagnostics(
    int StepIndex,
    IReadOnlyList<string>? Thinking = null,
    string? RawResponse = null);

public sealed record ExamAttempt(
    EvaluationCaseResult Result,
    TimeSpan Elapsed,
    IReadOnlyList<ExamStepDiagnostics>? StepDiagnostics = null);

public sealed record ExamExecutionOptions(
    LoadedDocumentCorpus? Corpus = null,
    ExamEmbeddingContext? Embedding = null);

public static class ExamExecutor
{
    private const int InlineSnapshotDocumentLimit = 30;

    public static Task<ExamAttempt> RunAsync(ExamScenario scenario, IAgentModelClient? model = null,
        CancellationToken cancellationToken = default) =>
        RunAsync(scenario, model, options: null, cancellationToken);

    public static async Task<ExamAttempt> RunAsync(ExamScenario scenario, IAgentModelClient? model,
        ExamExecutionOptions? options, CancellationToken cancellationToken = default)
    {
        ScenarioLoader.Validate(scenario);
        var documents = ResolveDocuments(scenario, options?.Corpus);
        ValidateCurrentDocumentPaths(scenario, documents);
        var docsRepositoryUrl = scenario.Corpus == ExamCorpusModes.External
            ? options?.Corpus?.DocsRepositoryUrl
            : null;
        var corpusNavConfig = scenario.Corpus == ExamCorpusModes.External
            ? options?.Corpus?.NavConfig
            : null;
        var scripted = model is null ? new ScriptedExamModel(scenario.Turns) : null;
        model ??= scripted!;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(TimeSpan.FromSeconds(scenario.TimeoutSeconds));
        var clock = Stopwatch.StartNew();
        var expected = ScenarioLoader.ToCase(scenario);
        var evidence = new List<EvaluationStepEvidence>();
        var stepDiagnostics = new List<ExamStepDiagnostics>();
        using var db = new InMemoryContext(new DbContextOptionsBuilder<InMemoryContext>()
            .UseInMemoryDatabase($"agent-exam-{Guid.NewGuid():N}").Options);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        using var ownedHttp = new HttpClient();
        var embeddingContext = options?.Embedding;
        var embeddingEnabled = embeddingContext is not null;
        var embeddingHttp = embeddingContext?.HttpClient ?? ownedHttp;
        using var services = new ServiceCollection().AddLogging().AddRouting().BuildServiceProvider();
        var settingValues = new Dictionary<string, string?>
        {
            ["GlobalSettings:" + SettingsMap.EnableEmbeddingBasedSearch] = embeddingEnabled ? "True" : "False"
        };
        if (embeddingContext is not null)
        {
            settingValues["GlobalSettings:" + SettingsMap.EmbeddingOllamaInstance] = embeddingContext.Options.Endpoint;
            settingValues["GlobalSettings:" + SettingsMap.EmbeddingModel] = embeddingContext.Options.Model;
            if (!string.IsNullOrWhiteSpace(embeddingContext.Options.Credential))
            {
                settingValues["GlobalSettings:" + SettingsMap.EmbeddingApiToken] = embeddingContext.Options.Credential;
            }
        }
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settingValues).Build();
        var settings = new GlobalSettingsService(db, configuration, null!, cache, new EphemeralDataProtectionProvider(), NullLogger<GlobalSettingsService>.Instance);
        var embeddingCache = new DocumentEmbeddingCache(NullLogger<DocumentEmbeddingCache>.Instance);
        var vector = new DocumentVectorSearchService(db,
            embeddingCache, settings,
            new ExamHttpFactory(embeddingHttp), NullLogger<DocumentVectorSearchService>.Instance);
        var search = new DocumentSearchAgentTool(db, vector, services.GetRequiredService<LinkGenerator>(),
            new HttpContextAccessor());
        var read = new DocumentReadAgentTool(db, search);
        var contextProvider = new CurrentDocumentContextProvider(db);
        var executor = new GroundedDocumentAnswerService(new BoundedAgentRunner(model),
            new DocumentAgentToolCatalog(search, read), search, new AgentRequestLimiter(), settings);
        IReadOnlyList<TranscriptMessage> history = [];
        var verifiedCitations = new List<DocumentCitation>();
        string? lastDocumentPath = null;
        var nextLabel = 0;
        try
        {
            if (embeddingContext is not null && documents.Count > 0)
            {
                await embeddingContext.Store.EnsureEmbeddingsAsync(documents, embeddingHttp, deadline.Token);
            }
            foreach (var document in documents)
            {
                var serializedEmbedding = embeddingContext?.Store.TryGetSerializedEmbedding(document);
                db.Documents.Add(new Document
                {
                    Title = document.Title, Category = document.Category, FilePath = document.Path,
                    Content = document.Content, SourceCulture = scenario.Culture, FileLastModified = DateTime.UnixEpoch,
                    Embedding = serializedEmbedding,
                    LastEmbeddedAt = serializedEmbedding is not null ? DateTime.UnixEpoch : DateTime.MinValue
                });
            }
            await db.SaveChangesAsync(deadline.Token);
            if (embeddingEnabled)
            {
                await embeddingCache.LoadAsync(db);
            }
            var documentCount = documents.Count;
            JArray? inlineDocumentsSnapshot = documentCount <= InlineSnapshotDocumentLimit
                ? JArray.FromObject(documents.OrderBy(d => d.Path, StringComparer.Ordinal)
                    .Select(d => new { path = d.Path, title = d.Title }).ToArray())
                : null;
            for (var index = 0; index < scenario.Turns.Count; index++)
            {
                var turn = scenario.Turns[index];
                scripted?.BeginTurn(index);
                var normalizedDocPath = CurrentDocumentContextProvider.NormalizeDocumentPath(turn.CurrentDocumentPath);
                var switchedPage = index > 0 &&
                    !string.IsNullOrEmpty(normalizedDocPath) &&
                    !string.Equals(lastDocumentPath, normalizedDocPath, StringComparison.OrdinalIgnoreCase);
                CurrentDocumentContext? currentDocument = null;
                if (!string.IsNullOrEmpty(normalizedDocPath))
                {
                    currentDocument = await contextProvider.BuildContextAsync(
                        normalizedDocPath,
                        scenario.Culture,
                        switchedPage,
                        lastDocumentPath,
                        deadline.Token);
                    if (currentDocument is null)
                        throw new InvalidOperationException($"Current document '{normalizedDocPath}' could not be resolved.");
                    if (corpusNavConfig is not null)
                    {
                        var repoLinks = NavConfig.ResolveRepositoryLinks(docsRepositoryUrl, corpusNavConfig, currentDocument.Path);
                        currentDocument = currentDocument with
                        {
                            DocsRepositoryUrl = repoLinks.RepositoryWebUrl ?? currentDocument.DocsRepositoryUrl,
                            EditUrl = repoLinks.EditUrl ?? currentDocument.EditUrl
                        };
                    }
                }
                var turnContext = verifiedCitations.Count > 0 || currentDocument is not null || switchedPage || !string.IsNullOrWhiteSpace(docsRepositoryUrl)
                    ? new DocumentTurnContext(
                        PriorCitations: verifiedCitations.Count > 0 ? verifiedCitations.ToArray() : null,
                        CurrentDocument: currentDocument,
                        SwitchedDocumentPage: switchedPage,
                        DocsRepositoryUrl: currentDocument?.DocsRepositoryUrl ?? docsRepositoryUrl)
                    : null;
                var watch = Stopwatch.StartNew();
                var output = await executor.ExecuteTurnAsync(turn.Question, history, nextLabel, scenario.Culture,
                    scenario.PathBase, null, null, deadline.Token, turnContext);
                if (output.Run is null) throw new InvalidOperationException("Document turn produced no agent run.");
                scripted?.EndTurn();
                var adapted = AgentRunEvidenceAdapter.ToStepEvidence(
                    new EvaluationStepIdentity(index, "document-user", scenario.Id),
                    output.Run,
                    new JObject(),
                    watch.Elapsed,
                    new AgentRunEvidenceOptions(TranscriptStartIndex: output.RunTranscriptStartIndex));
                var toolsUsed = adapted.Tools
                    .Select(tool => tool.Name)
                    .Distinct(StringComparer.Ordinal)
                    .OrderBy(name => name, StringComparer.Ordinal)
                    .ToArray();
                var snapshot = new JObject
                {
                    ["status"] = output.Answer.Status.ToString(),
                    ["sufficientEvidence"] = output.Answer.SufficientEvidence,
                    ["currentDocumentPath"] = currentDocument?.Path,
                    ["toolsUsed"] = JArray.FromObject(toolsUsed),
                    ["toolCallCount"] = adapted.Tools.Count,
                    ["embeddingEnabled"] = embeddingEnabled,
                    ["usedVectorSearch"] = search.LastEvidence.UsedAi,
                    ["documentCount"] = documentCount,
                    ["citations"] = JArray.FromObject(output.Answer.Citations.Select(c => new
                    {
                        label = c.Label, path = c.Path, url = c.Url
                    }).ToArray())
                };
                if (inlineDocumentsSnapshot is not null)
                {
                    snapshot["documents"] = inlineDocumentsSnapshot.DeepClone();
                }
                evidence.Add(adapted with { State = snapshot, Response = output.Answer.Answer });
                var thinkingBlocks = ExtractThinkingBlocks(output.Run.Transcript, output.RunTranscriptStartIndex);
                var rawResponse = string.Equals(output.Run.FinalText, output.Answer.Answer, StringComparison.Ordinal)
                    ? null
                    : output.Run.FinalText;
                if (thinkingBlocks.Length > 0 || rawResponse is not null)
                {
                    stepDiagnostics.Add(new ExamStepDiagnostics(
                        index,
                        thinkingBlocks.Length > 0 ? thinkingBlocks : null,
                        rawResponse));
                }
                history = output.Transcript;
                nextLabel = output.NextLabel;
                if (!string.IsNullOrEmpty(normalizedDocPath) &&
                    output.Answer.Status is not (DocumentAnswerStatus.ModelFailure or DocumentAnswerStatus.MaxIterations))
                {
                    lastDocumentPath = normalizedDocPath;
                }
                UpdateVerifiedCitations(verifiedCitations, output);
            }
            if (scripted is not null && !scripted.Complete)
                throw new InvalidOperationException("Replay was not completely consumed.");
            return new ExamAttempt(
                new AssertionEvaluator().Evaluate(expected, new EvaluationEvidence(evidence)),
                clock.Elapsed,
                stepDiagnostics.Count > 0 ? stepDiagnostics : null);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var reason = ex is OperationCanceledException ? "Timeout or cancellation" : ex.GetType().Name;
            return new ExamAttempt(
                new AssertionEvaluator().Evaluate(expected, new EvaluationEvidence(evidence, false, reason)),
                clock.Elapsed,
                stepDiagnostics.Count > 0 ? stepDiagnostics : null);
        }
    }

    private static string[] ExtractThinkingBlocks(IReadOnlyList<TranscriptMessage> transcript, int startIndex)
    {
        if (startIndex < 0 || startIndex >= transcript.Count) return [];
        var blocks = new List<string>();
        for (var i = startIndex; i < transcript.Count; i++)
        {
            var message = transcript[i];
            if (message.Role != TranscriptRole.Assistant) continue;
            foreach (var thinking in message.Content.OfType<ThinkingBlock>())
            {
                if (!string.IsNullOrWhiteSpace(thinking.Text))
                {
                    blocks.Add(thinking.Text);
                }
            }
        }
        return blocks.ToArray();
    }

    private static void ValidateCurrentDocumentPaths(ExamScenario scenario, IReadOnlyList<ExamDocument> documents)
    {
        var available = documents.Select(document => document.Path).ToHashSet(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < scenario.Turns.Count; i++)
        {
            var rawPath = scenario.Turns[i].CurrentDocumentPath;
            if (rawPath is null) continue;
            var normalized = CurrentDocumentContextProvider.NormalizeDocumentPath(rawPath)
                ?? throw new ArgumentException($"Turn {i} has an invalid currentDocumentPath.", nameof(scenario));
            if (!available.Contains(normalized))
                throw new InvalidOperationException(
                    $"Scenario '{scenario.Id}' turn {i} currentDocumentPath '{normalized}' was not found in the loaded documents.");
        }
    }

    private static IReadOnlyList<ExamDocument> ResolveDocuments(ExamScenario scenario, LoadedDocumentCorpus? corpus)
    {
        if (scenario.Corpus == ExamCorpusModes.Inline)
            return scenario.Documents;

        if (corpus is null || corpus.Documents.Count == 0)
            throw new InvalidOperationException($"Scenario '{scenario.Id}' requires an external document corpus.");

        var merged = new Dictionary<string, ExamDocument>(StringComparer.OrdinalIgnoreCase);
        foreach (var document in corpus.Documents)
            merged[document.Path] = document;
        foreach (var document in scenario.Documents)
            merged[document.Path] = document;

        return merged.Values.OrderBy(document => document.Path, StringComparer.Ordinal).ToArray();
    }

    private static void UpdateVerifiedCitations(List<DocumentCitation> verifiedCitations, DocumentTurnResult output)
    {
        const int maxSessionCitations = 100;
        if (output.Answer.Status == DocumentAnswerStatus.InsufficientEvidence)
        {
            verifiedCitations.Clear();
            return;
        }
        if (output.Answer.Status != DocumentAnswerStatus.Completed) return;
        var added = output.TurnCitations ?? output.Answer.Citations;
        if (added.Count == 0) return;
        var existingLabels = verifiedCitations
            .Select(citation => citation.Label)
            .ToHashSet(StringComparer.Ordinal);
        foreach (var citation in added)
        {
            if (verifiedCitations.Count >= maxSessionCitations) break;
            if (existingLabels.Add(citation.Label))
                verifiedCitations.Add(citation);
        }
    }

    private sealed class ExamHttpFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
