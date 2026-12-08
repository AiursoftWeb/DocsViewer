using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.FileStorage;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DocsViewer.Controllers;

[LimitPerMin]
public class SeoController(
    DocsViewerDbContext db,
    GlobalSettingsService globalSettingsService,
    StorageRootPathProvider storageRootPathProvider,
    NavConfigParser navConfigParser) : Controller
{
    private static readonly XNamespace SitemapNamespace = "http://www.sitemaps.org/schemas/sitemap/0.9";

    [HttpGet("/robots.txt")]
    public async Task<IActionResult> Robots()
    {
        var requireLogin = await globalSettingsService.GetBoolSettingAsync(SettingsMap.RequireLoginToRead);
        var sb = new StringBuilder();
        sb.AppendLine("User-agent: *");

        if (requireLogin)
        {
            Response.Headers.CacheControl = "no-store";
            sb.AppendLine("Disallow: /");
            return Content(sb.ToString(), "text/plain", Encoding.UTF8);
        }

        Response.Headers.CacheControl = "public, max-age=3600";
        var baseUrl = SeoMetadataExtractor.GetPublicBaseUrl(Request);
        sb.AppendLine("Allow: /");
        sb.AppendLine("Disallow: /Account/");
        sb.AppendLine("Disallow: /Manage/");
        sb.AppendLine("Disallow: /Dashboard/");
        sb.AppendLine("Disallow: /Users/");
        sb.AppendLine("Disallow: /Roles/");
        sb.AppendLine("Disallow: /Permissions/");
        sb.AppendLine("Disallow: /GlobalSettings/");
        sb.AppendLine("Disallow: /Jobs/");
        sb.AppendLine("Disallow: /System/");
        sb.AppendLine("Disallow: /Documents/Search");
        sb.AppendLine("Disallow: /Documents/Similar/");
        sb.AppendLine("Disallow: /Documents/Random");
        sb.AppendLine("Disallow: /Agent/");
        sb.AppendLine("Disallow: /Comments/");
        sb.AppendLine("Disallow: /Culture/");
        sb.AppendLine();
        sb.AppendLine($"Sitemap: {baseUrl}/sitemap.xml");
        return Content(sb.ToString(), "text/plain", Encoding.UTF8);
    }

    [HttpGet("/sitemap.xml")]
    public async Task<IActionResult> Sitemap()
    {
        var requireLogin = await globalSettingsService.GetBoolSettingAsync(SettingsMap.RequireLoginToRead);
        if (requireLogin)
        {
            Response.Headers.CacheControl = "no-store";
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=1800";
        var baseUrl = SeoMetadataExtractor.GetPublicBaseUrl(Request);
        var repoPath = Path.Combine(storageRootPathProvider.GetStorageRootPath(), "repo");
        var navConfig = await navConfigParser.ParseAsync(repoPath);
        var activeHomePagePath = navConfig?.GetExistingHomePageRelativePath(repoPath);

        var documents = await db.Documents
            .AsNoTracking()
            .Where(d => !d.IsDeleted)
            .OrderBy(d => d.FilePath)
            .Select(d => new { d.FilePath, d.FileLastModified })
            .ToListAsync();

        var homeDoc = activeHomePagePath != null
            ? documents.FirstOrDefault(d => SeoMetadataExtractor.IsSameRelativePath(d.FilePath, activeHomePagePath))
            : null;

        var urlset = new XElement(SitemapNamespace + "urlset");
        var rootUrlElement = new XElement(
            SitemapNamespace + "url",
            new XElement(SitemapNamespace + "loc", $"{baseUrl}/"),
            new XElement(SitemapNamespace + "changefreq", "daily"),
            new XElement(SitemapNamespace + "priority", "1.0"));
        if (homeDoc != null && homeDoc.FileLastModified > DateTime.MinValue)
        {
            rootUrlElement.Add(new XElement(
                SitemapNamespace + "lastmod",
                homeDoc.FileLastModified.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        }
        urlset.Add(rootUrlElement);

        urlset.Add(new XElement(
            SitemapNamespace + "url",
            new XElement(SitemapNamespace + "loc", $"{baseUrl}/Documents/Index"),
            new XElement(SitemapNamespace + "changefreq", "daily"),
            new XElement(SitemapNamespace + "priority", "0.8")));

        foreach (var doc in documents)
        {
            if (string.IsNullOrWhiteSpace(doc.FilePath) ||
                !doc.FilePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            // The active home page document is served at "/" and redirects there from its .html path.
            if (activeHomePagePath != null && SeoMetadataExtractor.IsSameRelativePath(doc.FilePath, activeHomePagePath))
            {
                continue;
            }

            var htmlPath = SeoMetadataExtractor.GetCanonicalHtmlRelativePath(doc.FilePath);
            var escapedPath = SeoMetadataExtractor.GetEscapedRelativeUrlPath(htmlPath);

            var urlElement = new XElement(
                SitemapNamespace + "url",
                new XElement(SitemapNamespace + "loc", $"{baseUrl}/{escapedPath}"),
                new XElement(SitemapNamespace + "changefreq", "weekly"),
                new XElement(SitemapNamespace + "priority", "0.8"));

            if (doc.FileLastModified > DateTime.MinValue)
            {
                urlElement.Add(new XElement(
                    SitemapNamespace + "lastmod",
                    doc.FileLastModified.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
            }

            urlset.Add(urlElement);
        }

        var document = new XDocument(new XDeclaration("1.0", "utf-8", null), urlset);
        return Content(document.Declaration + Environment.NewLine + document.Root, "application/xml", Encoding.UTF8);
    }

    [HttpGet("/llms.txt")]
    public async Task<IActionResult> LlmsTxt()
    {
        var requireLogin = await globalSettingsService.GetBoolSettingAsync(SettingsMap.RequireLoginToRead);
        if (requireLogin)
        {
            Response.Headers.CacheControl = "no-store";
            return NotFound();
        }

        Response.Headers.CacheControl = "public, max-age=1800";
        var baseUrl = SeoMetadataExtractor.GetPublicBaseUrl(Request);
        var projectName = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectName);
        if (string.IsNullOrWhiteSpace(projectName))
        {
            projectName = "Documentation";
        }

        var repoPath = Path.Combine(storageRootPathProvider.GetStorageRootPath(), "repo");
        var navConfig = await navConfigParser.ParseAsync(repoPath);
        var activeHomePagePath = navConfig?.GetExistingHomePageRelativePath(repoPath);

        var documents = await db.Documents
            .AsNoTracking()
            .Where(d => !d.IsDeleted)
            .OrderBy(d => d.Category)
            .ThenBy(d => d.FilePath)
            .Select(d => new { d.Title, d.Category, d.FilePath, d.MetaDescription, d.Content })
            .ToListAsync();

        var homeDoc = activeHomePagePath != null
            ? documents.FirstOrDefault(d => SeoMetadataExtractor.IsSameRelativePath(d.FilePath, activeHomePagePath))
            : null;

        var sb = new StringBuilder();
        sb.AppendLine($"# {projectName}");
        sb.AppendLine();

        var homeSummary = homeDoc != null
            ? ResolveSingleLineDescription(homeDoc.MetaDescription, homeDoc.Content)
            : string.Empty;
        if (!string.IsNullOrWhiteSpace(homeSummary))
        {
            sb.AppendLine($"> {homeSummary}");
            sb.AppendLine();
        }

        sb.AppendLine($"Canonical documentation home: [{projectName}]({baseUrl}/)");
        sb.AppendLine($"XML Sitemap: {baseUrl}/sitemap.xml");
        sb.AppendLine();

        var grouped = documents
            .Where(d => !string.IsNullOrWhiteSpace(d.FilePath) &&
                        d.FilePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase) &&
                        (activeHomePagePath == null || !SeoMetadataExtractor.IsSameRelativePath(d.FilePath, activeHomePagePath)))
            .GroupBy(d => string.IsNullOrWhiteSpace(d.Category) ? "General" : d.Category, StringComparer.OrdinalIgnoreCase)
            .OrderBy(g => string.Equals(g.Key, "root", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .ThenBy(g => g.Key, StringComparer.OrdinalIgnoreCase);

        foreach (var group in grouped)
        {
            var sectionTitle = string.Equals(group.Key, "root", StringComparison.OrdinalIgnoreCase)
                ? "General"
                : group.Key;
            sb.AppendLine($"## {sectionTitle}");
            sb.AppendLine();

            foreach (var doc in group)
            {
                var htmlPath = SeoMetadataExtractor.GetCanonicalHtmlRelativePath(doc.FilePath);
                var escapedPath = SeoMetadataExtractor.GetEscapedRelativeUrlPath(htmlPath);
                var safeTitle = EscapeMarkdownLinkText(string.IsNullOrWhiteSpace(doc.Title) ? htmlPath : doc.Title);
                var description = ResolveSingleLineDescription(doc.MetaDescription, doc.Content);
                if (!string.IsNullOrWhiteSpace(description))
                {
                    sb.AppendLine($"- [{safeTitle}]({baseUrl}/{escapedPath}): {description}");
                }
                else
                {
                    sb.AppendLine($"- [{safeTitle}]({baseUrl}/{escapedPath})");
                }
            }

            sb.AppendLine();
        }

        return Content(sb.ToString().TrimEnd() + "\n", "text/plain", Encoding.UTF8);
    }

    private static string ResolveSingleLineDescription(string? metaDescription, string? markdownContent)
    {
        var raw = !string.IsNullOrWhiteSpace(metaDescription)
            ? metaDescription
            : SeoMetadataExtractor.ExtractDescriptionFromMarkdown(markdownContent);
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        return raw.Replace("\r", " ").Replace("\n", " ").Trim();
    }

    private static string EscapeMarkdownLinkText(string text)
    {
        return text.Replace("[", "\\[").Replace("]", "\\]").Replace("\r", " ").Replace("\n", " ").Trim();
    }
}
