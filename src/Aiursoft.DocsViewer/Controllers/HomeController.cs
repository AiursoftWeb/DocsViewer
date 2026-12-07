using Aiursoft.DocsViewer.Authorization;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Models.HomeViewModels;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.FileStorage;
using Aiursoft.UiStack.Layout;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.DocsViewer.Controllers;

[RequireLoginToRead]
[LimitPerMin]
public class HomeController(
    DocsViewerDbContext db,
    StorageRootPathProvider storageRootPathProvider,
    GlobalSettingsService globalSettingsService,
    DocumentMarkdownRenderer renderer,
    FeatureFoldersProvider featureFolders,
    NavConfigParser navConfigParser,
    IStringLocalizer<HomeController> localizer,
    ILogger<HomeController> logger) : Controller
{
    public async Task<IActionResult> Index()
    {
        var repoPath = Path.Combine(storageRootPathProvider.GetStorageRootPath(), "repo");
        var navConfig = await navConfigParser.ParseAsync(repoPath);
        var requireLoginToRead = await globalSettingsService.GetBoolSettingAsync(SettingsMap.RequireLoginToRead);

        if (navConfig?.HomePage != null)
        {
            // Resolve: docsDir + homePage path relative to repo
            var homePagePath = Path.Combine(repoPath, navConfig.DocsDir, navConfig.HomePage);
            if (System.IO.File.Exists(homePagePath))
            {
                string content;
                string? storedMetaDescription = null;

                var relativePath = navConfig.HomePage.Replace('\\', '/').ToLowerInvariant();
                var dbDoc = await db.Documents
                    .FirstOrDefaultAsync(d => d.FilePath.ToLower() == relativePath);

                if (dbDoc != null)
                {
                    var currentCulture = HttpContext.Features
                        .Get<Microsoft.AspNetCore.Localization.IRequestCultureFeature>()
                        ?.RequestCulture.Culture.Name ?? string.Empty;
                    var isSourceCulture = dbDoc.SourceCulture != null &&
                        string.Equals(dbDoc.SourceCulture, currentCulture, StringComparison.OrdinalIgnoreCase);
                    var localized = isSourceCulture
                        ? null
                        : await db.LocalizedDocuments
                            .FirstOrDefaultAsync(ld => ld.DocumentId == dbDoc.Id && ld.Culture == currentCulture);
                    content = localized?.LocalizedContent ?? dbDoc.Content;
                    storedMetaDescription = isSourceCulture
                        ? dbDoc.MetaDescription
                        : localized?.LocalizedMetaDescription ?? (localized == null ? dbDoc.MetaDescription : null);
                }
                else
                {
                    var markdown = await System.IO.File.ReadAllTextAsync(homePagePath);
                    content = DocumentImageStorage.PrepareImages(repoPath, Path.GetDirectoryName(homePagePath)!,
                        markdown, featureFolders, logger);
                }

                var html = renderer.RenderHtml(content);
                var baseUrl = SeoMetadataExtractor.GetPublicBaseUrl(Request);
                var metaDescription = !string.IsNullOrWhiteSpace(storedMetaDescription)
                    ? storedMetaDescription
                    : SeoMetadataExtractor.ExtractDescriptionFromHtml(html);

                return this.StackView(new IndexViewModel
                {
                    HasReadme = true,
                    ReadmeHtml = html,
                    DocumentId = dbDoc?.Id,
                    MetaDescription = metaDescription,
                    CanonicalUrl = $"{baseUrl}/",
                    Seo = await BuildHomeSeoAsync(requireLoginToRead, baseUrl, metaDescription)
                });
            }
        }

        var fallbackBaseUrl = SeoMetadataExtractor.GetPublicBaseUrl(Request);
        return this.StackView(new IndexViewModel
        {
            HasReadme = false,
            ReadmeHtml = localizer["No properdocs.yml found, or the first document could not be located. Please check your repository configuration."].Value,
            CanonicalUrl = $"{fallbackBaseUrl}/",
            Seo = await BuildHomeSeoAsync(requireLoginToRead, fallbackBaseUrl, description: null)
        });
    }

    private async Task<UiStackSeoViewModel?> BuildHomeSeoAsync(bool requireLoginToRead, string baseUrl, string? description)
    {
        if (requireLoginToRead)
        {
            return null;
        }

        var projectName = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectName);
        var brandName = await globalSettingsService.GetSettingValueAsync(SettingsMap.BrandName);
        var brandHomeUrl = await globalSettingsService.GetSettingValueAsync(SettingsMap.BrandHomeUrl);

        return new UiStackSeoViewModel
        {
            JsonLdScripts =
            [
                DocsStructuredDataBuilder.BuildWebSiteJsonLd(
                    baseUrl: baseUrl,
                    siteName: projectName,
                    description: description,
                    publisherName: brandName,
                    publisherUrl: brandHomeUrl)
            ]
        };
    }
}
