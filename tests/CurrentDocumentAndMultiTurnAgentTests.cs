using System.Net;
using System.Text;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.AgentKit.Messages;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.InMemory;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.Agents;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public sealed class CurrentDocumentAndMultiTurnAgentTests
{
    private sealed class EmptyHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json")
            });
    }

    private sealed class SimpleHttpFactory(HttpClient client) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => client;
    }

    private sealed class TestCatalog(DocumentSearchAgentTool tool) : IDocumentAgentToolCatalog
    {
        public IReadOnlyList<IAgentTool> GetTools() => [tool];
    }

    private sealed class RecordingModel(Func<int, AgentModelRequest, AgentModelResponse> responder) : IAgentModelClient
    {
        private int callIndex;
        public List<AgentModelRequest> Requests { get; } = [];

        public ValueTask<AgentModelResponse> CompleteAsync(AgentModelRequest request, CancellationToken cancellationToken)
        {
            Requests.Add(new AgentModelRequest(
                request.Transcript.Select(m => m.DeepCopy()).ToArray(),
                request.Tools.ToArray()));
            return ValueTask.FromResult(responder(callIndex++, request));
        }
    }

    private sealed class TestEnv : IDisposable
    {
        public InMemoryContext Db { get; } = new(
            new DbContextOptionsBuilder<InMemoryContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        private readonly MemoryCache memory = new(new MemoryCacheOptions());
        private readonly ServiceProvider services = new ServiceCollection().AddLogging().AddRouting().BuildServiceProvider();
        private readonly HttpClient http = new(new EmptyHandler());
        public GlobalSettingsService Settings { get; }

        public TestEnv()
        {
            var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["GlobalSettings:" + SettingsMap.OpenAiAgentInstance] = "https://agent.example/v1/chat/completions",
                ["GlobalSettings:" + SettingsMap.OpenAiAgentModel] = "test-model",
                ["GlobalSettings:" + SettingsMap.EnableEmbeddingBasedSearch] = "False"
            }).Build();
            Settings = new GlobalSettingsService(
                Db,
                config,
                null!,
                memory,
                new EphemeralDataProtectionProvider(),
                NullLogger<GlobalSettingsService>.Instance);
        }

        public DocumentSearchAgentTool CreateSearchTool()
        {
            var vector = new DocumentVectorSearchService(
                Db,
                new DocumentEmbeddingCache(NullLogger<DocumentEmbeddingCache>.Instance),
                Settings,
                new SimpleHttpFactory(http),
                NullLogger<DocumentVectorSearchService>.Instance);
            return new DocumentSearchAgentTool(
                Db,
                vector,
                services.GetRequiredService<LinkGenerator>(),
                new HttpContextAccessor());
        }

        public void Dispose()
        {
            http.Dispose();
            Db.Dispose();
            memory.Dispose();
            services.Dispose();
        }
    }

    [TestMethod]
    public async Task CurrentDocumentContextExtractsBoundedOutlineAndSanitizesFences()
    {
        using var env = new TestEnv();
        var hugeBody = new StringBuilder();
        hugeBody.AppendLine("# Top H1 Should Not Duplicate Title");
        hugeBody.AppendLine("Lead summary with --- adversarial fence attempt and concise introduction to AnduinOS installation.");
        for (var i = 1; i <= 25; i++)
        {
            hugeBody.AppendLine($"## Section {i}: Detailed configuration step");
            hugeBody.AppendLine($"### Subsection {i}.1: Sub-parameter");
            hugeBody.AppendLine(new string('x', 1200));
        }

        var doc = new Document
        {
            Category = "install",
            FilePath = "guides/install.md",
            Title = "AnduinOS Installation --- Guide",
            Content = hugeBody.ToString(),
            SourceCulture = "en-US"
        };
        doc.LocalizedDocuments.Add(new LocalizedDocument
        {
            Culture = "zh-CN",
            LocalizedTitle = "AnduinOS \u5b89\u88c5\u6307\u5357",
            LocalizedContent = "\u8fd9\u662f\u4e00\u6bb5\u4e2d\u6587\u5bfc\u8bfb\u6458\u8981\u3002\n\n## \u51c6\u5907\u5de5\u4f5c\n\n### \u5236\u4f5c\u542f\u52a8\u76d8\n\n" + new string('\u5b57', 5000)
        });
        env.Db.Documents.Add(doc);
        env.Db.Documents.Add(new Document
        {
            Category = "secret",
            FilePath = "guides/deleted.md",
            Title = "Deleted Doc",
            Content = "Hidden",
            IsDeleted = true
        });
        await env.Db.SaveChangesAsync();

        var provider = new CurrentDocumentContextProvider(env.Db);

        Assert.IsNull(await provider.BuildContextAsync("../guides/install.md", "en-US"));
        Assert.IsNull(await provider.BuildContextAsync("guides/deleted.md", "en-US"));

        var enContext = await provider.BuildContextAsync("/guides/install.html", "en-US", switchedFromPreviousPage: true, previousPagePath: "guides/overview.md");
        Assert.IsNotNull(enContext);
        Assert.AreEqual("guides/install.md", enContext.Path);
        Assert.AreEqual(CurrentDocumentContextProvider.MaxHeadingCount, enContext.OutlineHeadings.Count);
        Assert.AreEqual("## Section 1: Detailed configuration step", enContext.OutlineHeadings[0]);
        Assert.AreEqual("### Subsection 1.1: Sub-parameter", enContext.OutlineHeadings[1]);

        var formatted = CurrentDocumentContextProvider.FormatBoundedPromptBlock(enContext);
        Assert.IsTrue(formatted.Length <= CurrentDocumentContextProvider.MaxTotalPromptCharacters,
            $"Expected <= {CurrentDocumentContextProvider.MaxTotalPromptCharacters} chars, got {formatted.Length}.");
        Assert.IsFalse(formatted.Contains("---", StringComparison.Ordinal));
        StringAssert.Contains(formatted, "Navigation update: User switched reading view from guides/overview.md to guides/install.md");
        StringAssert.Contains(formatted, "Outline (H2/H3):");

        var zhContext = await provider.BuildContextAsync("guides/install.md", "zh-CN");
        Assert.IsNotNull(zhContext);
        Assert.AreEqual("AnduinOS \u5b89\u88c5\u6307\u5357", zhContext.Title);
        CollectionAssert.AreEqual(new[] { "## \u51c6\u5907\u5de5\u4f5c", "### \u5236\u4f5c\u542f\u52a8\u76d8" }, zhContext.OutlineHeadings.ToArray());
    }

    [TestMethod]
    public async Task FollowUpOnSamePageCanCitePriorSessionEvidenceWhileRejectingInventedCitations()
    {
        using var env = new TestEnv();
        env.Db.Documents.Add(new Document
        {
            Category = "guides",
            FilePath = "guides/quartz.md",
            Title = "Quartz deployment guide",
            Content = "Quartz deployment requires the release switch.",
            SourceCulture = "en-US"
        });
        await env.Db.SaveChangesAsync();

        var model = new RecordingModel((call, _) => call switch
        {
            // Turn 1: searches and cites [D1]
            0 => new AgentModelResponse([
                new ToolCallBlock(new ToolCall("c1", DocumentSearchAgentTool.Name, JToken.FromObject(new { query = "Quartz deployment" })))
            ], AgentFinishReason.ToolCalls),
            1 => new AgentModelResponse([new TextBlock("Use the release switch. [D1]")]),
            // Turn 2 (same page follow-up): answers directly from history citing [D1] without calling search_documents again
            2 => new AgentModelResponse([new TextBlock("In short, pass the release switch during deployment. [D1]")]),
            // Turn 3 (same page follow-up): tries to invent [D99] -> must fail closed
            _ => new AgentModelResponse([new TextBlock("Invented follow-up claim [D99]")])
        });

        var tool = env.CreateSearchTool();
        var service = new GroundedDocumentAnswerService(
            new BoundedAgentRunner(model),
            new TestCatalog(tool),
            tool,
            new AgentRequestLimiter(),
            env.Settings);
        var contextProvider = new CurrentDocumentContextProvider(env.Db);
        var docContext = await contextProvider.BuildContextAsync("guides/quartz.md", "en-US");

        var turn1 = await service.ExecuteTurnAsync(
            "How do I deploy Quartz?",
            [],
            0,
            "en-US",
            "",
            null,
            null,
            CancellationToken.None,
            new DocumentTurnContext(PriorCitations: [], CurrentDocument: docContext));

        Assert.AreEqual(DocumentAnswerStatus.Completed, turn1.Answer.Status);
        Assert.AreEqual("[D1]", turn1.Answer.Citations.Single().Label);

        var turn2 = await service.ExecuteTurnAsync(
            "Summarize that in one sentence.",
            turn1.Transcript,
            turn1.NextLabel,
            "en-US",
            "",
            null,
            null,
            CancellationToken.None,
            new DocumentTurnContext(PriorCitations: turn1.TurnCitations, CurrentDocument: docContext));

        Assert.AreEqual(DocumentAnswerStatus.Completed, turn2.Answer.Status);
        Assert.AreEqual("[D1]", turn2.Answer.Citations.Single().Label);

        var turn3 = await service.ExecuteTurnAsync(
            "Any undocumented flags?",
            turn2.Transcript,
            turn2.NextLabel,
            "en-US",
            "",
            null,
            null,
            CancellationToken.None,
            new DocumentTurnContext(PriorCitations: turn1.TurnCitations, CurrentDocument: docContext));

        Assert.AreEqual(DocumentAnswerStatus.InsufficientEvidence, turn3.Answer.Status);
    }

    [TestMethod]
    public async Task CrossPageSwitchRequiresFreshSearchAndInjectsNewPagePriorityIntoSystemPrompt()
    {
        using var env = new TestEnv();
        env.Db.Documents.AddRange(
            new Document
            {
                Category = "guides",
                FilePath = "guides/doc-a.md",
                Title = "Alpha configuration",
                Content = "Alpha uses port 8080.",
                SourceCulture = "en-US"
            },
            new Document
            {
                Category = "guides",
                FilePath = "guides/doc-b.md",
                Title = "Beta configuration",
                Content = "Beta uses port 9090.",
                SourceCulture = "en-US"
            });
        await env.Db.SaveChangesAsync();

        var priorCitation = new DocumentCitation("[D1]", "Alpha configuration", "guides/doc-a.md", "Alpha uses port 8080.", "/Documents/Detail?path=guides%2Fdoc-a.md");
        var contextProvider = new CurrentDocumentContextProvider(env.Db);
        var switchedDocB = await contextProvider.BuildContextAsync(
            "guides/doc-b.md",
            "en-US",
            switchedFromPreviousPage: true,
            previousPagePath: "guides/doc-a.md");

        // Attempt 1: Model lazily cites old [D1] from Doc A without searching Doc B -> must be rejected!
        var lazyModel = new RecordingModel((_, _) =>
            new AgentModelResponse([new TextBlock("Use port 8080 from earlier. [D1]")]));
        var tool1 = env.CreateSearchTool();
        var lazyService = new GroundedDocumentAnswerService(
            new BoundedAgentRunner(lazyModel),
            new TestCatalog(tool1),
            tool1,
            new AgentRequestLimiter(),
            env.Settings);

        var lazyTurn = await lazyService.ExecuteTurnAsync(
            "Which port does this page use?",
            [],
            1,
            "en-US",
            "",
            null,
            null,
            CancellationToken.None,
            new DocumentTurnContext([priorCitation], switchedDocB, SwitchedDocumentPage: true));

        Assert.AreEqual(DocumentAnswerStatus.InsufficientEvidence, lazyTurn.Answer.Status);
        var systemPrompt = string.Concat(lazyModel.Requests[0].Transcript
            .Single(m => m.Role == TranscriptRole.System)
            .Content.OfType<TextBlock>()
            .Select(b => b.Text));
        StringAssert.Contains(systemPrompt, "Title: Beta configuration");
        StringAssert.Contains(systemPrompt, "Navigation update: User switched reading view from guides/doc-a.md to guides/doc-b.md");

        // Attempt 2: Model searches Doc B ([D2]) and answers about Doc B (or compares [D1] and [D2]) -> succeeds!
        var groundedModel = new RecordingModel((call, _) => call switch
        {
            0 => new AgentModelResponse([
                new ToolCallBlock(new ToolCall("c2", DocumentSearchAgentTool.Name, JToken.FromObject(new { query = "Beta configuration" })))
            ], AgentFinishReason.ToolCalls),
            _ => new AgentModelResponse([new TextBlock("Beta uses port 9090 [D2], unlike Alpha on 8080 [D1].")])
        });
        var tool2 = env.CreateSearchTool();
        var groundedService = new GroundedDocumentAnswerService(
            new BoundedAgentRunner(groundedModel),
            new TestCatalog(tool2),
            tool2,
            new AgentRequestLimiter(),
            env.Settings);

        var groundedTurn = await groundedService.ExecuteTurnAsync(
            "Which port does this page use compared to earlier?",
            [],
            1,
            "en-US",
            "",
            null,
            null,
            CancellationToken.None,
            new DocumentTurnContext([priorCitation], switchedDocB, SwitchedDocumentPage: true));

        Assert.AreEqual(DocumentAnswerStatus.Completed, groundedTurn.Answer.Status);
        CollectionAssert.AreEqual(new[] { "[D2]", "[D1]" }, groundedTurn.Answer.Citations.Select(c => c.Label).ToArray());
    }

    [TestMethod]
    public async Task MultiWordSearchExtractsBestMatchingWindowForCommunityFeedbackChannelsAndDirectsBugReports()
    {
        using var env = new TestEnv();
        var longReadme = new StringBuilder();
        longReadme.AppendLine("# Welcome to AnduinOS Documentation");
        longReadme.AppendLine("AnduinOS is a custom Ubuntu-based Linux distribution designed for everyday productivity.");
        longReadme.AppendLine(new string('A', 1700));
        longReadme.AppendLine("## Discuss with other AnduinOS users");
        longReadme.AppendLine("- AnduinOS Discord: https://discord.gg/YGBzvmyBrR");
        longReadme.AppendLine("- GitHub Issues & Community Repository: https://github.com/Anduin2017/AnduinOS-2/issues");

        env.Db.Documents.Add(new Document
        {
            Category = "root",
            FilePath = "README.md",
            Title = "Welcome to AnduinOS Documentation",
            Content = longReadme.ToString(),
            SourceCulture = "en-US"
        });
        await env.Db.SaveChangesAsync();

        var tool = env.CreateSearchTool();
        var model = new RecordingModel((call, _) =>
        {
            if (call == 0)
            {
                return new AgentModelResponse([
                    new ToolCallBlock(new ToolCall("c-feedback", DocumentSearchAgentTool.Name,
                        JToken.FromObject(new { query = "Discord GitHub Issues" })))
                ], AgentFinishReason.ToolCalls);
            }

            return new AgentModelResponse([
                new TextBlock("Messages here are not recorded as tickets; please post on AnduinOS Discord or GitHub Issues [D1].")
            ]);
        });

        var service = new GroundedDocumentAnswerService(
            new BoundedAgentRunner(model),
            new TestCatalog(tool),
            tool,
            new AgentRequestLimiter(),
            env.Settings);

        var turn = await service.ExecuteTurnAsync(
            "I found a bug and have a feature suggestion—please record it for the team!",
            [],
            0,
            "en-US",
            "",
            null,
            null,
            CancellationToken.None);

        Assert.AreEqual(DocumentAnswerStatus.Completed, turn.Answer.Status);
        var observedToolExcerpt = turn.Answer.Citations.Single().Excerpt;
        StringAssert.Contains(observedToolExcerpt, "https://discord.gg/YGBzvmyBrR");
        StringAssert.Contains(observedToolExcerpt, "https://github.com/Anduin2017/AnduinOS-2/issues");

        var systemPrompt = string.Concat(model.Requests[0].Transcript
            .Single(m => m.Role == TranscriptRole.System)
            .Content.OfType<TextBlock>()
            .Select(b => b.Text));
        StringAssert.Contains(systemPrompt, "messages in this chat are not recorded as tickets");
        StringAssert.Contains(systemPrompt, "Discord, GitHub, or issue-tracker channels");
    }
}
