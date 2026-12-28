using System.Text.RegularExpressions;
using Aiursoft.DocsViewer.Entities;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Playwright;
using SkiaSharp;
using static Microsoft.Playwright.Assertions;

namespace Aiursoft.DocsViewer.Tests.BrowserTests;

[TestClass]
public class SmokeTests : BrowserTestBase
{
    [TestMethod]
    public async Task DocumentPageRendersLucideAdmonitionsClearSidebarChevronAndDarkTables()
    {
        using (var scope = Server!.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<DocsViewerDbContext>();
            db.Documents.Add(new Document
            {
                FilePath = "Skills/File System Management/Mounting-Remote-Folder.md",
                Title = "Mounting Remote Folder",
                Category = "Skills",
                SourceCulture = "en-US",
                FileLastModified = DateTime.UtcNow,
                Content = """
                          # Mounting Remote Folder

                          !!! tip "Need a quick answer while reading?"
                              Use Docs Assistant in the corner.

                          !!! warning "Heads up"
                              Verify mount permissions first.

                          | Branch | Support Window |
                          | --- | --- |
                          | 2.0 LTS | 5 years |
                          | 2.1 Standard | 9 months |
                          """
            });
            await db.SaveChangesAsync();

            var cache = scope.ServiceProvider.GetRequiredService<IMemoryCache>();
            cache.Remove("document_tree");
        }

        await Page.SetViewportSizeAsync(1440, 900);
        await NavigateAsync("/Skills/File%20System%20Management/Mounting-Remote-Folder.html");

        // 1. Lucide replaced admonition <i> tags with real inline <svg> icons (no emoji tofu).
        var tipSvg = Page.Locator(".admonition .admonition-title svg.lucide-lightbulb");
        var warningSvg = Page.Locator(".admonition .admonition-title svg.lucide-triangle-alert");
        await Expect(tipSvg).ToBeVisibleAsync();
        await Expect(warningSvg).ToBeVisibleAsync();

        var tipBox = await tipSvg.BoundingBoxAsync();
        Assert.IsNotNull(tipBox);
        Assert.IsGreaterThan(0, tipBox.Width);
        Assert.IsGreaterThan(0, tipBox.Height);

        // 2. Sidebar collapsible label "File System Management" has clear space before the ::before chevron.
        var folderLink = Page.Locator("#sidebar a.sidebar-link[data-bs-toggle='collapse']", new() { HasTextString = "File System Management" });
        await Expect(folderLink).ToBeVisibleAsync();

        var chevronClearancePx = await folderLink.EvaluateAsync<double>("""
            link => {
                const linkRect = link.getBoundingClientRect();
                const span = link.querySelector('span');
                const range = document.createRange();
                range.selectNodeContents(span);
                const textRect = range.getBoundingClientRect();
                const spanRect = span.getBoundingClientRect();
                const effectiveRight = Math.max(textRect.right, spanRect.right);
                const before = getComputedStyle(link, '::before');
                const rightOffset = parseFloat(before.right) || 0;
                const chevronLeft = linkRect.right - rightOffset - 6;
                return chevronLeft - effectiveRight;
            }
            """);
        Assert.IsGreaterThan(8.0, chevronClearancePx, $"Expected > 8px clearance between sidebar label and chevron, got {chevronClearancePx:F1}px.");

        // 3. Dark mode markdown tables use dark surfaces instead of light #f6f8fa.
        await Page.EvaluateAsync("() => document.documentElement.setAttribute('data-bs-theme', 'dark')");
        var tableColors = await Page.EvaluateAsync<string[]>("""
            () => {
                const th = document.querySelector('.markdown-content table th');
                const evenRow = document.querySelector('.markdown-content table tr:nth-child(even)');
                return [getComputedStyle(th).backgroundColor, getComputedStyle(evenRow).backgroundColor];
            }
            """);
        Assert.AreEqual("rgb(22, 27, 34)", tableColors[0], $"Expected dark header background in dark mode, got {tableColors[0]}.");
        Assert.AreNotEqual("rgb(246, 248, 250)", tableColors[1], "Even table rows must not stay light #f6f8fa in dark mode.");
    }

