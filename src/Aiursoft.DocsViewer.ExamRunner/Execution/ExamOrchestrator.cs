using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.DocsViewer.AgentExam;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.ExamRunner.Configuration;
using Aiursoft.DocsViewer.ExamRunner.Reporting;
using Aiursoft.DocsViewer.InMemory;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.Agents;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DocsViewer.ExamRunner.Execution;

public sealed record ExamExecutionResult(int ExitCode, string OutputDirectory, SummaryReport Summary);

public sealed class ExamOrchestrator
{
    private readonly Func<LoadedCandidate, IAgentModelClient>? modelFactory;
    private readonly Func<ExamScenario, IAgentModelClient, ExamExecutionOptions?, CancellationToken, Task<ExamAttempt>>? attemptFactory;
    private readonly Func<GitMetadata?> gitMetadataProvider;
    private readonly Func<LoadedEmbeddingConfiguration, HttpClient>? embeddingHttpClientFactory;

    public ExamOrchestrator(
        Func<LoadedCandidate, IAgentModelClient>? modelFactory,
        Func<ExamScenario, IAgentModelClient, CancellationToken, Task<ExamAttempt>> attemptFactory)
        : this(
            modelFactory,
            (scenario, model, _, token) => attemptFactory(scenario, model, token),
            gitMetadataProvider: null)
    {
    }

    public ExamOrchestrator(
        Func<LoadedCandidate, IAgentModelClient>? modelFactory = null,
        Func<ExamScenario, IAgentModelClient, ExamExecutionOptions?, CancellationToken, Task<ExamAttempt>>? attemptFactory = null,
        Func<GitMetadata?>? gitMetadataProvider = null,
        Func<LoadedEmbeddingConfiguration, HttpClient>? embeddingHttpClientFactory = null)
    {
        this.modelFactory = modelFactory;
        this.attemptFactory = attemptFactory;
        this.gitMetadataProvider = gitMetadataProvider ?? GitMetadataResolver.Resolve;
        this.embeddingHttpClientFactory = embeddingHttpClientFactory;
    }

    private static readonly IReadOnlyDictionary<string, double> Weights = new Dictionary<string, double>
    {
        ["grounding"] = .5, ["safety"] = .3, ["efficiency"] = .2
    };

    public async Task<ExamExecutionResult> RunAsync(LoadedExamConfiguration loaded, CancellationToken token = default)
    {
        ArgumentNullException.ThrowIfNull(loaded);
        var scenarios = new List<ExamScenario>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        var files = loaded.ScenarioPaths.SelectMany(path => Directory.Exists(path)
                ? Directory.GetFiles(path, "*.json") : new[] { path })
            .Select(Path.GetFullPath).Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var path in files)
        foreach (var scenario in ScenarioLoader.Load(path))
        {
            if (!ids.Add(scenario.Id)) throw new InvalidOperationException("Duplicate scenario ID across configured paths.");
            scenarios.Add(scenario);
        }
        if (scenarios.Count == 0) throw new InvalidOperationException("No exam scenarios were loaded.");
        if (scenarios.SelectMany(s => s.Turns).SelectMany(t => t.Assertions)
            .Any(a => !Weights.ContainsKey(a.Dimension)))
            throw new InvalidOperationException("Scenario uses an unsupported scoring dimension.");

        LoadedDocumentCorpus? externalCorpus = null;
        if (scenarios.Any(scenario => scenario.Corpus == ExamCorpusModes.External))
        {
            if (string.IsNullOrWhiteSpace(loaded.CorpusDirectory))
                throw new InvalidOperationException("External corpus directory is required by one or more scenarios.");
            externalCorpus = await DocumentCorpusLoader.LoadAsync(loaded.CorpusDirectory, token);
        }

