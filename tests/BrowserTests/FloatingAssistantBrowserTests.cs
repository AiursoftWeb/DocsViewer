using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;
using Microsoft.Playwright;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.DocsViewer.Tests.BrowserTests;

[TestClass]
public class FloatingAssistantBrowserTests : BrowserTestBase
{
    [TestMethod]
    public async Task FloatingAssistantExpandsShowsLiveRagDocsResumesAcrossNavigationAndAdaptsToMobileDvh()
    {
        var docKey = $"AnduinBoot{Guid.NewGuid():N}";
        var synthesisEntered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseSynthesis = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCounter = 0;
        var requests = new ConcurrentQueue<JsonElement>();
        var screenshotDir = Environment.GetEnvironmentVariable("CAPTURE_ASSISTANT_SCREENSHOTS_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
        {
            Directory.CreateDirectory(screenshotDir);
        }

        async Task MaybeScreenshotAsync(string fileName)
        {
            if (!string.IsNullOrWhiteSpace(screenshotDir))
            {
                await Page.ScreenshotAsync(new PageScreenshotOptions
                {
                    Path = Path.Combine(screenshotDir, fileName)
                });
            }
        }

        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpRequest request) =>
        {
            using var body = await JsonDocument.ParseAsync(request.Body);
            requests.Enqueue(body.RootElement.Clone());
            var step = Interlocked.Increment(ref callCounter);
            if (step == 1)
            {
                return Results.Json(new
                {
                    choices = new[]
                    {
                        new
                        {
                            finish_reason = "tool_calls",
                            message = new
                            {
                                role = "assistant",
                                tool_calls = new[]
                                {
                                    new
                                    {
                                        id = "rag-1",
                                        type = "function",
                                        function = new
                                        {
                                            name = "search_documents",
                                            arguments = JsonSerializer.Serialize(new { query = $"{docKey} UEFI" })
                                        }
                                    }
                                }
                            }
                        }
                    }
                });
            }

            // Hold synthesis so the browser observes live RAG "Reading matched documents" state
            // AND navigates to another page mid-generation!
            synthesisEntered.TrySetResult();
            await releaseSynthesis.Task.WaitAsync(TimeSpan.FromSeconds(20));

            return Results.Json(new
            {
                choices = new[]
                {
                    new
                    {
                        finish_reason = "stop",
                        message = new
                        {
                            role = "assistant",
                            content = "Enable **UEFI boot** and disable Legacy CSM before installing [D1]."
                        }
                    }
                }
            });
        });
        await provider.StartAsync();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, $"{provider.Urls.Single()}/v1/chat/completions");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "browser-test-model");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentApiToken, "");
                await settings.UpdateSettingAsync(SettingsMap.EnableEmbeddingBasedSearch, "False");
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");

                var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
                db.Documents.AddRange(
                    new Document
                    {
                        FilePath = $"guides/{docKey}-install.md",
                        Title = $"{docKey} Installation Guide",
                        Content = $"Overview of {docKey}.\n\n## BIOS Preparation\n\nEnable UEFI boot and disable Legacy CSM.",
                        Category = "guides",
                        SourceCulture = "en-US",
                        FileLastModified = DateTime.UtcNow
                    },
                    new Document
                    {
                        FilePath = $"guides/{docKey}-encrypt.md",
                        Title = $"{docKey} Encryption Guide",
                        Content = "Disk encryption with LUKS2.\n\n## Recovery Key\n\nStore your recovery passphrase safely.",
                        Category = "guides",
                        SourceCulture = "en-US",
                        FileLastModified = DateTime.UtcNow
                    });
                await db.SaveChangesAsync();
            }

            // 1. Anonymous visitor on public site sees floating assistant with guest note, and hides it when disabled
            await Page.SetViewportSizeAsync(1280, 820);
            var anonResp = await Page.GotoAsync($"/guides/{docKey}-install.html");
            Assert.IsNotNull(anonResp);
            Assert.IsTrue(anonResp.Ok);
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveCountAsync(1);
            await Expect(Page.Locator(".doc-assistant-guest-note")).ToContainTextAsync("4 questions every 15 minutes");

            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "False");
            }
            await Page.ReloadAsync();
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveCountAsync(0);

            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
            }

            // 2. Sign in through browser
            await Page.GotoAsync("/Manage/Index");
            var loginForm = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
            await loginForm.Locator("#EmailOrUserName").FillAsync("admin@default.com");
            await loginForm.Locator("#Password").FillAsync("Admin@123456!");
            await loginForm.Locator("button[type=submit]").ClickAsync();
            await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));

            // 3. Visit Document A: verify bottom-right floating circular trigger button
            await Page.GotoAsync($"/guides/{docKey}-install.html");
            var fab = Page.Locator("#doc-assistant-toggle");
            await Expect(fab).ToBeVisibleAsync();
            var fabBox = await fab.BoundingBoxAsync();
            Assert.IsNotNull(fabBox);
            Assert.IsGreaterThan(1150, fabBox.X, "FAB must be anchored in the bottom-right corner.");
            Assert.IsGreaterThan(700, fabBox.Y, "FAB must be anchored in the bottom-right corner.");
            await MaybeScreenshotAsync("01-desktop-fab-closed.png");

            // 4. Click FAB to unfold chat panel and verify current page context header
            await fab.ClickAsync();
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveClassAsync(new Regex("\\bis-open\\b"));
            await Expect(Page.Locator(".doc-assistant-context-label")).ToHaveTextAsync($"{docKey} Installation Guide");
            await Expect(Page.Locator("#doc-assistant-welcome")).ToBeVisibleAsync();
            await MaybeScreenshotAsync("02-desktop-panel-welcome.png");

            // 5. Submit question and verify live RAG "Reading matched documents" stage with sliding bookmark card
            await Page.Locator("#doc-assistant-input").FillAsync("How should I configure BIOS on this page?");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            // Optimistic user bubble appears immediately
            await Expect(Page.Locator(".doc-msg-user")).ToContainTextAsync("How should I configure BIOS on this page?");
            await synthesisEntered.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Live RAG stage displays vertical research timeline and matched document bookmark card [D1]
            var liveStage = Page.Locator("#doc-assistant-live");
            await Expect(liveStage).ToBeVisibleAsync();
            await Expect(liveStage.Locator(".doc-timeline-step").First).ToContainTextAsync($"{docKey} UEFI");
            await Expect(liveStage.Locator(".doc-live-doc-card").First).ToContainTextAsync($"{docKey} Installation Guide");
            await MaybeScreenshotAsync("03-desktop-live-rag-reading.png");

            // 6. Navigate to Document B MID-GENERATION (while synthesis is still in-flight!)
            await Page.GotoAsync($"/guides/{docKey}-encrypt.html");
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveClassAsync(new Regex("\\bis-open\\b"));
            await Expect(Page.Locator(".doc-assistant-context-label")).ToHaveTextAsync($"{docKey} Encryption Guide");

            // Verify new page automatically resumed polling the in-flight turn
            await Expect(Page.Locator("#doc-assistant-live")).ToBeVisibleAsync();

            // Release synthesis and verify final grounded Markdown answer + inline [D1] badge + collapsible trail
            releaseSynthesis.TrySetResult();
            var assistantMsg = Page.Locator(".doc-msg-assistant");
            await Expect(assistantMsg).ToBeVisibleAsync(new() { Timeout = 10_000 });
            await Expect(assistantMsg.Locator("strong")).ToHaveTextAsync("UEFI boot");
            await Expect(assistantMsg.Locator(".doc-inline-citation")).ToHaveTextAsync("D1");
            await assistantMsg.Locator(".doc-inline-citation").HoverAsync();
            var citationPopover = Page.Locator(".doc-citation-popover");
            await Expect(citationPopover).ToBeVisibleAsync();
            await Expect(citationPopover.Locator(".doc-citation-popover-title")).ToContainTextAsync($"{docKey} Installation Guide");
            await Expect(citationPopover.Locator(".doc-citation-popover-path")).ToContainTextAsync($"guides/{docKey}-install.md");
            await Expect(assistantMsg.Locator(".doc-trail-summary")).ToContainTextAsync("Reviewed documents");
            var bookIconBox = await assistantMsg.Locator(".doc-trail-summary > svg").First.BoundingBoxAsync();
            Assert.IsNotNull(bookIconBox, "Expected book icon SVG inside .doc-trail-summary.");
            Assert.IsTrue(bookIconBox.Width <= 20 && bookIconBox.Height <= 20,
                $"Expected compact book icon SVG (<=20px), but got {bookIconBox.Width}x{bookIconBox.Height}.");
            await Expect(assistantMsg.Locator(".doc-trail-details")).Not.ToHaveAttributeAsync("open", "");
            await assistantMsg.Locator(".doc-trail-summary").ClickAsync();
            await Expect(assistantMsg.Locator(".doc-trail-details .doc-timeline-step.is-done").First).ToContainTextAsync($"{docKey} UEFI");
            await assistantMsg.Locator(".doc-trail-summary").ClickAsync();
            await Expect(assistantMsg.Locator(".doc-assistant-sources .doc-source-chip")).ToContainTextAsync($"{docKey} Installation Guide");
            await AssertAllAssistantSvgsBoundedAndNoOverflowAsync("desktop-normal-grounded-answer");
            await MaybeScreenshotAsync("04-desktop-grounded-answer.png");

            // 6a. Desktop expand toggle widens the panel smoothly, shows active state, and toggles back cleanly
            var expandBtn = Page.Locator("#doc-assistant-expand");
            await Expect(expandBtn).ToBeVisibleAsync();
            await Expect(expandBtn).ToHaveAttributeAsync("aria-pressed", "false");
            var normalPanelBox = await Page.Locator("#doc-assistant-panel").BoundingBoxAsync();
            Assert.IsNotNull(normalPanelBox);

            await expandBtn.ClickAsync();
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveClassAsync(new Regex("\\bis-expanded\\b"));
            await Expect(expandBtn).ToHaveAttributeAsync("aria-pressed", "true");
            await Page.WaitForFunctionAsync("() => document.getElementById('doc-assistant-panel').getBoundingClientRect().width >= 660");
            var expandedPanelBox = await Page.Locator("#doc-assistant-panel").BoundingBoxAsync();
            Assert.IsNotNull(expandedPanelBox);
            Assert.IsGreaterThan(normalPanelBox.Width + 200, expandedPanelBox.Width,
                $"Expected expanded desktop panel to be significantly wider than normal ({normalPanelBox.Width}px), got {expandedPanelBox.Width}px.");
            await AssertAllAssistantSvgsBoundedAndNoOverflowAsync("desktop-expanded-grounded-answer");
            await MaybeScreenshotAsync("04b-desktop-expanded-answer.png");

            await expandBtn.ClickAsync();
            await Expect(Page.Locator("#doc-assistant-widget")).Not.ToHaveClassAsync(new Regex("\\bis-expanded\\b"));
            await Expect(expandBtn).ToHaveAttributeAsync("aria-pressed", "false");
            await Page.WaitForFunctionAsync("() => document.getElementById('doc-assistant-panel').getBoundingClientRect().width <= 420");
            var restoredPanelBox = await Page.Locator("#doc-assistant-panel").BoundingBoxAsync();
            Assert.IsNotNull(restoredPanelBox);
            Assert.IsLessThan(expandedPanelBox.Width - 200, restoredPanelBox.Width,
                $"Expected restored panel width to shrink back from {expandedPanelBox.Width}px, got {restoredPanelBox.Width}px.");

            // 6b. Click '+' (New conversation), verify welcome state + badge '1', then switch back to old conversation via history popover!
            await Page.Locator("#doc-assistant-new").ClickAsync();
            await Expect(Page.Locator("#doc-assistant-welcome")).ToBeVisibleAsync();
            await Expect(Page.Locator("#doc-assistant-history-badge")).ToHaveTextAsync("1");

            await Page.Locator("#doc-assistant-history-btn").ClickAsync();
            var historyPopover = Page.Locator("#doc-assistant-history-popover");
            await Expect(historyPopover).ToBeVisibleAsync();
            await Expect(historyPopover.Locator(".doc-assistant-history-title").First).ToContainTextAsync("How should I configure BIOS on this page?");
            await historyPopover.Locator(".doc-assistant-history-select").First.ClickAsync();

            await Expect(historyPopover).ToBeHiddenAsync();
            await Expect(Page.Locator(".doc-msg-assistant strong")).ToHaveTextAsync("UEFI boot");
            await Expect(Page.Locator(".doc-msg-assistant .doc-inline-citation")).ToHaveTextAsync("D1");

            // Verify browser passed CurrentDocumentPath into system prompt
            var recorded = requests.ToArray();
            Assert.IsGreaterThanOrEqualTo(2, recorded.Length);
            var systemPrompt = recorded[0].GetProperty("messages")[0].GetProperty("content").GetString()!;
            StringAssert.Contains(systemPrompt, $"Title: {docKey} Installation Guide");
            StringAssert.Contains(systemPrompt, "## BIOS Preparation");

            // 7. Mobile viewport (390x844): verify expand button is hidden, 75dvh Bottom Sheet geometry holds even if expanded, and zero oversized SVGs or horizontal overflow
            await expandBtn.ClickAsync();
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveClassAsync(new Regex("\\bis-expanded\\b"));
            await Page.SetViewportSizeAsync(390, 844);
            await Expect(expandBtn).ToBeHiddenAsync();
            await Page.WaitForFunctionAsync("() => document.getElementById('doc-assistant-panel').getBoundingClientRect().width <= 390");
            var panelBox = await Page.Locator("#doc-assistant-panel").BoundingBoxAsync();
            Assert.IsNotNull(panelBox);
            Assert.IsTrue(panelBox.Width is >= 360 and <= 390, $"Expected mobile bottom sheet width within viewport, got {panelBox.Width}");
            Assert.IsTrue(panelBox.Height is >= 580 and <= 670, $"Expected ~75dvh (~633px) mobile bottom sheet height, got {panelBox.Height}");
            await AssertAllAssistantSvgsBoundedAndNoOverflowAsync("mobile-bottom-sheet");
            await MaybeScreenshotAsync("05-mobile-bottom-sheet.png");
        }
        finally
        {
            releaseSynthesis.TrySetResult();
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
            }
            await provider.StopAsync();
        }
    }

    [TestMethod]
    public async Task FloatingAssistantStreamsTokensProgressivelyAndCleanlyFinalizes()
    {
        var docKey = $"LiveSse{Guid.NewGuid():N}";
        var firstChunkSent = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseRest = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var callCounter = 0;
        var pageErrors = new List<string>();
        Page.PageError += (_, error) => pageErrors.Add(error);

        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async ctx =>
        {
            var step = Interlocked.Increment(ref callCounter);
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            if (step == 1)
            {
                var argsJson = JsonSerializer.Serialize(new { query = $"{docKey} UEFI" });
                var escapedArgs = JsonSerializer.Serialize(argsJson);
                await ctx.Response.WriteAsync(
                    $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"sse-browser-1\",\"type\":\"function\",\"function\":{{\"name\":\"search_documents\",\"arguments\":{escapedArgs}}}}}]}},\"finish_reason\":null}}]}}\n\n");
                await ctx.Response.WriteAsync(
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n");
                await ctx.Response.WriteAsync("data: [DONE]\n\n");
                await ctx.Response.Body.FlushAsync();
                return;
            }

            await ctx.Response.WriteAsync(
                "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Enable **UEFI \"},\"finish_reason\":null}]}\n\n");
            await ctx.Response.Body.FlushAsync();
            firstChunkSent.TrySetResult();

            await releaseRest.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await ctx.Response.WriteAsync(
                "data: {\"choices\":[{\"delta\":{\"content\":\"boot** [D1].\"},\"finish_reason\":null}]}\n\n");
            await ctx.Response.WriteAsync(
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
            await ctx.Response.WriteAsync("data: [DONE]\n\n");
            await ctx.Response.Body.FlushAsync();
        });
        await provider.StartAsync();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, $"{provider.Urls.Single()}/v1/chat/completions");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "sse-browser-model");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentApiToken, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.EnableEmbeddingBasedSearch, "False");
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");

                var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
                db.Documents.Add(new Document
                {
                    FilePath = $"guides/{docKey}-stream.md",
                    Title = $"{docKey} Stream Guide",
                    Content = $"# {docKey} Stream Guide\n\nEnable UEFI boot before installing.",
                    Category = "guides",
                    SourceCulture = "en-US",
                    FileLastModified = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }

            await Page.SetViewportSizeAsync(1280, 820);
            await Page.GotoAsync($"/guides/{docKey}-stream.html");
            await Page.Locator("#doc-assistant-toggle").ClickAsync();
            await Page.Locator("#doc-assistant-input").FillAsync($"How do I enable {docKey} UEFI?");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            await firstChunkSent.Task.WaitAsync(TimeSpan.FromSeconds(10));

            // Mid-stream: progressive streaming bubble MUST be visible with proper styled bubble + partial text.
            var streamingBubble = Page.Locator(".doc-msg-streaming .doc-msg-bubble .doc-assistant-markdown");
            await Expect(streamingBubble).ToBeVisibleAsync(new() { Timeout = 10_000 });
            await Expect(streamingBubble).ToContainTextAsync("Enable");
            await Expect(streamingBubble).ToContainTextAsync("UEFI");

            // Release remaining chunks and verify clean replacement with zero duplicate bubbles.
            releaseRest.TrySetResult();
            await Expect(Page.Locator(".doc-msg-streaming")).ToHaveCountAsync(0, new() { Timeout = 10_000 });
            var assistantMessages = Page.Locator(".doc-msg-assistant");
            await Expect(assistantMessages).ToHaveCountAsync(1);
            await Expect(assistantMessages.First.Locator("strong")).ToHaveTextAsync("UEFI boot");
            await Expect(assistantMessages.First.Locator(".doc-inline-citation")).ToHaveTextAsync("D1");

            // Also verify standalone /Agent reset button throws zero JS errors.
            await Page.GotoAsync("/Agent");
            await Page.Locator("#agent-new").ClickAsync();

            Assert.AreEqual(0, pageErrors.Count, $"Unexpected browser page errors: {string.Join(" | ", pageErrors)}");
        }
        finally
        {
            releaseRest.TrySetResult();
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
            }
            await provider.StopAsync();
        }
    }

    [TestMethod]
    public async Task FloatingAssistantDarkModeGroupedCitationsOpenTimelineAndTightMobileRenderCleanly()
    {
        var docKey = $"DarkGuard{Guid.NewGuid():N}";
        var callCounter = 0;
        var pageErrors = new List<string>();
        Page.PageError += (_, error) => pageErrors.Add(error);
        var screenshotDir = Environment.GetEnvironmentVariable("CAPTURE_ASSISTANT_SCREENSHOTS_DIR");
        if (!string.IsNullOrWhiteSpace(screenshotDir))
        {
            Directory.CreateDirectory(screenshotDir);
        }

        async Task MaybeScreenshotAsync(string fileName)
        {
            if (!string.IsNullOrWhiteSpace(screenshotDir))
            {
                await Page.ScreenshotAsync(new PageScreenshotOptions
                {
                    Path = Path.Combine(screenshotDir, fileName)
                });
            }
        }

        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async ctx =>
        {
            var step = Interlocked.Increment(ref callCounter);
            ctx.Response.ContentType = "text/event-stream; charset=utf-8";
            if (step == 1)
            {
                var argsJson = JsonSerializer.Serialize(new { query = $"{docKey} stability" });
                var escapedArgs = JsonSerializer.Serialize(argsJson);
                await ctx.Response.WriteAsync(
                    $"data: {{\"choices\":[{{\"delta\":{{\"tool_calls\":[{{\"index\":0,\"id\":\"dark-rag-1\",\"type\":\"function\",\"function\":{{\"name\":\"search_documents\",\"arguments\":{escapedArgs}}}}}]}},\"finish_reason\":null}}]}}\n\n");
                await ctx.Response.WriteAsync(
                    "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"tool_calls\"}]}\n\n");
                await ctx.Response.WriteAsync("data: [DONE]\n\n");
                await ctx.Response.Body.FlushAsync();
                return;
            }

            // Stream a realistic answer combining grouped citations [D1, D2], an ordinary Markdown link [Debian](...),
            // and ordinary brackets [Desktop] — verifying !274 does NOT wipe out the final answer.
            await ctx.Response.WriteAsync(
                "data: {\"choices\":[{\"delta\":{\"role\":\"assistant\",\"content\":\"Built on [Debian](https://www.debian.org) [Desktop] with verified stability \"},\"finish_reason\":null}]}\n\n");
            await ctx.Response.WriteAsync(
                "data: {\"choices\":[{\"delta\":{\"content\":\"across releases [D1, D2].\"},\"finish_reason\":null}]}\n\n");
            await ctx.Response.WriteAsync(
                "data: {\"choices\":[{\"delta\":{},\"finish_reason\":\"stop\"}]}\n\n");
            await ctx.Response.WriteAsync("data: [DONE]\n\n");
            await ctx.Response.Body.FlushAsync();
        });
        await provider.StartAsync();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, $"{provider.Urls.Single()}/v1/chat/completions");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "dark-browser-model");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentApiToken, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.EnableEmbeddingBasedSearch, "False");
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");

                var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
                db.Documents.AddRange(
                    new Document
                    {
                        FilePath = $"guides/{docKey}-stability.md",
                        Title = $"{docKey} Stability Architecture",
                        Content = $"# {docKey} Stability Architecture\n\n{docKey} stability relies on Debian LTS packages.",
                        Category = "guides",
                        SourceCulture = "en-US",
                        FileLastModified = DateTime.UtcNow
                    },
                    new Document
                    {
                        FilePath = $"guides/{docKey}-updates.md",
                        Title = $"{docKey} Update Policy",
                        Content = $"# {docKey} Update Policy\n\n{docKey} stability is preserved via unattended security updates.",
                        Category = "guides",
                        SourceCulture = "en-US",
                        FileLastModified = DateTime.UtcNow
                    });
                await db.SaveChangesAsync();
            }

            await Page.SetViewportSizeAsync(1280, 820);
            await Page.GotoAsync($"/guides/{docKey}-stability.html");
            // Activate real server-persisted dark theme cookie & reload
            var darkRes = await Page.EvaluateAsync<int>(
                "async () => (await fetch('/api/switch-theme', { method: 'POST', headers: { 'Content-Type': 'application/json' }, body: JSON.stringify({ theme: 'dark' }) })).status");
            Assert.AreEqual(200, darkRes);
            await Page.ReloadAsync();
            await Expect(Page.Locator("html")).ToHaveAttributeAsync("data-bs-theme", "dark");

            await Page.Locator("#doc-assistant-toggle").ClickAsync();
            await Page.Locator("#doc-assistant-input").FillAsync($"Is {docKey} stability reliable?");
            await Page.Locator("#doc-assistant-send").ClickAsync();

            var assistantMsg = Page.Locator(".doc-msg-assistant");
            await Expect(assistantMsg).ToBeVisibleAsync(new() { Timeout = 10_000 });
            await Expect(Page.Locator(".doc-msg-streaming")).ToHaveCountAsync(0, new() { Timeout = 10_000 });

            // Final answer must NOT be wiped out; grouped [D1, D2] must normalize into 2 clickable badges,
            // [Debian](...) remains a real external link, and [Desktop] stays intact.
            await Expect(assistantMsg).Not.ToContainTextAsync("Hi, I am a document assistant");
            await Expect(assistantMsg).ToContainTextAsync("[Desktop]");
            await Expect(assistantMsg.Locator("a[href='https://www.debian.org/']")).ToHaveTextAsync("Debian");
            await Expect(assistantMsg.Locator(".doc-inline-citation")).ToHaveCountAsync(2);
            await Expect(assistantMsg.Locator(".doc-inline-citation").Nth(0)).ToHaveTextAsync("D1");
            await Expect(assistantMsg.Locator(".doc-inline-citation").Nth(1)).ToHaveTextAsync("D2");

            // Expand panel on desktop, open the research timeline, click copy button, and hover [D1] in dark mode
            var expandBtn = Page.Locator("#doc-assistant-expand");
            await expandBtn.ClickAsync();
            await Page.WaitForFunctionAsync("() => document.getElementById('doc-assistant-panel').getBoundingClientRect().width >= 660");
            await assistantMsg.Locator(".doc-trail-summary").ClickAsync();
            await Expect(assistantMsg.Locator(".doc-trail-details")).ToHaveAttributeAsync("open", "");
            await Expect(assistantMsg.Locator(".doc-trail-details .doc-timeline-step.is-done").First).ToBeVisibleAsync();

            await assistantMsg.Locator(".doc-msg-copy-btn").ClickAsync();
            await Expect(assistantMsg.Locator(".doc-msg-copy-btn")).ToHaveClassAsync(new Regex("\\bis-copied\\b"));
            await assistantMsg.Locator(".doc-inline-citation").First.HoverAsync();
            var citationPopover = Page.Locator(".doc-citation-popover");
            await Expect(citationPopover).ToBeVisibleAsync();
            var popBox = await citationPopover.BoundingBoxAsync();
            Assert.IsNotNull(popBox);
            Assert.IsTrue(popBox.X >= 0 && popBox.X + popBox.Width <= 1280,
                $"Citation popover overflowed desktop viewport: x={popBox.X}, width={popBox.Width}");

            await AssertAllAssistantSvgsBoundedAndNoOverflowAsync("dark-desktop-expanded-open-timeline");
            await MaybeScreenshotAsync("dark-01-desktop-expanded-open-timeline.png");

            // Navigate to Document B and verify isExpanded persists across page navigation automatically
            await Page.GotoAsync($"/guides/{docKey}-updates.html");
            await Expect(Page.Locator("html")).ToHaveAttributeAsync("data-bs-theme", "dark");
            await Expect(Page.Locator("#doc-assistant-widget")).ToHaveClassAsync(new Regex("\\bis-expanded\\b"));
            await Page.WaitForFunctionAsync("() => document.getElementById('doc-assistant-panel').getBoundingClientRect().width >= 660");
            await Expect(Page.Locator(".doc-msg-assistant .doc-inline-citation")).ToHaveCountAsync(2, new() { Timeout = 10_000 });
            await MaybeScreenshotAsync("dark-02-desktop-expanded-persisted.png");

            // Tight Android mobile viewport (360x800) in dark mode with OPEN research timeline
            await Page.SetViewportSizeAsync(360, 800);
            await Expect(Page.Locator("#doc-assistant-expand")).ToBeHiddenAsync();
            await Page.WaitForFunctionAsync("() => document.getElementById('doc-assistant-panel').getBoundingClientRect().width <= 360");
            await Page.Locator(".doc-msg-assistant .doc-trail-summary").ClickAsync();
            await Expect(Page.Locator(".doc-msg-assistant .doc-trail-details")).ToHaveAttributeAsync("open", "");
            await AssertAllAssistantSvgsBoundedAndNoOverflowAsync("dark-mobile-360-open-timeline");
            var emptyOverflowY = await Page.EvaluateAsync<string>(
                "() => getComputedStyle(document.getElementById('doc-assistant-input')).overflowY");
            Assert.AreEqual("hidden", emptyOverflowY, $"Expected empty textarea overflow-y hidden on 360px mobile, got {emptyOverflowY}.");
            await MaybeScreenshotAsync("dark-03-mobile-360-open-timeline.png");

            await Page.Locator("#doc-assistant-input").FillAsync("Line 1\nLine 2\nLine 3\nLine 4\nLine 5\nLine 6\nLine 7\nLine 8");
            var filledMetrics = await Page.EvaluateAsync<string>(@"() => {
                const el = document.getElementById('doc-assistant-input');
                return `${Math.round(el.getBoundingClientRect().height)}:${getComputedStyle(el).overflowY}`;
            }");
            var textareaParts = filledMetrics.Split(':');
            var filledHeight = int.Parse(textareaParts[0]);
            Assert.IsTrue(filledHeight is >= 96 and <= 112, $"Expected filled textarea height in [96, 112], got {filledMetrics}.");
            Assert.AreEqual("auto", textareaParts[1], $"Expected filled textarea overflow-y auto, got {filledMetrics}.");

            await Page.Locator("#doc-assistant-input").FillAsync(string.Empty);
            var clearedOverflowY = await Page.EvaluateAsync<string>(
                "() => getComputedStyle(document.getElementById('doc-assistant-input')).overflowY");
            Assert.AreEqual("hidden", clearedOverflowY, $"Expected cleared textarea overflow-y hidden, got {clearedOverflowY}.");

            Assert.AreEqual(0, pageErrors.Count, $"Unexpected browser page errors: {string.Join(" | ", pageErrors)}");
        }
        finally
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
            }
            await provider.StopAsync();
        }
    }

    private async Task AssertAllAssistantSvgsBoundedAndNoOverflowAsync(string stageLabel)
    {
        var violations = await Page.EvaluateAsync<string[]>(@"() => {
            const problems = [];
            const widget = document.getElementById('doc-assistant-widget');
            const panel = document.getElementById('doc-assistant-panel');
            const viewport = document.getElementById('doc-assistant-viewport');
            if (!widget || !panel) {
                return ['Missing #doc-assistant-widget or #doc-assistant-panel'];
            }
            if (document.documentElement.scrollWidth > window.innerWidth + 1) {
                problems.push(`Document horizontal overflow: scrollWidth=${document.documentElement.scrollWidth} > innerWidth=${window.innerWidth}`);
            }
            if (panel.scrollWidth > panel.clientWidth + 1) {
                problems.push(`Panel horizontal overflow: scrollWidth=${panel.scrollWidth} > clientWidth=${panel.clientWidth}`);
            }
            if (viewport && viewport.scrollWidth > viewport.clientWidth + 1) {
                problems.push(`Viewport horizontal overflow: scrollWidth=${viewport.scrollWidth} > clientWidth=${viewport.clientWidth}`);
            }
            const panelRect = panel.getBoundingClientRect();
            for (const bubble of panel.querySelectorAll('.doc-msg-bubble')) {
                const bRect = bubble.getBoundingClientRect();
                if (bRect.width > 0 && (bRect.left < panelRect.left - 1 || bRect.right > panelRect.right + 1)) {
                    problems.push(`Bubble clipped outside panel: bubble=[${Math.round(bRect.left)}..${Math.round(bRect.right)}] vs panel=[${Math.round(panelRect.left)}..${Math.round(panelRect.right)}]`);
                }
            }
            for (const svg of widget.querySelectorAll('svg')) {
                const style = window.getComputedStyle(svg);
                if (style.display === 'none' || style.visibility === 'hidden') {
                    continue;
                }
                const rect = svg.getBoundingClientRect();
                if (rect.width === 0 && rect.height === 0) {
                    continue;
                }
                if (rect.width > 36 || rect.height > 36) {
                    const parentClass = svg.parentElement ? svg.parentElement.className : '';
                    problems.push(`Oversized SVG (${Math.round(rect.width)}x${Math.round(rect.height)}) inside '${parentClass}'`);
                }
            }
            return problems;
        }");

        Assert.AreEqual(0, violations.Length,
            $"Visual layout violations at [{stageLabel}]: {string.Join("; ", violations)}");
    }
}
