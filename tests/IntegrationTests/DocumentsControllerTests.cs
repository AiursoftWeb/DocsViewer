using System.Net;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Services;
using Microsoft.AspNetCore.Localization;

namespace Aiursoft.DocsViewer.Tests.IntegrationTests;

[TestClass]
public class DocumentsControllerTests : TestBase
{
    [TestMethod]
    public async Task GetDocumentDetail()
    {
        // Add a test document directly into the database.
        if (Server != null)
        {
            using var scope = Server.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            if (!db.Documents.Any(d => d.FilePath == "test-doc.md"))
            {
                db.Documents.Add(new Document
                {
                    FilePath = "test-doc.md",
                    Content = "# Test content\n\n## First section\n\nBody",
                    Title = "Test Document",
                    Category = "root",
                    SourceCulture = "en-US",
                    FileLastModified = DateTime.UtcNow
                });
                await db.SaveChangesAsync();
            }
        }

        // Test the Details endpoint which triggers EF Core translation for path
        var url = "/test-doc.html";
        var response = await Http.GetAsync(url);
        
        // This validates that the request completes without crashing (500 Error)
        response.EnsureSuccessStatusCode();
        var html = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(html, "data-document-outline");
        StringAssert.Contains(html, "/scripts/document-outline.js");
    }

    [TestMethod]
    [DataRow("en-US", true, false)]
    [DataRow("en-GB", true, true)]
    [DataRow("en-GB", false, false)]
    [DataRow("zh-CN", true, true)]
    [DataRow("zh-CN", false, false)]
    public async Task DocumentNoticeMatchesTheDisplayedLanguage(string culture, bool hasTranslation, bool showsTranslation)
    {
        var path = $"Install/From-USB-{Guid.NewGuid():N}";
        await using (var scope = Server!.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var document = new Document
            {
                FilePath = path + ".md",
                Category = "Install",
                Title = "Install from USB",
                Content = "Original installation instructions.",
                SourceCulture = "en-US",
                FileLastModified = DateTime.UtcNow
            };
            if (hasTranslation)
            {
                document.LocalizedDocuments.Add(new LocalizedDocument
                {
                    Culture = culture,
                    LocalizedTitle = "USB installation guide",
                    LocalizedContent = "Translated installation instructions.",
                    LastLocalizedAt = DateTime.UtcNow
                });
            }
            db.Documents.Add(document);
            await db.SaveChangesAsync();
        }

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/{path}.html");
        var cookie = Uri.EscapeDataString(CookieRequestCultureProvider.MakeCookieValue(new RequestCulture(culture)));
        request.Headers.Add("Cookie", $"{CookieRequestCultureProvider.DefaultCookieName}={cookie}");
        using var response = await Http.SendAsync(request);
        response.EnsureSuccessStatusCode();
        var markup = WebUtility.HtmlDecode(await response.Content.ReadAsStringAsync());
        Assert.Contains($"<html lang=\"{culture}\"", markup);
        var showsFallback = culture != "en-US" && !hasTranslation;
        Assert.AreEqual(showsTranslation, markup.Contains("AI Translation Notice", StringComparison.Ordinal));
        Assert.AreEqual(showsFallback, markup.Contains("You are reading the original.", StringComparison.Ordinal));
        Assert.Contains(showsTranslation ? "Translated installation instructions." : "Original installation instructions.", markup);
    }

    [TestMethod]
    public async Task LimitedSearch_DoesNotClaimKeywordFallbackOrNoMatches()
    {
        await DisableVectorSearch();
        const string url = "/Documents/Search?q=quartz%20%26%20deployment&page=3";
        for (var i = 0; i < 8; i++)
        {
            using var response = await Http.GetAsync(url);
            response.EnsureSuccessStatusCode();
        }

        var content = await Http.GetStringAsync(url);

        StringAssert.Contains(content, "Search is temporarily limited. Please try again in a minute.");
        StringAssert.Contains(content, "Try again");
        StringAssert.Contains(content, "q=quartz%20%26%20deployment");
        StringAssert.Contains(content, "page=3");
        StringAssert.Contains(content, "<meta name=\"robots\" content=\"noindex, follow\">");
        Assert.IsFalse(content.Contains("Showing keyword results"));
        Assert.IsFalse(content.Contains("Keyword Search"));
        Assert.IsFalse(content.Contains("Found 0 documents"));
        Assert.IsFalse(content.Contains("No documents matched your search"));
    }

    [TestMethod]
    public async Task PageBeyondSearchResults_OffersFirstPageWithoutClaimingNoMatches()
    {
        var term = $"PaginationFixture{Guid.NewGuid():N}";
        await DisableVectorSearch();
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            for (var i = 0; i < 11; i++)
            {
                db.Documents.Add(new Document
                {
                    Title = $"Pagination guide {i}", FilePath = $"{term}-{i}.md", Category = "root", Content = term
                });
            }
            await db.SaveChangesAsync();
        }

        var content = await Http.GetStringAsync($"/Documents/Search?q={term}&page=99");

