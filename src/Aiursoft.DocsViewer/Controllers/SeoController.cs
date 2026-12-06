using System.Globalization;
using System.Text;
using System.Xml.Linq;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DocsViewer.Controllers;

[LimitPerMin]
public class SeoController(
    DocsViewerDbContext db,
    GlobalSettingsService globalSettingsService) : Controller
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
        var baseUrl = GetPublicBaseUrl();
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
        sb.AppendLine("Disallow: /Search/");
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
        var baseUrl = GetPublicBaseUrl();
        var documents = await db.Documents
            .AsNoTracking()
            .Where(d => !d.IsDeleted)
            .OrderBy(d => d.FilePath)
            .Select(d => new { d.FilePath, d.FileLastModified })
            .ToListAsync();

        var urlset = new XElement(SitemapNamespace + "urlset");
        urlset.Add(new XElement(
            SitemapNamespace + "url",
            new XElement(SitemapNamespace + "loc", $"{baseUrl}/"),
            new XElement(SitemapNamespace + "changefreq", "daily"),
            new XElement(SitemapNamespace + "priority", "1.0")));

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

            var htmlPath = doc.FilePath[..^3].Replace('\\', '/') + ".html";
            var escapedPath = string.Join(
                '/',
                htmlPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString));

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

    private string GetPublicBaseUrl()
    {
        var scheme = string.IsNullOrWhiteSpace(Request.Scheme) ? "https" : Request.Scheme;
        var host = Request.Host.Value;
        return string.IsNullOrWhiteSpace(host) ? "https://localhost" : $"{scheme}://{host}";
    }
}
