using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;

namespace Aiursoft.DocsViewer.Tests.IntegrationTests;

[TestClass]
public sealed class FloatingAssistantIntegrationTests : TestBase
{
    [TestMethod]
    public async Task FloatingAssistantFollowsVisibilityRulesAndRemovesSidebarMenu()
    {
        var docSlug = $"getting-started-{Guid.NewGuid():N}";
        var docFilePath = $"guides/{docSlug}.md";
        var docUrl = $"/guides/{docSlug}.html";

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, "https://agent.example/v1/chat/completions");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "test-model");
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");

                var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
                db.Documents.Add(new Document
                {
                    FilePath = docFilePath,
                    Title = "Getting Started Guide",
                    Content = "Welcome to DocsViewer.\n\n## Installation\n\nRun the installer.",
                    Category = "guides",
                    SourceCulture = "en-US",
                    FileLastModified = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }

            // 1a. Anonymous visitor on public site with AllowAnonymousAgent=True: floating widget IS rendered with guest note
            var anonDoc = await Http.GetAsync(docUrl);
            Assert.AreEqual(HttpStatusCode.OK, anonDoc.StatusCode);
            var anonHtml = await anonDoc.Content.ReadAsStringAsync();
            Assert.Contains("id=\"doc-assistant-widget\"", anonHtml);
            Assert.Contains("styles/agent-widget.css", anonHtml);
            Assert.Contains("Guest mode: up to 4 questions every 15 minutes.", anonHtml);
            Assert.Contains("Automated AI assistant", anonHtml);
            Assert.Contains("href=\"https://www.aiursoft.com/privacy\"", anonHtml);
            Assert.DoesNotContain("href=\"/Agent\"", anonHtml);

            // 1a-ii. Custom PrivacyPolicyUrl overrides footer and assistant link; unsafe URL is suppressed
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.PrivacyPolicyUrl, "https://www.anduinos.com/privacy.html");
            }
            var customPrivacyHtml = await (await Http.GetAsync(docUrl)).Content.ReadAsStringAsync();
            Assert.Contains("href=\"https://www.anduinos.com/privacy.html\"", customPrivacyHtml);
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.PrivacyPolicyUrl, "javascript:alert(1)");
            }
            var unsafePrivacyHtml = await (await Http.GetAsync(docUrl)).Content.ReadAsStringAsync();
            Assert.DoesNotContain("javascript:alert(1)", unsafePrivacyHtml);
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.PrivacyPolicyUrl, "https://www.aiursoft.com/privacy");
            }

            // 1b. Anonymous visitor when AllowAnonymousAgent=False: widget is hidden
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "False");
            }
            var anonDisabledDoc = await Http.GetAsync(docUrl);
            Assert.AreEqual(HttpStatusCode.OK, anonDisabledDoc.StatusCode);
            var anonDisabledHtml = await anonDisabledDoc.Content.ReadAsStringAsync();
            Assert.DoesNotContain("id=\"doc-assistant-widget\"", anonDisabledHtml);
            Assert.DoesNotContain("styles/agent-widget.css", anonDisabledHtml);
            Assert.DoesNotContain("href=\"/Agent\"", anonDisabledHtml);

            // 2. Signed-in user when Agent IS configured: floating widget IS rendered with current doc metadata
            await LoginAsAdmin();
            var configuredDoc = await Http.GetAsync(docUrl);
            Assert.AreEqual(HttpStatusCode.OK, configuredDoc.StatusCode);
            var configuredHtml = await configuredDoc.Content.ReadAsStringAsync();
            Assert.Contains("id=\"doc-assistant-widget\"", configuredHtml);
            Assert.Contains("styles/agent-widget.css", configuredHtml);
            Assert.Contains($"data-current-doc-path=\"{docFilePath}\"", configuredHtml);
            Assert.Contains("data-current-doc-title=\"Getting Started Guide\"", configuredHtml);
            Assert.DoesNotContain("Guest mode: up to 4 questions every 15 minutes.", configuredHtml);
            Assert.DoesNotContain("href=\"/Agent\"", configuredHtml);

            // 3. Legacy /Agent fallback page does not duplicate the floating widget
            var fallbackPage = await Http.GetAsync("/Agent");
            Assert.AreEqual(HttpStatusCode.OK, fallbackPage.StatusCode);
            var fallbackHtml = await fallbackPage.Content.ReadAsStringAsync();
            Assert.Contains("id=\"agent-form\"", fallbackHtml);
            Assert.DoesNotContain("id=\"doc-assistant-widget\"", fallbackHtml);

            // 4. Signed-in user when Agent is NOT configured: no floating widget and no sidebar nav item
            using (var scope = Server.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, string.Empty);
            }

            var unconfiguredDoc = await Http.GetAsync(docUrl);
            Assert.AreEqual(HttpStatusCode.OK, unconfiguredDoc.StatusCode);
            var unconfiguredHtml = await unconfiguredDoc.Content.ReadAsStringAsync();
            Assert.DoesNotContain("id=\"doc-assistant-widget\"", unconfiguredHtml);
            Assert.DoesNotContain("href=\"/Agent\"", unconfiguredHtml);
        }
        finally
        {
            using var scope = Server!.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, string.Empty);
            await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, string.Empty);
            await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
            await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
        }
    }

    [TestMethod]
    public async Task MultiTurnConversationSupportsSamePageFollowUpAndCrossPageTopicSwitch()
    {
        var alphaKey = $"Alpha{Guid.NewGuid():N}";
        var betaKey = $"Beta{Guid.NewGuid():N}";
        var requests = new ConcurrentQueue<JsonElement>();

        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpRequest request) =>
        {
            using var body = await JsonDocument.ParseAsync(request.Body);
            requests.Enqueue(body.RootElement.Clone());
            var step = requests.Count;
            return step switch
            {
                // Turn 1 (Alpha page): searches Alpha -> answers with [D1]
                1 => Results.Json(new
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
                                        id = "call-alpha",
                                        type = "function",
                                        function = new { name = "search_documents", arguments = JsonSerializer.Serialize(new { query = alphaKey }) }
                                    }
                                }
                            }
                        }
                    }
                }),
                2 => Results.Json(new
                {
                    choices = new[]
                    {
                        new { finish_reason = "stop", message = new { role = "assistant", content = "Alpha listens on port 8080. [D1]" } }
                    }
                }),
                // Turn 2 (Same Alpha page follow-up): answers directly from Turn 1's [D1] without re-searching
                3 => Results.Json(new
                {
                    choices = new[]
                    {
                        new { finish_reason = "stop", message = new { role = "assistant", content = "Summary: port 8080 is used. [D1]" } }
                    }
                }),
                // Turn 3 (Switched to Beta page): searches Beta -> answers with [D2]
                4 => Results.Json(new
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
                                        id = "call-beta",
                                        type = "function",
                                        function = new { name = "search_documents", arguments = JsonSerializer.Serialize(new { query = betaKey }) }
                                    }
                                }
                            }
                        }
                    }
                }),
                _ => Results.Json(new
                {
                    choices = new[]
                    {
                        new { finish_reason = "stop", message = new { role = "assistant", content = "Beta listens on port 9090. [D2]" } }
                    }
                })
            };
        });
        await provider.StartAsync();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, $"{provider.Urls.Single()}/v1/chat/completions");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "test-model");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentApiToken, "");
                await settings.UpdateSettingAsync(SettingsMap.EnableEmbeddingBasedSearch, "False");

                var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
                db.Documents.AddRange(
                    new Document
                    {
                        FilePath = $"guides/{alphaKey}.md",
                        Title = $"{alphaKey} Manual",
                        Content = $"Lead overview for {alphaKey}.\n\n## Network Port\n\nAlpha listens on port 8080.",
                        Category = "guides",
                        SourceCulture = "en-US",
                        FileLastModified = DateTime.UtcNow
                    },
                    new Document
                    {
                        FilePath = $"guides/{betaKey}.md",
                        Title = $"{betaKey} Manual",
                        Content = $"Lead overview for {betaKey}.\n\n## Network Port\n\nBeta listens on port 9090.",
                        Category = "guides",
                        SourceCulture = "en-US",
                        FileLastModified = DateTime.UtcNow
                    });
                await db.SaveChangesAsync();
            }

            await LoginAsAdmin();
            var token = await GetAntiCsrfToken($"/guides/{alphaKey}.html");

            async Task<Guid> SendTurn(string message, Guid? conversationId, string docPath)
            {
                using var req = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
                req.Content = JsonContent.Create(new
                {
                    Message = message,
                    ConversationId = conversationId,
                    CurrentDocumentPath = docPath
                });
                req.Headers.Add("RequestVerificationToken", token);
                using var resp = await Http.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode);
                return (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ConversationId").GetGuid();
            }

            async Task<JsonElement> WaitCompleted(Guid id)
            {
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(15));
                while (true)
                {
                    var state = await Http.GetFromJsonAsync<JsonElement>($"/Agent/Status?conversationId={id}", cts.Token);
                    if (state.GetProperty("State").GetString() is "Completed" or "Error" or "Cancelled")
                        return state;
                    await Task.Delay(80, cts.Token);
                }
            }

            // Turn 1 on Alpha
            var convId = await SendTurn("What port does this service use?", null, $"guides/{alphaKey}.md");
            var state1 = await WaitCompleted(convId);
            Assert.AreEqual("Completed", state1.GetProperty("State").GetString());
            Assert.AreEqual("Alpha listens on port 8080. [D1]", state1.GetProperty("Messages")[1].GetProperty("Content").GetString());

            // Turn 2 follow-up on same Alpha page (reusing [D1] without new tool call)
            await SendTurn("Give me a one-line summary of that.", convId, $"guides/{alphaKey}.md");
            var state2 = await WaitCompleted(convId);
            Assert.AreEqual("Completed", state2.GetProperty("State").GetString());
            Assert.AreEqual("Summary: port 8080 is used. [D1]", state2.GetProperty("Messages")[3].GetProperty("Content").GetString());
            Assert.AreEqual("[D1]", state2.GetProperty("Messages")[3].GetProperty("Citations")[0].GetProperty("Label").GetString());

            // Turn 3 after navigating to Beta page
            await SendTurn("What about the port on this page?", convId, $"guides/{betaKey}.md");
            var state3 = await WaitCompleted(convId);
            Assert.AreEqual("Completed", state3.GetProperty("State").GetString());
            Assert.AreEqual("Beta listens on port 9090. [D2]", state3.GetProperty("Messages")[5].GetProperty("Content").GetString());

            var recorded = requests.ToArray();
            var turn1System = recorded[0].GetProperty("messages")[0].GetProperty("content").GetString()!;
            StringAssert.Contains(turn1System, $"Title: {alphaKey} Manual");
            StringAssert.Contains(turn1System, "## Network Port");

            var turn3System = recorded[3].GetProperty("messages")[0].GetProperty("content").GetString()!;
            StringAssert.Contains(turn3System, $"Navigation update: User switched reading view from guides/{alphaKey}.md to guides/{betaKey}.md");
            StringAssert.Contains(turn3System, $"Title: {betaKey} Manual");
        }
        finally
        {
            using var scope = Server!.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, string.Empty);
            await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, string.Empty);
            await provider.StopAsync();
        }
    }
}
