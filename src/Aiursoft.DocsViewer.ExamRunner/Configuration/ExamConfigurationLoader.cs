using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Aiursoft.DocsViewer.ExamRunner.Configuration;

public static partial class ExamConfigurationLoader
{
    private static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web)
    {
        PropertyNameCaseInsensitive = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow
    };

    [GeneratedRegex("^[a-z0-9]+(?:-[a-z0-9]+)*$", RegexOptions.CultureInvariant)]
    private static partial Regex CandidateIdPattern();

    public static async Task<LoadedExamConfiguration> LoadAsync(
        string path,
        CancellationToken token = default,
        string? corpusDirectoryOverride = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        var configurationPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(configurationPath)!;
        var json = await File.ReadAllTextAsync(configurationPath, token);
        var configuration = JsonSerializer.Deserialize<ExamConfiguration>(json, Options) ??
            throw new InvalidOperationException("Exam configuration is empty.");
        if (configuration.SchemaVersion != "1.0" || configuration.Scenarios is not { Length: > 0 } ||
            configuration.Candidates is not { Length: > 0 } || !double.IsFinite(configuration.FailBelow) ||
            configuration.FailBelow is < 0 or > 100)
            throw new InvalidOperationException("Invalid exam configuration.");
        if (!string.IsNullOrWhiteSpace(configuration.CorpusDirectory) &&
            !string.IsNullOrWhiteSpace(configuration.CorpusDirectoryEnvironmentVariable))
            throw new InvalidOperationException("Configure either corpusDirectory or corpusDirectoryEnvironmentVariable, not both.");

        var paths = configuration.Scenarios.Select(value => ResolvePath(directory, value)).Distinct(StringComparer.Ordinal)
            .Order(StringComparer.Ordinal).ToArray();
        foreach (var scenarioPath in paths)
            if (!File.Exists(scenarioPath) && !Directory.Exists(scenarioPath))
                throw new InvalidOperationException("Configured scenario path does not exist.");
        var output = ResolvePath(directory, configuration.OutputDirectory);
        if (paths.Any(scenarioPath => PathsOverlap(scenarioPath, output)))
            throw new InvalidOperationException("Report output must be separate from scenario paths.");

        string? corpusDirectory = null;
        if (!string.IsNullOrWhiteSpace(corpusDirectoryOverride))
        {
            corpusDirectory = ResolveCorpusDirectory(Environment.CurrentDirectory, corpusDirectoryOverride);
        }
        else if (!string.IsNullOrWhiteSpace(configuration.CorpusDirectoryEnvironmentVariable))
        {
            var rawCorpus = Environment.GetEnvironmentVariable(configuration.CorpusDirectoryEnvironmentVariable);
            if (string.IsNullOrWhiteSpace(rawCorpus))
                throw new InvalidOperationException("Exam corpus directory environment variable is missing.");
            corpusDirectory = ResolveCorpusDirectory(directory, rawCorpus);
        }
        else if (!string.IsNullOrWhiteSpace(configuration.CorpusDirectory))
        {
            corpusDirectory = ResolveCorpusDirectory(directory, configuration.CorpusDirectory);
        }

        if (corpusDirectory is not null && PathsOverlap(corpusDirectory, output))
            throw new InvalidOperationException("Report output must be separate from the corpus directory.");

        LoadedEmbeddingConfiguration? embedding = null;
        if (configuration.Embedding is { } embeddingConfig)
        {
            if (string.IsNullOrWhiteSpace(embeddingConfig.Model) ||
                embeddingConfig.MaxConcurrency is < 1 or > 16 ||
                !Uri.TryCreate(embeddingConfig.Endpoint, UriKind.Absolute, out var embeddingUri) ||
                !IsAllowedEmbeddingUri(embeddingUri) ||
                !string.IsNullOrEmpty(embeddingUri.UserInfo) ||
                embeddingUri.Fragment.Length > 0)
                throw new InvalidOperationException("Invalid exam embedding configuration.");

            var embeddingCredential = ResolveAuthentication(embeddingConfig.Authentication, "embedding");
            if (embeddingCredential is not null && embeddingUri.Scheme != Uri.UriSchemeHttps && !embeddingUri.IsLoopback)
                throw new InvalidOperationException("Bearer authentication for non-loopback embedding endpoints requires HTTPS.");

            var cachePath = ResolvePath(directory, embeddingConfig.CachePath);
            if (paths.Any(scenarioPath => PathsOverlap(scenarioPath, cachePath)))
                throw new InvalidOperationException("Embedding cache path must be separate from scenario paths.");
            if (corpusDirectory is not null && PathsOverlap(corpusDirectory, cachePath))
                throw new InvalidOperationException("Embedding cache path must be separate from the corpus directory.");

            embedding = new LoadedEmbeddingConfiguration(embeddingConfig, embeddingCredential, cachePath);
        }

        var candidates = new List<LoadedCandidate>();
        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var candidate in configuration.Candidates)
        {
            if (string.IsNullOrWhiteSpace(candidate.Id) || !CandidateIdPattern().IsMatch(candidate.Id) ||
                !ids.Add(candidate.Id) || string.IsNullOrWhiteSpace(candidate.Model) || candidate.Repetitions is < 1 or > 20 ||
                !Uri.TryCreate(candidate.Endpoint, UriKind.Absolute, out var endpoint) || endpoint.Scheme != Uri.UriSchemeHttps ||
                !string.IsNullOrEmpty(endpoint.UserInfo) || endpoint.Fragment.Length > 0)
                throw new InvalidOperationException("Invalid exam candidate configuration.");
            var credential = ResolveAuthentication(candidate.Authentication, "candidate");
            candidates.Add(new LoadedCandidate(candidate, credential));
        }
        return new LoadedExamConfiguration(configuration, paths, output, candidates, corpusDirectory, embedding);
    }

    private static bool IsAllowedEmbeddingUri(Uri uri) =>
        uri.Scheme == Uri.UriSchemeHttps ||
        (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);

    private static string? ResolveAuthentication(CandidateAuthentication authentication, string targetName)
    {
        switch (authentication.Mode)
        {
            case "none" when authentication.EnvironmentVariable is null:
                return null;
            case "bearer" when !string.IsNullOrWhiteSpace(authentication.EnvironmentVariable):
                var credential = Environment.GetEnvironmentVariable(authentication.EnvironmentVariable);
                if (string.IsNullOrWhiteSpace(credential))
                    throw new InvalidOperationException($"Exam {targetName} credential environment variable is missing.");
                return credential;
            default:
                throw new InvalidOperationException("Unsupported exam authentication configuration.");
        }
    }

    public static string ResolveCorpusDirectory(string baseDirectory, string value)
    {
        if (string.IsNullOrWhiteSpace(value))
            throw new InvalidOperationException("Exam corpus directory cannot be empty.");
        var resolved = Path.IsPathRooted(value)
            ? Path.GetFullPath(value)
            : Path.GetFullPath(Path.Combine(Path.GetFullPath(baseDirectory), value));
        if (!Directory.Exists(resolved))
            throw new InvalidOperationException("Configured corpus directory does not exist.");
        if (File.GetAttributes(resolved).HasFlag(FileAttributes.ReparsePoint))
            throw new InvalidOperationException("Exam corpus directory cannot be a symbolic link.");
        return resolved;
    }

    private static bool PathsOverlap(string first, string second)
    {
        var left = first.TrimEnd(Path.DirectorySeparatorChar);
        var right = second.TrimEnd(Path.DirectorySeparatorChar);
        return string.Equals(left, right, StringComparison.Ordinal) ||
            left.StartsWith(right + Path.DirectorySeparatorChar, StringComparison.Ordinal) ||
            right.StartsWith(left + Path.DirectorySeparatorChar, StringComparison.Ordinal);
    }

    public static string ResolvePath(string root, string relative)
    {
        if (string.IsNullOrWhiteSpace(relative) || Path.IsPathRooted(relative))
            throw new InvalidOperationException("Exam paths must be relative to the configuration directory.");
        var basePath = Path.GetFullPath(root);
        var result = Path.GetFullPath(Path.Combine(basePath, relative));
        if (!result.StartsWith(basePath.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                StringComparison.Ordinal) && result != basePath)
            throw new InvalidOperationException("Exam path escapes configuration directory.");
        var current = basePath;
        foreach (var part in Path.GetRelativePath(basePath, result).Split(Path.DirectorySeparatorChar))
        {
            if (part == ".") continue;
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) && File.GetAttributes(current).HasFlag(FileAttributes.ReparsePoint))
                throw new InvalidOperationException("Exam paths cannot traverse symbolic links.");
        }
        return result;
    }
}
