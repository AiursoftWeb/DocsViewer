using System.Globalization;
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
public sealed class DocumentReadAndRetrievalTests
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

        public (DocumentSearchAgentTool Search, DocumentReadAgentTool Read, DocumentAgentToolCatalog Catalog) CreateTools()
        {
            var vector = new DocumentVectorSearchService(
                Db,
                new DocumentEmbeddingCache(NullLogger<DocumentEmbeddingCache>.Instance),
                Settings,
                new SimpleHttpFactory(http),
                NullLogger<DocumentVectorSearchService>.Instance);
            var search = new DocumentSearchAgentTool(
                Db,
                vector,
                services.GetRequiredService<LinkGenerator>(),
                new HttpContextAccessor());
            var read = new DocumentReadAgentTool(Db, search);
            return (search, read, new DocumentAgentToolCatalog(search, read));
        }

        public void Dispose()
        {
            http.Dispose();
            Db.Dispose();
            memory.Dispose();
            services.Dispose();
        }
    }

    private static string BuildLongProDocument()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# AnduinOS Pro");
        sb.AppendLine();
        sb.AppendLine("AnduinOS 2 Pro adds extra protection on top of free AnduinOS 2. Both editions share the same free ISO.");
        sb.AppendLine();
        sb.AppendLine("## What AnduinOS 2 Pro Includes");
        sb.AppendLine();
        // Repeat "AnduinOS", "Pro", and "free" well over 12 times in the opening ~5,200 characters
        // to reproduce the historical 8-hit truncation bug that locked excerpts onto offset 0.
        for (var i = 1; i <= 15; i++)
        {
            sb.AppendLine($"### {i}. Pro Capability {i}");
            sb.AppendLine($"AnduinOS Pro feature {i} builds on the free AnduinOS desktop with extra tooling, management, and verification details. " +
                          new string('x', 240));
            sb.AppendLine();
        }
        sb.AppendLine("## Free vs. Pro Comparison");
        sb.AppendLine("Standard AnduinOS 2 is free forever (GPLv3). AnduinOS 2 Pro is an optional add-on.");
        sb.AppendLine();
        sb.AppendLine("## 30-Day Pro Public Preview");
        sb.AppendLine("You can try AnduinOS 2 Pro for 30 days with no account and no payment required.");
        sb.AppendLine("Use preview activation code `11111-11111-11111-11111` online before February 1, 2027.");
        return sb.ToString();
    }

    [TestMethod]
    public async Task SearchExcerptFindsRareTailSectionPastEightOpeningHitsAndReturnsHeadings()
    {
        using var env = new TestEnv();
        var content = BuildLongProDocument();
        Assert.IsTrue(content.Length > 5000);
        env.Db.Documents.Add(new Document
        {
            Category = "Home",
            Title = "AnduinOS Pro",
            FilePath = "AnduinOS-Pro.md",
            Content = content,
            SourceCulture = "en-US"
        });
        await env.Db.SaveChangesAsync();

        var (search, _, _) = env.CreateTools();
        var raw = (JObject)await search.ExecuteAsync(
            JToken.FromObject(new { query = "Where can we claim the free Pro preview" }),
            CancellationToken.None);

        var first = (JObject)raw["results"]![0]!;
        Assert.AreEqual("[D1]", first.Value<string>("citation"));
        Assert.IsTrue(first.Value<bool>("truncated"));
        Assert.AreEqual(content.Length, first.Value<int>("total_length"));

        var excerpt = first.Value<string>("excerpt")!;
        StringAssert.Contains(excerpt, "11111-11111-11111-11111",
            "Rare tail token ('preview') must beat repeated opening occurrences of 'Pro'/'free'.");

        var headings = first["headings"]!.Values<string>().ToArray();
        CollectionAssert.Contains(headings, "## 30-Day Pro Public Preview");
        CollectionAssert.Contains(headings, "## Free vs. Pro Comparison");
    }

    [TestMethod]
    public async Task ReadDocumentJumpsToTailSectionPaginatesAndSharesCitationCounter()
    {
        using var env = new TestEnv();
        var content = BuildLongProDocument();
        var doc = new Document
        {
            Category = "Home",
            Title = "AnduinOS Pro",
            FilePath = "AnduinOS-Pro.md",
            Content = content,
            SourceCulture = "en-US"
        };
        doc.LocalizedDocuments.Add(new LocalizedDocument
        {
            Culture = "zh-CN",
            LocalizedTitle = "AnduinOS 专业版",
            LocalizedContent = "# AnduinOS 专业版\n\n## 30 天公开预览\n\n激活码 `11111-11111-11111-11111`。"
        });
        env.Db.Documents.Add(doc);
        await env.Db.SaveChangesAsync();

        var (search, read, _) = env.CreateTools();
        var observedEvents = new List<DocumentProcessEvent>();
        search.ConfigureExecution(0, "en-US", "", (ev, _) =>
        {
            observedEvents.Add(ev);
            return ValueTask.CompletedTask;
        });

        // 1. Search returns [D1]
        await search.ExecuteAsync(JToken.FromObject(new { query = "AnduinOS Pro" }), CancellationToken.None);

        // 2. Read by section jumps straight to tail heading and mints [D2]
        var sectionResult = (JObject)await read.ExecuteAsync(
            JToken.FromObject(new { path = "AnduinOS-Pro.md", section = "30-Day Pro Public Preview" }),
            CancellationToken.None);
        Assert.IsTrue(sectionResult.Value<bool>("found"));
        Assert.AreEqual("[D2]", sectionResult.Value<string>("citation"));
        Assert.IsTrue(sectionResult.Value<bool>("matched_section"));
        StringAssert.Contains(sectionResult.Value<string>("content")!, "11111-11111-11111-11111");
        Assert.IsFalse(sectionResult.Value<bool>("has_more"));

        // 3. Read from offset 0 returns first 4000 chars with has_more=true and next_offset=4000 ([D3])
        var page1 = (JObject)await read.ExecuteAsync(
            JToken.FromObject(new { path = "/AnduinOS-Pro.html", offset = 0 }),
            CancellationToken.None);
        Assert.IsTrue(page1.Value<bool>("found"));
        Assert.AreEqual("[D3]", page1.Value<string>("citation"));
        Assert.AreEqual(DocumentReadAgentTool.MaxChunkLength, page1.Value<int>("length"));
        Assert.IsTrue(page1.Value<bool>("has_more"));
        Assert.AreEqual(DocumentReadAgentTool.MaxChunkLength, page1.Value<int>("next_offset"));

        // 4. Read second page reaches end of document ([D4])
        var page2 = (JObject)await read.ExecuteAsync(
            JToken.FromObject(new { path = "AnduinOS-Pro.md", offset = page1.Value<int>("next_offset") }),
            CancellationToken.None);
        Assert.AreEqual("[D4]", page2.Value<string>("citation"));
        Assert.IsFalse(page2.Value<bool>("has_more"));
        StringAssert.Contains(page2.Value<string>("content")!, "11111-11111-11111-11111");

        // All 4 citations share one monotonic counter and bounded excerpts.
        CollectionAssert.AreEqual(new[] { "[D1]", "[D2]", "[D3]", "[D4]" }, search.Citations.Select(c => c.Label).ToArray());
        Assert.IsTrue(search.Citations.All(c => c.Excerpt.Length <= 800));
        Assert.AreEqual(3, observedEvents.Count(e => e.ToolName == DocumentReadAgentTool.Name && e.Status == DocumentProcessEvent.Succeeded));

        // 5. Culture resolution uses localized content when matching executionCulture.
        search.ConfigureExecution(0, "zh-CN", "");
        var zhRead = (JObject)await read.ExecuteAsync(
            JToken.FromObject(new { path = "AnduinOS-Pro.md", section = "30 天公开预览" }),
            CancellationToken.None);
        Assert.AreEqual("AnduinOS 专业版", zhRead.Value<string>("title"));
        StringAssert.Contains(zhRead.Value<string>("content")!, "11111-11111-11111-11111");
    }

    [TestMethod]
    public async Task ReadDocumentRejectsTraversalDeletedMissingAndInvalidArguments()
    {
        using var env = new TestEnv();
        env.Db.Documents.Add(new Document
        {
            Category = "Private",
            Title = "Deleted",
            FilePath = "deleted.md",
            Content = "secret",
            IsDeleted = true
        });
        await env.Db.SaveChangesAsync();

        var (search, read, _) = env.CreateTools();

        var traversal = (JObject)await read.ExecuteAsync(JToken.FromObject(new { path = "../deleted.md" }), CancellationToken.None);
        Assert.IsFalse(traversal.Value<bool>("found"));

        var deleted = (JObject)await read.ExecuteAsync(JToken.FromObject(new { path = "deleted.md" }), CancellationToken.None);
        Assert.IsFalse(deleted.Value<bool>("found"));

        var missing = (JObject)await read.ExecuteAsync(JToken.FromObject(new { path = "does-not-exist.md" }), CancellationToken.None);
        Assert.IsFalse(missing.Value<bool>("found"));

        Assert.AreEqual(0, search.Citations.Count);

        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await read.ExecuteAsync(JToken.FromObject(new { path = "ok.md", extra = "nope" }), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () =>
            await read.ExecuteAsync(JToken.FromObject(new { path = "ok.md", offset = -1 }), CancellationToken.None));
    }

    [TestMethod]
    public async Task GroundedAnswerSupportsSearchThenReadDocumentAndDirectReadDocument()
    {
        using var env = new TestEnv();
        env.Db.Documents.Add(new Document
        {
            Category = "Home",
            Title = "AnduinOS Pro",
            FilePath = "AnduinOS-Pro.md",
            Content = BuildLongProDocument(),
            SourceCulture = "en-US"
        });
        await env.Db.SaveChangesAsync();

        // Scenario A: search_documents -> read_document(section) -> grounded answer citing [D2]
        var searchThenReadModel = new RecordingModel((call, _) => call switch
        {
            0 => new AgentModelResponse([
                new ToolCallBlock(new ToolCall("c1", DocumentSearchAgentTool.Name,
                    JToken.FromObject(new { query = "AnduinOS Pro" })))
            ], AgentFinishReason.ToolCalls),
            1 => new AgentModelResponse([
                new ToolCallBlock(new ToolCall("c2", DocumentReadAgentTool.Name,
                    JToken.FromObject(new { path = "AnduinOS-Pro.md", section = "30-Day Pro Public Preview" })))
            ], AgentFinishReason.ToolCalls),
            _ => new AgentModelResponse([
                new TextBlock("Use preview code 11111-11111-11111-11111 before February 1, 2027 [D2].")
            ])
        });

        var (search1, _, catalog1) = env.CreateTools();
        var service1 = new GroundedDocumentAnswerService(
            new BoundedAgentRunner(searchThenReadModel),
            catalog1,
            search1,
            new AgentRequestLimiter(),
            env.Settings);

        var turn1 = await service1.ExecuteTurnAsync(
            "Where can we claim The free Pro plan",
            [],
            0,
            CultureInfo.InvariantCulture.Name,
            "",
            null,
            null,
            CancellationToken.None);

        Assert.AreEqual(DocumentAnswerStatus.Completed, turn1.Answer.Status);
        Assert.IsTrue(turn1.Answer.SufficientEvidence);
        Assert.AreEqual("[D2]", turn1.Answer.Citations.Single().Label);
        var exposedToolNames = searchThenReadModel.Requests[0].Tools.Select(t => t.Name).ToArray();
        Assert.AreEqual(2, exposedToolNames.Length);
        CollectionAssert.Contains(exposedToolNames, DocumentSearchAgentTool.Name);
        CollectionAssert.Contains(exposedToolNames, DocumentReadAgentTool.Name);

        var systemPrompt = string.Concat(searchThenReadModel.Requests[0].Transcript
            .Single(m => m.Role == TranscriptRole.System)
            .Content.OfType<TextBlock>()
            .Select(b => b.Text));
        StringAssert.Contains(systemPrompt, "read_document");
        StringAssert.Contains(systemPrompt, "what is the paid vs free version?");

        // Scenario B: direct read_document (e.g. from current reading context) satisfies grounded evidence check
        var directReadModel = new RecordingModel((call, _) => call switch
        {
            0 => new AgentModelResponse([
                new ToolCallBlock(new ToolCall("c3", DocumentReadAgentTool.Name,
                    JToken.FromObject(new { path = "AnduinOS-Pro.md", section = "Free vs. Pro Comparison" })))
            ], AgentFinishReason.ToolCalls),
            _ => new AgentModelResponse([
                new TextBlock("Standard AnduinOS 2 is free forever, and Pro is optional [D1].")
            ])
        });

        var (search2, _, catalog2) = env.CreateTools();
        var service2 = new GroundedDocumentAnswerService(
            new BoundedAgentRunner(directReadModel),
            catalog2,
            search2,
            new AgentRequestLimiter(),
            env.Settings);

        var turn2 = await service2.ExecuteTurnAsync(
            "what is the paid vs free version?",
            [],
            0,
            "en-US",
            "",
            null,
            null,
            CancellationToken.None);

        Assert.AreEqual(DocumentAnswerStatus.Completed, turn2.Answer.Status);
        Assert.AreEqual("[D1]", turn2.Answer.Citations.Single().Label);
    }

    [TestMethod]
    public async Task ConversationServicePublishesSanitizedReadDocumentEventsAndPreservesCitations()
    {
        using var env = new TestEnv();
        env.Db.Documents.Add(new Document
        {
            Category = "Home",
            Title = "AnduinOS Pro",
            FilePath = "AnduinOS-Pro.md",
            Content = BuildLongProDocument(),
            SourceCulture = "en-US"
        });
        await env.Db.SaveChangesAsync();

        var model = new RecordingModel((call, _) => call switch
        {
            0 => new AgentModelResponse([
                new ToolCallBlock(new ToolCall("c1", DocumentReadAgentTool.Name,
                    JToken.FromObject(new { path = "AnduinOS-Pro.md", section = "30-Day Pro Public Preview" })))
            ], AgentFinishReason.ToolCalls),
            _ => new AgentModelResponse([
                new TextBlock("Preview code is 11111-11111-11111-11111 [D1].")
            ])
        });

        var (search, _, catalog) = env.CreateTools();
        var executor = new GroundedDocumentAnswerService(
            new BoundedAgentRunner(model),
            catalog,
            search,
            new AgentRequestLimiter(),
            env.Settings);

        var services = new ServiceCollection()
            .AddSingleton<IDocumentTurnExecutor>(executor)
            .BuildServiceProvider();

        using var queue = new InlineQueue();
        using var cts = new CancellationTokenSource();
        var lifetime = new SimpleLifetime(cts.Token);
        using var conversationService = new DocumentConversationService(
            queue,
            services.GetRequiredService<IServiceScopeFactory>(),
            new AgentRequestLimiter(),
            lifetime,
            TimeProvider.System,
            NullLogger<DocumentConversationService>.Instance);

        var admission = await conversationService.SendAsync("user-1", "Where is the free preview code?", null, "en-US", "");
        Assert.IsNotNull(admission.ConversationId);
        await queue.DrainAsync();

        var snapshot = conversationService.Status("user-1", admission.ConversationId.Value);
        Assert.IsNotNull(snapshot);
        Assert.AreEqual("Completed", snapshot.State);
        var assistant = snapshot.Messages.Last();
        Assert.AreEqual("[D1]", assistant.Citations.Single().Label);
        Assert.IsNotNull(assistant.ProcessEvents);
        Assert.IsTrue(assistant.ProcessEvents.Any(e =>
            e.Kind == DocumentProcessEvent.ToolCall &&
            e.ToolName == DocumentReadAgentTool.Name &&
            e.Arguments?["path"]?.ToObject<string>() == "AnduinOS-Pro.md" &&
            e.Arguments?["section"]?.ToObject<string>() == "30-Day Pro Public Preview"));
        Assert.IsTrue(assistant.ProcessEvents.Any(e =>
            e.Kind == DocumentProcessEvent.ToolExecution &&
            e.Status == DocumentProcessEvent.Succeeded &&
            e.ToolName == DocumentReadAgentTool.Name &&
            e.Citations?.Any(c => c.Label == "[D1]") == true));
    }

    private sealed class InlineQueue : IDocumentConversationQueue, IDisposable
    {
        private readonly List<Task> tasks = [];
        public void Enqueue(int lane, string name, Func<Task> work) => tasks.Add(work());
        public Task DrainAsync() => Task.WhenAll(tasks);
        public void Dispose() { }
    }

    private sealed class SimpleLifetime(CancellationToken stopping) : IHostApplicationLifetime
    {
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() { }
    }
}
