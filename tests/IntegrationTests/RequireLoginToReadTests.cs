using System.Text;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.FileStorage;

namespace Aiursoft.DocsViewer.Tests.IntegrationTests;

[TestClass]
public class RequireLoginToReadTests : TestBase
{
    private const string SecretTitle = "Confidential Internal Runbook 9481";
    private const string SecretContent = "Top secret deployment procedure token 9481.";

    private async Task<(int docId, string docImagePath, string logoPath)> SeedConfidentialFixtureAsync()
    {
        int docId;
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            var doc = new Document
            {
                FilePath = "internal/secret-runbook.md",
                Category = "internal",
                Title = SecretTitle,
                Content = $"# {SecretTitle}\n\n{SecretContent}",
                SourceCulture = "en-US",
                FileLastModified = DateTime.UtcNow
            };
            db.Documents.Add(doc);
            await db.SaveChangesAsync();
            docId = doc.Id;
        }

        var storage = GetService<StorageService>();
        await using var imageStream = new MemoryStream(Encoding.UTF8.GetBytes("confidential-image-bytes"));
        var docImagePath = await storage.SaveFromStream("doc-images/secret-diagram.txt", imageStream, isVault: false);

        await using var logoStream = new MemoryStream(Encoding.UTF8.GetBytes("<svg xmlns=\"http://www.w3.org/2000/svg\"></svg>"));
        var logoPath = await storage.SaveFromStream("project-logo/brand.svg", logoStream, isVault: false);

        return (docId, docImagePath, logoPath);
    }

    [TestMethod]
    public async Task RequireLoginToRead_DefaultsToFalse_AllowsAnonymousReading()
    {
        var (_, docImagePath, _) = await SeedConfidentialFixtureAsync();

        using (var scope = Server!.Services.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            Assert.IsFalse(await settings.GetBoolSettingAsync(SettingsMap.RequireLoginToRead));
        }

        var homeResponse = await Http.GetAsync("/");
        homeResponse.EnsureSuccessStatusCode();
        var homeHtml = await homeResponse.Content.ReadAsStringAsync();
        Assert.Contains(SecretTitle, homeHtml);

        var detailResponse = await Http.GetAsync("/internal/secret-runbook.html");
        detailResponse.EnsureSuccessStatusCode();
        var detailHtml = await detailResponse.Content.ReadAsStringAsync();
        Assert.Contains(SecretContent, detailHtml);

        var imageResponse = await Http.GetAsync($"/download/{docImagePath}");
        imageResponse.EnsureSuccessStatusCode();
    }

    [TestMethod]
    public async Task RequireLoginToRead_WhenEnabled_BlocksAnonymousAndAllowsSignedInUsers()
    {
        var (docId, docImagePath, logoPath) = await SeedConfidentialFixtureAsync();

        using (var scope = Server!.Services.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.RequireLoginToRead, "True");
            await settings.UpdateSettingAsync(SettingsMap.EnableEmbeddingBasedSearch, "False");
        }

        var protectedUrls = new[]
        {
            "/",
            "/Documents/Index",
            "/Documents/LoadMore?page=2",
            "/Documents/Random",
            $"/Documents/DetailById/{docId}",
            "/internal/secret-runbook.html",
            "/internal/secret-runbook.md",
            $"/Documents/Similar/{docId}",
            "/Documents/Search?q=9481",
            $"/download/{docImagePath}",
            $"/download/project-logo/../{docImagePath}"
        };

        foreach (var url in protectedUrls)
        {
            var response = await Http.GetAsync(url);
            AssertRedirect(response, "/Account/Login", exact: false);
        }

        // Anonymous login page remains accessible and must not leak document titles or search form.
        var loginPage = await Http.GetAsync("/Account/Login");
        loginPage.EnsureSuccessStatusCode();
        var loginHtml = await loginPage.Content.ReadAsStringAsync();
        Assert.DoesNotContain(SecretTitle, loginHtml);
        Assert.DoesNotContain("/Documents/Search", loginHtml);

        // Public brand logo remains accessible so the login page renders its logo.
        var logoResponse = await Http.GetAsync($"/download/{logoPath}");
        logoResponse.EnsureSuccessStatusCode();

        // Regular signed-in user (non-admin) can read, search, download doc assets, and comment.
        await RegisterAndLoginAsync();

        var homeResponse = await Http.GetAsync("/");
        homeResponse.EnsureSuccessStatusCode();
        var homeHtml = await homeResponse.Content.ReadAsStringAsync();
        Assert.Contains(SecretTitle, homeHtml);
        Assert.Contains("/Documents/Search", homeHtml);

        var detailResponse = await Http.GetAsync("/internal/secret-runbook.html");
        detailResponse.EnsureSuccessStatusCode();
        var detailHtml = await detailResponse.Content.ReadAsStringAsync();
        Assert.Contains(SecretContent, detailHtml);

        var searchResponse = await Http.GetAsync("/Documents/Search?q=9481");
        searchResponse.EnsureSuccessStatusCode();
        var searchHtml = await searchResponse.Content.ReadAsStringAsync();
        Assert.Contains(SecretTitle, searchHtml);

        var assetResponse = await Http.GetAsync($"/download/{docImagePath}");
        assetResponse.EnsureSuccessStatusCode();
        Assert.IsTrue(
            assetResponse.Headers.CacheControl?.Private == true,
            "Protected document assets must be served with private Cache-Control when RequireLoginToRead is enabled.");
    }

    [TestMethod]
    public async Task DocsRepoAccessToken_IsSecret_AndEmbeddedUrlCredentialsAreRedactedFromHtml()
    {
        await SeedConfidentialFixtureAsync();
        const string secretToken = "glpat-super-secret-repo-token-12345";
        const string embeddedCred = "oauth2:leaked-url-token-98765";

        using (var scope = Server!.Services.CreateScope())
        {
            var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
            await settings.UpdateSettingAsync(SettingsMap.DocsRepoAccessToken, secretToken);
            await settings.UpdateSettingAsync(
                SettingsMap.DocsRepoUrl,
                $"https://{embeddedCred}@gitlab.aiursoft.com/aiursoft/WorkNote.git");
        }

        await LoginAsAdmin();

        var globalSettingsHtml = await Http.GetStringAsync("/GlobalSettings/Index");
        Assert.Contains(SettingsMap.DocsRepoAccessToken, globalSettingsHtml);
        Assert.DoesNotContain(secretToken, globalSettingsHtml);

        var detailHtml = await Http.GetStringAsync("/internal/secret-runbook.html");
        Assert.DoesNotContain(embeddedCred, detailHtml);
        Assert.DoesNotContain(secretToken, detailHtml);
        Assert.Contains("https://gitlab.aiursoft.com/aiursoft/WorkNote/", detailHtml);
    }
}

[TestClass]
public class RequireLoginToReadConfigOverrideTests : TestBase
{
    protected override string[] ServerArguments => ["GlobalSettings:RequireLoginToRead=true"];

    [TestMethod]
    public async Task ConfigOverride_EnforcesLoginFromStartup()
    {
        var response = await Http.GetAsync("/");
        AssertRedirect(response, "/Account/Login", exact: false);

        using var scope = Server!.Services.CreateScope();
        var settings = scope.ServiceProvider.GetRequiredService<GlobalSettingsService>();
        Assert.IsTrue(await settings.GetBoolSettingAsync(SettingsMap.RequireLoginToRead));
        Assert.IsTrue(settings.IsOverriddenByConfig(SettingsMap.RequireLoginToRead));
    }
}
