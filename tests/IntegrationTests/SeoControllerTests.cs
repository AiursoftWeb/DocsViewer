using System.Net;
using System.Xml.Linq;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;

namespace Aiursoft.DocsViewer.Tests.IntegrationTests;

[TestClass]
public class SeoControllerTests : TestBase
{
    private static readonly XNamespace SitemapNs = "http://www.sitemaps.org/schemas/sitemap/0.9";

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
    public async Task RequireLoginToReadModeDisallowsRobotsAndHidesSitemap()
    {
        using (var scope = Server!.Services.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "True");
        }

        var robotsResponse = await Http.GetAsync("/robots.txt");
        Assert.AreEqual(HttpStatusCode.OK, robotsResponse.StatusCode);
        var robotsBody = await robotsResponse.Content.ReadAsStringAsync();
        Assert.Contains("Disallow: /", robotsBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Sitemap:", robotsBody, StringComparison.Ordinal);

        var sitemapResponse = await Http.GetAsync("/sitemap.xml");
        Assert.AreEqual(HttpStatusCode.NotFound, sitemapResponse.StatusCode);
    }
}
