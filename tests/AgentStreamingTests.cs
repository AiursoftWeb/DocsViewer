using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.Messages;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.Agents;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Newtonsoft.Json.Linq;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public class AgentStreamingTests
{
    private sealed class TestDocsViewerDbContext(DbContextOptions<DocsViewerDbContext> options)
        : DocsViewerDbContext(options);

    private sealed class StubHttpClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private sealed class CaptureHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        public List<string> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            }
            return await responder(request);
        }
    }

    private static GlobalSettingsService CreateSettings(string dbName)
    {
        var options = new DbContextOptionsBuilder<DocsViewerDbContext>()
            .UseInMemoryDatabase(dbName)
            .Options;
        var db = new TestDocsViewerDbContext(options);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [$"GlobalSettings:{SettingsMap.OpenAiAgentInstance}"] = "https://ollama.example.com/v1/chat/completions",
                [$"GlobalSettings:{SettingsMap.OpenAiAgentModel}"] = "aiursoft-instruct:latest"
            })
            .Build();
        return new GlobalSettingsService(
            db,
            config,
            null!,
            new MemoryCache(new MemoryCacheOptions()),
            DataProtectionProvider.Create("DocsViewerStreamingTests"),
            NullLogger<GlobalSettingsService>.Instance);
    }

    [TestMethod]
    public async Task OpenAiModelClient_StreamsSseTextDeltas_AndSetsStreamTrue()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_StreamsSseTextDeltas_AndSetsStreamTrue));
        var ssePayload = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Hello \"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"AnduinOS [D1]!\"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}",
            "",
            "data: [DONE]",
            ""
        ]);

        var handler = new CaptureHandler(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8)
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<(string Text, bool Reset)>();
        client.ConfigureTextDeltaObserver((delta, reset, _) =>
        {
            received.Add((delta, reset));
            return ValueTask.CompletedTask;
        });

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("Hi")], []),
            CancellationToken.None);

        Assert.AreEqual(AgentFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("Hello AnduinOS [D1]!", string.Concat(response.Content.OfType<TextBlock>().Select(x => x.Text)));
        Assert.AreEqual(2, received.Count);
        Assert.AreEqual(("Hello ", true), received[0]);
        Assert.AreEqual(("AnduinOS [D1]!", false), received[1]);

        var wireJson = JObject.Parse(handler.Bodies[0]);
        Assert.IsTrue(wireJson["stream"]!.Value<bool>());
    }

    [TestMethod]
    public async Task OpenAiModelClient_AssemblesStreamingSseToolCallsAcrossChunks()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_AssemblesStreamingSseToolCallsAcrossChunks));
        var ssePayload = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_1\",\"type\":\"function\",\"function\":{\"name\":\"search_\",\"arguments\":\"{\\\"query\\\":\\\"\"}}]},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"function\":{\"name\":\"documents\",\"arguments\":\"secure boot\\\"}\"}}]},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}",
            "",
            "data: [DONE]",
            ""
        ]);

        var handler = new CaptureHandler(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8)
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var deltaCount = 0;
        client.ConfigureTextDeltaObserver((_, _, _) =>
        {
            deltaCount++;
            return ValueTask.CompletedTask;
        });

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("Secure boot?")], []),
            CancellationToken.None);

        Assert.AreEqual(AgentFinishReason.ToolCalls, response.FinishReason);
        Assert.AreEqual(0, deltaCount);
        var toolBlock = response.Content.OfType<ToolCallBlock>().Single();
        Assert.AreEqual("call_1", toolBlock.Call.Id);
        Assert.AreEqual("search_documents", toolBlock.Call.Name);
        Assert.AreEqual("secure boot", toolBlock.Call.Arguments["query"]!.Value<string>());
    }

    [TestMethod]
    public async Task OpenAiModelClient_FallsBackGracefullyWhenServerReturnsJsonDespiteStreamTrue()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_FallsBackGracefullyWhenServerReturnsJsonDespiteStreamTrue));
        var handler = new CaptureHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                """{"choices":[{"message":{"content":"Fallback JSON reply [D1]"},"finish_reason":"stop"}]}""",
                Encoding.UTF8,
                "application/json")
        }));

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<string>();
        client.ConfigureTextDeltaObserver((delta, _, _) =>
        {
            received.Add(delta);
            return ValueTask.CompletedTask;
        });

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("Hi")], []),
            CancellationToken.None);

        Assert.AreEqual(AgentFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("Fallback JSON reply [D1]", string.Concat(response.Content.OfType<TextBlock>().Select(x => x.Text)));
        Assert.AreEqual(1, received.Count);
        Assert.AreEqual("Fallback JSON reply [D1]", received[0]);
    }

    [TestMethod]
    public async Task OpenAiModelClient_ResetsStreamedPreambleWhenToolCallsArrive()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_ResetsStreamedPreambleWhenToolCallsArrive));
        var ssePayload = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"content\":\"Let me check...\"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"tool_calls\":[{\"index\":0,\"id\":\"call_2\",\"type\":\"function\",\"function\":{\"name\":\"search_documents\",\"arguments\":\"{\\\"query\\\":\\\"uefi\\\"}\"}}]},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}",
            "",
            "data: {\"choices\":[],\"usage\":{\"total_tokens\":42}}",
            "",
            "data: [DONE]",
            ""
        ]);

        var handler = new CaptureHandler(_ =>
        {
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8)
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<(string Text, bool Reset)>();
        client.ConfigureTextDeltaObserver((delta, reset, _) =>
        {
            received.Add((delta, reset));
            return ValueTask.CompletedTask;
        });

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("UEFI?")], []),
            CancellationToken.None);

        Assert.AreEqual(AgentFinishReason.ToolCalls, response.FinishReason);
        Assert.AreEqual(2, received.Count);
        Assert.AreEqual(("Let me check...", true), received[0]);
        Assert.AreEqual((string.Empty, true), received[1]);
        var toolBlock = response.Content.OfType<ToolCallBlock>().Single();
        Assert.AreEqual("search_documents", toolBlock.Call.Name);
    }

    private sealed class FaultySseStream(string initialChunk) : Stream
    {
        private readonly byte[] _chunk = Encoding.UTF8.GetBytes(initialChunk);
        private bool _sentChunk;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sentChunk)
            {
                _sentChunk = true;
                _chunk.CopyTo(buffer);
                return ValueTask.FromResult(_chunk.Length);
            }

            throw new IOException("Connection reset mid-stream.");
        }
    }

    [TestMethod]
    public async Task OpenAiModelClient_RetriesPreHeaderHttpRequestException_UpToTwoTimes_AndStreams()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_RetriesPreHeaderHttpRequestException_UpToTwoTimes_AndStreams));
        var attempts = 0;
        var ssePayload = string.Join("\n", [
            "data: {\"choices\":[{\"delta\":{\"content\":\"Recovered \"},\"finish_reason\":null}]}",
            "",
            "data: {\"choices\":[{\"delta\":{\"content\":\"answer!\"},\"finish_reason\":\"stop\"}]}",
            "",
            "data: [DONE]",
            ""
        ]);

        var handler = new CaptureHandler(_ =>
        {
            attempts++;
            if (attempts <= 2)
            {
                throw new HttpRequestException("The SSL connection could not be established.");
            }

            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(ssePayload, Encoding.UTF8)
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<string>();
        client.ConfigureTextDeltaObserver((delta, _, _) =>
        {
            received.Add(delta);
            return ValueTask.CompletedTask;
        });

        var response = await client.CompleteAsync(
            new AgentModelRequest([TranscriptMessage.User("Retry test")], []),
            CancellationToken.None);

        Assert.AreEqual(3, attempts);
        Assert.AreEqual(AgentFinishReason.Stop, response.FinishReason);
        Assert.AreEqual("Recovered answer!", string.Concat(received));
    }

    [TestMethod]
    public async Task OpenAiModelClient_StopsAfterTwoRetries_WhenPreHeaderFailurePersists()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_StopsAfterTwoRetries_WhenPreHeaderFailurePersists));
        var attempts = 0;
        var handler = new CaptureHandler(_ =>
        {
            attempts++;
            throw new HttpRequestException("Connection reset by peer.");
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        await Assert.ThrowsAsync<AgentModelClientException>(async () =>
            await client.CompleteAsync(new AgentModelRequest([TranscriptMessage.User("Fail test")], []), CancellationToken.None));
        Assert.AreEqual(3, attempts);
    }

    [TestMethod]
    public async Task OpenAiModelClient_DoesNotRetry_WhenStreamFailsAfterHeadersReceived()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_DoesNotRetry_WhenStreamFailsAfterHeadersReceived));
        var attempts = 0;
        var handler = new CaptureHandler(_ =>
        {
            attempts++;
            var msg = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new FaultySseStream(
                    "data: {\"choices\":[{\"delta\":{\"content\":\"Partial\"},\"finish_reason\":null}]}\n\n"))
            };
            msg.Content.Headers.ContentType = new MediaTypeHeaderValue("text/event-stream");
            return Task.FromResult(msg);
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        var received = new List<string>();
        client.ConfigureTextDeltaObserver((delta, _, _) =>
        {
            received.Add(delta);
            return ValueTask.CompletedTask;
        });

        await Assert.ThrowsAsync<AgentModelClientException>(async () =>
            await client.CompleteAsync(new AgentModelRequest([TranscriptMessage.User("Mid-stream fail")], []), CancellationToken.None));
        Assert.AreEqual(1, attempts);
        Assert.AreEqual("Partial", string.Concat(received));
    }

    [TestMethod]
    public async Task OpenAiModelClient_RespectsCancellationToken_DuringConnectRetryBackoff()
    {
        var settings = CreateSettings(nameof(OpenAiModelClient_RespectsCancellationToken_DuringConnectRetryBackoff));
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(80));
        var attempts = 0;
        var handler = new CaptureHandler(_ =>
        {
            attempts++;
            throw new HttpRequestException("Transient TLS reset.");
        });

        var client = new OpenAiCompatibleAgentModelClient(
            new StubHttpClientFactory(handler),
            settings,
            NullLogger<OpenAiCompatibleAgentModelClient>.Instance);

        await Assert.ThrowsAsync<TaskCanceledException>(async () =>
            await client.CompleteAsync(new AgentModelRequest([TranscriptMessage.User("Cancel during backoff")], []), cts.Token));
        Assert.AreEqual(1, attempts);
    }
}
