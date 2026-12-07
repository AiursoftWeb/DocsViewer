using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;

namespace Aiursoft.DocsViewer.Tests.IntegrationTests;

[TestClass]
public partial class SeoControllerTests : TestBase
{
    private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";

    [GeneratedRegex("""<script\s+type="application/ld\+json">(.*?)</script>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex JsonLdScriptRegex();

    [TestMethod]
    public async Task PublicModeServesRobotsTxtAndDynamicSitemapXml()
    {
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            db.Documents.AddRange(
                new Document
                {
                    Title = "Download-AnduinOS",
                    Category = "Install",
                    FilePath = "Install/Download-AnduinOS.md",
                    Content = "# Download AnduinOS",
                    FileLastModified = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc),
                    IsDeleted = false
                },
                new Document
                {
                    Title = "Deleted-Doc",
                    Category = "Install",
                    FilePath = "Install/Deleted-Doc.md",
                    Content = "# Deleted",
                    FileLastModified = new DateTime(2026, 12, 1, 0, 0, 0, DateTimeKind.Utc),
                    IsDeleted = true
                });
            await db.SaveChangesAsync();
        }

        var robotsResponse = await Http.GetAsync("/robots.txt");
        Assert.AreEqual(HttpStatusCode.OK, robotsResponse.StatusCode);
        Assert.AreEqual("text/plain", robotsResponse.Content.Headers.ContentType?.MediaType);
        var robotsBody = await robotsResponse.Content.ReadAsStringAsync();
        Assert.Contains("User-agent: *", robotsBody, StringComparison.Ordinal);
        Assert.Contains("Allow: /", robotsBody, StringComparison.Ordinal);
        Assert.Contains("Disallow: /Account/", robotsBody, StringComparison.Ordinal);
        Assert.Contains("Disallow: /Culture/", robotsBody, StringComparison.Ordinal);
        Assert.Contains("Sitemap: ", robotsBody, StringComparison.Ordinal);
        Assert.Contains("/sitemap.xml", robotsBody, StringComparison.Ordinal);

        var sitemapResponse = await Http.GetAsync("/sitemap.xml");
        Assert.AreEqual(HttpStatusCode.OK, sitemapResponse.StatusCode);
        Assert.AreEqual("application/xml", sitemapResponse.Content.Headers.ContentType?.MediaType);
        var xml = await sitemapResponse.Content.ReadAsStringAsync();
        var doc = XDocument.Parse(xml);
        var locs = doc.Descendants(SitemapNs + "loc").Select(e => e.Value).ToList();

        Assert.IsTrue(locs.Any(u => u.EndsWith("/", StringComparison.Ordinal)), "Root URL missing from sitemap.");
        Assert.IsTrue(locs.Any(u => u.EndsWith("/Documents/Index", StringComparison.Ordinal)), "/Documents/Index missing from sitemap.");
        Assert.IsTrue(locs.Any(u => u.EndsWith("/Install/Download-AnduinOS.html", StringComparison.Ordinal)), "Active document missing from sitemap.");
        Assert.IsFalse(locs.Any(u => u.Contains("Deleted-Doc", StringComparison.Ordinal)), "Soft-deleted document must not appear in sitemap.");
        Assert.Contains("<lastmod>2026-12-05</lastmod>", xml, StringComparison.Ordinal);
    }

    [TestMethod]
    public async Task PublicDocumentPageRendersTechArticleAndBreadcrumbJsonLd()
    {
        var slug = $"jsonld-guide-{Guid.NewGuid():N}";
        int seededDocId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var doc = new Document
            {
                Title = "Install AnduinOS Guide",
                Category = "Install",
                FilePath = $"Install/{slug}.md",
                Content = "# Install AnduinOS Guide\n\nFollow these steps to install AnduinOS cleanly.",
                MetaDescription = "Clean installation guide for AnduinOS desktop.",
                SourceCulture = "en-US",
                FileLastModified = new DateTime(2026, 12, 6, 9, 15, 0, DateTimeKind.Utc),
                IsDeleted = false
            };
            db.Documents.Add(doc);
            await db.SaveChangesAsync();
            seededDocId = doc.Id;
        }

        try
        {
            var baseUrl = Http.BaseAddress!.ToString().TrimEnd('/');
            var expectedCanonical = $"{baseUrl}/Install/{slug}.html";

            // Public document detail page emits TechArticle + BreadcrumbList JSON-LD
            var detailResponse = await Http.GetAsync($"/Install/{slug}.html");
            Assert.AreEqual(HttpStatusCode.OK, detailResponse.StatusCode);
            var detailHtml = await detailResponse.Content.ReadAsStringAsync();

            var blocks = ExtractJsonLdBlocks(detailHtml);
            Assert.HasCount(2, blocks, "Expected TechArticle and BreadcrumbList JSON-LD scripts on public doc detail page.");

            var byType = blocks.ToDictionary(b => b.RootElement.GetProperty("@type").GetString()!);
            Assert.IsTrue(byType.ContainsKey("TechArticle"));
            Assert.IsTrue(byType.ContainsKey("BreadcrumbList"));

            var article = byType["TechArticle"].RootElement;
            Assert.AreEqual("Install AnduinOS Guide", article.GetProperty("headline").GetString());
            Assert.AreEqual("Clean installation guide for AnduinOS desktop.", article.GetProperty("description").GetString());
            Assert.AreEqual(expectedCanonical, article.GetProperty("url").GetString());
            Assert.AreEqual(expectedCanonical, article.GetProperty("mainEntityOfPage").GetProperty("@id").GetString());
            Assert.AreEqual("Install", article.GetProperty("articleSection").GetString());
            Assert.AreEqual("en-US", article.GetProperty("inLanguage").GetString());
            Assert.AreEqual("2026-12-06T09:15:00Z", article.GetProperty("dateModified").GetString());

            var breadcrumbs = byType["BreadcrumbList"].RootElement.GetProperty("itemListElement");
            Assert.AreEqual(3, breadcrumbs.GetArrayLength());
            Assert.AreEqual($"{baseUrl}/", breadcrumbs[0].GetProperty("item").GetString());
            Assert.AreEqual($"{baseUrl}/Documents/Index?category=Install", breadcrumbs[1].GetProperty("item").GetString());
            Assert.AreEqual(expectedCanonical, breadcrumbs[2].GetProperty("item").GetString());

            // Public home page emits WebSite JSON-LD with SearchAction
            var homeResponse = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, homeResponse.StatusCode);
            var homeHtml = await homeResponse.Content.ReadAsStringAsync();
            var homeBlocks = ExtractJsonLdBlocks(homeHtml);
            Assert.HasCount(1, homeBlocks, "Expected WebSite JSON-LD on public home page.");
            Assert.AreEqual("WebSite", homeBlocks[0].RootElement.GetProperty("@type").GetString());
            Assert.AreEqual(
                $"{baseUrl}/Documents/Search?q={{search_term_string}}",
                homeBlocks[0].RootElement.GetProperty("potentialAction").GetProperty("target").GetString());

            foreach (var b in blocks) b.Dispose();
            foreach (var b in homeBlocks) b.Dispose();
        }
        finally
        {
            using var scope = Server!.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var doc = await db.Documents.FindAsync(seededDocId);
            if (doc != null)
            {
                db.Documents.Remove(doc);
                await db.SaveChangesAsync();
            }
        }
    }

    [TestMethod]
    public async Task RequireLoginToReadModeDisallowsRobotsHidesSitemapAndOmitsJsonLd()
    {
        var slug = $"private-doc-{Guid.NewGuid():N}";
        int seededDocId;
        using (var scope = Server!.Services.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "True");

            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var doc = new Document
            {
                Title = "Internal Only Runbook",
                Category = "Internal",
                FilePath = $"Internal/{slug}.md",
                Content = "# Internal Only Runbook",
                SourceCulture = "en-US",
                FileLastModified = new DateTime(2026, 12, 6, 9, 15, 0, DateTimeKind.Utc),
                IsDeleted = false
            };
            db.Documents.Add(doc);
            await db.SaveChangesAsync();
            seededDocId = doc.Id;
        }

        try
        {
            var robotsResponse = await Http.GetAsync("/robots.txt");
            Assert.AreEqual(HttpStatusCode.OK, robotsResponse.StatusCode);
            var robotsBody = await robotsResponse.Content.ReadAsStringAsync();
            Assert.Contains("Disallow: /", robotsBody, StringComparison.Ordinal);
            Assert.DoesNotContain("Sitemap:", robotsBody, StringComparison.Ordinal);

            var sitemapResponse = await Http.GetAsync("/sitemap.xml");
            Assert.AreEqual(HttpStatusCode.NotFound, sitemapResponse.StatusCode);

            // Even after signing in, private DocsViewer sites must not emit search-engine JSON-LD
            await RegisterAndLoginAsync();

            var detailResponse = await Http.GetAsync($"/Internal/{slug}.html");
            Assert.AreEqual(HttpStatusCode.OK, detailResponse.StatusCode);
            var detailHtml = await detailResponse.Content.ReadAsStringAsync();
            Assert.DoesNotContain("application/ld+json", detailHtml, StringComparison.OrdinalIgnoreCase);

            var homeResponse = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, homeResponse.StatusCode);
            var homeHtml = await homeResponse.Content.ReadAsStringAsync();
            Assert.DoesNotContain("application/ld+json", homeHtml, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            using var scope = Server!.Services.CreateScope();
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "False");
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var doc = await db.Documents.FindAsync(seededDocId);
            if (doc != null)
            {
                db.Documents.Remove(doc);
                await db.SaveChangesAsync();
            }
        }
    }

    private static List<JsonDocument> ExtractJsonLdBlocks(string html)
    {
        return JsonLdScriptRegex()
            .Matches(html)
            .Select(m => JsonDocument.Parse(m.Groups[1].Value))
            .ToList();
    }
}