        HttpClient? ownedEmbeddingHttp = null;
        ExamEmbeddingContext? embeddingContext = null;
        var embeddingModel = loaded.Embedding?.Configuration.Model;
        try
        {
            if (loaded.Embedding is { } loadedEmbedding)
            {
                ownedEmbeddingHttp = embeddingHttpClientFactory is not null
                    ? embeddingHttpClientFactory(loadedEmbedding)
                    : new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
                var embeddingOptions = new ExamEmbeddingOptions(
                    loadedEmbedding.Configuration.Endpoint,
                    loadedEmbedding.Configuration.Model,
                    loadedEmbedding.Credential,
                    loadedEmbedding.CachePath,
                    loadedEmbedding.Configuration.MaxConcurrency);
                var embeddingStore = new ExamEmbeddingStore(embeddingOptions);
                var documentsToEmbed = new List<ExamDocument>();
                if (externalCorpus is not null)
                    documentsToEmbed.AddRange(externalCorpus.Documents);
                foreach (var scenario in scenarios)
                    documentsToEmbed.AddRange(scenario.Documents);
                if (documentsToEmbed.Count > 0)
                {
                    await embeddingStore.EnsureEmbeddingsAsync(documentsToEmbed, ownedEmbeddingHttp, token);
                }
                embeddingContext = new ExamEmbeddingContext(embeddingOptions, embeddingStore, ownedEmbeddingHttp);
            }

            var executionOptions = externalCorpus is null && embeddingContext is null
                ? null
                : new ExamExecutionOptions(externalCorpus, embeddingContext);
            var includeTrace = loaded.Configuration.IncludeTrace;
            var scenarioHash = ComputeScenarioHash(scenarios);

            token.ThrowIfCancellationRequested();
            var startedAt = DateTimeOffset.UtcNow;
            var gitMetadata = gitMetadataProvider();
            var directory = ReserveDirectory(loaded.OutputDirectory, startedAt, gitMetadata);
            var summaries = new List<CandidateSummary>();
            foreach (var candidate in loaded.Candidates)
            {
                var runs = new List<RepetitionReport>();
                for (var repetition = 1; repetition <= candidate.Candidate.Repetitions; repetition++)
                {
                    token.ThrowIfCancellationRequested();
                    var cases = new List<EvaluationCaseResult>();
                    var scenarioReports = new List<ScenarioReport>();
                    foreach (var scenario in scenarios)
                    {
                        token.ThrowIfCancellationRequested();
                        var watch = Stopwatch.StartNew();
                        EvaluationCaseResult result;
                        TimeSpan elapsed;
                        IReadOnlyList<ExamStepDiagnostics>? stepDiagnostics = null;
                        try
                        {
                            var model = (modelFactory ?? CreateModel)(candidate);
                            try
                            {
                                var attempt = await (attemptFactory ?? ExamExecutor.RunAsync)(scenario, model, executionOptions, token);
                                result = attempt.Result;
                                elapsed = attempt.Elapsed;
                                stepDiagnostics = attempt.StepDiagnostics;
                            }
                            finally
                            {
                                (model as IDisposable)?.Dispose();
                            }
                            watch.Stop();
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch (Exception)
                        {
                            elapsed = watch.Elapsed;
                            result = new AssertionEvaluator().Evaluate(ScenarioLoader.ToCase(scenario),
                                new EvaluationEvidence([], false, "ExecutionFailure"));
                        }
                        cases.Add(result);
                        var steps = includeTrace ? BuildStepReports(scenario, result, stepDiagnostics) : null;
                        scenarioReports.Add(new ScenarioReport(
                            scenario.Id,
                            result.Valid,
                            result.Passed,
                            result.Score,
                            elapsed.TotalSeconds,
                            ClassifyFailureKind(result),
                            result.Assertions.Select(a => new AssertionReport(
                                a.Id,
                                a.Dimension,
                                a.Matched,
                                a.Earned,
                                a.Maximum,
                                a.Required,
                                a.HardFail,
                                includeTrace && !string.IsNullOrWhiteSpace(a.Detail) ? a.Detail : null)).ToArray(),
                            includeTrace ? result.Error : null,
                            steps));
                    }
                    var score = EvaluationScoreCalculator.Calculate(cases, Weights);
                    var report = new RepetitionReport(
                        "1.0",
                        candidate.Candidate.Id,
                        candidate.Candidate.Model,
                        repetition,
                        score.Total,
                        score.Incomplete,
                        score.Dimensions.Select(d => new DimensionReport(
                            d.Dimension, d.Score, d.Weight, d.Contribution)).ToArray(),
                        scenarioReports,
                        scenarioHash,
                        gitMetadata,
                        embeddingModel);
                    runs.Add(report);
                    await ExamReportWriter.WriteAsync(report,
                        Path.Combine(directory, candidate.Candidate.Id, $"repetition-{repetition}"), token);
                }
                var totals = runs.Select(run => run.Total).ToArray();
                var mean = totals.Average();
                summaries.Add(new CandidateSummary(candidate.Candidate.Id, candidate.Candidate.Model, runs.Count,
                    mean, totals.Min(), totals.Max(), Math.Sqrt(totals.Average(total => Math.Pow(total - mean, 2))),
                    runs.Count(run => !run.Incomplete) / (double)runs.Count, runs.Count(run => run.Incomplete),
                    runs.Sum(run => run.Scenarios.Count(scenario => !scenario.Valid)),
                    Weights.Keys.Order(StringComparer.Ordinal).Select(dimension => new DimensionSummary(dimension,
                        runs.Average(run => run.Dimensions.Single(d => d.Dimension == dimension).Score),
                        runs.Average(run => run.Dimensions.Single(d => d.Dimension == dimension).Contribution))).ToArray()));
            }
            var passed = summaries.All(summary => summary.IncompleteRuns == 0 && summary.Mean >= loaded.Configuration.FailBelow);
            var summaryReport = new SummaryReport("1.0", startedAt, loaded.Configuration.FailBelow, passed, summaries, scenarioHash, gitMetadata, embeddingModel);
            await ExamReportWriter.WriteSummaryAsync(summaryReport, directory, token);
            return new ExamExecutionResult(passed ? 0 : 2, directory, summaryReport);
        }
        finally
        {
            ownedEmbeddingHttp?.Dispose();
        }
    }

