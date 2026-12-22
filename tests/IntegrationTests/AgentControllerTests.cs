using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using Aiursoft.DocsViewer.Controllers;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Models.AgentViewModels;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Abstractions;
using Microsoft.AspNetCore.Mvc.ModelBinding;
using Microsoft.AspNetCore.Mvc.Razor;
using Microsoft.AspNetCore.Mvc.Rendering;
using Microsoft.AspNetCore.Mvc.ViewFeatures;

namespace Aiursoft.DocsViewer.Tests.IntegrationTests;

[TestClass]
public sealed class AgentControllerTests : TestBase
{
    private async Task ResetAgentSettingsAsync()
    {
        if (Server is null) return;
        using var scope = Server.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, string.Empty);
        await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, string.Empty);
        await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentApiToken, string.Empty);
        await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
        await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
    }

    private HttpClient CreateFreshAnonymousClient()
    {
        var handler = new HttpClientHandler
        {
            CookieContainer = new CookieContainer(),
            AllowAutoRedirect = false
        };
        return new HttpClient(handler) { BaseAddress = Http.BaseAddress };
    }

    private static async Task<string> GetAntiCsrfTokenAsync(HttpClient client, string url)
    {
        var response = await client.GetAsync(url);
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        var match = Regex.Match(html,
            @"<input name=""__RequestVerificationToken"" type=""hidden"" value=""([^""]+)"" />");
        Assert.IsTrue(match.Success, $"Could not find anti-CSRF token on {url}");
        return match.Groups[1].Value;
    }

    [TestMethod]
    public async Task AnonymousAgentAccessRespectsRequireLoginToReadAndAllowAnonymousSetting()
    {
        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, "https://agent.example/v1/chat/completions");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "aiursoft-instruct:latest");
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
            }

            // Default public site: anonymous visitor can access /Agent and sees the floating widget on /.
            var publicAgent = await Http.GetAsync("/Agent");
            Assert.AreEqual(HttpStatusCode.OK, publicAgent.StatusCode);
            var publicAgentHtml = await publicAgent.Content.ReadAsStringAsync();
            Assert.Contains("Guest mode: up to 4 questions every 15 minutes.", publicAgentHtml);

            var publicHome = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, publicHome.StatusCode);
            var publicHomeHtml = await publicHome.Content.ReadAsStringAsync();
            Assert.Contains("id=\"doc-assistant-widget\"", publicHomeHtml);

            // When RequireLoginToRead is enabled, anonymous access is strictly blocked even if AllowAnonymousAgent is True.
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "True");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
            }

            AssertRedirect(await Http.GetAsync("/Agent"), "/Account/Login", exact: false);
            AssertRedirect(await Http.GetAsync("/Agent/Conversations"), "/Account/Login", exact: false);
            AssertRedirect(await Http.GetAsync($"/Agent/Status?conversationId={Guid.NewGuid()}"), "/Account/Login", exact: false);

            // When AllowAnonymousAgent is False on a public site, anonymous access is also blocked and widget is hidden.
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "False");
            }

            AssertRedirect(await Http.GetAsync("/Agent"), "/Account/Login", exact: false);
            AssertRedirect(await Http.GetAsync("/Agent/Conversations"), "/Account/Login", exact: false);
            var disabledHome = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, disabledHome.StatusCode);
            Assert.DoesNotContain("id=\"doc-assistant-widget\"", await disabledHome.Content.ReadAsStringAsync());

            // Signed-in users still have full access when AllowAnonymousAgent is False.
            await LoginAsAdmin();
            var authAgent = await Http.GetAsync("/Agent");
            Assert.AreEqual(HttpStatusCode.OK, authAgent.StatusCode);
            var authHome = await Http.GetAsync("/");
            Assert.Contains("id=\"doc-assistant-widget\"", await authHome.Content.ReadAsStringAsync());
        }
        finally
        {
            await ResetAgentSettingsAsync();
        }
    }

    [TestMethod]
    public async Task AnonymousVisitorsHaveIsolatedConversationsAndSharePerIpFourPerFifteenMinutesLimit()
    {
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", () => Results.Json(new
        {
            choices = new[]
            {
                new
                {
                    finish_reason = "stop",
                    message = new { role = "assistant", content = "Quick test reply." }
                }
            }
        }));
        await provider.StartAsync();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, $"{provider.Urls.Single()}/v1/chat/completions");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "local-test-model");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentApiToken, string.Empty);
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
            }

            using var visitorA = CreateFreshAnonymousClient();
            using var visitorB = CreateFreshAnonymousClient();

            var tokenA = await GetAntiCsrfTokenAsync(visitorA, "/Agent");
            using var sendA = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
            sendA.Content = JsonContent.Create(new { Message = "Hello from visitor A", ConversationId = (Guid?)null });
            sendA.Headers.Add("RequestVerificationToken", tokenA);
            var respA = await visitorA.SendAsync(sendA);
            Assert.AreEqual(HttpStatusCode.OK, respA.StatusCode);

            // Verify an HttpOnly anonymous owner cookie was issued.
            Assert.IsTrue(respA.Headers.TryGetValues("Set-Cookie", out var setCookies));
            Assert.IsNotNull(setCookies);
            var anonCookieHeader = setCookies.FirstOrDefault(c => c.StartsWith($"{AgentController.AnonymousOwnerCookieName}=", StringComparison.Ordinal));
            Assert.IsNotNull(anonCookieHeader, "Expected anonymous owner cookie to be set.");
            Assert.Contains("httponly", anonCookieHeader.ToLowerInvariant());

            var payloadA = await respA.Content.ReadFromJsonAsync<JsonElement>();
            var convIdA = payloadA.GetProperty("ConversationId").GetGuid();

            // Visitor B on the exact same localhost IP MUST NOT see Visitor A's conversation or status.
            var listB = await visitorB.GetAsync("/Agent/Conversations");
            Assert.AreEqual(HttpStatusCode.OK, listB.StatusCode);
            var listBJson = await listB.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual(0, listBJson.GetProperty("Conversations").GetArrayLength());

            var statusB = await visitorB.GetAsync($"/Agent/Status?conversationId={convIdA}");
            Assert.AreEqual(HttpStatusCode.NotFound, statusB.StatusCode);

            // Visitor A sees its own conversation.
            var statusA = await visitorA.GetAsync($"/Agent/Status?conversationId={convIdA}");
            Assert.AreEqual(HttpStatusCode.OK, statusA.StatusCode);

            // Exhaust the remaining 3 messages (total 4 from this IP) using fresh anonymous clients (simulating cookie clears).
            for (var i = 0; i < 3; i++)
            {
                using var freshVisitor = CreateFreshAnonymousClient();
                var token = await GetAntiCsrfTokenAsync(freshVisitor, "/Agent");
                using var req = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
                req.Content = JsonContent.Create(new { Message = $"Guest message {i + 2}", ConversationId = (Guid?)null });
                req.Headers.Add("RequestVerificationToken", token);
                var resp = await freshVisitor.SendAsync(req);
                Assert.AreEqual(HttpStatusCode.OK, resp.StatusCode, $"Expected guest message #{i + 2} to succeed.");
                // Wait briefly for the mock provider turn to finish so concurrency slot is released.
                var cid = (await resp.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ConversationId").GetGuid();
                for (var poll = 0; poll < 30; poll++)
                {
                    var st = await freshVisitor.GetFromJsonAsync<JsonElement>($"/Agent/Status?conversationId={cid}");
                    if (st.GetProperty("State").GetString() is "Completed" or "Error" or "Cancelled") break;
                    await Task.Delay(50);
                }
            }

            // 5th anonymous message from the same IP (even with a brand new client / cleared cookies) MUST be 429 rate limited.
            using var fifthVisitor = CreateFreshAnonymousClient();
            var token5 = await GetAntiCsrfTokenAsync(fifthVisitor, "/Agent");
            using var req5 = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
            req5.Content = JsonContent.Create(new { Message = "Guest message 5 should be blocked", ConversationId = (Guid?)null });
            req5.Headers.Add("RequestVerificationToken", token5);
            var resp5 = await fifthVisitor.SendAsync(req5);
            Assert.AreEqual(HttpStatusCode.TooManyRequests, resp5.StatusCode);
            Assert.IsTrue(resp5.Headers.Contains("Retry-After"));
            var payload5 = await resp5.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("AnonymousRateLimited", payload5.GetProperty("Code").GetString());
            Assert.IsTrue(payload5.GetProperty("SignInSuggested").GetBoolean());
            Assert.Contains("4 questions every 15 minutes", payload5.GetProperty("ErrorMessage").GetString()!);
        }
        finally
        {
            await ResetAgentSettingsAsync();
            await provider.StopAsync();
        }
    }

    [TestMethod]
    public async Task AuthenticatedPageRendersFormAndNavigationWithoutConfiguration()
    {
        await ResetAgentSettingsAsync();
        await LoginAsAdmin();
        var response = await Http.GetAsync("/Agent");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        Assert.AreEqual("noindex, nofollow", response.Headers.GetValues("X-Robots-Tag").Single());
        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains("Document Assistant", html);
        Assert.Contains("__RequestVerificationToken", html);
        Assert.Contains("The assistant is not configured", html);
        Assert.Contains("maxlength=\"2000\"", html);
        Assert.Contains("node_modules/@aiursoft/uistack-markdown-ui/dist/index.global.js", html);
        Assert.Contains("styles/markdown-reader.css", html);
        Assert.Contains("scripts/agent-chat.js", html);
        Assert.Contains("Press Enter to send and Shift+Enter for a new line.", html);
        Assert.Contains("/Agent", html);
        Assert.DoesNotContain("<form id=\"agent-form\" method=\"post\"", html);
    }

    [TestMethod]
    public async Task LegacyFormPostToAgentIndexIsRejectedWithoutCallingProvider()
    {
        var providerCalls = 0;
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", () =>
        {
            Interlocked.Increment(ref providerCalls);
            return Results.Json(new { choices = Array.Empty<object>() });
        });
        await provider.StartAsync();

        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, $"{provider.Urls.Single()}/v1/chat/completions");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "local-test-model");
                await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
                await settings.UpdateSettingAsync(SettingsMap.AllowAnonymousAgent, "True");
            }

            var anonResponse = await PostForm("/Agent", new() { ["Question"] = "spam contact form message" });
            Assert.AreEqual(HttpStatusCode.NotFound, anonResponse.StatusCode);

            var noTokenResponse = await PostForm("/Agent", new() { ["Question"] = "spam without token" }, includeToken: false);
            Assert.AreEqual(HttpStatusCode.NotFound, noTokenResponse.StatusCode);

            Assert.AreEqual(0, providerCalls);
        }
        finally
        {
            await ResetAgentSettingsAsync();
            await provider.StopAsync();
        }
    }

    [TestMethod]
    public async Task SendMessageRequiresAntiforgery()
    {
        await LoginAsAdmin();
        using var request = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
        request.Content = JsonContent.Create(new { Message = "hello", ConversationId = (Guid?)null });
        var response = await Http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [TestMethod]
    public async Task UnconfiguredSendMessageReturnsBadRequestAndNeverContactsProvider()
    {
        await ResetAgentSettingsAsync();
        await LoginAsAdmin();
        var token = await GetAntiCsrfToken("/Agent");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
        request.Content = JsonContent.Create(new { Message = "<script>alert(1)</script>", ConversationId = (Guid?)null });
        request.Headers.Add("RequestVerificationToken", token);
        var response = await Http.SendAsync(request);
        Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.AreEqual("The assistant is not configured.", payload.GetProperty("ErrorMessage").GetString());
    }

    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConfiguredSendMessageSearchesDocumentsAndValidatesCitations(bool inventCitation)
    {
        var keyword = $"Quartz{Guid.NewGuid():N}";
        var requests = new ConcurrentQueue<JsonElement>();
        var providerBuilder = WebApplication.CreateSlimBuilder();
        providerBuilder.WebHost.UseUrls("http://127.0.0.1:0");
        await using var provider = providerBuilder.Build();
        provider.MapPost("/v1/chat/completions", async (HttpRequest request) =>
        {
            using var body = await JsonDocument.ParseAsync(request.Body, cancellationToken: request.HttpContext.RequestAborted);
            requests.Enqueue(body.RootElement.Clone());
            if (requests.Count == 1)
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
                                        id = "search-1",
                                        type = "function",
                                        function = new { name = "search_documents", arguments = JsonSerializer.Serialize(new { query = $"{keyword} deployment" }) }
                                    }
                                }
                            }
                        }
                    }
                });
            }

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
                            content = inventCitation
                                ? "Unsupported provider claim [D999]"
                                : "Quartz deployment requires the release switch. [D1]"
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
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "local-test-model");
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentApiToken, string.Empty);
                // Force deterministic lexical retrieval without making any embedding requests.
                await settings.UpdateSettingAsync(SettingsMap.EnableEmbeddingBasedSearch, "False");
                var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
                db.Documents.Add(new Document
                {
                    FilePath = $"guides/{keyword}/quartz.md",
                    Title = $"{keyword} deployment guide",
                    Content = "Quartz deployment requires the release switch.",
                    Category = "guides",
                    SourceCulture = "en-US",
                    FileLastModified = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                });
                await db.SaveChangesAsync();
            }

            await LoginAsAdmin();
            var token = await GetAntiCsrfToken("/Agent");
            using var sendReq = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
            sendReq.Content = JsonContent.Create(new { Message = "What does Quartz deployment require?", ConversationId = (Guid?)null });
            sendReq.Headers.Add("RequestVerificationToken", token);
            var response = await Http.SendAsync(sendReq);
            Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
            var conversationId = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("ConversationId").GetGuid();

            JsonElement status = default;
            for (var poll = 0; poll < 60; poll++)
            {
                status = await Http.GetFromJsonAsync<JsonElement>($"/Agent/Status?conversationId={conversationId}");
                if (status.GetProperty("State").GetString() is "Completed" or "Error" or "Cancelled") break;
                await Task.Delay(50);
            }

            Assert.AreEqual("Completed", status.GetProperty("State").GetString());
            Assert.AreEqual(2, requests.Count);
            var calls = requests.ToArray();
            Assert.AreEqual("local-test-model", calls[0].GetProperty("model").GetString());
            var exposedTools = calls[0].GetProperty("tools").EnumerateArray()
                .Select(t => t.GetProperty("function").GetProperty("name").GetString())
                .ToArray();
            CollectionAssert.Contains(exposedTools, "search_documents");
            CollectionAssert.Contains(exposedTools, "read_document");
            var toolMessage = calls[1].GetProperty("messages").EnumerateArray()
                .Single(message => message.GetProperty("role").GetString() == "tool");
            Assert.AreEqual("search-1", toolMessage.GetProperty("tool_call_id").GetString());
            using var evidence = JsonDocument.Parse(toolMessage.GetProperty("content").GetString()!);
            // Keyword search matches any term; the unique title term must rank this document first.
            var document = evidence.RootElement.GetProperty("results").EnumerateArray().First();
            Assert.AreEqual($"{keyword} deployment guide", document.GetProperty("title").GetString());
            Assert.AreEqual("[D1]", document.GetProperty("citation").GetString());
            Assert.AreEqual("Quartz deployment requires the release switch.", document.GetProperty("excerpt").GetString());

            var assistantMessage = status.GetProperty("Messages").EnumerateArray()
                .Last(m => m.GetProperty("Role").GetString() == "assistant");
            var content = assistantMessage.GetProperty("Content").GetString()!;
            var citations = assistantMessage.GetProperty("Citations").EnumerateArray().ToArray();

            if (inventCitation)
            {
                Assert.Contains("Please try asking about the available documents", content);
                Assert.DoesNotContain("Unsupported provider claim", content);
                Assert.AreEqual(0, citations.Length);
            }
            else
            {
                Assert.Contains("Quartz deployment requires the release switch. [D1]", content);
                Assert.AreEqual(1, citations.Length);
                Assert.AreEqual($"{keyword} deployment guide", citations[0].GetProperty("Title").GetString());
                Assert.Contains("/Documents/Detail?path=guides", citations[0].GetProperty("Url").GetString()!);
                Assert.Contains("quartz.md", citations[0].GetProperty("Url").GetString()!);
            }
        }
        finally
        {
            await ResetAgentSettingsAsync();
            await provider.StopAsync();
        }
    }

    [TestMethod]
    public async Task AnswerAndCitationTextAreHtmlEncoded()
    {
        using var scope = Server!.Services.CreateScope();
        var services = scope.ServiceProvider;
        var http = new DefaultHttpContext { RequestServices = services };
        http.Request.Scheme = "http";
        http.Request.Host = new HostString("localhost");
        http.SetEndpoint(new Endpoint(_ => Task.CompletedTask, new EndpointMetadataCollection(), "test"));
        var action = new ActionContext(http, new RouteData(), new ActionDescriptor());
        var engine = services.GetRequiredService<IRazorViewEngine>();
        var view = engine.GetView(null, "/Views/Agent/Index.cshtml", false);
        Assert.IsTrue(view.Success);
        var razorView = view.View ?? throw new InvalidOperationException("The Agent view could not be loaded.");
        var data = new ViewDataDictionary(
            new EmptyModelMetadataProvider(),
            new ModelStateDictionary())
        {
            Model = new IndexViewModel
            {
                Configured = true,
                Answer = "<script>alert('answer')</script> [D1]",
                Citations = [new("[D1]", "<img src=x onerror=alert(1)>", "file.md", "excerpt", "/Documents/Detail?path=file.md")]
            }
        };
        var temp = new TempDataDictionary(http, services.GetRequiredService<ITempDataProvider>());
        using var writer = new StringWriter();
        var context = new ViewContext(action, razorView, data, temp, writer, new HtmlHelperOptions());
        await razorView.RenderAsync(context);
        var html = writer.ToString();
        Assert.Contains("&lt;script&gt;", html);
        Assert.Contains("&lt;img", html);
        Assert.DoesNotContain("<script>alert", html);
        Assert.DoesNotContain("<img src=x", html);
    }

    [TestMethod]
    [DataRow("not-a-uri", "test-model")]
    [DataRow("ftp://agent.example/v1/chat/completions", "test-model")]
    [DataRow("http://127.0.0.1:1/v1/chat/completions", " ")]
    public async Task InvalidAgentEndpointOrModelIsRejectedBeforeConversationAdmission(string endpoint, string model)
    {
        try
        {
            using (var scope = Server!.Services.CreateScope())
            {
                var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, endpoint);
                await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, model);
            }

            await LoginAsAdmin();
            var page = await Http.GetAsync("/Agent");
            Assert.AreEqual(HttpStatusCode.OK, page.StatusCode);
            var html = await page.Content.ReadAsStringAsync();
            Assert.Contains("The assistant is not configured", html);
            Assert.Contains("id=\"agent-send\" type=\"submit\" class=\"btn btn-primary\" disabled", html);

            var token = await GetAntiCsrfToken("/Agent");
            using var request = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
            request.Content = JsonContent.Create(new { Message = "question", ConversationId = (Guid?)null });
            request.Headers.Add("RequestVerificationToken", token);
            var response = await Http.SendAsync(request);
            Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
            var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.AreEqual("The assistant is not configured.", payload.GetProperty("ErrorMessage").GetString());
            Assert.IsFalse(payload.TryGetProperty("ConversationId", out _));
        }
        finally
        {
            await ResetAgentSettingsAsync();
        }
    }

    [TestMethod]
    public async Task OversizedAndBlankQuestionsAreRejectedBeforeProviderCall()
    {
        try
        {
            await LoginAsAdmin();
            using var scope = Server!.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentInstance, "http://127.0.0.1:1/v1/chat/completions");
            await settings.UpdateSettingAsync(SettingsMap.OpenAiAgentModel, "test");
            var token = await GetAntiCsrfToken("/Agent");
            foreach (var question in new[] { " ", new string('x', 2001) })
            {
                using var request = new HttpRequestMessage(HttpMethod.Post, "/Agent/SendMessage");
                request.Content = JsonContent.Create(new { Message = question, ConversationId = (Guid?)null });
                request.Headers.Add("RequestVerificationToken", token);
                var response = await Http.SendAsync(request);
                Assert.AreEqual(HttpStatusCode.BadRequest, response.StatusCode);
                var payload = await response.Content.ReadFromJsonAsync<JsonElement>();
                Assert.Contains("at most 2000 characters", payload.GetProperty("ErrorMessage").GetString()!);
            }
        }
        finally
        {
            await ResetAgentSettingsAsync();
        }
    }
}
