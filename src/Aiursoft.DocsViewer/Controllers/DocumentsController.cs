using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using Aiursoft.DocsViewer.Authorization;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Models;
using Aiursoft.DocsViewer.Models.DocumentsViewModels;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.BackgroundJobs;
using Aiursoft.DocsViewer.Services.FileStorage;
using Aiursoft.Dotlang.Shared;
using Aiursoft.UiStack.Layout;
using Aiursoft.WebTools.Attributes;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Localization;

namespace Aiursoft.DocsViewer.Controllers;

[RequireLoginToRead]
[LimitPerMin]
public class DocumentsController(
    DocsViewerDbContext db,
    UserManager<User> userManager,
    StorageRootPathProvider storageRootPathProvider,
    StorageService storageService,
    GlobalSettingsService globalSettingsService,
    DocumentLocalizationService documentLocalization,
    DocumentEmbeddingCache embeddingCache,
    DocumentVectorSearchService vectorSearchService,
    SearchRateLimiter rateLimiter,
    DocumentMarkdownRenderer renderer,
    NavConfigParser navConfigParser,
    DocumentContributorService documentContributorService,
    IStringLocalizer<DocumentsController> localizer) : Controller
{
    [ExcludeFromCodeCoverage]
    // ReSharper disable once UnusedMember.Local
    private void _useless_for_localizer()
    {
        _ = localizer["All Documents"];
        _ = localizer["Most Liked"];
        _ = localizer["Least Liked"];
        _ = localizer["Most Commented"];
        _ = localizer["Least Commented"];
        _ = localizer["Most Favorited"];
        _ = localizer["Least Favorited"];
    }

    public async Task<IActionResult> Index(string? category, string? sortBy)
    {
        var baseQuery = BuildQuery(category, sortBy);
        var totalCount = await baseQuery.CountAsync();
        var documents = await baseQuery
            .Take(IndexViewModel.PageSize)
            .ToListAsync();

        var displayName = GetDisplayName(category, sortBy);
        var (localizedTitles, localizedContents) = await documentLocalization.LoadLocalizedStringsAsync(documents);
        var baseUrl = SeoMetadataExtractor.GetPublicBaseUrl(Request);
        var canonicalUrl = string.IsNullOrEmpty(category)
            ? $"{baseUrl}/Documents/Index"
            : $"{baseUrl}/Documents/Index?category={Uri.EscapeDataString(category)}";
        var sampleTitles = documents
            .Take(5)
            .Select(d => localizedTitles.GetValueOrDefault(d.Id, d.Title))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        var rawDescription = sampleTitles.Count > 0
            ? $"{displayName}: {string.Join(", ", sampleTitles)}"
            : displayName;
        var metaDescription = SeoMetadataExtractor.TruncateAtWordBoundary(rawDescription);
        var requireLoginToRead = await globalSettingsService.GetBoolSettingAsync(SettingsMap.RequireLoginToRead);
        var noIndex = !string.IsNullOrEmpty(sortBy);

        UiStackSeoViewModel? seo = null;
        SocialMetaViewModel? socialMeta = null;
        if (!requireLoginToRead)
        {
            var projectName = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectName);
            var logoPath = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectLogo);
            var logoUrl = !string.IsNullOrWhiteSpace(logoPath)
                ? storageService.RelativePathToInternetUrl(logoPath, HttpContext)
                : null;

            seo = new UiStackSeoViewModel
            {
                Description = metaDescription,
                CanonicalUrl = canonicalUrl,
                Robots = noIndex ? "noindex, follow" : null
            };
            socialMeta = SeoMetadataExtractor.BuildSocialMeta(
                type: "website",
                title: displayName,
                description: metaDescription,
                url: canonicalUrl,
                siteName: projectName,
                renderedHtml: null,
                configuredLogoUrl: logoUrl,
                baseUrl: baseUrl);
        }
        else if (noIndex)
        {
            seo = new UiStackSeoViewModel
            {
                Robots = "noindex, follow"
            };
        }

        return this.StackView(new IndexViewModel
        {
            PageTitle = displayName,
            Category = category,
            SortBy = sortBy,
            CategoryDisplayName = displayName,
            Documents = documents,
            TotalCount = totalCount,
            HasMore = totalCount > IndexViewModel.PageSize,
            LikeCounts = await LoadLikeCountsAsync(documents),
            LocalizedTitles = localizedTitles,
            LocalizedContents = localizedContents,
            Seo = seo,
            SocialMeta = socialMeta
        });
    }

    [HttpGet]
    public async Task<IActionResult> LoadMore(string? category, string? sortBy, int page = 2)
    {
        page = Math.Max(2, page);
        var baseQuery = BuildQuery(category, sortBy);
        var totalCount = await baseQuery.CountAsync();
        var documents = await baseQuery
            .Skip((page - 1) * IndexViewModel.PageSize)
            .Take(IndexViewModel.PageSize)
            .ToListAsync();

        var hasMore = page * IndexViewModel.PageSize < totalCount;
        Response.Headers["X-Has-More"] = hasMore ? "true" : "false";
        Response.Headers["X-Next-Page"] = (page + 1).ToString();

        var (localizedTitles, localizedContents) = await documentLocalization.LoadLocalizedStringsAsync(documents);
        return PartialView("_DocumentCards", new DocumentCardsViewModel
        {
            Documents = documents,
            LikeCounts = await LoadLikeCountsAsync(documents),
            LocalizedTitles = localizedTitles,
            LocalizedContents = localizedContents
        });
    }

    private IQueryable<Document> BuildQuery(string? category, string? sortBy)
    {
        var query = db.Documents.AsQueryable();

        if (!string.IsNullOrEmpty(category))
            query = query.Where(r => r.Category == category);

        IOrderedQueryable<Document> ordered = sortBy switch
        {
            "likes_desc" => query.OrderByDescending(r => db.DocumentLikes.Count(l => l.DocumentId == r.Id)),
            "likes_asc" => query.OrderBy(r => db.DocumentLikes.Count(l => l.DocumentId == r.Id)),
            "comments_desc" => query.OrderByDescending(r => db.DocumentComments.Count(c => c.DocumentId == r.Id && c.Status == CommentStatus.Approved)),
            "comments_asc" => query.OrderBy(r => db.DocumentComments.Count(c => c.DocumentId == r.Id && c.Status == CommentStatus.Approved)),
            "favorites_desc" => query.OrderByDescending(r => db.DocumentFavorites.Count(f => f.DocumentId == r.Id)),
            "favorites_asc" => query.OrderBy(r => db.DocumentFavorites.Count(f => f.DocumentId == r.Id)),
            _ => query.OrderBy(r => r.Title)
        };

        if (string.IsNullOrEmpty(sortBy))
        {
            return ordered
                .ThenByDescending(r => db.DocumentLikes.Count(l => l.DocumentId == r.Id))
                .ThenByDescending(r => db.DocumentFavorites.Count(f => f.DocumentId == r.Id));
        }

        return ordered
            .ThenByDescending(r => db.DocumentLikes.Count(l => l.DocumentId == r.Id))
            .ThenByDescending(r => db.DocumentFavorites.Count(f => f.DocumentId == r.Id))
            .ThenBy(r => r.Title);
    }

    private string GetDisplayName(string? category, string? sortBy) =>
        sortBy switch
        {
            "likes_desc" => localizer["Most Liked"].Value,
            "likes_asc" => localizer["Least Liked"].Value,
            "comments_desc" => localizer["Most Commented"].Value,
            "comments_asc" => localizer["Least Commented"].Value,
            "favorites_desc" => localizer["Most Favorited"].Value,
            "favorites_asc" => localizer["Least Favorited"].Value,
            _ => string.IsNullOrEmpty(category)
                    ? localizer["All Documents"].Value
                    : category
        };

    private async Task<Dictionary<int, int>> LoadLikeCountsAsync(List<Document> documents)
    {
        if (documents.Count == 0) return [];
        var ids = documents.Select(r => r.Id).ToList();
        return await db.DocumentLikes
            .Where(l => ids.Contains(l.DocumentId))
            .GroupBy(l => l.DocumentId)
            .Select(g => new { DocumentId = g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.DocumentId, x => x.Count);
    }

    public async Task<IActionResult> Random(string? category, string? sortBy)
    {
        var query = db.Documents.AsQueryable();

        if (!string.IsNullOrEmpty(category))
            query = query.Where(r => r.Category == category);

        var ids = await query.Select(r => r.Id).ToListAsync();
        if (ids.Count == 0)
            return RedirectToAction(nameof(Index), new { category, sortBy });

        var randomId = ids[System.Random.Shared.Next(ids.Count)];
        return RedirectToAction(nameof(DetailById), new { id = randomId });
    }

    public async Task<IActionResult> DetailById(int id)
    {
        var doc = await db.Documents
            .FirstOrDefaultAsync(r => r.Id == id);

        if (doc == null)
            return NotFound();

        var repoPath = Path.Combine(storageRootPathProvider.GetStorageRootPath(), "repo");
        var navConfig = await navConfigParser.ParseAsync(repoPath);
        var activeHomePagePath = navConfig?.GetExistingHomePageRelativePath(repoPath);
        if (activeHomePagePath != null && SeoMetadataExtractor.IsSameRelativePath(doc.FilePath, activeHomePagePath))
        {
            return Redirect("/");
        }

        var canonicalPath = SeoMetadataExtractor.GetCanonicalHtmlRelativePath(doc.FilePath);
        return Redirect($"/{SeoMetadataExtractor.GetEscapedRelativeUrlPath(canonicalPath)}");
    }

    public async Task<IActionResult> Detail(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            return NotFound();

        var trimmedPath = SeoMetadataExtractor.NormalizeRelativePath(path);
        if (string.IsNullOrWhiteSpace(trimmedPath))
            return NotFound();

        // Support .md (MkDocs-style), .html, and extensionless document paths (redirecting non-canonical forms to .html)
        string mdPath;
        if (trimmedPath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            mdPath = trimmedPath;
        }
        else if (trimmedPath.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            mdPath = trimmedPath[..^5] + ".md";
        }
        else if (!Path.HasExtension(trimmedPath))
        {
            mdPath = trimmedPath + ".md";
        }
        else
        {
            return NotFound();
        }

        var searchPath = mdPath.ToLowerInvariant();
        var doc = await db.Documents.FirstOrDefaultAsync(d => d.FilePath.ToLower() == searchPath);

        if (doc == null)
        {
            if (string.Equals(trimmedPath, "index.html", StringComparison.OrdinalIgnoreCase))
            {
                return RedirectPermanent("/");
            }

            return NotFound();
        }

        var repoPath = Path.Combine(storageRootPathProvider.GetStorageRootPath(), "repo");
        var navConfig = await navConfigParser.ParseAsync(repoPath);
        var activeHomePagePath = navConfig?.GetExistingHomePageRelativePath(repoPath);
        if (activeHomePagePath != null && SeoMetadataExtractor.IsSameRelativePath(doc.FilePath, activeHomePagePath))
        {
            return RedirectPermanent("/");
        }

        var canonicalRelativePath = SeoMetadataExtractor.GetCanonicalHtmlRelativePath(doc.FilePath);
        var normalizedRequestPath = path.Replace('\\', '/').TrimStart('/');
        if (!string.Equals(normalizedRequestPath, canonicalRelativePath, StringComparison.Ordinal))
        {
            var escapedCanonicalPath = SeoMetadataExtractor.GetEscapedRelativeUrlPath(canonicalRelativePath);
            return RedirectPermanent($"/{escapedCanonicalPath}");
        }

        var id = doc.Id;
        var currentCulture = HttpContext.Features.Get<Microsoft.AspNetCore.Localization.IRequestCultureFeature>()
            ?.RequestCulture.Culture.Name ?? string.Empty;
        // When viewing in the document's original language, use source content directly
        // to avoid serving stale localized copies (the pass-through localization may lag
        // behind source updates by up to a full job cycle).
        var isSourceCulture = doc.SourceCulture != null &&
            string.Equals(doc.SourceCulture, currentCulture, StringComparison.OrdinalIgnoreCase);

        var localized = isSourceCulture
            ? null
            : await db.LocalizedDocuments
                .FirstOrDefaultAsync(lr => lr.DocumentId == id && lr.Culture == currentCulture);

        var isDifferentLanguage = doc.SourceCulture != null && !isSourceCulture;
        var showTranslationNotice = isDifferentLanguage && localized != null;
        var showSourceFallbackNotice = isDifferentLanguage && localized == null;
        var sourceLanguageName = doc.SourceCulture != null
            ? LanguageMetadata.SupportedCultures.GetValueOrDefault(doc.SourceCulture, doc.SourceCulture)
            : null;

        var userId = userManager.GetUserId(User);
        var isFavorited = userId != null &&
            await db.DocumentFavorites.AnyAsync(f => f.UserId == userId && f.DocumentId == id);
        var isLiked = userId != null &&
            await db.DocumentLikes.AnyAsync(l => l.UserId == userId && l.DocumentId == id);
        var likeCount = await db.DocumentLikes.CountAsync(l => l.DocumentId == id);

        var comments = await db.DocumentComments
            .Where(c => c.DocumentId == id && c.ParentCommentId == null && c.Status == CommentStatus.Approved)
            .Include(c => c.User)
            .Include(c => c.Replies.Where(r => r.Status == CommentStatus.Approved)).ThenInclude(r => r.User)
            .OrderBy(c => c.CreatedAt)
            .ToListAsync();

        var markdown = localized?.LocalizedContent ?? doc.Content;
        var title = localized?.LocalizedTitle ?? doc.Title;

        var html = renderer.RenderHtml(markdown);

        var repoUrl = SyncDocsRepoJob.RedactUrlCredentials(
            await globalSettingsService.GetSettingValueAsync(SettingsMap.DocsRepoUrl));
        var repoWebUrl = repoUrl.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? repoUrl[..^4]
            : repoUrl;

        var docsDir = navConfig?.DocsDir ?? "Docs";
        var docsRootPrefix = $"{docsDir}/";

        string? gitHubEditUrl = null;
        string? gitHubHistoryUrl = null;
        if (!string.IsNullOrWhiteSpace(repoUrl))
        {
            if (navConfig?.EditUri != null)
            {
                if (!string.IsNullOrWhiteSpace(navConfig.EditUri))
                {
                    var editUri = navConfig.EditUri.TrimStart('/');
                    gitHubEditUrl = $"{repoWebUrl}/{editUri}{doc.FilePath.Replace('\\', '/')}";

                    // Derive history URL from the same EditUri: replace edit/ with commits/
                    var historyUri = editUri.StartsWith("edit/", StringComparison.OrdinalIgnoreCase)
                        ? "commits/" + editUri[5..]
                        : editUri;
                    gitHubHistoryUrl = $"{repoWebUrl}/{historyUri}{doc.FilePath.Replace('\\', '/')}";
                }
            }
            else
            {
                gitHubEditUrl = $"{repoWebUrl}/edit/main/{docsRootPrefix}{doc.FilePath.Replace('\\', '/')}";
                gitHubHistoryUrl = $"{repoWebUrl}/commits/main/{docsRootPrefix}{doc.FilePath.Replace('\\', '/')}";
            }
        }

        var contributors = await documentContributorService.GetContributorsAsync($"{docsRootPrefix}{doc.FilePath.Replace('\\', '/')}");
        var baseUrl = SeoMetadataExtractor.GetPublicBaseUrl(Request);
        var canonicalUrl = $"{baseUrl}/{SeoMetadataExtractor.GetEscapedRelativeUrlPath(canonicalRelativePath)}";
        var metaDescription = ResolveMetaDescription(doc, localized, isSourceCulture, html);
        var categoryDisplayName = GetDisplayName(doc.Category, null);
        var requireLoginToRead = await globalSettingsService.GetBoolSettingAsync(SettingsMap.RequireLoginToRead);

        UiStackSeoViewModel? seo = null;
        SocialMetaViewModel? socialMeta = null;
        if (!requireLoginToRead)
        {
            var projectName = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectName);
            var brandName = await globalSettingsService.GetSettingValueAsync(SettingsMap.BrandName);
            var brandHomeUrl = await globalSettingsService.GetSettingValueAsync(SettingsMap.BrandHomeUrl);
            var logoPath = await globalSettingsService.GetSettingValueAsync(SettingsMap.ProjectLogo);
            var logoUrl = !string.IsNullOrWhiteSpace(logoPath)
                ? storageService.RelativePathToInternetUrl(logoPath, HttpContext)
                : null;
            var effectiveLanguage = localized != null
                ? currentCulture
                : !string.IsNullOrWhiteSpace(doc.SourceCulture)
                    ? doc.SourceCulture
                    : currentCulture;
            var dateModified = localized != null && localized.LastLocalizedAt > doc.FileLastModified
                ? localized.LastLocalizedAt
                : doc.FileLastModified;

            if (dateModified > DateTime.MinValue)
            {
                Response.Headers.LastModified = dateModified.ToUniversalTime().ToString("R", CultureInfo.InvariantCulture);
            }

            seo = new UiStackSeoViewModel
            {
                Description = metaDescription,
                CanonicalUrl = canonicalUrl,
                JsonLdScripts =
                [
                    DocsStructuredDataBuilder.BuildTechArticleJsonLd(new TechArticleStructuredData
                    {
                        Headline = title,
                        Description = metaDescription,
                        CanonicalUrl = canonicalUrl,
                        BaseUrl = baseUrl,
                        SiteName = projectName,
                        PublisherName = brandName,
                        PublisherUrl = brandHomeUrl,
                        ArticleSection = categoryDisplayName,
                        InLanguage = effectiveLanguage,
                        DateModified = dateModified,
                        Contributors = contributors
                    }),
                    DocsStructuredDataBuilder.BuildBreadcrumbListJsonLd(
                        baseUrl: baseUrl,
                        siteName: projectName,
                        category: doc.Category,
                        categoryDisplayName: categoryDisplayName,
                        documentTitle: title,
                        canonicalUrl: canonicalUrl)
                ]
            };

            socialMeta = SeoMetadataExtractor.BuildSocialMeta(
                type: "article",
                title: title,
                description: metaDescription,
                url: canonicalUrl,
                siteName: projectName,
                renderedHtml: html,
                configuredLogoUrl: logoUrl,
                baseUrl: baseUrl);
        }

        return this.StackView(new DetailViewModel
        {
            PageTitle = title,
            Document = doc,
            RenderedMarkdown = html,
            IsFavorited = isFavorited,
            IsLiked = isLiked,
            LikeCount = likeCount,
            Comments = comments,
            CommentsEnabled = await globalSettingsService.GetBoolSettingAsync(SettingsMap.EnableComments),
            GitHubEditUrl = gitHubEditUrl,
            GitHubHistoryUrl = gitHubHistoryUrl,
            CategoryDisplayName = categoryDisplayName,
            LocalizedDocument = localized,
            ShowTranslationNotice = showTranslationNotice,
            ShowSourceFallbackNotice = showSourceFallbackNotice,
            SourceLanguageName = sourceLanguageName,
            ShowSimilarDocumentsButton = embeddingCache.Count > 0 && embeddingCache.Count >= await db.Documents.CountAsync(),
            Contributors = contributors,
            Seo = seo,
            SocialMeta = socialMeta
        });
    }

    private static string ResolveMetaDescription(Document doc, LocalizedDocument? localized, bool isSourceCulture, string html)
    {
        var stored = isSourceCulture
            ? doc.MetaDescription
            : localized?.LocalizedMetaDescription ?? (localized == null ? doc.MetaDescription : null);
        return !string.IsNullOrWhiteSpace(stored)
            ? stored
            : SeoMetadataExtractor.ExtractDescriptionFromHtml(html);
    }

    [HttpGet]
    public async Task<IActionResult> Similar(int id)
    {
        var sourceDoc = await db.Documents
            .FirstOrDefaultAsync(r => r.Id == id);

        if (sourceDoc == null)
            return NotFound();

        var documents = await vectorSearchService.GetSimilarDocumentsAsync(db.Documents, id, 20);
        var (localizedTitles, localizedContents) = await documentLocalization.LoadLocalizedStringsAsync(documents);

        return this.StackView(new SimilarViewModel
        {
            PageTitle = $"Similar to: {sourceDoc.Title}",
            SourceDocument = sourceDoc,
            CategoryDisplayName = GetDisplayName(sourceDoc.Category, null),
            SimilarDocuments = documents,
            LikeCounts = await LoadLikeCountsAsync(documents),
            LocalizedTitles = localizedTitles,
            LocalizedContents = localizedContents,
            Seo = new UiStackSeoViewModel
            {
                Robots = "noindex, follow"
            }
        });
    }

    [HttpGet]
    public async Task<IActionResult> Search(string? q, int page = 1)
    {
        if (string.IsNullOrWhiteSpace(q))
            return RedirectToAction(nameof(Index));

        page = Math.Max(1, page);

        var ip = HttpContext.Connection.RemoteIpAddress?.ToString() ?? "unknown";
        if (!rateLimiter.TryConsume(ip))
        {
            return this.StackView(new SearchViewModel
            {
                PageTitle = $"Search: {q}",
                Keyword = q,
                Page = page,
                RateLimited = true,
                Documents = [],
                TotalCount = 0,
                LikeCounts = [],
                LocalizedTitles = [],
                LocalizedContents = [],
                Seo = new UiStackSeoViewModel
                {
                    Robots = "noindex, follow"
                }
            });
        }

        var (usedAi, results, total) = await vectorSearchService.SearchAsync(
            db.Documents, q, page, SearchViewModel.PageSize);

        if (!usedAi && results.Count == 0)
        {
            var searchRes = await DocumentSearchService.SearchAsync(
                db.Documents, db, q, page, SearchViewModel.PageSize);
            results = searchRes.Items;
            total = searchRes.TotalCount;
        }

        var (localizedTitles, localizedContents) = await documentLocalization.LoadLocalizedStringsAsync(results);

        return this.StackView(new SearchViewModel
        {
            PageTitle = $"Search: {q}",
            Keyword = q,
            Page = page,
            TotalCount = total,
            Documents = results,
            UsedAi = usedAi,
            LikeCounts = await LoadLikeCountsAsync(results),
            LocalizedTitles = localizedTitles,
            LocalizedContents = localizedContents,
            Seo = new UiStackSeoViewModel
            {
                Robots = "noindex, follow"
            }
        });
    }
}
