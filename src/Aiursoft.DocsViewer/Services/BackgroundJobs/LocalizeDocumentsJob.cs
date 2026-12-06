using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Util;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DocsViewer.Services.BackgroundJobs;

/// <summary>
/// Translates documents into configured target languages.
///
/// SourceCulture routing:
/// - SourceCulture is null            → Skip (pending detection by DetectSourceCultureJob)
/// - targetCulture == SourceCulture   → Pass-through (copy original content, no AI call)
/// - targetCulture != SourceCulture   → Translate (call AI to translate)
///
/// Staleness is tracked per (document × culture) pair against
/// <see cref="Document.FileLastModified"/> and <see cref="LocalizedDocument.IsTitleStale"/>.
/// </summary>
public class LocalizeDocumentsJob(
    DocsViewerDbContext dbContext,
    GlobalSettingsService globalSettingsService,
    IDocumentTranslationService documentTranslationService,
    ILogger<LocalizeDocumentsJob> logger) : IBackgroundJob
{
    private static readonly SemaphoreSlim RunLock = new(1, 1);

    public string Name => "Localize Documents";

    public string Description =>
        "Translates documents into all configured languages. " +
        "Documents whose SourceCulture is null are skipped (pending language detection). " +
        "When the target language matches the document's SourceCulture, " +
        "the original content is copied through without calling AI. " +
        "When they differ, the content is translated via the configured AI endpoint. " +
        "When only the title changed, only LocalizedTitle is refreshed while LocalizedContent is preserved.";

    public async Task ExecuteAsync()
    {
        if (!await RunLock.WaitAsync(0))
        {
            logger.LogInformation("LocalizeDocumentsJob: previous run is still active. Skipping.");
            return;
        }

        try
        {
            await ExecuteCoreAsync();
        }
        finally
        {
            RunLock.Release();
        }
    }

    private async Task ExecuteCoreAsync()
    {
        if (!await globalSettingsService.IsAiLocalizationEnabledAsync())
        {
            logger.LogInformation("LocalizeDocumentsJob: AI endpoint not configured. Skipping.");
            return;
        }

        var languagesRaw = await globalSettingsService.GetSettingValueAsync(SettingsMap.LocalizationLanguages);
        var cultures = languagesRaw
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (cultures.Length == 0)
        {
            logger.LogInformation("LocalizeDocumentsJob: No target languages configured. Skipping.");
            return;
        }

        logger.LogInformation("LocalizeDocumentsJob: starting with {Count} target languages: {Languages}",
            cultures.Length, string.Join(", ", cultures));

        var totalProcessed = 0;
        var lastId = 0;

        while (true)
        {
            var currentLastId = lastId;

            // Fetch the next batch of documents that might need translation
            var batchDocs = await dbContext.Documents
                .Where(d => d.SourceCulture != null &&
                            !d.IsDeleted &&
                            d.Id > currentLastId &&
                            dbContext.LocalizedDocuments.Count(ld =>
                                ld.DocumentId == d.Id &&
                                ld.LastLocalizedAt >= d.FileLastModified &&
                                !ld.IsTitleStale) < cultures.Length)
                .OrderBy(d => d.Id)
                .Take(20)
                .ToListAsync();

            if (batchDocs.Count == 0) break;

            foreach (var document in batchDocs)
            {
                // Fetch existing localized records for this document to avoid N+1 queries
                var existingLocalizations = await dbContext.LocalizedDocuments
                    .Where(ld => ld.DocumentId == document.Id)
                    .ToListAsync();

                foreach (var culture in cultures)
                {
                    var existing = existingLocalizations.FirstOrDefault(ld => ld.Culture == culture);
                    var isContentUpToDate = existing != null &&
                                            existing.LastLocalizedAt >= document.FileLastModified;
                    var isUpToDate = isContentUpToDate && !existing!.IsTitleStale;

                    if (!isUpToDate)
                    {
                        var titleOnly = isContentUpToDate && existing!.IsTitleStale;
                        var success = titleOnly
                            ? await LocalizeTitleOnlyAsync(document, existing!, culture)
                            : await LocalizeDocumentAsync(document, culture);
                        if (success)
                        {
                            totalProcessed++;
                            await dbContext.SaveChangesAsync();
                        }
                    }
                }
            }

            lastId = batchDocs.Max(d => d.Id);
            logger.LogInformation("LocalizeDocumentsJob: Document batch finished. Last ID: {LastId}. Total translations so far: {Total}.", lastId, totalProcessed);
        }

        logger.LogInformation("LocalizeDocumentsJob: done. Processed {Count} pair(s) this run.", totalProcessed);
    }

    private async Task<bool> LocalizeTitleOnlyAsync(Document document, LocalizedDocument existing, string culture)
    {
        try
        {
            if (string.Equals(document.SourceCulture, culture, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation(
                    "LocalizeDocumentsJob: title-only pass-through '{Title}' (source={SourceCulture}, target={TargetCulture}).",
                    document.Title, document.SourceCulture, culture);

                existing.LocalizedTitle = document.Title;
            }
            else
            {
                logger.LogInformation(
                    "LocalizeDocumentsJob: title-only translation '{Title}' (source={SourceCulture} → {TargetCulture}).",
                    document.Title, document.SourceCulture, culture);

                existing.LocalizedTitle = await documentTranslationService.TranslateAsync(document.Title, culture);
            }

            existing.IsTitleStale = false;
            existing.LastLocalizedAt = DateTime.UtcNow;
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "LocalizeDocumentsJob: failed title-only localization for '{Title}' to {Culture}.",
                document.Title, culture);
            return false;
        }
    }

    private async Task<bool> LocalizeDocumentAsync(Document document, string culture)
    {
        try
        {
            // Pass-through: same language — copy original content, no AI call.
            if (string.Equals(document.SourceCulture, culture, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogInformation(
                    "LocalizeDocumentsJob: pass-through '{Title}' (source={SourceCulture}, target={TargetCulture}).",
                    document.Title, document.SourceCulture, culture);

                await SaveLocalizedAsync(document, culture,
                    document.Title, document.Content);
                return true;
            }

            // Translate: different language — call AI.
            logger.LogInformation(
                "LocalizeDocumentsJob: translating '{Title}' (source={SourceCulture} → {TargetCulture}).",
                document.Title, document.SourceCulture, culture);

            var titleResult = await documentTranslationService.TranslateAsync(document.Title, culture);
            var contentResult = await documentTranslationService.TranslateAsync(document.Content, culture);

            // Validate: check that translated content actually contains the target script.
            if (TranslationScriptValidator.IsTranslationLikelyFailed(contentResult, culture))
            {
                logger.LogWarning(
                    "LocalizeDocumentsJob: translation of '{Title}' to {Culture} lacks expected script. " +
                    "The AI may have returned the original text. Retrying once...",
                    document.Title, culture);

                contentResult = await documentTranslationService.TranslateAsync(document.Content, culture);

                if (TranslationScriptValidator.IsTranslationLikelyFailed(contentResult, culture))
                {
                    logger.LogError(
                        "LocalizeDocumentsJob: translation of '{Title}' to {Culture} still lacks " +
                        "expected script after retry. Saving anyway — manual review may be needed.",
                        document.Title, culture);
                }
                else
                {
                    logger.LogInformation(
                        "LocalizeDocumentsJob: retry succeeded for '{Title}' to {Culture}.",
                        document.Title, culture);
                }
            }

            await SaveLocalizedAsync(document, culture, titleResult, contentResult);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "LocalizeDocumentsJob: failed to localize '{Title}' to {Culture}.",
                document.Title, culture);
            return false;
        }
    }

    private async Task SaveLocalizedAsync(Document doc, string culture,
        string title, string content)
    {
        var existing = await dbContext.LocalizedDocuments
            .FirstOrDefaultAsync(ld => ld.DocumentId == doc.Id && ld.Culture == culture);

        if (existing == null)
        {
            dbContext.LocalizedDocuments.Add(new LocalizedDocument
            {
                DocumentId       = doc.Id,
                Culture          = culture,
                LocalizedTitle   = title,
                LocalizedContent = content,
                LastLocalizedAt  = DateTime.UtcNow,
                IsTitleStale     = false
            });
        }
        else
        {
            existing.LocalizedTitle   = title;
            existing.LocalizedContent = content;
            existing.LastLocalizedAt  = DateTime.UtcNow;
            existing.IsTitleStale     = false;
        }
    }
}
