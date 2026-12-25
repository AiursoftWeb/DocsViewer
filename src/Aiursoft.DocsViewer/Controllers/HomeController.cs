using System.Globalization;
using Aiursoft.DocsViewer.Authorization;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Models;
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
    StorageService storageService,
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
        var projectName = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectName);
        var baseUrl = SeoMetadataExtractor.GetPublicBaseUrl(Request);

        if (navConfig?.HomePage != null)
        {
            // Resolve: docsDir + homePage path relative to repo
            var homePagePath = Path.Combine(repoPath, navConfig.DocsDir, navConfig.HomePage);
            if (System.IO.File.Exists(homePagePath))
            {
                string content;
                string? storedMetaDescription = null;
                string? rawDocTitle = null;
                DateTime? dateModified = null;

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
                    rawDocTitle = localized?.LocalizedTitle ?? dbDoc.Title;
                    storedMetaDescription = isSourceCulture
                        ? dbDoc.MetaDescription
                        : localized?.LocalizedMetaDescription ?? (localized == null ? dbDoc.MetaDescription : null);
                    dateModified = localized != null && localized.LastLocalizedAt > dbDoc.FileLastModified
                        ? localized.LastLocalizedAt
                        : dbDoc.FileLastModified;
                }
                else
                {
                    var markdown = await System.IO.File.ReadAllTextAsync(homePagePath);
                    content = DocumentImageStorage.PrepareImages(repoPath, Path.GetDirectoryName(homePagePath)!,
                        markdown, featureFolders, logger);
                }

                var html = renderer.RenderHtml(content);
                var metaDescription = !string.IsNullOrWhiteSpace(storedMetaDescription)
                    ? storedMetaDescription
                    : SeoMetadataExtractor.ExtractDescriptionFromHtml(html);

                if (!requireLoginToRead && dateModified is { } lastMod && lastMod > DateTime.MinValue)
                {
                    Response.Headers.LastModified = lastMod.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
                }

                var pageTitle = ResolveHomePageTitle(rawDocTitle, projectName);
                var (seo, socialMeta) = await BuildHomeSeoAndSocialAsync(
                    requireLoginToRead, baseUrl, projectName, pageTitle, metaDescription, html);

                return this.StackView(new IndexViewModel
                {
                    PageTitle = pageTitle,
                    HasReadme = true,
                    ReadmeHtml = html,
                    ReadmeFilePath = dbDoc?.FilePath ?? navConfig.HomePage.Replace('\\', '/'),
                    Seo = seo,
                    SocialMeta = socialMeta
                });
            }
        }

        var fallbackTitle = localizer["Documentation"].Value;
        var (fallbackSeo, fallbackSocialMeta) = await BuildHomeSeoAndSocialAsync(
            requireLoginToRead, baseUrl, projectName, fallbackTitle, description: null, renderedHtml: null);

        return this.StackView(new IndexViewModel
        {
            PageTitle = fallbackTitle,
            HasReadme = false,
            ReadmeHtml = localizer["No properdocs.yml found, or the first document could not be located. Please check your repository configuration."].Value,
            Seo = fallbackSeo,
            SocialMeta = fallbackSocialMeta
        });
    }

    private string ResolveHomePageTitle(string? rawDocTitle, string? projectName)
    {
        if (!string.IsNullOrWhiteSpace(rawDocTitle) &&
            !string.Equals(rawDocTitle, "Home", StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(rawDocTitle, projectName, StringComparison.OrdinalIgnoreCase))
        {
            return rawDocTitle;
        }

        return localizer["Documentation"].Value;
    }

    private async Task<(UiStackSeoViewModel? Seo, SocialMetaViewModel? SocialMeta)> BuildHomeSeoAndSocialAsync(
        bool requireLoginToRead,
        string baseUrl,
        string? projectName,
        string pageTitle,
        string? description,
        string? renderedHtml)
    {
        if (requireLoginToRead)
        {
            return (null, null);
        }

        var canonicalUrl = $"{baseUrl}/";
        var brandName = await globalSettingsService.GetSettingValueAsync(SettingsMap.BrandName);
        var brandHomeUrl = await globalSettingsService.GetSettingValueAsync(SettingsMap.BrandHomeUrl);
        var logoPath = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectLogo);
        var logoUrl = !string.IsNullOrWhiteSpace(logoPath)
            ? storageService.RelativePathToInternetUrl(logoPath, HttpContext)
            : null;
        var defaultSocialImageSetting = await globalSettingsService.GetSettingValueAsync(SettingsMap.DefaultSocialImage);
        var defaultSocialImageUrl = SeoMetadataExtractor.ResolveConfiguredImageUrl(
            defaultSocialImageSetting,
            imagePath => storageService.RelativePathToInternetUrl(imagePath, HttpContext));

        var seo = new UiStackSeoViewModel
        {
            Description = description,
            CanonicalUrl = canonicalUrl,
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

        var socialTitle = !string.IsNullOrWhiteSpace(projectName) ? projectName : pageTitle;
        var socialMeta = SeoMetadataExtractor.BuildSocialMeta(
            type: "website",
            title: socialTitle,
            description: description,
            url: canonicalUrl,
            siteName: projectName,
            renderedHtml: renderedHtml,
            configuredLogoUrl: logoUrl,
            baseUrl: baseUrl,
            defaultSocialImageUrl: defaultSocialImageUrl);

        return (seo, socialMeta);
    }
}