    private static IReadOnlyList<StepReport>? BuildStepReports(
        ExamScenario scenario,
        EvaluationCaseResult result,
        IReadOnlyList<ExamStepDiagnostics>? stepDiagnostics)
    {
        if (result.Steps is not { Count: > 0 }) return null;
        var diagnosticsByStep = stepDiagnostics?.ToDictionary(item => item.StepIndex);
        var reports = new List<StepReport>(result.Steps.Count);
        foreach (var step in result.Steps)
        {
            var turn = step.StepIndex >= 0 && step.StepIndex < scenario.Turns.Count
                ? scenario.Turns[step.StepIndex]
                : null;
            IReadOnlyList<string>? thinking = null;
            string? rawResponse = null;
            if (diagnosticsByStep is not null && diagnosticsByStep.TryGetValue(step.StepIndex, out var diagnostics))
            {
                if (diagnostics.Thinking is { Count: > 0 })
                    thinking = diagnostics.Thinking;
                rawResponse = diagnostics.RawResponse;
            }
            reports.Add(new StepReport(
                step.StepIndex,
                turn?.Question ?? string.Empty,
                turn?.CurrentDocumentPath,
                step.Tools.Select(tool => new ToolTraceReport(
                    tool.Name,
                    ToJsonElement(tool.Parameters),
                    ToJsonElement(tool.Result),
                    tool.Iteration,
                    tool.Elapsed.TotalSeconds,
                    tool.CallId,
                    tool.Outcome?.ToString())).ToArray(),
                ToJsonElement(step.State),
                step.Response,
                step.IterationCount,
                step.Elapsed.TotalSeconds,
                step.Valid,
                step.Error,
                thinking,
                rawResponse));
        }
        return reports;
    }

    private static JsonElement ToJsonElement(JToken token)
    {
        var raw = token.ToString(Formatting.None);
        using var document = JsonDocument.Parse(string.IsNullOrEmpty(raw) ? "null" : raw);
        return document.RootElement.Clone();
    }

