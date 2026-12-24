using Aiursoft.DocsViewer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.DocsViewer.AgentExam;

public sealed record LoadedDocumentCorpus(
    IReadOnlyList<ExamDocument> Documents,
    NavConfig? NavConfig = null,
    string? DocsRepositoryUrl = null);

public static class DocumentCorpusLoader
{
    public const int MaxDocuments = 2_000;
    public const int MaxDocumentCharacters = 200_000;
    public const int MaxTotalCharacters = 20_000_000;

    public static async Task<LoadedDocumentCorpus> LoadAsync(
        string directoryPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directoryPath);
        cancellationToken.ThrowIfCancellationRequested();

        var rootPath = Path.GetFullPath(directoryPath);
        if (!Directory.Exists(rootPath))
            throw new DirectoryNotFoundException($"Document corpus directory does not exist: {rootPath}");
        if (IsReparsePoint(rootPath))
            throw new InvalidOperationException("Document corpus directory cannot be a symbolic link.");

        NavConfig? navConfig = null;
        string baseDocPath;
        var properDocsPath = Path.Combine(rootPath, "properdocs.yml");
        if (File.Exists(properDocsPath) && !IsReparsePoint(properDocsPath))
        {
            navConfig = await new NavConfigParser(NullLogger<NavConfigParser>.Instance).ParseAsync(rootPath);
            var docsDir = navConfig?.DocsDir;
            if (!string.IsNullOrWhiteSpace(docsDir))
            {
                baseDocPath = ResolveContainedDirectory(rootPath, docsDir);
            }
            else
            {
                var defaultDocsDir = Path.Combine(rootPath, "Docs");
                baseDocPath = Directory.Exists(defaultDocsDir) && !IsReparsePoint(defaultDocsDir)
                    ? defaultDocsDir
                    : rootPath;
            }
        }
        else
        {
            baseDocPath = rootPath;
        }

        if (!Directory.Exists(baseDocPath))
            throw new DirectoryNotFoundException($"Resolved documentation directory does not exist: {baseDocPath}");
        if (IsReparsePoint(baseDocPath))
            throw new InvalidOperationException("Resolved documentation directory cannot be a symbolic link.");

        var titleMap = navConfig?.BuildTitleMap() ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var docsRepositoryUrl = NavConfig.NormalizeHttpRepositoryWebUrl(navConfig?.RepoUrl);
        var markdownFiles = EnumerateMarkdownFiles(baseDocPath, cancellationToken);

        var documents = new List<ExamDocument>();
        var seenPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        long totalCharacters = 0;

        foreach (var file in markdownFiles)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var relativePath = Path.GetRelativePath(baseDocPath, file).Replace('\\', '/');
            if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) ||
                relativePath.Split('/').Any(part => part is ".." or "." or ""))
                continue;

            var content = await File.ReadAllTextAsync(file, cancellationToken);
            if (string.IsNullOrWhiteSpace(content))
                continue;

            if (documents.Count >= MaxDocuments)
                throw new InvalidOperationException($"Document corpus exceeds the maximum limit of {MaxDocuments} documents.");
            if (content.Length > MaxDocumentCharacters)
                throw new InvalidOperationException($"Document '{relativePath}' exceeds the maximum limit of {MaxDocumentCharacters} characters.");
            totalCharacters += content.Length;
            if (totalCharacters > MaxTotalCharacters)
                throw new InvalidOperationException($"Document corpus exceeds the maximum total size of {MaxTotalCharacters} characters.");
            if (!seenPaths.Add(relativePath))
                throw new InvalidOperationException($"Duplicate document path in corpus: '{relativePath}'.");

            var parts = relativePath.Split('/');
            var category = parts.Length > 1 ? parts[0] : "root";
            var title = titleMap.GetValueOrDefault(relativePath, Path.GetFileNameWithoutExtension(file));
            if (string.IsNullOrWhiteSpace(title))
                title = Path.GetFileNameWithoutExtension(file);

            documents.Add(new ExamDocument
            {
                Title = title,
                Category = category,
                Path = relativePath,
                Content = content
            });
        }

        if (documents.Count == 0)
            throw new InvalidOperationException("No Markdown documents were found in the corpus directory.");

        documents.Sort((left, right) => StringComparer.Ordinal.Compare(left.Path, right.Path));
        return new LoadedDocumentCorpus(documents, navConfig, docsRepositoryUrl);
    }

    private static string ResolveContainedDirectory(string rootPath, string relativeDir)
    {
        if (Path.IsPathRooted(relativeDir))
            throw new InvalidOperationException("properdocs.yml docs_dir must be relative to the repository root.");
        var baseFull = Path.GetFullPath(rootPath);
        var resolved = Path.GetFullPath(Path.Combine(baseFull, relativeDir));
        var prefix = baseFull.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (!resolved.StartsWith(prefix, StringComparison.Ordinal) && resolved != baseFull)
            throw new InvalidOperationException("properdocs.yml docs_dir escapes the repository root.");

        var current = baseFull;
        foreach (var part in Path.GetRelativePath(baseFull, resolved).Split(Path.DirectorySeparatorChar))
        {
            if (part is "." or "") continue;
            current = Path.Combine(current, part);
            if ((Directory.Exists(current) || File.Exists(current)) && IsReparsePoint(current))
                throw new InvalidOperationException("properdocs.yml docs_dir cannot traverse symbolic links.");
        }
        return resolved;
    }

    private static List<string> EnumerateMarkdownFiles(string rootDirectory, CancellationToken cancellationToken)
    {
        var result = new List<string>();
        var pending = new Stack<string>();
        pending.Push(rootDirectory);

        while (pending.Count > 0)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var current = pending.Pop();

            foreach (var file in Directory.EnumerateFiles(current).OrderBy(path => path, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(file);
                if (name.StartsWith('.') || !name.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    continue;
                if (IsReparsePoint(file))
                    continue;
                result.Add(file);
            }

            foreach (var subDirectory in Directory.EnumerateDirectories(current).OrderByDescending(path => path, StringComparer.Ordinal))
            {
                var name = Path.GetFileName(subDirectory);
                if (name.StartsWith('.'))
                    continue;
                if (IsReparsePoint(subDirectory))
                    continue;
                pending.Push(subDirectory);
            }
        }

        return result;
    }

    private static bool IsReparsePoint(string path) =>
        File.GetAttributes(path).HasFlag(FileAttributes.ReparsePoint);
}
