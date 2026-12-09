using System.Text;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.Scanner.Abstractions;
using Markdig;
using Markdig.Syntax;
using Markdig.Syntax.Inlines;
using Microsoft.EntityFrameworkCore;

namespace Aiursoft.DocsViewer.Services.Agents;

public sealed record CurrentDocumentContext(
    string Title,
    string Path,
    string Category,
    IReadOnlyList<string> OutlineHeadings,
    string Excerpt,
    bool SwitchedFromPreviousPage = false,
    string? PreviousPagePath = null);

public sealed record DocumentTurnContext(
    IReadOnlyList<DocumentCitation>? PriorCitations = null,
    CurrentDocumentContext? CurrentDocument = null,
    bool SwitchedDocumentPage = false);

public sealed class CurrentDocumentContextProvider(DocsViewerDbContext db) : IScopedDependency
{
    public const int MaxTotalPromptCharacters = 1200;
    public const int MaxHeadingCount = 16;
    public const int MaxHeadingLength = 80;
    public const int MaxExcerptLength = 420;

    private static readonly MarkdownPipeline AstPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    public static string? NormalizeDocumentPath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        var normalized = rawPath.Trim().Replace('\\', '/').TrimStart('/');
        if (normalized.Length is 0 or > 300 || normalized.Contains('\0')) return null;

        var segments = normalized.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length == 0 || segments.Any(segment => segment is "." or "..")) return null;

        var rejoined = string.Join('/', segments);
        if (rejoined.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            rejoined = rejoined[..^5] + ".md";
        }

        return rejoined;
    }

    public async Task<CurrentDocumentContext?> BuildContextAsync(
        string? rawPath,
        string culture,
        bool switchedFromPreviousPage = false,
        string? previousPagePath = null,
        CancellationToken cancellationToken = default)
    {
        var normalized = NormalizeDocumentPath(rawPath);
        if (normalized is null) return null;

        var normalizedLower = normalized.ToLowerInvariant();
        var doc = await db.Documents
            .AsNoTracking()
            .Include(x => x.LocalizedDocuments)
            .FirstOrDefaultAsync(
                x => !x.IsDeleted && x.FilePath.ToLower() == normalizedLower,
                cancellationToken);
        if (doc is null) return null;

        var localized = string.Equals(doc.SourceCulture, culture, StringComparison.OrdinalIgnoreCase)
            ? null
            : doc.LocalizedDocuments.FirstOrDefault(x =>
                string.Equals(x.Culture, culture, StringComparison.OrdinalIgnoreCase));

        var rawTitle = string.IsNullOrWhiteSpace(localized?.LocalizedTitle) ? doc.Title : localized.LocalizedTitle;
        var content = string.IsNullOrWhiteSpace(localized?.LocalizedContent) ? doc.Content : localized.LocalizedContent;

        var title = SanitizeInline(rawTitle, 160);
        var path = SanitizeInline(doc.FilePath.Replace('\\', '/'), 200);
        var category = SanitizeInline(doc.Category, 80);
        var headings = ExtractOutlineHeadings(content);
        var excerpt = SanitizeMultiline(
            SeoMetadataExtractor.ExtractDescriptionFromMarkdown(content, MaxExcerptLength),
            MaxExcerptLength);

        return new CurrentDocumentContext(
            title,
            path,
            category,
            headings,
            excerpt,
            switchedFromPreviousPage,
            SanitizeInline(previousPagePath, 200));
    }

    public static string FormatBoundedPromptBlock(CurrentDocumentContext context)
    {
        var builder = new StringBuilder(MaxTotalPromptCharacters);
        if (context.SwitchedFromPreviousPage)
        {
            var fromClause = string.IsNullOrWhiteSpace(context.PreviousPagePath)
                ? "another page"
                : context.PreviousPagePath;
            builder.Append("Navigation update: User switched reading view from ")
                .Append(fromClause)
                .Append(" to ")
                .Append(context.Path)
                .AppendLine(". Prioritize this current document over earlier turns when resolving relative references.");
        }

        builder.Append("Title: ").AppendLine(context.Title);
        builder.Append("Path: ").AppendLine(context.Path);
        if (!string.IsNullOrWhiteSpace(context.Category))
        {
            builder.Append("Category: ").AppendLine(context.Category);
        }

        if (context.OutlineHeadings.Count > 0)
        {
            builder.AppendLine("Outline (H2/H3):");
            var outlineBudget = 480;
            foreach (var heading in context.OutlineHeadings)
            {
                if (outlineBudget - heading.Length - 3 < 0) break;
                builder.Append("- ").AppendLine(heading);
                outlineBudget -= heading.Length + 3;
            }
        }

        if (!string.IsNullOrWhiteSpace(context.Excerpt))
        {
            var remaining = MaxTotalPromptCharacters - builder.Length - 24;
            if (remaining > 40)
            {
                var clippedExcerpt = context.Excerpt.Length <= remaining
                    ? context.Excerpt
                    : context.Excerpt[..(remaining - 1)].TrimEnd() + "…";
                builder.Append("Lead excerpt: ").AppendLine(clippedExcerpt);
            }
        }

        var formatted = builder.ToString().TrimEnd();
        return formatted.Length <= MaxTotalPromptCharacters
            ? formatted
            : formatted[..(MaxTotalPromptCharacters - 1)].TrimEnd() + "…";
    }

    private static IReadOnlyList<string> ExtractOutlineHeadings(string? markdown)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return [];

        // Bound AST parsing input on huge documents while still covering deep outlines.
        var boundedInput = markdown.Length <= 60_000 ? markdown : markdown[..60_000];
        var document = Markdown.Parse(boundedInput, AstPipeline);
        var headings = new List<string>(MaxHeadingCount);

        foreach (var heading in document.Descendants<HeadingBlock>())
        {
            if (heading.Level is not (2 or 3)) continue;
            var text = SanitizeInline(ExtractInlineText(heading.Inline), MaxHeadingLength);
            if (string.IsNullOrWhiteSpace(text)) continue;
            var prefix = heading.Level == 2 ? "## " : "### ";
            headings.Add(prefix + text);
            if (headings.Count >= MaxHeadingCount) break;
        }

        return headings;
    }

    private static string ExtractInlineText(ContainerInline? container)
    {
        if (container is null) return string.Empty;
        var sb = new StringBuilder();
        foreach (var inline in container.Descendants())
        {
            switch (inline)
            {
                case LiteralInline literal:
                    sb.Append(literal.Content.AsSpan());
                    break;
                case CodeInline code:
                    sb.Append(code.Content);
                    break;
            }
        }
        return sb.ToString();
    }

    private static string SanitizeInline(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var flattened = value
            .Replace('\r', ' ')
            .Replace('\n', ' ')
            .Replace("---", "—", StringComparison.Ordinal)
            .Trim();
        return flattened.Length <= maxLength ? flattened : flattened[..(maxLength - 1)].TrimEnd() + "…";
    }

    private static string SanitizeMultiline(string? value, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        var cleaned = value
            .Replace("---", "—", StringComparison.Ordinal)
            .Trim();
        return cleaned.Length <= maxLength ? cleaned : cleaned[..(maxLength - 1)].TrimEnd() + "…";
    }
}