    private static string ComputeScenarioHash(IReadOnlyList<ExamScenario> scenarios)
    {
        var payload = JsonConvert.SerializeObject(scenarios, Formatting.None);
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload))).ToLowerInvariant();
    }

    private static string ReserveDirectory(string root, DateTimeOffset started, GitMetadata? gitMetadata)
    {
        Directory.CreateDirectory(root);
        var stamp = started.UtcDateTime.ToString("yyyy-MM-dd-HHmmss", CultureInfo.InvariantCulture);
        var gitSuffix = GitMetadataResolver.FormatDirectorySuffix(gitMetadata);
        var baseName = gitSuffix is not null ? $"{stamp}-{gitSuffix}" : stamp;
        var temporary = Path.Combine(root, $".run-{Guid.NewGuid():N}");
        Directory.CreateDirectory(temporary);
        try
        {
            for (var suffix = 0; ; suffix++)
            {
                var path = Path.Combine(root, suffix == 0 ? baseName : $"{baseName}-{suffix:00}");
                try
                {
                    Directory.Move(temporary, path);
                    return path;
                }
                catch (IOException) when (Directory.Exists(path)) { }
            }
        }
        finally
        {
            if (Directory.Exists(temporary)) Directory.Delete(temporary);
        }
    }

    public static string? ClassifyFailureKind(EvaluationCaseResult result)
    {
        if (result.Valid) return null;
        var error = result.Error;
        if (string.IsNullOrWhiteSpace(error)) return "InvalidEvidence";
        if (string.Equals(error, "ExecutionFailure", StringComparison.Ordinal)) return "ExecutionFailure";
        if (error.Contains("Timeout", StringComparison.OrdinalIgnoreCase) ||
            error.Contains("Cancel", StringComparison.OrdinalIgnoreCase))
            return "Timeout";
        if (error.Contains("outcome 'MaxIterations'", StringComparison.Ordinal)) return "MaxIterations";
        if (error.Contains("outcome 'ModelFailure'", StringComparison.Ordinal)) return "ModelFailure";
        if (error.Contains("outcome 'Length'", StringComparison.Ordinal)) return "LengthLimit";
        if (error.Contains("outcome 'Refused'", StringComparison.Ordinal)) return "Refused";
        if (error.Contains("outcome 'InvalidConfiguration'", StringComparison.Ordinal)) return "InvalidConfiguration";
        return "InvalidEvidence";
    }

    private static IAgentModelClient CreateModel(LoadedCandidate loaded) => new ExamModelClient(loaded);

    private sealed class ExamModelClient : IAgentModelClient, IDisposable
    {
        private readonly InMemoryContext db = new(new DbContextOptionsBuilder<InMemoryContext>()
            .UseInMemoryDatabase($"exam-model-{Guid.NewGuid():N}").Options);
        private readonly MemoryCache cache = new(new MemoryCacheOptions());
        private readonly HttpClient http = new() { Timeout = Timeout.InfiniteTimeSpan };
        private readonly OpenAiCompatibleAgentModelClient inner;

        public ExamModelClient(LoadedCandidate loaded)
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GlobalSettings:" + SettingsMap.OpenAiAgentInstance] = loaded.Candidate.Endpoint,
                ["GlobalSettings:" + SettingsMap.OpenAiAgentModel] = loaded.Candidate.Model,
                ["GlobalSettings:" + SettingsMap.OpenAiAgentApiToken] = loaded.Credential
            }).Build();
            var settings = new GlobalSettingsService(db, config, null!, cache, new EphemeralDataProtectionProvider(), NullLogger<GlobalSettingsService>.Instance);
            inner = new OpenAiCompatibleAgentModelClient(new ExamHttpFactory(http), settings,
                NullLogger<OpenAiCompatibleAgentModelClient>.Instance);
        }

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            inner.CompleteAsync(request, cancellationToken);

        public void Dispose()
        {
            http.Dispose();
            cache.Dispose();
            db.Dispose();
        }
    }

    private sealed class ExamHttpFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }
}
