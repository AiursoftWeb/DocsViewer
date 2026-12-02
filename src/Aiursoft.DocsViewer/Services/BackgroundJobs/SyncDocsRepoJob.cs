using Aiursoft.CSTools.Tools;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Services.FileStorage;
using Aiursoft.GitRunner;
using Aiursoft.GitRunner.Models;

namespace Aiursoft.DocsViewer.Services.BackgroundJobs;

public class SyncDocsRepoJob(
    GlobalSettingsService settingsService,
    WorkspaceManager workspaceManager,
    StorageRootPathProvider storageRootPathProvider,
    ILogger<SyncDocsRepoJob> logger) : IBackgroundJob
{
    public string Name => "Sync Docs Repo Job";

    public string Description => "Syncs the docs repository periodically.";

    public async Task ExecuteAsync()
    {
        var url = await settingsService.GetSettingValueAsync(SettingsMap.DocsRepoUrl);
        var backupUrl = await settingsService.GetSettingValueAsync(SettingsMap.DocsRepoBackupUrl);
        var accessToken = await settingsService.GetSettingValueAsync(SettingsMap.DocsRepoAccessToken);
        var effectiveToken = string.IsNullOrWhiteSpace(accessToken) ? null : accessToken;

        if (string.IsNullOrWhiteSpace(url))
        {
            return;
        }

        var safeUrl = RedactUrlCredentials(url);
        var path = Path.Combine(storageRootPathProvider.GetStorageRootPath(), "repo");

        Directory.CreateDirectory(path);

        try
        {
            logger.LogInformation("SyncDocsRepoJob: cloning from primary URL '{RepoUrl}'.", safeUrl);
            await workspaceManager.ResetRepo(
                path,
                branch: null,
                endPoint: url,
                cloneMode: CloneMode.Full,
                personalAccessToken: effectiveToken);
            logger.LogInformation("SyncDocsRepoJob: repo is up to date.");
        }
        catch (TimeoutException)
        {
            if (string.IsNullOrWhiteSpace(backupUrl) || backupUrl == url)
                throw;

            var safeBackupUrl = RedactUrlCredentials(backupUrl);
            logger.LogWarning("SyncDocsRepoJob: primary URL '{RepoUrl}' timed out. Cleaning up and falling back to backup URL '{BackupUrl}'.", safeUrl, safeBackupUrl);
            FolderDeleter.DeleteByForce(path, keepFolder: true);
            Directory.CreateDirectory(path);
            await workspaceManager.ResetRepo(
                path,
                branch: null,
                endPoint: backupUrl,
                cloneMode: CloneMode.Full,
                personalAccessToken: effectiveToken);
            logger.LogInformation("SyncDocsRepoJob: repo is up to date (via backup URL).");
        }
        catch (Exception)
        {
            logger.LogError("SyncDocsRepoJob: failed to sync repo. Cleaning up local directory to avoid partial state.");
            FolderDeleter.DeleteByForce(path, keepFolder: true);
            throw;
        }
    }

    public static string RedactUrlCredentials(string url)
    {
        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals(Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) &&
            !string.IsNullOrEmpty(uri.UserInfo))
        {
            var builder = new UriBuilder(uri)
            {
                UserName = string.Empty,
                Password = string.Empty
            };
            return builder.Uri.AbsoluteUri;
        }

        return url;
    }
}
