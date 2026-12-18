using Aiursoft.AgentKit;
using Newtonsoft.Json.Linq;
using Aiursoft.AgentKit.Messages;
using Aiursoft.DocsViewer.Controllers;
using Aiursoft.DocsViewer.Services.Agents;
using Aiursoft.WebTools.Attributes;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public sealed class DocumentConversationTests
{
    [TestMethod]
    public async Task QueuedCancelReleasesLeaseAndStaleCallbackCannotExecute()
    {
        using var test = new Fixture();
        var id = (await test.Send()).ConversationId!.Value;
        Assert.IsTrue(test.Service.Cancel("owner", id));
        Assert.IsTrue(test.Service.Cancel("owner", id));
        Assert.AreEqual("Cancelled", test.Service.Status("owner", id)!.State);
        using var lease = (await test.Limiter.AcquireAsync("owner")).Lease;
        Assert.IsNotNull(lease);
        await test.Queue.RunNext();
        Assert.AreEqual(0, test.Executor.Calls);
    }

    [TestMethod]
    public async Task ShutdownFinalizesPendingWorkWithoutQueueCallback()
    {
        using var test = new Fixture();
        var ids = new List<Guid>();
        for (var i = 0; i < 4; i++) ids.Add((await test.Send($"owner{i}")).ConversationId!.Value);
        test.Lifetime.StopApplication();
        test.Service.Dispose();
        for (var i = 0; i < 4; i++)
        {
            Assert.AreEqual("Cancelled", test.Service.Status($"owner{i}", ids[i])!.State);
            using var lease = (await test.Limiter.AcquireAsync($"owner{i}")).Lease;
            Assert.IsNotNull(lease);
        }
        Assert.AreEqual("Stopping", (await test.Send("other")).Error);
        while (test.Queue.Work.Count > 0) await test.Queue.RunNext();
        Assert.AreEqual(0, test.Executor.Calls);
    }

    [TestMethod]
    public async Task RunningCancellationRetainsLeaseUntilIgnoringWorkerExits()
    {
        using var test = new Fixture();
        test.Executor.Block = true;
        var id = (await test.Send()).ConversationId!.Value;
        var work = test.Queue.RunNext();
        await test.Executor.Started.Task;
        test.Service.Cancel("owner", id);
        test.Lifetime.StopApplication();
        Assert.AreEqual("Cancelling", test.Service.Status("owner", id)!.State);
        Assert.AreEqual(AgentLimitStatus.ConcurrencyLimited, (await test.Limiter.AcquireAsync("owner")).Status);
        test.Executor.Release.SetResult();
        await work;
        var snapshot = test.Service.Status("owner", id)!;
        Assert.AreEqual("Cancelled", snapshot.State);
        Assert.AreEqual(1, snapshot.Messages.Count);
        using var lease = (await test.Limiter.AcquireAsync("owner")).Lease;
        Assert.IsNotNull(lease);
    }

    [TestMethod]
    public async Task EnqueueFailureRollsBackAndReleasesLease()
    {
        using var test = new Fixture();
        test.Queue.Fail = true;
        Assert.AreEqual("QueueFailure", (await test.Send()).Error);
        using var lease = (await test.Limiter.AcquireAsync("owner")).Lease;
        Assert.IsNotNull(lease);
        Assert.AreEqual(0, test.Executor.Calls);
    }

    [TestMethod]
    public async Task SimultaneousContinuationAdmitsOnlyOneTurn()
    {
        using var test = new Fixture();
        var id = (await test.Send()).ConversationId!.Value;
        await test.Queue.RunNext();
        var service = test.Service;
        var admissions = await Task.WhenAll(Enumerable.Range(0, 8)
            .Select(_ => Task.Run(() => service.SendAsync("owner", "message", id, "en-US", ""))));
        Assert.AreEqual(1, admissions.Count(a => a.ConversationId.HasValue));
        Assert.AreEqual(1, test.Queue.Work.Count);
    }

    [TestMethod]
    public async Task CompletedConversationExposesOnlyCuratedSearchEvents()
    {
        using var test = new Fixture();
        test.Executor.Events =
        [
            new(1, 1, DocumentProcessEvent.ToolExecution, DocumentProcessEvent.Succeeded,
                ToolName: DocumentSearchAgentTool.Name,
                ResultCount: 1,
                Citations: [new ConversationCitation("[D1]", "Safe source", "/Documents/Detail?path=safe.md")]),
            new("UnknownTool", "Raw error with <script>secret</script>")
        ];
        var id = (await test.Send()).ConversationId!.Value;
        await test.Queue.RunNext();

        var message = test.Service.Status("owner", id)!.Messages.Single(x => x.Role == "assistant");
        Assert.AreEqual(1, message.ProcessEvents!.Count);
        Assert.AreEqual(DocumentProcessEvent.ToolExecution, message.ProcessEvents[0].Kind);
        Assert.AreEqual(DocumentProcessEvent.Succeeded, message.ProcessEvents[0].Status);
        Assert.IsFalse(message.ProcessEvents.Any(x => x.Status.Contains("secret", StringComparison.Ordinal)));
    }

    [TestMethod]
    public async Task AssistantContentIsNotExposedAsProcessActivity()
    {
        using var test = new Fixture();
        test.Executor.AgentEvents =
        [
            new(1, 1, AgentRunEventKind.AssistantContent, Text: "Unverified provider answer"),
            new(2, 1, AgentRunEventKind.ToolCallProposed, ToolName: DocumentSearchAgentTool.Name,
                ToolCall: new ToolCall("call", DocumentSearchAgentTool.Name, JToken.FromObject(new { query = "safe" }))),
            new(3, 1, AgentRunEventKind.ToolExecutionStarted, ToolName: DocumentSearchAgentTool.Name),
            new(4, 1, AgentRunEventKind.ToolExecutionCompleted, ToolName: DocumentSearchAgentTool.Name, ToolOutcome: ToolOutcome.Succeeded)
        ];
        test.Executor.ProcessObserverEvents =
        [
            new(0, 1, DocumentProcessEvent.ToolExecution, DocumentProcessEvent.Succeeded,
                ToolName: DocumentSearchAgentTool.Name, ResultCount: 1,
                Citations: [new ConversationCitation("[D1]", "Safe source", "/Documents/Detail?path=safe.md")])
        ];

        var id = (await test.Send()).ConversationId!.Value;
        await test.Queue.RunNext();

        var message = test.Service.Status("owner", id)!.Messages.Single(item => item.Role == "assistant");
        Assert.AreEqual("safe answer", message.Content);
        var diagnostics = test.Service.Status("owner", id)!.MetaEvents ?? [];
        Assert.IsTrue(diagnostics.All(item => item.IsMeta));
        Assert.IsTrue(diagnostics.Any(item => item.Kind == AgentRunEventKind.AssistantContent.ToString() &&
            item.Text == "Unverified provider answer"));
        Assert.IsTrue(diagnostics.Any(item => item.Kind == AgentRunEventKind.ToolCallProposed.ToString() &&
            item.Arguments?["query"]?.ToObject<string>() == "safe"));
        var processEvents = message.ProcessEvents ?? [];
        Assert.IsFalse(processEvents.Any(item => item.Kind == DocumentProcessEvent.AssistantMessage ||
            string.Equals(item.Text, "Unverified provider answer", StringComparison.Ordinal)));
        Assert.IsTrue(processEvents.Any(item => item.Kind == DocumentProcessEvent.ToolCall && item.Status == DocumentProcessEvent.Proposed));
        Assert.IsTrue(processEvents.Any(item => item.Kind == DocumentProcessEvent.ToolExecution && item.Status == DocumentProcessEvent.Started));
        Assert.IsTrue(processEvents.Any(item => item.Kind == DocumentProcessEvent.ToolExecution && item.Status == DocumentProcessEvent.Succeeded));
    }

    [TestMethod]
    public async Task ProcessEventsRemainOwnerScopedAndCancelledTurnsExposeNone()
    {
        using var test = new Fixture();
        test.Executor.Block = true;
        test.Executor.Events = [new(DocumentProcessEvent.DocumentationSearch, DocumentProcessEvent.Succeeded)];
        var id = (await test.Send()).ConversationId!.Value;
        var work = test.Queue.RunNext();
        await test.Executor.Started.Task;
        test.Service.Cancel("owner", id);
        test.Executor.Release.SetResult();
        await work;

        Assert.IsNull(test.Service.Status("other", id));
        var owner = test.Service.Status("owner", id)!;
        Assert.AreEqual("Cancelled", owner.State);
        Assert.IsFalse(owner.Messages.Any(message => message.ProcessEvents is { Count: > 0 }));
    }

    [TestMethod]
    public async Task ModelFailurePersistsSafeCheckpointForContinuation()
    {
        using var test = new Fixture();
        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer(string.Empty, [], false, DocumentAnswerStatus.ModelFailure),
            [TranscriptMessage.System("rules"), TranscriptMessage.User("first question")],
            7));
        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer("safe answer", [], true),
            [TranscriptMessage.System("rules"), TranscriptMessage.User("first question"),
                TranscriptMessage.User("second question"), TranscriptMessage.Assistant([new TextBlock("safe answer")])],
            8));

        var id = (await test.Send("owner", null, "first question")).ConversationId!.Value;
        await test.Queue.RunNext();
        var failed = test.Service.Status("owner", id)!;
        Assert.AreEqual("Error", failed.State);
        Assert.AreEqual("ModelFailure", failed.ErrorMessage);
        Assert.AreEqual(1, failed.Messages.Count);

        Assert.IsNotNull((await test.Send("owner", id, "second question")).ConversationId);
        await test.Queue.RunNext();
        var followUpHistory = test.Executor.Histories[1];
        Assert.AreEqual(2, followUpHistory.Count);
        Assert.AreEqual("first question", followUpHistory[1].Content.OfType<TextBlock>().Single().Text);
        Assert.AreEqual(7, test.Executor.Labels[1]);
        Assert.AreEqual("Completed", test.Service.Status("owner", id)!.State);
    }

    [TestMethod]
    public async Task IdleExpiryEvictsOldestIdleOnNewConversationSupportsListDeleteAndPreservesActiveWork()
    {
        using var test = new Fixture();
        var ids = new List<Guid>();
        for (var i = 0; i < 5; i++)
        {
            var created = (await test.Send("owner", null, $"Topic {i + 1} question")).ConversationId!.Value;
            ids.Add(created);
            await test.Queue.RunNext();
            test.Clock.Now += TimeSpan.FromMinutes(2);
        }

        // Starting a 6th conversation automatically evicts the oldest idle conversation (ids[0]) instead of failing with Capacity.
        var sixthAdmission = await test.Send("owner", null, "Topic 6 question");
        Assert.IsNull(sixthAdmission.Error);
        var sixthId = sixthAdmission.ConversationId!.Value;
        await test.Queue.RunNext();

        Assert.IsNull(test.Service.Status("owner", ids[0]));
        Assert.IsNotNull(test.Service.Status("owner", ids[1]));

        var listed = test.Service.ListConversations("owner");
        Assert.AreEqual(5, listed.Count);
        Assert.AreEqual(sixthId, listed[0].ConversationId);
        Assert.AreEqual("Topic 6 question", listed[0].Title);
        Assert.AreEqual(ids[1], listed[4].ConversationId);

        // Owner isolation on Delete & ListConversations
        Assert.AreEqual(0, test.Service.ListConversations("other").Count);
        Assert.IsFalse(test.Service.Delete("other", sixthId));
        Assert.IsTrue(test.Service.Delete("owner", sixthId));
        Assert.IsNull(test.Service.Status("owner", sixthId));
        Assert.AreEqual(4, test.Service.ListConversations("owner").Count);

        // 31-minute idle expiry removes idle conversations, while active work is never evicted by idle cleanup.
        test.Clock.Now += TimeSpan.FromMinutes(31);
        Assert.IsNull(test.Service.Status("owner", ids[4]));
        var activeId = (await test.Send()).ConversationId!.Value;
        test.Clock.Now += TimeSpan.FromMinutes(31);
        Assert.IsNotNull(test.Service.Status("owner", activeId));
        test.Service.Cancel("owner", activeId);
    }

    [TestMethod]
    public async Task SessionCitationsAccumulateAcrossCompletedTurnsAndTrackPageSwitches()
    {
        using var test = new Fixture();
        var citation1 = new DocumentCitation("[D1]", "Doc A", "guides/doc-a.md", "excerpt a", "/Documents/Detail?path=guides%2Fdoc-a.md");
        var citation2 = new DocumentCitation("[D2]", "Doc B", "guides/doc-b.md", "excerpt b", "/Documents/Detail?path=guides%2Fdoc-b.md");

        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer("Answer A [D1]", [citation1], true),
            [TranscriptMessage.User("q1"), TranscriptMessage.Assistant([new TextBlock("Answer A [D1]")])],
            1,
            TurnCitations: [citation1]));
        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer("Follow-up A [D1]", [citation1], true),
            [TranscriptMessage.User("q1"), TranscriptMessage.Assistant([new TextBlock("Answer A [D1]")]),
                TranscriptMessage.User("q2"), TranscriptMessage.Assistant([new TextBlock("Follow-up A [D1]")])],
            1));
        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer("Answer B [D2]", [citation2], true),
            [TranscriptMessage.User("q3"), TranscriptMessage.Assistant([new TextBlock("Answer B [D2]")])],
            2,
            TurnCitations: [citation2]));

        var id = (await test.Service.SendAsync("owner", "q1", null, "en-US", "", currentDocumentPath: "guides/doc-a.md")).ConversationId!.Value;
        await test.Queue.RunNext();

        await test.Service.SendAsync("owner", "q2", id, "en-US", "", currentDocumentPath: "guides/doc-a.html");
        await test.Queue.RunNext();

        await test.Service.SendAsync("owner", "q3", id, "en-US", "", currentDocumentPath: "guides/doc-b.md");
        await test.Queue.RunNext();

        Assert.AreEqual(0, test.Executor.Contexts[0]?.PriorCitations?.Count ?? 0);
        Assert.IsFalse(test.Executor.Contexts[0]?.SwitchedDocumentPage ?? false);

        Assert.AreEqual("[D1]", test.Executor.Contexts[1]!.PriorCitations!.Single().Label);
        Assert.IsFalse(test.Executor.Contexts[1]!.SwitchedDocumentPage);

        Assert.AreEqual("[D1]", test.Executor.Contexts[2]!.PriorCitations!.Single().Label);
        Assert.IsTrue(test.Executor.Contexts[2]!.SwitchedDocumentPage);
    }

    [TestMethod]
    public async Task InsufficientEvidenceTurnClearsPriorVerifiedCitations()
    {
        using var test = new Fixture();
        var citation1 = new DocumentCitation("[D1]", "Doc A", "guides/doc-a.md", "excerpt A", "/Documents/Detail?path=guides%2Fdoc-a.md");
        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer("Answer A [D1]", [citation1], true),
            [TranscriptMessage.User("q1"), TranscriptMessage.Assistant([new TextBlock("Answer A [D1]")])],
            1,
            TurnCitations: [citation1]));
        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer("Insufficient", [], false, DocumentAnswerStatus.InsufficientEvidence),
            [TranscriptMessage.User("q1"), TranscriptMessage.Assistant([new TextBlock("Answer A [D1]")]),
                TranscriptMessage.User("chitchat"), TranscriptMessage.Assistant([new TextBlock("Insufficient")])],
            1));
        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer("Insufficient", [], false, DocumentAnswerStatus.InsufficientEvidence),
            [TranscriptMessage.User("follow-up"), TranscriptMessage.Assistant([new TextBlock("Insufficient")])],
            1));

        var id = (await test.Service.SendAsync("owner", "q1", null, "en-US", "")).ConversationId!.Value;
        await test.Queue.RunNext();

        await test.Service.SendAsync("owner", "chitchat", id, "en-US", "");
        await test.Queue.RunNext();

        await test.Service.SendAsync("owner", "follow-up", id, "en-US", "");
        await test.Queue.RunNext();

        Assert.AreEqual(1, test.Executor.Contexts[1]!.PriorCitations!.Count);
        Assert.AreEqual(0, test.Executor.Contexts[2]!.PriorCitations!.Count);
    }

    [TestMethod]
    public void AgentControllerStatusHasDedicatedPollingLimitWithoutClassLevelCap()
    {
        var controllerType = typeof(AgentController);
        Assert.AreEqual(0, controllerType.GetCustomAttributes(typeof(LimitPerMin), false).Length);
        var statusMethod = controllerType.GetMethod(nameof(AgentController.Status));
        Assert.IsNotNull(statusMethod);
        Assert.AreEqual(1, statusMethod.GetCustomAttributes(typeof(LimitPerMin), false).Length);
    }

    [TestMethod]
    public async Task StructuredFailureMetadataPreservesSafeBoundaryAndLogsDetailedFailure()
    {
        using var test = new Fixture();
        var modelException = new HttpRequestException("sensitive-provider-secret");
        var toolException = new InvalidOperationException("sensitive-tool-secret");
        test.Executor.AgentEvents =
        [
            new(1, 1, AgentRunEventKind.ToolExecutionCompleted,
                ToolCallId: "call-1",
                ToolName: DocumentSearchAgentTool.Name,
                ToolOutcome: ToolOutcome.Failed,
                Error: "sensitive-tool-secret",
                FailureExceptionType: nameof(InvalidOperationException)),
            new(2, 1, AgentRunEventKind.RunCompleted,
                RunOutcome: AgentRunOutcome.ModelFailure,
                Error: "sensitive-provider-secret",
                FailureKind: ModelFailureKind.ClientException,
                FailureExceptionType: nameof(HttpRequestException))
        ];
        test.Executor.Results.Enqueue(new DocumentTurnResult(
            new GroundedDocumentAnswer(string.Empty, [], false, DocumentAnswerStatus.ModelFailure),
            [TranscriptMessage.System("rules"), TranscriptMessage.User("question")],
            0,
            Run: new AgentRunResult(
                AgentRunOutcome.ModelFailure,
                string.Empty,
                [],
                [new ToolResult("call-1", DocumentSearchAgentTool.Name, ToolOutcome.Failed, Error: "sensitive-tool-secret")],
                [new ToolTrace("call-1", DocumentSearchAgentTool.Name, ToolOutcome.Failed, TimeSpan.FromMilliseconds(12), "sensitive-tool-secret", toolException)],
                [TranscriptMessage.System("rules"), TranscriptMessage.User("question")],
                1,
                Failure: new AgentRunFailure("sensitive-provider-secret", nameof(HttpRequestException), modelException, ModelFailureKind.ClientException))));

        var id = (await test.Send()).ConversationId!.Value;
        await test.Queue.RunNext();

        var snapshot = test.Service.Status("owner", id)!;
        Assert.AreEqual("Error", snapshot.State);
        Assert.AreEqual("ModelFailure", snapshot.ErrorMessage);
        var serializedMeta = Newtonsoft.Json.JsonConvert.SerializeObject(snapshot.MetaEvents);
        Assert.IsFalse(serializedMeta.Contains("sensitive-provider-secret", StringComparison.Ordinal));
        Assert.IsFalse(serializedMeta.Contains("sensitive-tool-secret", StringComparison.Ordinal));

        var runCompleted = snapshot.MetaEvents!.Single(item => item.Kind == AgentRunEventKind.RunCompleted.ToString());
        Assert.AreEqual("ModelFailure", runCompleted.FailureCategory);
        Assert.AreEqual(ModelFailureKind.ClientException, runCompleted.FailureKind);
        Assert.AreEqual(nameof(HttpRequestException), runCompleted.FailureExceptionType);

        var runResult = snapshot.MetaEvents!.Single(item => item.Kind == "RunResult");
        Assert.AreEqual("ModelFailure", runResult.FailureCategory);
        Assert.AreEqual(ModelFailureKind.ClientException, runResult.FailureKind);
        Assert.AreEqual(nameof(HttpRequestException), runResult.FailureExceptionType);

        var toolCompleted = snapshot.MetaEvents!.Single(item => item.Kind == AgentRunEventKind.ToolExecutionCompleted.ToString());
        Assert.AreEqual(nameof(InvalidOperationException), toolCompleted.FailureExceptionType);

        var logs = string.Join("\n", test.Logger.Messages);
        StringAssert.Contains(logs, "sensitive-provider-secret");
        StringAssert.Contains(logs, nameof(HttpRequestException));
        StringAssert.Contains(logs, "ClientException");
        StringAssert.Contains(logs, "sensitive-tool-secret");
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public List<string> Messages { get; } = [];
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add($"{logLevel}: {formatter(state, exception)}");
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Lifetime : IHostApplicationLifetime, IDisposable
    {
        private readonly CancellationTokenSource stopping = new();
        public CancellationToken ApplicationStarted => CancellationToken.None;
        public CancellationToken ApplicationStopping => stopping.Token;
        public CancellationToken ApplicationStopped => CancellationToken.None;
        public void StopApplication() => stopping.Cancel();
        public void Dispose() => stopping.Dispose();
    }

    private sealed class Queue : IDocumentConversationQueue
    {
        public readonly Queue<Func<Task>> Work = new();
        public bool Fail;
        public void Enqueue(int lane, string name, Func<Task> work)
        {
            Assert.IsTrue(lane is >= 0 and < 4);
            if (Fail) throw new InvalidOperationException("test enqueue failure");
            Work.Enqueue(work);
        }
        public Task RunNext() => Work.Dequeue()();
    }

    private sealed class Executor : IDocumentTurnExecutor
    {
        public int Calls;
        public bool Block;
        public IReadOnlyList<DocumentProcessEvent> Events { get; set; } = [];
        public IReadOnlyList<DocumentProcessEvent> ProcessObserverEvents { get; set; } = [];
        public IReadOnlyList<AgentRunEvent> AgentEvents { get; set; } = [];
        public Queue<DocumentTurnResult> Results { get; } = new();
        public List<IReadOnlyList<TranscriptMessage>> Histories { get; } = [];
        public List<int> Labels { get; } = [];
        public List<DocumentTurnContext?> Contexts { get; } = [];
        public TaskCompletionSource Started { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public async Task<DocumentTurnResult> ExecuteTurnAsync(
            string question,
            IReadOnlyList<TranscriptMessage> history,
            int nextLabel,
            string culture,
            string? pathBase,
            Func<AgentRunEvent, CancellationToken, ValueTask>? onProgress,
            Func<DocumentProcessEvent, CancellationToken, ValueTask>? onProcess,
            CancellationToken cancellationToken,
            DocumentTurnContext? turnContext = null)
        {
            Calls++;
            Histories.Add(history.Select(message => message.DeepCopy()).ToArray());
            Labels.Add(nextLabel);
            Contexts.Add(turnContext);
            Started.TrySetResult();
            if (Block) await Release.Task; // Deliberately ignore cancellation to test lease ownership.
            if (onProgress is not null)
                foreach (var agentEvent in AgentEvents)
                    await onProgress(agentEvent, cancellationToken);
            if (onProcess is not null)
                foreach (var processEvent in ProcessObserverEvents)
                    await onProcess(processEvent, cancellationToken);
            if (Results.TryDequeue(out var result)) return result;
            return new(new("safe answer", [], true), [TranscriptMessage.User(question),
                TranscriptMessage.Assistant([new TextBlock("safe answer")])], nextLabel, Events);
        }
    }

    private sealed class Fixture : IDisposable
    {
        public Clock Clock { get; } = new();
        public Lifetime Lifetime { get; } = new();
        public Queue Queue { get; } = new();
        public Executor Executor { get; } = new();
        public AgentRequestLimiter Limiter { get; }
        public CapturingLogger<DocumentConversationService> Logger { get; } = new();
        public DocumentConversationService Service { get; }
        private readonly ServiceProvider provider;
        public Fixture()
        {
            provider = new ServiceCollection().AddScoped<IDocumentTurnExecutor>(_ => Executor).BuildServiceProvider();
            Limiter = new(Clock);
            Service = new(Queue, provider.GetRequiredService<IServiceScopeFactory>(), Limiter, Lifetime, Clock, Logger);
        }
        public Task<ConversationAdmission> Send(string owner = "owner", Guid? id = null, string question = "question") =>
            Service.SendAsync(owner, question, id, "en-US", "");
        public void Dispose() { Service.Dispose(); provider.Dispose(); Lifetime.Dispose(); }
    }
}
