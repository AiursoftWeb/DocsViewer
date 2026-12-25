using System.Net;
using System.Text.RegularExpressions;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Models;
using Markdig;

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

    public static string NormalizeRelativePath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Replace('\\', '/').Trim('/');
    }

    public static bool IsSameRelativePath(string? left, string? right)
    {
        if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right))
        {
            return false;
        }

        return string.Equals(
            NormalizeRelativePath(left),
            NormalizeRelativePath(right),
            StringComparison.OrdinalIgnoreCase);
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

    /// <summary>
    /// Extracts the first raster image URL from rendered HTML suitable for OpenGraph/Twitter cards
    /// (skips inline data URIs and SVG files, which social crawlers generally ignore).
    /// </summary>
    public static string? ExtractFirstImageUrlFromHtml(string? html, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return null;
        }

        foreach (Match match in ImgSrcRegex().Matches(html))
        {
            var rawSrc = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            if (!IsRasterImageUrl(rawSrc))
            {
                continue;
            }

            var resolved = ResolveAbsoluteUrl(rawSrc, baseUrl);
            if (!string.IsNullOrWhiteSpace(resolved))
            {
                return resolved;
            }
        }

        return null;
    }

    public static bool IsRasterImageUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return false;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith("data:", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("javascript:", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var pathPart = trimmed;
        var queryIndex = pathPart.IndexOfAny(['?', '#']);
        if (queryIndex >= 0)
        {
            pathPart = pathPart[..queryIndex];
        }

        return !pathPart.EndsWith(".svg", StringComparison.OrdinalIgnoreCase);
    }

    public static string? ResolveAbsoluteUrl(string? url, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return null;
        }

        var trimmed = url.Trim();
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            return trimmed;
        }

        var normalizedBase = baseUrl.TrimEnd('/');
        if (trimmed.StartsWith("//", StringComparison.Ordinal))
        {
            var schemePrefix = normalizedBase.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
                ? "http:"
                : "https:";
            return schemePrefix + trimmed;
        }

        if (trimmed.StartsWith('/'))
        {
            return normalizedBase + trimmed;
        }

        return $"{normalizedBase}/{trimmed}";
    }

    public static string? ResolveConfiguredImageUrl(string? configuredValue, Func<string, string> resolveStoragePath)
    {
        if (string.IsNullOrWhiteSpace(configuredValue))
        {
            return null;
        }

        var trimmed = configuredValue.Trim();
        var safeUrl = SettingsMap.TryNormalizeSafeUrl(trimmed);
        if (!string.IsNullOrWhiteSpace(safeUrl))
        {
            return IsRasterImageUrl(safeUrl) ? safeUrl : null;
        }

        if (trimmed.StartsWith("//", StringComparison.Ordinal) ||
            trimmed.Contains(':', StringComparison.Ordinal) ||
            !IsRasterImageUrl(trimmed))
        {
            return null;
        }

        var resolved = resolveStoragePath(trimmed);
        return string.IsNullOrWhiteSpace(resolved) || !IsRasterImageUrl(resolved) ? null : resolved;
    }

    public static SocialMetaViewModel BuildSocialMeta(
        string type,
        string title,
        string? description,
        string url,
        string? siteName,
        string? renderedHtml,
        string? configuredLogoUrl,
        string baseUrl,
        string? defaultSocialImageUrl = null)
    {
        var contentImage = ExtractFirstImageUrlFromHtml(renderedHtml, baseUrl);
        if (!string.IsNullOrWhiteSpace(contentImage))
        {
            return new SocialMetaViewModel
            {
                Type = type,
                Title = title,
                Description = description,
                Url = url,
                SiteName = siteName,
                ImageUrl = contentImage,
                TwitterCard = "summary_large_image"
            };
        }

        if (IsRasterImageUrl(defaultSocialImageUrl))
        {
            var resolvedDefaultImage = ResolveAbsoluteUrl(defaultSocialImageUrl, baseUrl);
            if (!string.IsNullOrWhiteSpace(resolvedDefaultImage))
            {
                return new SocialMetaViewModel
                {
                    Type = type,
                    Title = title,
                    Description = description,
                    Url = url,
                    SiteName = siteName,
                    ImageUrl = resolvedDefaultImage,
                    TwitterCard = "summary_large_image"
                };
            }
        }

        var fallbackImage = IsRasterImageUrl(configuredLogoUrl)
            ? ResolveAbsoluteUrl(configuredLogoUrl, baseUrl)
            : $"{baseUrl.TrimEnd('/')}/apple-touch-icon.png";

        return new SocialMetaViewModel
        {
            Type = type,
            Title = title,
            Description = description,
            Url = url,
            SiteName = siteName,
            ImageUrl = fallbackImage,
            TwitterCard = "summary"
        };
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

    [GeneratedRegex(@"<img\b[^>]*?\bsrc\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.Singleline)]
    private static partial Regex ImgSrcRegex();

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
