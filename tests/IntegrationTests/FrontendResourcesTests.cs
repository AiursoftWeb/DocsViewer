using Aiursoft.DocsViewer.Services;

namespace Aiursoft.DocsViewer.Tests.IntegrationTests;

[TestClass]
public class FrontendResourcesTests : TestBase
{
    [TestMethod]
    [DataRow("css/app.css", "text/css")]
    [DataRow("js/app.js", "text/javascript")]
    [DataRow("fonts/poppins-latin-400-normal.woff2", "font/woff2")]
    [DataRow("img/flags/cn.png", "image/png")]
    public async Task ServesApplicationUiStackAssets(string path, string contentType)
    {
        var response = await Http.GetAsync($"/node_modules/@aiursoft/uistack/dist/{path}");
        response.EnsureSuccessStatusCode();
        Assert.AreEqual(contentType, response.Content.Headers.ContentType?.MediaType);
        Assert.IsGreaterThan(0, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [TestMethod]
    [DataRow("/scripts/clickable-row.js")]
    [DataRow("/scripts/auto-submit.js")]
    [DataRow("/scripts/file-upload.js")]
    [DataRow("/scripts/jobs.js")]
    [DataRow("/scripts/delete-account.js")]
    [DataRow("/scripts/system.js")]
    public async Task ServesExternalizedApplicationScripts(string path)
    {
        var response = await Http.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.AreEqual("text/javascript", response.Content.Headers.ContentType?.MediaType);
        Assert.IsGreaterThan(0, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [TestMethod]
    [DataRow("/styles/docs-layout.css")]
    [DataRow("/styles/markdown-reader.css")]
    public async Task ServesDocsViewerStylesheets(string path)
    {
        var response = await Http.GetAsync(path);
        response.EnsureSuccessStatusCode();
        Assert.AreEqual("text/css", response.Content.Headers.ContentType?.MediaType);
        Assert.IsGreaterThan(0, (await response.Content.ReadAsByteArrayAsync()).Length);
    }

    [TestMethod]
    public void MarkdownRendererPreservesAdmonitionLucideIconsWhileDisablingRawHtml()
    {
        using var scope = Server!.Services.CreateScope();
        var renderer = scope.ServiceProvider.GetRequiredService<DocumentMarkdownRenderer>();
        var html = renderer.RenderHtml(
            "!!! tip \"Need a quick answer?\"\n    Use the assistant.\n\n<i data-lucide=\"skull\"></i><script>alert(1)</script>");

        Assert.Contains("data-lucide=\"lightbulb\"", html, StringComparison.Ordinal);
        Assert.Contains("aria-hidden=\"true\"", html, StringComparison.Ordinal);
        Assert.Contains("admonition-icon text-success", html, StringComparison.Ordinal);
        Assert.DoesNotContain("&#128161;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<i data-lucide=\"skull\"", html, StringComparison.Ordinal);
        Assert.Contains("&lt;i data-lucide=\"skull\"&gt;", html, StringComparison.Ordinal);
        Assert.DoesNotContain("<script>", html, StringComparison.Ordinal);
    }
}
