using Aiursoft.DocsViewer.Services.BackgroundJobs;
using Aiursoft.Scanner.Abstractions;
using YamlDotNet.Serialization;
using YamlDotNet.Serialization.NamingConventions;

namespace Aiursoft.DocsViewer.Services;

/// <summary>
/// Parses an MkDocs properdocs.yml file to extract:
/// - docs_dir: where .md files live (e.g. "Docs")
/// - nav: ordered sidebar tree with display names and file paths
/// - homePage: the first document in the nav tree (for the / route)
/// - repo_url / edit_uri: optional web repository and edit path overrides
/// </summary>
public class NavConfigParser(ILogger<NavConfigParser> logger) : IScopedDependency
{
    private static readonly IDeserializer Deserializer = new DeserializerBuilder()
        .WithNamingConvention(UnderscoredNamingConvention.Instance)
        .IgnoreUnmatchedProperties()
        .Build();

    public async Task<NavConfig?> ParseAsync(string repoPath)
    {
        var ymlPath = Path.Combine(repoPath, "properdocs.yml");
        if (!File.Exists(ymlPath))
        {
            logger.LogInformation("NavConfigParser: properdocs.yml not found at {Path}. Using alphabetical order.", ymlPath);
            return null;
        }

        try
        {
            var yaml = await File.ReadAllTextAsync(ymlPath);
            var config = Deserializer.Deserialize<MkDocsConfig>(yaml);

            if (config.Nav == null || config.Nav.Count == 0)
            {
                logger.LogWarning("NavConfigParser: properdocs.yml has no nav entries. Using alphabetical order.");
                return null;
            }

            var navItems = ParseNavList(config.Nav);
            var docsDir = string.IsNullOrWhiteSpace(config.DocsDir) ? "." : config.DocsDir.Trim('/');
            var homePage = FindFirstDocument(navItems);

            return new NavConfig
            {
                DocsDir = docsDir,
                NavItems = navItems,
                HomePage = homePage,
                EditUri = config.EditUri,
                RepoUrl = config.RepoUrl
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "NavConfigParser: failed to parse properdocs.yml. Using alphabetical order.");
            return null;
        }
    }

    private static List<NavEntry> ParseNavList(List<object> entries)
    {
        var result = new List<NavEntry>();
        foreach (var entry in entries)
        {
            if (entry is Dictionary<object, object> dict)
            {
                foreach (var kv in dict)
                {
                    var key = kv.Key.ToString()!;
                    if (kv.Value is string strValue)
                    {
                        // Leaf: "DisplayName: path/to/file.md" or external url
                        result.Add(new NavEntry { Title = key, Path = strValue });
                    }
                    else if (kv.Value is List<object> children)
                    {
                        // Branch: "GroupName:" with sub-items
                        result.Add(new NavEntry
                        {
                            Title = key,
                            Children = ParseNavList(children)
                        });
                    }
                }
            }
        }
        return result;
    }

    private static string? FindFirstDocument(List<NavEntry> entries)
    {
        foreach (var entry in entries)
        {
            if (!string.IsNullOrEmpty(entry.Path) && !IsExternalUrl(entry.Path))
                return entry.Path;
            if (entry.Children.Count > 0)
            {
                var found = FindFirstDocument(entry.Children);
                if (found != null) return found;
            }
        }
        return null;
    }

    private static bool IsExternalUrl(string path) =>
        path.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
        path.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
}

public sealed record DocumentRepositoryLinks(
    string? RepositoryWebUrl,
    string? EditUrl,
    string? HistoryUrl);

public class NavConfig
{
    public string DocsDir { get; set; } = ".";
    public List<NavEntry> NavItems { get; set; } = [];
    public string? HomePage { get; set; }
    public string? EditUri { get; set; }
    public string? RepoUrl { get; set; }

    /// <summary>
    /// Flattens the nav tree into a normalized relative filePath to display title map.
    /// </summary>
    public Dictionary<string, string> BuildTitleMap()
    {
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        WalkNavEntries(NavItems, map);
        return map;
    }

    private static void WalkNavEntries(List<NavEntry> entries, Dictionary<string, string> map)
    {
        foreach (var entry in entries)
        {
            if (!string.IsNullOrEmpty(entry.Path))
            {
                var normalizedPath = entry.Path.TrimStart('.', '/', '\\').Replace('\\', '/');
                map[normalizedPath] = entry.Title;
            }
            if (entry.Children.Count > 0)
            {
                WalkNavEntries(entry.Children, map);
            }
        }
    }

