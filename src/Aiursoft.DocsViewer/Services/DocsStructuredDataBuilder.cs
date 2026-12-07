using System.Globalization;
using System.Text.Encodings.Web;
using System.Text.Json;
using Aiursoft.DocsViewer.Models.DocumentsViewModels;

namespace Aiursoft.DocsViewer.Services;

public sealed record TechArticleStructuredData
{
    public required string Headline { get; init; }
    public string? Description { get; init; }
    public required string CanonicalUrl { get; init; }
    public required string BaseUrl { get; init; }
    public string? SiteName { get; init; }
    public string? PublisherName { get; init; }
    public string? PublisherUrl { get; init; }
    public string? ArticleSection { get; init; }
    public string? InLanguage { get; init; }
    public DateTime DateModified { get; init; }
    public IReadOnlyList<ContributorViewModel> Contributors { get; init; } = [];
}

public static class DocsStructuredDataBuilder
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false
    };

    public static string BuildTechArticleJsonLd(TechArticleStructuredData data)
    {
        var normalizedBaseUrl = NormalizeBaseUrl(data.BaseUrl);
        var siteName = NormalizeText(data.SiteName);
        var publisherName = NormalizeText(data.PublisherName) ?? siteName;
        var publisherUrl = NormalizeHttpUrl(data.PublisherUrl);

        var authors = data.Contributors
            .Where(c => !string.IsNullOrWhiteSpace(c.Name))
            .Select(c =>
            {
                var person = new Dictionary<string, object>
                {
                    ["@type"] = "Person",
                    ["name"] = c.Name.Trim()
                };
                AddIfNotNull(person, "url", NormalizeHttpUrl(c.GitHubProfileUrl));
                return person;
            })
            .ToList();

        var payload = new Dictionary<string, object>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "TechArticle",
            ["headline"] = data.Headline.Trim(),
            ["url"] = data.CanonicalUrl,
            ["mainEntityOfPage"] = new Dictionary<string, object>
            {
                ["@type"] = "WebPage",
                ["@id"] = data.CanonicalUrl
            }
        };

        AddIfNotNull(payload, "description", NormalizeText(data.Description));
        AddIfNotNull(payload, "inLanguage", NormalizeText(data.InLanguage));
        AddIfNotNull(payload, "articleSection", NormalizeText(data.ArticleSection));

        if (data.DateModified > DateTime.MinValue)
        {
            payload["dateModified"] = data.DateModified
                .ToUniversalTime()
                .ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
        }

        if (siteName != null && normalizedBaseUrl != null)
        {
            payload["isPartOf"] = new Dictionary<string, object>
            {
                ["@type"] = "WebSite",
                ["name"] = siteName,
                ["url"] = $"{normalizedBaseUrl}/"
            };
        }

        if (publisherName != null)
        {
            var publisher = new Dictionary<string, object>
            {
                ["@type"] = "Organization",
                ["name"] = publisherName
            };
            AddIfNotNull(publisher, "url", publisherUrl);
            payload["publisher"] = publisher;
        }

        if (authors.Count > 0)
        {
            payload["author"] = authors;
        }

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public static string BuildBreadcrumbListJsonLd(
        string baseUrl,
        string? siteName,
        string? category,
        string? categoryDisplayName,
        string documentTitle,
        string canonicalUrl)
    {
        var normalizedBaseUrl = NormalizeBaseUrl(baseUrl) ?? "https://localhost";
        var rootName = NormalizeText(siteName) ?? "Home";

        var items = new List<Dictionary<string, object>>
        {
            new()
            {
                ["@type"] = "ListItem",
                ["position"] = 1,
                ["name"] = rootName,
                ["item"] = $"{normalizedBaseUrl}/"
            }
        };

        var trimmedCategory = NormalizeText(category);
        if (trimmedCategory != null)
        {
            items.Add(new Dictionary<string, object>
            {
                ["@type"] = "ListItem",
                ["position"] = items.Count + 1,
                ["name"] = NormalizeText(categoryDisplayName) ?? trimmedCategory,
                ["item"] = $"{normalizedBaseUrl}/Documents/Index?category={Uri.EscapeDataString(trimmedCategory)}"
            });
        }

        items.Add(new Dictionary<string, object>
        {
            ["@type"] = "ListItem",
            ["position"] = items.Count + 1,
            ["name"] = documentTitle.Trim(),
            ["item"] = canonicalUrl
        });

        var payload = new Dictionary<string, object>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "BreadcrumbList",
            ["itemListElement"] = items
        };

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    public static string BuildWebSiteJsonLd(
        string baseUrl,
        string? siteName,
        string? description,
        string? publisherName,
        string? publisherUrl)
    {
        var normalizedBaseUrl = NormalizeBaseUrl(baseUrl) ?? "https://localhost";
        var resolvedSiteName = NormalizeText(siteName) ?? "DocsViewer";
        var resolvedPublisherName = NormalizeText(publisherName) ?? resolvedSiteName;

        var publisher = new Dictionary<string, object>
        {
            ["@type"] = "Organization",
            ["name"] = resolvedPublisherName
        };
        AddIfNotNull(publisher, "url", NormalizeHttpUrl(publisherUrl));

        var payload = new Dictionary<string, object>
        {
            ["@context"] = "https://schema.org",
            ["@type"] = "WebSite",
            ["name"] = resolvedSiteName,
            ["url"] = $"{normalizedBaseUrl}/",
            ["publisher"] = publisher,
            ["potentialAction"] = new Dictionary<string, object>
            {
                ["@type"] = "SearchAction",
                ["target"] = $"{normalizedBaseUrl}/Documents/Search?q={{search_term_string}}",
                ["query-input"] = "required name=search_term_string"
            }
        };
        AddIfNotNull(payload, "description", NormalizeText(description));

        return JsonSerializer.Serialize(payload, JsonOptions);
    }

    private static void AddIfNotNull(Dictionary<string, object> dictionary, string key, object? value)
    {
        if (value != null)
        {
            dictionary[key] = value;
        }
    }

    private static string? NormalizeText(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    private static string? NormalizeBaseUrl(string? baseUrl)
    {
        var trimmed = NormalizeText(baseUrl);
        return trimmed?.TrimEnd('/');
    }

    private static string? NormalizeHttpUrl(string? rawUrl)
    {
        var trimmed = NormalizeText(rawUrl);
        if (trimmed == null)
        {
            return null;
        }

        return Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
               (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps)
            ? trimmed
            : null;
    }
}