    [TestMethod]
    public async Task LoginPageRendersWithLocalAssets()
    {
        const string assetRoot = "/node_modules/@aiursoft/uistack/dist/";
        var css = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == assetRoot + "css/app.css");
        var js = Page.WaitForResponseAsync(response => new Uri(response.Url).AbsolutePath == assetRoot + "js/app.js");
        await NavigateAsync("/Account/Login");
        await Expect(Page.Locator("#EmailOrUserName")).ToBeVisibleAsync();
        await Expect(Page.Locator("#Password")).ToBeVisibleAsync();
        foreach (var response in await Task.WhenAll(css, js))
        {
            Assert.IsTrue(response.Ok, $"{response.Url}: HTTP {response.Status}");
        }
    }

    [TestMethod]
    public async Task LocalLoginGrantsAccessToProtectedPage()
    {
        await SignInThroughBrowserAsync();
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator("h1.h3")).ToBeVisibleAsync();
    }

    [TestMethod]
    public async Task AvatarCanBeUploadedAndReplacedThroughTheBrowser()
    {
        await SignInThroughBrowserAsync();
        var changeAvatar = Page.Locator("a[href='/Manage/ChangeAvatar']");
        await changeAvatar.ClickAsync();
        await UploadAndSaveAvatarAsync("first-avatar.png", SKColors.Blue);
        await changeAvatar.ClickAsync();
        await ExpectCurrentAvatarAsync("first-avatar.png");

        await UploadAndSaveAvatarAsync("replacement-avatar.png", SKColors.Red);
        await changeAvatar.ClickAsync();
        await ExpectCurrentAvatarAsync("replacement-avatar.png");
    }

    private async Task SignInThroughBrowserAsync()
    {
        await NavigateAsync("/Manage/Index");
        await Expect(Page).ToHaveURLAsync(new Regex("/Account/Login\\?", RegexOptions.IgnoreCase));

        var form = Page.Locator("form").Filter(new() { Has = Page.Locator("#EmailOrUserName") });
        await form.Locator("#EmailOrUserName").FillAsync("admin@default.com");
        await form.Locator("#Password").FillAsync("Admin@123456!");
        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage/Index(?:\\?.*)?$", RegexOptions.IgnoreCase));
    }

    private async Task UploadAndSaveAvatarAsync(string name, SKColor color)
    {
        using var bitmap = new SKBitmap(32, 32);
        bitmap.Erase(color);
        using var image = SKImage.FromBitmap(bitmap);
        using var png = image.Encode(SKEncodedImageFormat.Png, 100);
        var avatarPath = $"avatar/{name}";
        var form = Page.Locator("form[action='/Manage/ChangeAvatar']");
        var uploader = form.Locator(".dropify-wrapper");
        await Expect(uploader).ToBeVisibleAsync();

        var upload = await Page.RunAndWaitForResponseAsync(
            () => uploader.Locator("input[type=file]").SetInputFilesAsync(new FilePayload
            {
                Name = name,
                MimeType = "image/png",
                Buffer = png.ToArray()
            }),
            response => response.Request.Method == "POST" && new Uri(response.Url).AbsolutePath == "/upload/avatar");
        Assert.IsTrue(upload.Ok, $"Avatar upload returned HTTP {upload.Status}.");
        await Expect(uploader.Locator(".dropify-render img[src^='data:image/png']")).ToBeVisibleAsync();
        await Expect(form.Locator("input[name=AvatarUrl]")).ToHaveValueAsync(avatarPath);

        await form.Locator("button[type=submit]").ClickAsync();
        await Expect(Page).ToHaveURLAsync(new Regex("/Manage(?:/Index)?\\?Message=ChangeAvatarSuccess$", RegexOptions.IgnoreCase));
        await Expect(Page.Locator(".alert-success[role=alert]")).ToBeVisibleAsync();
    }

    private async Task ExpectCurrentAvatarAsync(string name)
    {
        var avatar = Page.Locator($"img.rounded-circle[src$='/download/avatar/{name}?w=256&square=true']");
        await Expect(avatar).ToBeVisibleAsync();
        await Expect(avatar).ToHaveJSPropertyAsync("complete", true);
        Assert.IsTrue(await avatar.EvaluateAsync<int>("img => img.naturalWidth") > 0,
            $"The saved avatar {name} did not load as an image.");
    }

    private async Task NavigateAsync(string path)
    {
        var response = await Page.GotoAsync(path);
        Assert.IsNotNull(response);
        Assert.IsTrue(response.Ok, $"{path}: HTTP {response.Status}");
    }
}