    /// <summary>
    /// Returns the normalized relative path of the configured home page when its source file
    /// exists on disk (meaning the root route "/" actively serves this document).
    /// </summary>
    public string? GetExistingHomePageRelativePath(string repoPath)
    {
        if (string.IsNullOrWhiteSpace(HomePage))
        {
            return null;
        }

        var fullPath = Path.Combine(repoPath, DocsDir, HomePage);
        return File.Exists(fullPath)
            ? SeoMetadataExtractor.NormalizeRelativePath(HomePage)
            : null;
    }

    public static string? NormalizeHttpRepositoryWebUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return null;
        }

        var redacted = SyncDocsRepoJob.RedactUrlCredentials(rawUrl.Trim()).TrimEnd('/');
        if (!Uri.TryCreate(redacted, UriKind.Absolute, out var uri) ||
            uri.Scheme is not ("http" or "https"))
        {
            return null;
        }

        var webUrl = redacted.EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? redacted[..^4].TrimEnd('/')
            : redacted;

        return Uri.TryCreate(webUrl, UriKind.Absolute, out var webUri) &&
               webUri.Scheme is "http" or "https"
            ? webUrl
            : null;
    }

    public static DocumentRepositoryLinks ResolveRepositoryLinks(
        string? configuredRepoUrl,
        NavConfig? navConfig,
        string? documentFilePath)
    {
        var repoWebUrl = NormalizeHttpRepositoryWebUrl(configuredRepoUrl)
            ?? NormalizeHttpRepositoryWebUrl(navConfig?.RepoUrl);
        if (string.IsNullOrWhiteSpace(repoWebUrl))
        {
            return new DocumentRepositoryLinks(null, null, null);
        }

        if (string.IsNullOrWhiteSpace(documentFilePath))
        {
            return new DocumentRepositoryLinks(repoWebUrl, null, null);
        }

        var escapedDocPath = SeoMetadataExtractor.GetEscapedRelativeUrlPath(documentFilePath);
        if (string.IsNullOrWhiteSpace(escapedDocPath))
        {
            return new DocumentRepositoryLinks(repoWebUrl, null, null);
        }

        if (navConfig?.EditUri != null)
        {
            // In MkDocs / ProperDocs, explicit empty edit_uri: "" disables per-page edit links.
            if (string.IsNullOrWhiteSpace(navConfig.EditUri))
            {
                return new DocumentRepositoryLinks(repoWebUrl, null, null);
            }

            var editUri = navConfig.EditUri.TrimStart('/');
            if (!editUri.EndsWith('/') && !editUri.EndsWith('?') && !editUri.EndsWith('='))
            {
                editUri += "/";
            }

            var editUrl = $"{repoWebUrl}/{editUri}{escapedDocPath}";
            var historyUri = editUri.StartsWith("edit/", StringComparison.OrdinalIgnoreCase)
                ? "commits/" + editUri[5..]
                : editUri;
            var historyUrl = $"{repoWebUrl}/{historyUri}{escapedDocPath}";
            return new DocumentRepositoryLinks(repoWebUrl, editUrl, historyUrl);
        }

        var docsDir = navConfig?.DocsDir ?? "Docs";
        var docsRootPrefix = string.IsNullOrWhiteSpace(docsDir) || docsDir == "."
            ? string.Empty
            : $"{docsDir.Trim('/')}/";

        return new DocumentRepositoryLinks(
            repoWebUrl,
            $"{repoWebUrl}/edit/main/{docsRootPrefix}{escapedDocPath}",
            $"{repoWebUrl}/commits/main/{docsRootPrefix}{escapedDocPath}");
    }
}

public class NavEntry
{
    public string Title { get; set; } = "";
    public string? Path { get; set; }
    public List<NavEntry> Children { get; set; } = [];
}

// Minimal DTOs for deserializing only the fields we need
public class MkDocsConfig
{
    [YamlMember(Alias = "docs_dir")]
    public string? DocsDir { get; set; }

    [YamlMember(Alias = "nav")]
    public List<object>? Nav { get; set; }

    [YamlMember(Alias = "edit_uri")]
    public string? EditUri { get; set; }

    [YamlMember(Alias = "repo_url")]
    public string? RepoUrl { get; set; }
}