        StringAssert.Contains(content, "Found 11 documents matching your query.");
        StringAssert.Contains(content, "There are no documents on this page.");
        StringAssert.Contains(content, "Back to first page");
        StringAssert.Contains(content, "page=1");
        StringAssert.Contains(content, "<meta name=\"robots\" content=\"noindex, follow\">");
        Assert.IsFalse(content.Contains("No documents matched your search"));
    }

    [TestMethod]
    public async Task NonCanonicalDocUrlsRedirectPermanentlyAndCanonicalRendersSeoMetadata()
    {
        var slug = $"Canonical-SEO-{Guid.NewGuid():N}";
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            db.Documents.Add(new Document
            {
                FilePath = $"Install/{slug}.md",
                Category = "Install",
                Title = "Canonical SEO Guide",
                Content = "# Canonical SEO Guide\n\nStep-by-step instructions to install AnduinOS from a USB drive.\n\n![USB Screenshot](https://cdn.example.com/usb-install.png)",
                SourceCulture = "en-US",
                FileLastModified = new DateTime(2026, 12, 6, 10, 30, 0, DateTimeKind.Utc)
            });
            await db.SaveChangesAsync();
        }

        var mdResponse = await Http.GetAsync($"/Install/{slug}.md");
        Assert.AreEqual(HttpStatusCode.MovedPermanently, mdResponse.StatusCode);
        Assert.AreEqual($"/Install/{slug}.html", mdResponse.Headers.Location?.OriginalString);

        var wrongCaseResponse = await Http.GetAsync($"/install/{slug.ToLowerInvariant()}.html");
        Assert.AreEqual(HttpStatusCode.MovedPermanently, wrongCaseResponse.StatusCode);
        Assert.AreEqual($"/Install/{slug}.html", wrongCaseResponse.Headers.Location?.OriginalString);

        var extensionlessResponse = await Http.GetAsync($"/Install/{slug}");
        Assert.AreEqual(HttpStatusCode.MovedPermanently, extensionlessResponse.StatusCode);
        Assert.AreEqual($"/Install/{slug}.html", extensionlessResponse.Headers.Location?.OriginalString);

        var trailingSlashResponse = await Http.GetAsync($"/Install/{slug}/");
        Assert.AreEqual(HttpStatusCode.MovedPermanently, trailingSlashResponse.StatusCode);
        Assert.AreEqual($"/Install/{slug}.html", trailingSlashResponse.Headers.Location?.OriginalString);

        var canonicalResponse = await Http.GetAsync($"/Install/{slug}.html");
        Assert.AreEqual(HttpStatusCode.OK, canonicalResponse.StatusCode);
        Assert.IsNotNull(canonicalResponse.Content.Headers.LastModified, "Public doc should emit Last-Modified header.");
        var html = await canonicalResponse.Content.ReadAsStringAsync();
        StringAssert.Contains(html, "<meta name=\"description\" content=\"Step-by-step instructions to install AnduinOS from a USB drive.\">");
        StringAssert.Contains(html, $"<link rel=\"canonical\" href=\"{Http.BaseAddress}Install/{slug}.html\">");
        StringAssert.Contains(html, "<meta property=\"og:site_name\"");
        StringAssert.Contains(html, "<meta property=\"og:image\" content=\"https://cdn.example.com/usb-install.png\" />");
        StringAssert.Contains(html, "<meta name=\"twitter:card\" content=\"summary_large_image\" />");
        StringAssert.Contains(html, "<meta name=\"twitter:image\" content=\"https://cdn.example.com/usb-install.png\" />");
        StringAssert.Contains(html, "loading=\"lazy\"");
        StringAssert.Contains(html, "decoding=\"async\"");

        // Verify stored MetaDescription from GenerateSeoMetadataJob takes precedence over raw HTML extraction
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var entity = db.Documents.Single(d => d.FilePath == $"Install/{slug}.md");
            entity.MetaDescription = "AI-curated USB installation guide for AnduinOS 2.0 LTS.";
            await db.SaveChangesAsync();
        }

        var cachedResponse = await Http.GetAsync($"/Install/{slug}.html");
        Assert.AreEqual(HttpStatusCode.OK, cachedResponse.StatusCode);
        var cachedHtml = await cachedResponse.Content.ReadAsStringAsync();
        StringAssert.Contains(cachedHtml, "<meta name=\"description\" content=\"AI-curated USB installation guide for AnduinOS 2.0 LTS.\">");
    }

    [TestMethod]
    public async Task SimilarDocumentsPageEmitsNoIndexAndHeading()
    {
        int docId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var doc = new Document
            {
                FilePath = $"Install/Similar-Source-{Guid.NewGuid():N}.md",
                Category = "Install",
                Title = "Similar Source Doc",
                Content = "# Similar Source Doc\n\nBody.",
                SourceCulture = "en-US",
                FileLastModified = DateTime.UtcNow
            };
            db.Documents.Add(doc);
            await db.SaveChangesAsync();
            docId = doc.Id;
        }

        var response = await Http.GetAsync($"/Documents/Similar/{docId}");
        Assert.AreEqual(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();
        StringAssert.Contains(html, "<meta name=\"robots\" content=\"noindex, follow\">");
        StringAssert.Contains(html, "<h1 class=\"h3 mb-0\">");
    }

    [TestMethod]
    public async Task DocumentsIndexRendersH1MetaDescriptionAndNoIndexWhenSorted()
    {
        var indexHtml = await Http.GetStringAsync("/Documents/Index");
        StringAssert.Contains(indexHtml, "<h1 class=\"h3 mb-0\">");
        StringAssert.Contains(indexHtml, "<meta name=\"description\"");
        StringAssert.Contains(indexHtml, "<link rel=\"canonical\"");
        StringAssert.Contains(indexHtml, "<meta property=\"og:site_name\"");
        StringAssert.Contains(indexHtml, "<meta name=\"twitter:card\"");
        Assert.IsFalse(indexHtml.Contains("noindex, follow", StringComparison.Ordinal));

        var sortedHtml = await Http.GetStringAsync("/Documents/Index?sortBy=likes_desc");
        StringAssert.Contains(sortedHtml, "<h1 class=\"h3 mb-0\">");
        StringAssert.Contains(sortedHtml, "<meta name=\"robots\" content=\"noindex, follow\">");
    }

    private async Task DisableVectorSearch()
    {
        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        await settings.UpdateSettingAsync(SettingsMap.EnableEmbeddingBasedSearch, "False");
    }
}
