using System.Net;
using Markdig;
using System.Text.RegularExpressions;

namespace Aiursoft.DocsViewer.Services;

public static partial class SeoMetadataExtractor
{
    public const int DefaultMaxDescriptionLength = 160;

    private static readonly MarkdownPipeline PlainPipeline = new MarkdownPipelineBuilder()
        .UseAdvancedExtensions()
        .DisableHtml()
        .Build();

    public static string ExtractDescriptionFromMarkdown(string? markdown, int maxLength = DefaultMaxDescriptionLength)
    {
        if (string.IsNullOrWhiteSpace(markdown) || maxLength <= 0)
        {
            return string.Empty;
        }

        var html = Markdown.ToHtml(markdown, PlainPipeline);
        return ExtractDescriptionFromHtml(html, maxLength);
    }

    public static string GetPublicBaseUrl(HttpRequest request)
    {
        var scheme = string.IsNullOrWhiteSpace(request.Scheme) ? "https" : request.Scheme;
        var host = request.Host.Value;
        return string.IsNullOrWhiteSpace(host) ? "https://localhost" : $"{scheme}://{host}";
    }

    public static string GetCanonicalHtmlRelativePath(string filePath)
    {
        var normalized = filePath.Replace('\\', '/').TrimStart('/');
        if (normalized.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            return normalized[..^3] + ".html";
        }

        if (normalized.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
        {
            return normalized;
        }

        return normalized + ".html";
    }

    public static string GetEscapedRelativeUrlPath(string relativePath)
    {
        return string.Join(
            '/',
            relativePath
                .Replace('\\', '/')
                .Split('/', StringSplitOptions.RemoveEmptyEntries)
                .Select(Uri.EscapeDataString));
    }

    public static string ExtractDescriptionFromHtml(string? html, int maxLength = DefaultMaxDescriptionLength)
    {
        if (string.IsNullOrWhiteSpace(html) || maxLength <= 0)
        {
            return string.Empty;
        }

        var cleaned = ScriptStylePreH1Regex().Replace(html, " ");
        var plain = HtmlToPlainText(cleaned);

        if (string.IsNullOrWhiteSpace(plain))
        {
            var fallback = ScriptStyleRegex().Replace(html, " ");
            plain = HtmlToPlainText(fallback);
        }

        return TruncateAtWordBoundary(plain, maxLength);
    }

    /// <summary>
    /// Fits a description into <paramref name="maxLength"/> characters, preferring a complete
    /// sentence boundary before falling back to word-boundary ellipsis truncation.
    /// </summary>
    public static string FitToSeoLimit(string? text, int maxLength = DefaultMaxDescriptionLength)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLength <= 0)
        {
            return string.Empty;
        }

        var normalized = WhitespaceRegex().Replace(text, " ").Trim();
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        if (TryTrimToLastSentence(normalized, maxLength, out var completeSentence))
        {
            return completeSentence;
        }

        return TruncateAtWordBoundary(normalized, maxLength);
    }

    public static bool TryTrimToLastSentence(string text, int maxLength, out string sentence)
    {
        sentence = string.Empty;
        if (string.IsNullOrWhiteSpace(text) || maxLength <= 0)
        {
            return false;
        }

        var normalized = WhitespaceRegex().Replace(text, " ").Trim();
        if (normalized.Length <= maxLength)
        {
            sentence = normalized;
            return true;
        }

        var minLength = Math.Min(50, Math.Max(1, maxLength / 2));
        for (var i = Math.Min(maxLength, normalized.Length) - 1; i >= minLength - 1; i--)
        {
            var c = normalized[i];
            if (c is '。' or '！' or '？')
            {
                sentence = normalized[..(i + 1)];
                return true;
            }

            if (c is '.' or '!' or '?')
            {
                var atBoundary = i + 1 == normalized.Length || char.IsWhiteSpace(normalized[i + 1]);
                if (!atBoundary)
                {
                    continue;
                }

                // Skip dotted abbreviations like "e.g." or "U.S."
                if (c == '.' && i >= 2 && normalized[i - 2] == '.')
                {
                    continue;
                }

                sentence = normalized[..(i + 1)];
                return true;
            }
        }

        return false;
    }

    public static string TruncateAtWordBoundary(string? text, int maxLength = DefaultMaxDescriptionLength)
    {
        if (string.IsNullOrWhiteSpace(text) || maxLength <= 0)
        {
            return string.Empty;
        }

        var normalized = WhitespaceRegex().Replace(text, " ").Trim();
        if (normalized.Length <= maxLength)
        {
            return normalized;
        }

        var limit = Math.Max(1, maxLength - 1);
        var slice = normalized[..limit];
        var lastSpace = slice.LastIndexOf(' ');
        if (lastSpace >= Math.Max(1, limit - 35))
        {
            slice = slice[..lastSpace];
        }

        return slice.TrimEnd(' ', ',', ';', ':', '-', '—', '–') + "…";
    }

    private static string HtmlToPlainText(string html)
    {
        var withSpaces = BlockTagRegex().Replace(html, " ");
        var stripped = AnyTagRegex().Replace(withSpaces, string.Empty);
        var decoded = WebUtility.HtmlDecode(stripped);
        return WhitespaceRegex().Replace(decoded, " ").Trim();
    }

    [GeneratedRegex(@"<(script|style|pre|h1)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptStylePreH1Regex();

    [GeneratedRegex(@"<(script|style)\b[^>]*>.*?</\1>", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"</?(p|br|div|li|tr|td|th|h[1-6]|blockquote|section|article)\b[^>]*>", RegexOptions.IgnoreCase)]
    private static partial Regex BlockTagRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.Singleline)]
    private static partial Regex AnyTagRegex();

    [GeneratedRegex(@"\s+")]
    private static partial Regex WhitespaceRegex();
}
