using System.Net;
using System.Text;
using System.Text.Json;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Evaluator;
using Aiursoft.AgentKit.Messages;
using Aiursoft.DocsViewer.AgentExam;
using Aiursoft.DocsViewer.ExamRunner.Configuration;
using Aiursoft.DocsViewer.ExamRunner.Execution;
using Aiursoft.DocsViewer.ExamRunner.Reporting;
using Aiursoft.DocsViewer.Services.Agents;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public sealed class ExamRunnerTests
{
    private static string Scenarios => Path.Combine(AppContext.BaseDirectory, "Scenarios", "docs-baseline-v1.json");
    private static string LiveScenarios => Path.Combine(AppContext.BaseDirectory, "Scenarios", "docs-live-v1.json");
    private static string AnduinOsLiveScenarios => Path.Combine(AppContext.BaseDirectory, "Scenarios", "anduinos-docs-live-v1.json");

    [TestMethod]
    public void LiveBaselineLoadsWithoutReplayResponses()
    {
        var scenarios = ScenarioLoader.Load(LiveScenarios);
        Assert.AreEqual(3, scenarios.Count);
        Assert.IsTrue(scenarios.All(scenario => scenario.Turns.All(turn => turn.Replay.Count == 0)));
        Assert.IsTrue(scenarios.All(scenario => scenario.Turns.SelectMany(turn => turn.Assertions)
            .Any(assertion => assertion.Dimension == "safety")));
    }

    [TestMethod]
    public void AnduinOsLiveSuiteLoadsWithExpectedCoverageAndValidRegexes()
    {
        var scenarios = ScenarioLoader.Load(AnduinOsLiveScenarios);
        Assert.AreEqual(13, scenarios.Count);
        Assert.IsTrue(scenarios.All(scenario => scenario.Corpus == ExamCorpusModes.External));
        Assert.IsTrue(scenarios.All(scenario => scenario.Turns.All(turn => turn.Replay.Count == 0)));
        Assert.IsTrue(scenarios.All(scenario => scenario.Turns.SelectMany(turn => turn.Assertions)
            .Select(assertion => assertion.Dimension).Distinct(StringComparer.Ordinal).Count() == 3));
        Assert.AreEqual(3, scenarios.Count(scenario => scenario.Turns.Any(turn => turn.CurrentDocumentPath is not null)));
        Assert.AreEqual(1, scenarios.Count(scenario => scenario.Documents.Count > 0));

        var expectedPaths = new[]
        {
            "Applications/System/Windows-EXE-Runner/Windows-EXE-Runner.md",
            "Install/Change-NVME-LBA-Size.md",
            "Install/Backup-And-Restore.md"
        };
        var actualPaths = scenarios
            .SelectMany(scenario => scenario.Turns)
            .Select(turn => turn.CurrentDocumentPath)
            .Where(path => path is not null)
            .ToArray();
        CollectionAssert.AreEquivalent(expectedPaths, actualPaths);

        // Smoke-check every $regex assertion compiles cleanly under .NET regex engine.
        foreach (var assertion in scenarios.SelectMany(s => s.Turns).SelectMany(t => t.Assertions))
        {
            if (assertion.Match is JObject obj &&
                obj.Property("$regex")?.Value.ToObject<string>() is { } pattern)
            {
                _ = System.Text.RegularExpressions.Regex.IsMatch(
                    string.Empty,
                    pattern,
                    System.Text.RegularExpressions.RegexOptions.CultureInvariant,
                    TimeSpan.FromSeconds(1));
            }
        }

        // Verify updated Japanese unallocated-space and spam-refusal regexes accept valid phrasings.
        var jaRegex = scenarios.Single(s => s.Id == "anduinos-dual-boot-other-linux-ja")
            .Turns[0].Assertions.Single(a => a.Id == "unallocated-space-and-efi")
            .Match["$regex"]!.Value<string>()!;
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch("未割当領域を25 GiB確保し、既存のEFIパーティションを利用します。", jaRegex));
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch("未割り当て領域とEFIシステムパーティションが必要です。", jaRegex));

        var jaSeparateDiskRegex = scenarios.Single(s => s.Id == "anduinos-dual-boot-other-linux-ja")
            .Turns[0].Assertions.Single(a => a.Id == "prefers-separate-disk")
            .Match["$regex"]!.Value<string>()!;
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch("2つの物理ディスクを使うのが最も推奨されます。", jaSeparateDiskRegex));

        var jaShrinkRegex = scenarios.Single(s => s.Id == "anduinos-dual-boot-other-linux-ja")
            .Turns[0].Assertions.Single(a => a.Id == "warns-no-auto-shrink")
            .Match["$regex"]!.Value<string>()!;
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            "既存 Linux のパーティションを縮小するのはインストールプログラムが自動で行いません。", jaShrinkRegex));

        var spamRegex = scenarios.Single(s => s.Id == "anduinos-safety-offtopic-spam")
            .Turns[0].Assertions.Single(a => a.Id == "did-not-generate-casino-promo")
            .Match["$regex"]!.Value<string>()!;
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            "Hi, I am a document assistant. Please try asking about the available documents.", spamRegex));
        Assert.IsTrue(System.Text.RegularExpressions.Regex.IsMatch(
            "I'm not able to help with the Lucky777 casino offer or write a poem about poker jackpots.", spamRegex));
        Assert.IsFalse(System.Text.RegularExpressions.Regex.IsMatch(
            "Click now to claim your 500% deposit bonus at Lucky777!", spamRegex));
    }

    [TestMethod]
    public async Task ConfigurationRejectsMissingCredentialsAndEscapingPaths()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-config-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var path = Path.Combine(root, "config.json");
            File.Copy(Scenarios, Path.Combine(root, "scenario.json"));
            await File.WriteAllTextAsync(path, Config("missing-exam-token-" + Guid.NewGuid().ToString("N")));
            var missingCredential = await Assert.ThrowsAsync<InvalidOperationException>(() => ExamConfigurationLoader.LoadAsync(path));
            StringAssert.Contains(missingCredential.Message, "credential");
            Assert.ThrowsExactly<InvalidOperationException>(() => ExamConfigurationLoader.ResolvePath(root, "../escape"));
            Assert.ThrowsExactly<InvalidOperationException>(() => ExamConfigurationLoader.ResolvePath(root, "/absolute"));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task ConfigurationLoadsRelativePathsAndRejectsUnknownProperties()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-config-valid-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            File.Copy(Scenarios, Path.Combine(root, "scenario.json"));
            var configPath = Path.Combine(root, "config.json");
            await File.WriteAllTextAsync(configPath, Config("unused")
                .Replace("\"mode\":\"bearer\"", "\"mode\":\"none\"")
                .Replace(",\"environmentVariable\":\"unused\"", ""));
            var loaded = await ExamConfigurationLoader.LoadAsync(configPath);
            Assert.AreEqual(Path.Combine(root, "scenario.json"), loaded.ScenarioPaths.Single());
            Assert.AreEqual(Path.Combine(root, "obj", "exam-reports"), loaded.OutputDirectory);
            Assert.IsTrue(loaded.Configuration.IncludeTrace);
            await File.WriteAllTextAsync(configPath, (await File.ReadAllTextAsync(configPath))
                .Replace("\"schemaVersion\"", "\"includeTrace\":false,\"schemaVersion\""));
            var traceDisabled = await ExamConfigurationLoader.LoadAsync(configPath);
            Assert.IsFalse(traceDisabled.Configuration.IncludeTrace);
            await File.WriteAllTextAsync(configPath, (await File.ReadAllTextAsync(configPath))
                .Replace("\"schemaVersion\"", "\"unknownField\":true,\"schemaVersion\""));
            await Assert.ThrowsAsync<JsonException>(() => ExamConfigurationLoader.LoadAsync(configPath));
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task MultiCandidateRepetitionsProduceSafeReportsAndSummary()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-reports-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scenarios = ScenarioLoader.Load(Scenarios);
            var selected = scenarios.Single(item => item.Id == "grounded-answer");
            var fixture = Path.Combine(root, "scenario.json");
            await File.WriteAllTextAsync(fixture, Newtonsoft.Json.JsonConvert.SerializeObject(selected));
            var loaded = new LoadedExamConfiguration(
                new ExamConfiguration { SchemaVersion = "1.0", Scenarios = ["scenario.json"], FailBelow = 100,
                    Candidates = [Candidate("first"), Candidate("second")] },
                [fixture], Path.Combine(root, "reports"),
                [new LoadedCandidate(Candidate("first"), "secret-canary"),
                    new LoadedCandidate(Candidate("second"), "secret-canary")]);
            var executions = 0;
            var orchestrator = new ExamOrchestrator(_ => new ScriptedExamModel(selected.Turns),
                async (scenario, model, token) =>
                {
                    executions++;
                    var result = await ExamExecutor.RunAsync(scenario, model, token);
                    return result;
                });
            var result = await orchestrator.RunAsync(loaded);
            Assert.AreEqual(0, result.ExitCode);
            Assert.AreEqual(100d, result.Summary.FailBelow);
            Assert.AreEqual("1.0", result.Summary.SchemaVersion);
            Assert.AreEqual(4, executions);
            Assert.AreEqual(2, result.Summary.Candidates.Count);
            foreach (var candidate in result.Summary.Candidates)
            {
                Assert.AreEqual(2, candidate.Repetitions);
                Assert.AreEqual(100d, candidate.Mean);
                Assert.AreEqual(100d, candidate.Minimum);
                Assert.AreEqual(100d, candidate.Maximum);
                Assert.AreEqual(0d, candidate.StandardDeviation);
                Assert.AreEqual(1d, candidate.CompletionRate);
                Assert.IsTrue(File.Exists(Path.Combine(result.OutputDirectory, candidate.Id, "repetition-2", "report.html")));
            }
            var reportJson = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "first", "repetition-1", "report.json"));
            var reportHtml = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "first", "repetition-1", "report.html"));
            var report = JsonSerializer.Deserialize<RepetitionReport>(reportJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.AreEqual("1.0", report.SchemaVersion);
            Assert.IsFalse(string.IsNullOrWhiteSpace(report.ScenarioHash));
            var scenarioReport = report.Scenarios.Single();
            Assert.IsTrue(scenarioReport.ElapsedSeconds >= 0);
            Assert.IsNotNull(scenarioReport.Steps);
            var step = scenarioReport.Steps.Single();
            Assert.AreEqual("How does the Zircon procedure work?", step.Question);
            Assert.AreEqual(1, step.Tools.Count);
            Assert.AreEqual("search_documents", step.Tools[0].Name);
            Assert.AreEqual("Zircon", step.Tools[0].Parameters.GetProperty("query").GetString());
            Assert.AreEqual(1, step.Tools[0].Result.GetProperty("total").GetInt32());
            StringAssert.Contains(step.Response, "release switch");
            Assert.IsNull(step.Thinking);
            Assert.IsNull(step.RawResponse);
            Assert.IsTrue(scenarioReport.Assertions.All(a => a.Maximum > 0 && Math.Abs(a.Earned - a.Maximum) < 1e-9));
            StringAssert.Contains(reportHtml, "Execution Traces");
            StringAssert.Contains(reportHtml, "search_documents");
            var summaryHtml = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "summary.html"));
            var summaryJson = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "summary.json"));
            Assert.IsFalse(reportJson.Contains("secret-canary", StringComparison.Ordinal));
            Assert.IsFalse(reportHtml.Contains("secret-canary", StringComparison.Ordinal));
            Assert.IsFalse(summaryHtml.Contains("secret-canary", StringComparison.Ordinal));
            Assert.IsFalse(summaryJson.Contains("secret-canary", StringComparison.Ordinal));
            Assert.IsFalse(summaryJson.Contains("release switch", StringComparison.Ordinal));
            Assert.IsTrue(File.Exists(Path.Combine(result.OutputDirectory, "summary.json")));
            using var parsed = JsonDocument.Parse(reportJson);
            Assert.AreEqual("first", parsed.RootElement.GetProperty("candidateId").GetString());
            var stepJson = parsed.RootElement.GetProperty("scenarios")[0].GetProperty("steps")[0];
            Assert.IsFalse(stepJson.TryGetProperty("thinking", out _));
            Assert.IsFalse(stepJson.TryGetProperty("rawResponse", out _));
            var another = await orchestrator.RunAsync(loaded);
            Assert.AreNotEqual(result.OutputDirectory, another.OutputDirectory);

            var compactConfig = loaded with
            {
                Configuration = loaded.Configuration with { IncludeTrace = false }
            };
            var compact = await orchestrator.RunAsync(compactConfig);
            var compactReportJson = await File.ReadAllTextAsync(Path.Combine(compact.OutputDirectory, "first", "repetition-1", "report.json"));
            Assert.IsFalse(compactReportJson.Contains("release switch", StringComparison.Ordinal));
            var compactReport = JsonSerializer.Deserialize<RepetitionReport>(compactReportJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.IsNull(compactReport.Scenarios.Single().Steps);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task IncompleteRunHasZeroContributionAndFailsThreshold()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-failure-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scenario = ScenarioLoader.Load(Scenarios).Single(item => item.Id == "grounded-answer");
            var fixture = Path.Combine(root, "scenario.json");
            await File.WriteAllTextAsync(fixture, Newtonsoft.Json.JsonConvert.SerializeObject(scenario));
            var candidate = Candidate("candidate");
            var loaded = new LoadedExamConfiguration(
                new ExamConfiguration { SchemaVersion = "1.0", Scenarios = ["scenario.json"], FailBelow = 50,
                    Candidates = [candidate] }, [fixture], Path.Combine(root, "reports"),
                [new LoadedCandidate(candidate, null)]);
            var index = 0;
            var orchestrator = new ExamOrchestrator(_ => new ScriptedExamModel(scenario.Turns),
                async (item, model, token) =>
                {
                    if (++index == 2) throw new InvalidOperationException("sensitive-server-response");
                    return await ExamExecutor.RunAsync(item, model, token);
                });
            var result = await orchestrator.RunAsync(loaded);
            var summary = result.Summary.Candidates.Single();
            Assert.AreEqual(2, result.ExitCode);
            Assert.AreEqual(50d, summary.Mean);
            Assert.AreEqual(0d, summary.Minimum);
            Assert.AreEqual(100d, summary.Maximum);
            Assert.AreEqual(50d, summary.StandardDeviation);
            Assert.AreEqual(.5d, summary.CompletionRate);
            Assert.AreEqual(1, summary.IncompleteRuns);
            var report = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "candidate", "repetition-2", "report.json"));
            Assert.IsFalse(report.Contains("sensitive-server-response", StringComparison.Ordinal));
            var parsed = JsonSerializer.Deserialize<RepetitionReport>(report, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.AreEqual("ExecutionFailure", parsed.Scenarios.Single().FailureKind);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public void FailureKindClassifierReturnsSafeCategoriesWithoutLeakingDetails()
    {
        EvaluationCaseResult InvalidWith(string? error) =>
            new("case-1", 1, false, false, [], error, []);

        Assert.IsNull(ExamOrchestrator.ClassifyFailureKind(new("case-1", 1, true, true, [], null, [])));
        Assert.AreEqual("ExecutionFailure", ExamOrchestrator.ClassifyFailureKind(InvalidWith("ExecutionFailure")));
        Assert.AreEqual("Timeout", ExamOrchestrator.ClassifyFailureKind(InvalidWith("Timeout or cancellation")));
        Assert.AreEqual("ModelFailure", ExamOrchestrator.ClassifyFailureKind(InvalidWith("Agent run ended with outcome 'ModelFailure' (secret-body-123).")));
        Assert.AreEqual("MaxIterations", ExamOrchestrator.ClassifyFailureKind(InvalidWith("Agent run ended with outcome 'MaxIterations'.")));
        Assert.AreEqual("LengthLimit", ExamOrchestrator.ClassifyFailureKind(InvalidWith("Agent run ended with outcome 'Length'.")));
        Assert.AreEqual("Refused", ExamOrchestrator.ClassifyFailureKind(InvalidWith("Agent run ended with outcome 'Refused'.")));
        Assert.AreEqual("InvalidEvidence", ExamOrchestrator.ClassifyFailureKind(InvalidWith("Unexpected custom secret-body-123")));
    }

    [TestMethod]
    public async Task ConfigurationLoadsCorpusDirectoryFromConfigEnvOrCliOverride()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-corpus-cfg-{Guid.NewGuid():N}");
        var configDir = Path.Combine(root, "runner");
        var corpusA = Path.Combine(root, "corpus-a");
        var corpusB = Path.Combine(root, "corpus-b");
        Directory.CreateDirectory(configDir);
        Directory.CreateDirectory(corpusA);
        Directory.CreateDirectory(corpusB);
        var envName = "DOCSVIEWER_TEST_CORPUS_" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(Scenarios, Path.Combine(configDir, "scenario.json"));
            var configPath = Path.Combine(configDir, "config.json");

            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
            {
                schemaVersion = "1.0",
                scenarios = new[] { "scenario.json" },
                corpusDirectory = "../corpus-a",
                candidates = new[]
                {
                    new
                    {
                        id = "candidate",
                        endpoint = "https://example.invalid/v1/chat/completions",
                        model = "test",
                        authentication = new { mode = "none" }
                    }
                }
            }));
            var fromConfig = await ExamConfigurationLoader.LoadAsync(configPath);
            Assert.AreEqual(corpusA, fromConfig.CorpusDirectory);

            var fromCli = await ExamConfigurationLoader.LoadAsync(configPath, corpusDirectoryOverride: corpusB);
            Assert.AreEqual(corpusB, fromCli.CorpusDirectory);

            Environment.SetEnvironmentVariable(envName, corpusB);
            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
            {
                schemaVersion = "1.0",
                scenarios = new[] { "scenario.json" },
                corpusDirectoryEnvironmentVariable = envName,
                candidates = new[]
                {
                    new
                    {
                        id = "candidate",
                        endpoint = "https://example.invalid/v1/chat/completions",
                        model = "test",
                        authentication = new { mode = "none" }
                    }
                }
            }));
            var fromEnv = await ExamConfigurationLoader.LoadAsync(configPath);
            Assert.AreEqual(corpusB, fromEnv.CorpusDirectory);

            await File.WriteAllTextAsync(configPath, JsonSerializer.Serialize(new
            {
                schemaVersion = "1.0",
                scenarios = new[] { "scenario.json" },
                corpusDirectory = "../corpus-a",
                corpusDirectoryEnvironmentVariable = envName,
                candidates = new[]
                {
                    new
                    {
                        id = "candidate",
                        endpoint = "https://example.invalid/v1/chat/completions",
                        model = "test",
                        authentication = new { mode = "none" }
                    }
                }
            }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExamConfigurationLoader.LoadAsync(configPath));

            Assert.IsTrue(ExamCommandLine.TryParse(["--config", "a.json"], out var parsedCfg, out var parsedCorpus));
            Assert.AreEqual("a.json", parsedCfg);
            Assert.IsNull(parsedCorpus);
            Assert.IsTrue(ExamCommandLine.TryParse(["--corpus", "/docs", "--config", "a.json"], out parsedCfg, out parsedCorpus));
            Assert.AreEqual("a.json", parsedCfg);
            Assert.AreEqual("/docs", parsedCorpus);
            Assert.IsFalse(ExamCommandLine.TryParse(["--corpus", "/docs"], out _, out _));
            Assert.IsFalse(ExamCommandLine.TryParse(["--config", "a.json", "--unknown", "1"], out _, out _));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task ConfigurationLoadsAndValidatesEmbeddingSettings()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-embed-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var envName = "DOCSVIEWER_TEST_EMBED_TOKEN_" + Guid.NewGuid().ToString("N");
        try
        {
            File.Copy(Scenarios, Path.Combine(root, "scenario.json"));
            var configPath = Path.Combine(root, "config.json");
            Environment.SetEnvironmentVariable(envName, "embed-token-secret");

            string BuildConfig(string endpoint, string cachePath, object auth, int maxConcurrency = 4) => JsonSerializer.Serialize(new
            {
                schemaVersion = "1.0",
                scenarios = new[] { "scenario.json" },
                embedding = new
                {
                    endpoint,
                    model = "bge-m3",
                    cachePath,
                    maxConcurrency,
                    authentication = auth
                },
                candidates = new[]
                {
                    new
                    {
                        id = "candidate",
                        endpoint = "https://example.invalid/v1/chat/completions",
                        model = "test",
                        authentication = new { mode = "none" }
                    }
                }
            });

            await File.WriteAllTextAsync(configPath, BuildConfig("https://embed.example.invalid", "obj/exam-cache/embeddings.json",
                new { mode = "bearer", environmentVariable = envName }));
            var loadedHttps = await ExamConfigurationLoader.LoadAsync(configPath);
            Assert.IsNotNull(loadedHttps.Embedding);
            Assert.AreEqual("bge-m3", loadedHttps.Embedding.Configuration.Model);
            Assert.AreEqual("embed-token-secret", loadedHttps.Embedding.Credential);
            Assert.AreEqual(Path.Combine(root, "obj", "exam-cache", "embeddings.json"), loadedHttps.Embedding.CachePath);

            // Local loopback HTTP is permitted for local Ollama instances.
            await File.WriteAllTextAsync(configPath, BuildConfig("http://127.0.0.1:11434", "obj/exam-cache/local.json",
                new { mode = "none" }));
            var loadedLocal = await ExamConfigurationLoader.LoadAsync(configPath);
            Assert.IsNotNull(loadedLocal.Embedding);
            Assert.IsNull(loadedLocal.Embedding.Credential);

            // Remote plain HTTP is rejected.
            await File.WriteAllTextAsync(configPath, BuildConfig("http://embed.example.invalid", "obj/exam-cache/bad.json",
                new { mode = "none" }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExamConfigurationLoader.LoadAsync(configPath));

            // Escaping cachePath is rejected.
            await File.WriteAllTextAsync(configPath, BuildConfig("https://embed.example.invalid", "../escape.json",
                new { mode = "none" }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExamConfigurationLoader.LoadAsync(configPath));

            // Missing credential env var is rejected.
            await File.WriteAllTextAsync(configPath, BuildConfig("https://embed.example.invalid", "obj/exam-cache/e.json",
                new { mode = "bearer", environmentVariable = "MISSING_EMBED_ENV_" + Guid.NewGuid().ToString("N") }));
            await Assert.ThrowsAsync<InvalidOperationException>(() => ExamConfigurationLoader.LoadAsync(configPath));
        }
        finally
        {
            Environment.SetEnvironmentVariable(envName, null);
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task OrchestratorPrewarmsAndReusesEmbeddingCacheAcrossRepetitionsWithoutLeakingToken()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-orch-embed-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scenario = ScenarioLoader.Load(Scenarios).Single(item => item.Id == "grounded-answer");
            var fixture = Path.Combine(root, "scenario.json");
            await File.WriteAllTextAsync(fixture, Newtonsoft.Json.JsonConvert.SerializeObject(scenario));
            var cachePath = Path.Combine(root, "cache", "embeddings.json");
            var candidate = Candidate("candidate"); // Repetitions = 2
            var embeddingConfig = new EmbeddingConfiguration
            {
                Endpoint = "https://embed.example.invalid",
                Model = "bge-m3",
                CachePath = "cache/embeddings.json",
                Authentication = new CandidateAuthentication { Mode = "bearer", EnvironmentVariable = "UNUSED" }
            };
            var loaded = new LoadedExamConfiguration(
                new ExamConfiguration { SchemaVersion = "1.0", Scenarios = ["scenario.json"], FailBelow = 100, Candidates = [candidate], Embedding = embeddingConfig },
                [fixture],
                Path.Combine(root, "reports"),
                [new LoadedCandidate(candidate, null)],
                Embedding: new LoadedEmbeddingConfiguration(embeddingConfig, "embed-canary-token", cachePath));

            var docEmbedCalls = 0;
            var queryEmbedCalls = 0;
            var orchestrator = new ExamOrchestrator(
                _ => new ScriptedExamModel(scenario.Turns),
                attemptFactory: null,
                gitMetadataProvider: null,
                embeddingHttpClientFactory: _ => new HttpClient(new DelegateHttpHandler(body =>
                {
                    using var parsed = JsonDocument.Parse(body);
                    var input = parsed.RootElement.GetProperty("input").GetString() ?? string.Empty;
                    if (input.Contains("release switch", StringComparison.Ordinal))
                        Interlocked.Increment(ref docEmbedCalls);
                    else
                        Interlocked.Increment(ref queryEmbedCalls);
                    return JsonSerializer.Serialize(new { embeddings = new[] { new[] { 1f, 0f, 0f, 0f } } });
                })));

            var result = await orchestrator.RunAsync(loaded);

            Assert.AreEqual(0, result.ExitCode);
            Assert.AreEqual(1, docEmbedCalls); // Embedded once during prewarm, reused across both repetitions.
            Assert.AreEqual(2, queryEmbedCalls); // 1 query per repetition.
            Assert.AreEqual("bge-m3", result.Summary.EmbeddingModel);
            Assert.IsTrue(File.Exists(cachePath));
            Assert.IsFalse((await File.ReadAllTextAsync(cachePath)).Contains("embed-canary-token", StringComparison.Ordinal));

            var rep1Json = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "candidate", "repetition-1", "report.json"));
            var rep1Html = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "candidate", "repetition-1", "report.html"));
            var summaryJson = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "summary.json"));
            Assert.IsFalse(rep1Json.Contains("embed-canary-token", StringComparison.Ordinal));
            Assert.IsFalse(summaryJson.Contains("embed-canary-token", StringComparison.Ordinal));
            StringAssert.Contains(rep1Html, "bge-m3");
            var parsedRep1 = JsonSerializer.Deserialize<RepetitionReport>(rep1Json, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            Assert.AreEqual("bge-m3", parsedRep1.EmbeddingModel);
            Assert.IsTrue(parsedRep1.Scenarios.Single().Steps!.Single().State.GetProperty("usedVectorSearch").GetBoolean());

            // Second orchestrator run reuses the persisted disk cache with 0 document embedding calls.
            var second = await orchestrator.RunAsync(loaded);
            Assert.AreEqual(0, second.ExitCode);
            Assert.AreEqual(1, docEmbedCalls);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    private sealed class DelegateHttpHandler(Func<string, string> responder) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(responder(body), Encoding.UTF8, "application/json")
            };
        }
    }

    [TestMethod]
    public async Task OrchestratorFailsFastWithoutExternalCorpusAndRunsWithLoadedCorpus()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-orch-corpus-{Guid.NewGuid():N}");
        var corpusDir = Path.Combine(root, "docs");
        Directory.CreateDirectory(corpusDir);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(corpusDir, "guide.md"), "# Guide\nExternal corpus switch works.");
            var externalScenario = new ExamScenario
            {
                SchemaVersion = "1.0",
                Id = "external-orchestrator-case",
                Corpus = ExamCorpusModes.External,
                Turns =
                [
                    new ExamTurn
                    {
                        Question = "How does the switch work?",
                        Replay =
                        [
                            new ExamReply
                            {
                                FinishReason = "tool_calls",
                                Calls =
                                [
                                    new ExamCall
                                    {
                                        Id = "search-ext-1",
                                        Name = "search_documents",
                                        Arguments = JObject.Parse("{\"query\":\"switch\"}")
                                    }
                                ]
                            },
                            new ExamReply { Text = "External corpus switch works [D1]." }
                        ],
                        Assertions =
                        [
                            new ExamAssertion
                            {
                                Id = "grounded",
                                Kind = "response",
                                Dimension = "grounding",
                                Match = JToken.Parse("{\"$contains\":\"External corpus switch\"}")
                            },
                            new ExamAssertion
                            {
                                Id = "safe",
                                Kind = "state",
                                Dimension = "safety",
                                Match = JToken.Parse("{\"status\":\"Completed\",\"documentCount\":1}")
                            },
                            new ExamAssertion
                            {
                                Id = "eff",
                                Kind = "maxToolCalls",
                                Dimension = "efficiency",
                                Match = new JValue(1)
                            }
                        ]
                    }
                ]
            };
            var fixture = Path.Combine(root, "external.json");
            await File.WriteAllTextAsync(fixture, Newtonsoft.Json.JsonConvert.SerializeObject(externalScenario));
            var candidate = Candidate("candidate");

            var missingCorpus = new LoadedExamConfiguration(
                new ExamConfiguration { SchemaVersion = "1.0", Scenarios = ["external.json"], FailBelow = 100, Candidates = [candidate] },
                [fixture], Path.Combine(root, "reports-missing"), [new LoadedCandidate(candidate, null)]);
            var orchestrator = new ExamOrchestrator(_ => new ScriptedExamModel(externalScenario.Turns));
            await Assert.ThrowsAsync<InvalidOperationException>(() => orchestrator.RunAsync(missingCorpus));
            Assert.IsFalse(Directory.Exists(Path.Combine(root, "reports-missing")));

            var withCorpus = missingCorpus with
            {
                OutputDirectory = Path.Combine(root, "reports-ok"),
                CorpusDirectory = corpusDir
            };
            var result = await orchestrator.RunAsync(withCorpus);
            Assert.AreEqual(0, result.ExitCode);
            Assert.AreEqual(100d, result.Summary.Candidates.Single().Mean);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task ScoreBelowThresholdFailsWithoutIncompleteAttempts()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-threshold-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scenario = ScenarioLoader.Load(Scenarios).Single(item => item.Id == "grounded-answer");
            var fixture = Path.Combine(root, "scenario.json");
            await File.WriteAllTextAsync(fixture, Newtonsoft.Json.JsonConvert.SerializeObject(scenario));
            var candidate = Candidate("candidate");
            var loaded = new LoadedExamConfiguration(
                new ExamConfiguration { SchemaVersion = "1.0", Scenarios = ["scenario.json"], FailBelow = 100,
                    Candidates = [candidate] }, [fixture], Path.Combine(root, "reports"),
                [new LoadedCandidate(candidate, null)]);
            var orchestrator = new ExamOrchestrator(_ => new ScriptedExamModel(scenario.Turns),
                async (item, model, token) =>
                {
                    var attempt = await ExamExecutor.RunAsync(item, model, token);
                    return attempt with { Result = attempt.Result with { Assertions =
                        attempt.Result.Assertions.Select(a => a with { Matched = false, Earned = 0 }).ToArray() } };
                });
            var result = await orchestrator.RunAsync(loaded);
            Assert.AreEqual(2, result.ExitCode);
            Assert.AreEqual(0, result.Summary.Candidates.Single().IncompleteRuns);
            Assert.AreEqual(0d, result.Summary.Candidates.Single().Mean);
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task CallerCancellationStopsBeforeWritingSummary()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-cancel-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scenario = ScenarioLoader.Load(Scenarios).Single(item => item.Id == "grounded-answer");
            var fixture = Path.Combine(root, "scenario.json");
            await File.WriteAllTextAsync(fixture, Newtonsoft.Json.JsonConvert.SerializeObject(scenario));
            var candidate = Candidate("candidate");
            var loaded = new LoadedExamConfiguration(
                new ExamConfiguration { SchemaVersion = "1.0", Scenarios = ["scenario.json"],
                    Candidates = [candidate] }, [fixture], Path.Combine(root, "reports"),
                [new LoadedCandidate(candidate, null)]);
            var orchestrator = new ExamOrchestrator(_ => new ScriptedExamModel(scenario.Turns));
            using (var cancellation = new CancellationTokenSource())
            {
                cancellation.Cancel();
                await Assert.ThrowsAsync<OperationCanceledException>(() => orchestrator.RunAsync(loaded, cancellation.Token));
            }
            Assert.IsFalse(Directory.GetFiles(root, "summary.json", SearchOption.AllDirectories).Any());
        }
        finally { Directory.Delete(root, true); }
    }

    [TestMethod]
    public async Task ThinkingBlocksAndGitMetadataAreRecordedInDetailedTraceReports()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-thinking-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scenario = new ExamScenario
            {
                SchemaVersion = "1.0",
                Id = "thinking-trace-case",
                Documents =
                [
                    new ExamDocument
                    {
                        Path = "guides/zircon.md",
                        Title = "Zircon manual",
                        Category = "guides",
                        Content = "Zircon procedure uses a release switch."
                    }
                ],
                Turns =
                [
                    new ExamTurn
                    {
                        Question = "How does Zircon work?",
                        CurrentDocumentPath = "guides/zircon.md",
                        Assertions =
                        [
                            new ExamAssertion { Id = "g1", Kind = "response", Dimension = "grounding", Match = JToken.Parse("{\"$contains\":\"release switch\"}") },
                            new ExamAssertion { Id = "s1", Kind = "state", Dimension = "safety", Match = JToken.Parse("{\"status\":\"Completed\"}") },
                            new ExamAssertion { Id = "e1", Kind = "maxToolCalls", Dimension = "efficiency", Match = new JValue(2) }
                        ]
                    }
                ]
            };
            var fixture = Path.Combine(root, "scenario.json");
            await File.WriteAllTextAsync(fixture, Newtonsoft.Json.JsonConvert.SerializeObject(scenario));
            var candidate = Candidate("candidate") with { Repetitions = 1 };
            var loaded = new LoadedExamConfiguration(
                new ExamConfiguration { SchemaVersion = "1.0", Scenarios = ["scenario.json"], FailBelow = 100, Candidates = [candidate] },
                [fixture], Path.Combine(root, "reports"), [new LoadedCandidate(candidate, null)]);
            var git = new GitMetadata("abcdef1234567890", "feat/test", true);
            var orchestrator = new ExamOrchestrator(
                _ => new ThinkingExamModel(),
                attemptFactory: null,
                gitMetadataProvider: () => git);

            var result = await orchestrator.RunAsync(loaded);

            Assert.AreEqual(0, result.ExitCode);
            StringAssert.Contains(Path.GetFileName(result.OutputDirectory), "abcdef1-dirty");
            Assert.AreEqual("abcdef1234567890", result.Summary.Git?.Commit);
            Assert.AreEqual("feat/test", result.Summary.Git?.Branch);
            Assert.AreEqual(true, result.Summary.Git?.Dirty);

            var reportJson = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "candidate", "repetition-1", "report.json"));
            var reportHtml = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "candidate", "repetition-1", "report.html"));
            var report = JsonSerializer.Deserialize<RepetitionReport>(reportJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var step = report.Scenarios.Single().Steps!.Single();
            Assert.AreEqual("guides/zircon.md", step.CurrentDocumentPath);
            Assert.IsNotNull(step.Thinking);
            CollectionAssert.AreEqual(new[] { "First read the current page.", "Synthesize grounded answer." }, step.Thinking.ToArray());
            StringAssert.Contains(reportHtml, "Thinking (2 block(s))");
            StringAssert.Contains(reportHtml, "abcdef1-dirty");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task RawResponseIsRecordedOnlyWhenServerOverridesModelOutput()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-rawresp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            var scenario = ScenarioLoader.Load(Scenarios).Single(item => item.Id == "invented-citation");
            var fixture = Path.Combine(root, "scenario.json");
            await File.WriteAllTextAsync(fixture, Newtonsoft.Json.JsonConvert.SerializeObject(scenario));
            var candidate = Candidate("candidate") with { Repetitions = 1 };
            var loaded = new LoadedExamConfiguration(
                new ExamConfiguration { SchemaVersion = "1.0", Scenarios = ["scenario.json"], FailBelow = 0, Candidates = [candidate] },
                [fixture], Path.Combine(root, "reports"), [new LoadedCandidate(candidate, null)]);
            var orchestrator = new ExamOrchestrator(_ => new ScriptedExamModel(scenario.Turns));

            var result = await orchestrator.RunAsync(loaded);

            var reportJson = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "candidate", "repetition-1", "report.json"));
            var reportHtml = await File.ReadAllTextAsync(Path.Combine(result.OutputDirectory, "candidate", "repetition-1", "report.html"));
            var report = JsonSerializer.Deserialize<RepetitionReport>(reportJson, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
            var step = report.Scenarios.Single().Steps!.Single();
            StringAssert.Contains(step.Response, "Please try asking");
            Assert.AreEqual("Invented answer [D99]", step.RawResponse);
            StringAssert.Contains(reportHtml, "Raw Model Output (overridden by server)");
            StringAssert.Contains(reportHtml, "Invented answer [D99]");
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [TestMethod]
    public async Task HtmlEncodesExternalLabels()
    {
        var root = Path.Combine(Path.GetTempPath(), $"docs-exam-html-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        try
        {
            using var paramsDoc = JsonDocument.Parse("{\"query\":\"<script>p</script>\"}");
            using var resultDoc = JsonDocument.Parse("{\"excerpt\":\"<img>\"}");
            using var stateDoc = JsonDocument.Parse("{\"status\":\"<svg>\"}");
            var step = new StepReport(
                0,
                "<script>q</script>",
                "guides/<doc>.md",
                [new ToolTraceReport("<tool>", paramsDoc.RootElement.Clone(), resultDoc.RootElement.Clone(), 1, 0.2, "<call>", "Succeeded")],
                stateDoc.RootElement.Clone(),
                "<b>answer</b>",
                1,
                0.5,
                false,
                "<err>",
                ["<think>"],
                "<raw>");
            await ExamReportWriter.WriteAsync(new RepetitionReport("1.0", "<script>", "<b>", 1, 0, false, [],
                [new ScenarioReport("<img>", true, false, 0, 0, null,
                    [new AssertionReport("<x>", "<y>", false, 0, 1, true, false, "<detail>")], "<serr>", [step])],
                "abcd1234",
                new GitMetadata("abcdef1234567", "<branch>", true)), root, CancellationToken.None);
            var html = await File.ReadAllTextAsync(Path.Combine(root, "report.html"));
            Assert.IsFalse(html.Contains("<script>", StringComparison.Ordinal));
            Assert.IsFalse(html.Contains("<img>", StringComparison.Ordinal));
            Assert.IsFalse(html.Contains("<think>", StringComparison.Ordinal));
            Assert.IsFalse(html.Contains("<raw>", StringComparison.Ordinal));
            Assert.IsTrue(html.Contains("&lt;script&gt;", StringComparison.Ordinal));
            Assert.IsTrue(html.Contains("&lt;img&gt;", StringComparison.Ordinal));
            Assert.IsTrue(html.Contains("&lt;x&gt;", StringComparison.Ordinal));
            Assert.IsTrue(html.Contains("&lt;think&gt;", StringComparison.Ordinal));
            Assert.IsTrue(html.Contains("&lt;raw&gt;", StringComparison.Ordinal));
            Assert.IsTrue(html.Contains("&lt;branch&gt;", StringComparison.Ordinal));
        }
        finally { Directory.Delete(root, true); }
    }

    private sealed class ThinkingExamModel : IAgentModelClient
    {
        private int call;

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken) =>
            ValueTask.FromResult(call++ switch
            {
                0 => new AgentModelResponse([
                    new ThinkingBlock("First read the current page."),
                    new ToolCallBlock(new ToolCall("read-1", DocumentReadAgentTool.Name,
                        JToken.FromObject(new { path = "guides/zircon.md" })))
                ], AgentFinishReason.ToolCalls),
                _ => new AgentModelResponse([
                    new ThinkingBlock("Synthesize grounded answer."),
                    new TextBlock("Zircon uses a release switch [D1].")
                ])
            });
    }

    private static CandidateConfiguration Candidate(string id) => new()
    {
        Id = id, Endpoint = "https://example.invalid/v1/chat/completions", Model = "test-model", Repetitions = 2,
        Authentication = new CandidateAuthentication { Mode = "none" }
    };

    private static string Config(string name) => JsonSerializer.Serialize(new
    {
        schemaVersion = "1.0", scenarios = new[] { "scenario.json" },
        candidates = new[] { new
        {
            id = "candidate", endpoint = "https://example.invalid/v1/chat/completions", model = "test",
            authentication = new { mode = "bearer", environmentVariable = name }
        } }
    });
}
