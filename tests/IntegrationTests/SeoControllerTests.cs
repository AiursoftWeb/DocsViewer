using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.FileStorage;

namespace Aiursoft.DocsViewer.Tests.IntegrationTests;

[TestClass]
public partial class SeoControllerTests : TestBase
{
    private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";

    [GeneratedRegex("""<script\s+type="application/ld\+json">(.*?)</script>""", RegexOptions.Singleline | RegexOptions.IgnoreCase)]
    private static partial Regex JsonLdScriptRegex();

    [TestMethod]
    public async Task PublicModeServesRobotsTxtSitemapXmlAndLlmsTxt()
    {
        var activeSlug = $"Download-AnduinOS-{Guid.NewGuid():N}";
        var deletedSlug = $"Deleted-Doc-{Guid.NewGuid():N}";
        int activeId;
        int deletedId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var active = new Document
            {
                Title = "Download AnduinOS",
                Category = "Install",
                FilePath = $"Install/{activeSlug}.md",
                Content = "# Download AnduinOS\n\nOfficial ISO download guide.",
                MetaDescription = "Official ISO download and verification guide for AnduinOS.",
                FileLastModified = new DateTime(2026, 12, 5, 12, 0, 0, DateTimeKind.Utc),
                IsDeleted = false
            };
            var deleted = new Document
            {
                Title = "Deleted Doc",
                Category = "Install",
                FilePath = $"Install/{deletedSlug}.md",
                Content = "# Deleted",
                FileLastModified = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc),
                IsDeleted = true
            };
            db.Documents.AddRange(active, deleted);
            await db.SaveChangesAsync();
            activeId = active.Id;
            deletedId = deleted.Id;
        }

        try
        {
            var robotsResponse = await Http.GetAsync("/robots.txt");
            Assert.AreEqual(HttpStatusCode.OK, robotsResponse.StatusCode);
            Assert.AreEqual("text/plain", robotsResponse.Content.Headers.ContentType?.MediaType);
            var robotsBody = await robotsResponse.Content.ReadAsStringAsync();
            Assert.Contains("User-agent: *", robotsBody, StringComparison.Ordinal);
            Assert.Contains("Allow: /", robotsBody, StringComparison.Ordinal);
            Assert.Contains("Disallow: /Account/", robotsBody, StringComparison.Ordinal);
            Assert.Contains("Disallow: /Documents/Search", robotsBody, StringComparison.Ordinal);
            Assert.Contains("Disallow: /Documents/Similar/", robotsBody, StringComparison.Ordinal);
            Assert.Contains("Disallow: /Documents/Random", robotsBody, StringComparison.Ordinal);
            Assert.DoesNotContain("Disallow: /Search/", robotsBody, StringComparison.Ordinal);
            Assert.Contains("Disallow: /Agent\n", robotsBody.Replace("\r\n", "\n"), StringComparison.Ordinal);
            Assert.DoesNotContain("Disallow: /Agent/", robotsBody, StringComparison.Ordinal);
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
            Assert.IsTrue(locs.Any(u => u.EndsWith($"/Install/{activeSlug}.html", StringComparison.Ordinal)), "Active document missing from sitemap.");
            Assert.IsFalse(locs.Any(u => u.Contains(deletedSlug, StringComparison.Ordinal)), "Soft-deleted document must not appear in sitemap.");
            Assert.Contains("<lastmod>2026-12-05</lastmod>", xml, StringComparison.Ordinal);

            var llmsResponse = await Http.GetAsync("/llms.txt");
            Assert.AreEqual(HttpStatusCode.OK, llmsResponse.StatusCode);
            Assert.AreEqual("text/plain", llmsResponse.Content.Headers.ContentType?.MediaType);
            var llmsBody = await llmsResponse.Content.ReadAsStringAsync();
            Assert.Contains("## Install", llmsBody, StringComparison.Ordinal);
            Assert.Contains($"[Download AnduinOS]({Http.BaseAddress}Install/{activeSlug}.html): Official ISO download and verification guide for AnduinOS.", llmsBody, StringComparison.Ordinal);
            Assert.DoesNotContain(deletedSlug, llmsBody, StringComparison.Ordinal);
        }
        finally
        {
            using var scope = Server!.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var toRemove = db.Documents.Where(d => d.Id == activeId || d.Id == deletedId).ToList();
            db.Documents.RemoveRange(toRemove);
            await db.SaveChangesAsync();
        }
    }

    [TestMethod]
    public async Task ActiveHomePageDocumentRedirectsToRootAndIsDeduplicatedInSitemapAndLlmsTxt()
    {
        var repoPath = Path.Combine(GetService<StorageRootPathProvider>().GetStorageRootPath(), "repo");
        var docsDir = Path.Combine(repoPath, "Docs");
        Directory.CreateDirectory(docsDir);
        var ymlPath = Path.Combine(repoPath, "properdocs.yml");
        var readmePath = Path.Combine(docsDir, "README.md");
        var hadYml = File.Exists(ymlPath);
        var prevYml = hadYml ? await File.ReadAllTextAsync(ymlPath) : null;
        var hadReadme = File.Exists(readmePath);
        var prevReadme = hadReadme ? await File.ReadAllTextAsync(readmePath) : null;

        await File.WriteAllTextAsync(ymlPath, "docs_dir: Docs\nnav:\n  - Documentation: README.md\n");
        await File.WriteAllTextAsync(readmePath, "# Welcome\n\nOfficial project documentation portal.");

        int seededHomeId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var existing = db.Documents.FirstOrDefault(d => d.FilePath.ToLower() == "readme.md");
            if (existing != null)
            {
                db.Documents.Remove(existing);
                await db.SaveChangesAsync();
            }

            var homeDoc = new Document
            {
                Title = "Documentation",
                Category = "root",
                FilePath = "README.md",
                Content = "# Welcome\n\nOfficial project documentation portal.",
                MetaDescription = "Official project documentation portal for users and developers.",
                SourceCulture = "en-US",
                FileLastModified = new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc),
                IsDeleted = false
            };
            db.Documents.Add(homeDoc);
            await db.SaveChangesAsync();
            seededHomeId = homeDoc.Id;
        }

        try
        {
            var readmeHtmlResponse = await Http.GetAsync("/README.html");
            Assert.AreEqual(HttpStatusCode.MovedPermanently, readmeHtmlResponse.StatusCode);
            Assert.AreEqual("/", readmeHtmlResponse.Headers.Location?.OriginalString);

            var readmeMdResponse = await Http.GetAsync("/README.md");
            Assert.AreEqual(HttpStatusCode.MovedPermanently, readmeMdResponse.StatusCode);
            Assert.AreEqual("/", readmeMdResponse.Headers.Location?.OriginalString);

            var indexHtmlResponse = await Http.GetAsync("/index.html");
            Assert.AreEqual(HttpStatusCode.MovedPermanently, indexHtmlResponse.StatusCode);
            Assert.AreEqual("/", indexHtmlResponse.Headers.Location?.OriginalString);

            var homeResponse = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, homeResponse.StatusCode);
            Assert.IsNotNull(homeResponse.Content.Headers.LastModified, "Public homepage should emit Last-Modified header.");
            var homeHtml = await homeResponse.Content.ReadAsStringAsync();
            Assert.Contains("<title>Documentation | ", homeHtml, StringComparison.Ordinal);
            Assert.DoesNotContain("<title>Home | ", homeHtml, StringComparison.Ordinal);
            Assert.Contains("property=\"og:site_name\"", homeHtml, StringComparison.Ordinal);
            Assert.Contains("property=\"og:image\"", homeHtml, StringComparison.Ordinal);
            Assert.Contains("name=\"twitter:card\"", homeHtml, StringComparison.Ordinal);

            var sitemapXml = await Http.GetStringAsync("/sitemap.xml");
            var sitemapDoc = XDocument.Parse(sitemapXml);
            var urlElements = sitemapDoc.Descendants(SitemapNs + "url").ToList();
            var rootUrl = urlElements.Single(u => u.Element(SitemapNs + "loc")!.Value == $"{Http.BaseAddress}");
            Assert.AreEqual("2026-12-07", rootUrl.Element(SitemapNs + "lastmod")?.Value);
            Assert.IsFalse(
                urlElements.Any(u => u.Element(SitemapNs + "loc")!.Value.EndsWith("/README.html", StringComparison.OrdinalIgnoreCase)),
                "Active home page document should not be duplicated as /README.html in sitemap.xml.");

            var llmsBody = await Http.GetStringAsync("/llms.txt");
            Assert.Contains("> Official project documentation portal for users and developers.", llmsBody, StringComparison.Ordinal);
            Assert.DoesNotContain("/README.html", llmsBody, StringComparison.OrdinalIgnoreCase);
        }
        finally
        {
            if (hadYml) await File.WriteAllTextAsync(ymlPath, prevYml!);
            else if (File.Exists(ymlPath)) File.Delete(ymlPath);

            if (hadReadme) await File.WriteAllTextAsync(readmePath, prevReadme!);
            else if (File.Exists(readmePath)) File.Delete(readmePath);

            using var scope = Server!.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var doc = await db.Documents.FindAsync(seededHomeId);
            if (doc != null)
            {
                db.Documents.Remove(doc);
                await db.SaveChangesAsync();
            }
        }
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
    public async Task RequireLoginToReadModeDisallowsRobotsHidesSitemapAndLlmsTxtAndOmitsJsonLd()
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

            var llmsResponse = await Http.GetAsync("/llms.txt");
            Assert.AreEqual(HttpStatusCode.NotFound, llmsResponse.StatusCode);

            // Even after signing in, private DocsViewer sites must not emit search-engine JSON-LD or social meta
            await RegisterAndLoginAsync();

            var detailResponse = await Http.GetAsync($"/Internal/{slug}.html");
            Assert.AreEqual(HttpStatusCode.OK, detailResponse.StatusCode);
            var detailHtml = await detailResponse.Content.ReadAsStringAsync();
            Assert.DoesNotContain("application/ld+json", detailHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("property=\"og:title\"", detailHtml, StringComparison.OrdinalIgnoreCase);

            var homeResponse = await Http.GetAsync("/");
            Assert.AreEqual(HttpStatusCode.OK, homeResponse.StatusCode);
            var homeHtml = await homeResponse.Content.ReadAsStringAsync();
            Assert.DoesNotContain("application/ld+json", homeHtml, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("property=\"og:title\"", homeHtml, StringComparison.OrdinalIgnoreCase);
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

    [TestMethod]
    public async Task DefaultSocialImageAppliesLargeCardToPagesWithoutEmbeddedImages()
    {
        var slug = $"social-fallback-{Guid.NewGuid():N}";
        var uploadedLogicalPath = $"social-image/test-{Guid.NewGuid():N}.png";
        string physicalPath;
        int seededDocId;

        using (var scope = Server!.Services.CreateScope())
        {
            var storage = scope.ServiceProvider.GetRequiredService<StorageService>();
            physicalPath = storage.GetFilePhysicalPath(uploadedLogicalPath, isVault: false);
            Directory.CreateDirectory(Path.GetDirectoryName(physicalPath)!);
            await File.WriteAllBytesAsync(physicalPath, [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);

            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.DefaultSocialImage, uploadedLogicalPath);

            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var doc = new Document
            {
                Title = "Release Notes Without Image",
                Category = "Release-Notes",
                FilePath = $"Release-Notes/{slug}.md",
                Content = "# Release Notes Without Image\n\nPlain text release notes.",
                MetaDescription = "Plain text release notes summary.",
                SourceCulture = "en-US",
                FileLastModified = new DateTime(2026, 12, 25, 12, 0, 0, DateTimeKind.Utc),
                IsDeleted = false
            };
            db.Documents.Add(doc);
            await db.SaveChangesAsync();
            seededDocId = doc.Id;
        }

        try
        {
            var expectedUrlFragment = $"/download/{uploadedLogicalPath}";

            foreach (var route in new[] { "/", "/Documents/Index", $"/Release-Notes/{slug}.html" })
            {
                var response = await Http.GetAsync(route);
                Assert.AreEqual(HttpStatusCode.OK, response.StatusCode, $"Expected 200 for {route}");
                var html = await response.Content.ReadAsStringAsync();
                Assert.Contains(expectedUrlFragment, html, StringComparison.Ordinal);
                Assert.Contains("name=\"twitter:card\" content=\"summary_large_image\"", html, StringComparison.Ordinal);
            }
        }
        finally
        {
            using var scope = Server!.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var setting = db.GlobalSettings.FirstOrDefault(s => s.Key == SettingsMap.DefaultSocialImage);
            if (setting != null)
            {
                db.GlobalSettings.Remove(setting);
            }

            var doc = await db.Documents.FindAsync(seededDocId);
            if (doc != null)
            {
                db.Documents.Remove(doc);
            }

            await db.SaveChangesAsync();
            var cache = scope.ServiceProvider.GetRequiredService<Microsoft.Extensions.Caching.Memory.IMemoryCache>();
            cache.Remove($"global-setting-{SettingsMap.DefaultSocialImage}");

            if (File.Exists(physicalPath))
            {
                File.Delete(physicalPath);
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
