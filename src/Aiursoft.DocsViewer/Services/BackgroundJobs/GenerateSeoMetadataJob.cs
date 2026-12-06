using Aiursoft.Canon;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.Dotlang.Shared;
using Aiursoft.GptClient.Abstractions;
using Aiursoft.GptClient.Services;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DocsViewer.Services.BackgroundJobs;

/// <summary>
/// Generates and caches search-engine-optimized meta descriptions for documents
/// and their localized translations.
///
/// Behavior:
/// - When AI localization endpoint is configured: uses the configured LLM to write
///   a concise, search-intent-focused meta description (up to 160 chars) in the document's
///   language. Transient AI failures leave LastSeoGeneratedAt unchanged so the next
///   scheduled run retries automatically.
/// - When AI is not configured: deterministically pre-computes the description from
///   rendered markdown via <see cref="SeoMetadataExtractor"/>.
/// - Only processes records whose description is missing or older than the latest
///   document/localization update timestamp.
/// </summary>
public class GenerateSeoMetadataJob(
    DocsViewerDbContext db,
    GlobalSettingsService settingsService,
    RetryEngine retryEngine,
    ChatClient chatClient,
    ILogger<GenerateSeoMetadataJob> logger) : IBackgroundJob
{
    private const int ContentSampleLength = 2500;

    public string Name => "Generate SEO Metadata";

    public string Description =>
        "Generates and caches search-engine-optimized meta descriptions for documents and " +
        "localized translations using AI (or deterministic markdown extraction when AI is disabled). " +
        "Only processes records whose meta description is missing or stale.";

    public async Task ExecuteAsync()
    {
        var aiEnabled = await settingsService.IsAiLocalizationEnabledAsync();
        var docsUpdated = await ProcessSourceDocumentsAsync(aiEnabled);
        var localizedUpdated = await ProcessLocalizedDocumentsAsync(aiEnabled);

        logger.LogInformation(
            "GenerateSeoMetadataJob: done (aiEnabled={AiEnabled}). Updated {DocCount} source document(s) and {LocalizedCount} localized document(s).",
            aiEnabled, docsUpdated, localizedUpdated);
    }

    private async Task<int> ProcessSourceDocumentsAsync(bool aiEnabled)
    {
        var lastId = 0;
        var updated = 0;

        while (true)
        {
            var currentLastId = lastId;
            var pending = await db.Documents
                .Where(d => !d.IsDeleted &&
                            d.Id > currentLastId &&
                            (d.MetaDescription == null || d.LastSeoGeneratedAt < d.FileLastModified))
                .OrderBy(d => d.Id)
                .Take(20)
                .ToListAsync();

            if (pending.Count == 0)
            {
                break;
            }

            foreach (var doc in pending)
            {
                var description = await BuildDescriptionAsync(doc.Title, doc.Content, doc.SourceCulture, aiEnabled);
                if (!string.IsNullOrWhiteSpace(description))
                {
                    doc.MetaDescription = description;
                    doc.LastSeoGeneratedAt = DateTime.UtcNow;
                    updated++;
                    await db.SaveChangesAsync();
                }
            }

            lastId = pending.Max(d => d.Id);
        }

        return updated;
    }

    private async Task<int> ProcessLocalizedDocumentsAsync(bool aiEnabled)
    {
        var lastId = 0;
        var updated = 0;

        while (true)
        {
            var currentLastId = lastId;
            var pending = await db.LocalizedDocuments
                .Include(ld => ld.Document)
                .Where(ld => !ld.Document.IsDeleted &&
                             ld.Id > currentLastId &&
                             (ld.LocalizedMetaDescription == null || ld.LastSeoGeneratedAt < ld.LastLocalizedAt))
                .OrderBy(ld => ld.Id)
                .Take(20)
                .ToListAsync();

            if (pending.Count == 0)
            {
                break;
            }

            foreach (var localized in pending)
            {
                string? description;
                if (localized.Document.SourceCulture != null &&
                    string.Equals(localized.Culture, localized.Document.SourceCulture, StringComparison.OrdinalIgnoreCase) &&
                    !string.IsNullOrWhiteSpace(localized.Document.MetaDescription))
                {
                    description = localized.Document.MetaDescription;
                }
                else
                {
                    var title = string.IsNullOrWhiteSpace(localized.LocalizedTitle)
                        ? localized.Document.Title
                        : localized.LocalizedTitle;
                    description = await BuildDescriptionAsync(title, localized.LocalizedContent, localized.Culture, aiEnabled);
                }

                if (!string.IsNullOrWhiteSpace(description))
                {
                    localized.LocalizedMetaDescription = description;
                    localized.LastSeoGeneratedAt = DateTime.UtcNow;
                    updated++;
                    await db.SaveChangesAsync();
                }
            }

            lastId = pending.Max(ld => ld.Id);
        }

        return updated;
    }

    private async Task<string?> BuildDescriptionAsync(string title, string markdown, string? culture, bool aiEnabled)
    {
        if (aiEnabled)
        {
            var aiResult = await GenerateDescriptionWithAiAsync(title, markdown, culture);
            if (!string.IsNullOrWhiteSpace(aiResult))
            {
                return NormalizeDescription(aiResult);
            }

            return null;
        }

        var extracted = SeoMetadataExtractor.ExtractDescriptionFromMarkdown(markdown);
        return string.IsNullOrWhiteSpace(extracted) ? SeoMetadataExtractor.TruncateAtWordBoundary(title) : extracted;
    }

    protected virtual async Task<string?> GenerateDescriptionWithAiAsync(string title, string markdown, string? culture)
    {
        try
        {
            var sample = markdown.Length > ContentSampleLength
                ? markdown[..ContentSampleLength]
                : markdown;
            if (string.IsNullOrWhiteSpace(sample))
            {
                sample = title;
            }

            var languageHint = !string.IsNullOrWhiteSpace(culture)
                ? LanguageMetadata.SupportedCultures.GetValueOrDefault(culture, culture)
                : "the same language as the document";

            var endpoint = await settingsService.GetSettingValueAsync(SettingsMap.OpenAiInstance);
            var model = await settingsService.GetSettingValueAsync(SettingsMap.OpenAiLocalizationModel);
            var token = await settingsService.GetSettingValueAsync(SettingsMap.OpenAiApiToken);

            var result = await retryEngine.RunWithRetry(async _ =>
            {
                var response = await chatClient.AskModel(new OpenAiRequestModel
                {
                    Model = model,
                    Stream = false,
                    Messages =
                    [
                        new MessagesItem
                        {
                            Role = "user",
                            Content =
                                $"Write ONE concise, search-engine-friendly HTML meta description (between 110 and 155 characters) in {languageHint} for the following documentation page.\n" +
                                "Rules:\n" +
                                "- Summarize what the user will learn, configure, or solve.\n" +
                                "- Do NOT use quotes, markdown formatting, bullet points, or labels like \"Description:\".\n" +
                                "- Avoid generic boilerplate prefixes.\n" +
                                "- Reply with ONLY the plain-text meta description.\n\n" +
                                $"Title: {title}\n\n" +
                                $"Content:\n{sample}"
                        }
                    ]
                }, endpoint, token, CancellationToken.None);

                return response.GetAnswerPart().Trim();
            }, attempts: 3);

            if (string.IsNullOrWhiteSpace(result))
            {
                return null;
            }

            logger.LogInformation(
                "GenerateSeoMetadataJob: generated AI meta description for '{Title}' ({Culture}).",
                title, culture ?? "source");
            return result;
        }
        catch (Exception ex)
        {
            logger.LogError(ex,
                "GenerateSeoMetadataJob: failed to generate AI meta description for '{Title}' ({Culture}).",
                title, culture ?? "source");
            return null;
        }
    }

    public static string NormalizeDescription(string raw)
    {
        var cleaned = raw.Trim().Trim('"', '\'', '`', '“', '”', '「', '」');
        if (cleaned.StartsWith("Meta Description:", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned["Meta Description:".Length..].Trim();
        }
        else if (cleaned.StartsWith("Description:", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned["Description:".Length..].Trim();
        }

        cleaned = cleaned.Trim().Trim('"', '\'', '`', '“', '”');
        return SeoMetadataExtractor.TruncateAtWordBoundary(cleaned);
    }
}
