using Aiursoft.DocsViewer.Services;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public class SeoMetadataExtractorTests
{
    [TestMethod]
    public void ExtractDescriptionFromHtml_StripsHeadingCodeAndHtmlTags()
    {
        const string html = """
                            <h1>Download AnduinOS</h1>
                            <pre><code>sha256sum AnduinOS.iso</code></pre>
                            <p>Learn how to <strong>download</strong> &amp; verify AnduinOS 2.0 LTS safely on x86_64 and ARM64 devices.</p>
                            """;

        var description = SeoMetadataExtractor.ExtractDescriptionFromHtml(html);

        Assert.AreEqual("Learn how to download & verify AnduinOS 2.0 LTS safely on x86_64 and ARM64 devices.", description);
    }

    [TestMethod]
    public void ExtractDescriptionFromHtml_TruncatesAtWordBoundary()
    {
        var html = "<p>" + string.Join(' ', Enumerable.Repeat("AnduinOS", 40)) + "</p>";

        var description = SeoMetadataExtractor.ExtractDescriptionFromHtml(html);

        Assert.IsLessThanOrEqualTo(160, description.Length);
        Assert.IsTrue(description.EndsWith('…'));
        Assert.DoesNotContain("AnduinO…", description, StringComparison.Ordinal);
    }

    [TestMethod]
    public void ExtractDescriptionFromHtml_FallsBackWhenOnlyHeadingExists()
    {
        const string html = "<h1>Quick Reference</h1>";

        var description = SeoMetadataExtractor.ExtractDescriptionFromHtml(html);

        Assert.AreEqual("Quick Reference", description);
    }

    [TestMethod]
    public void GetCanonicalHtmlRelativePath_PreservesCasingAndNormalizesExtension()
    {
        Assert.AreEqual("Install/Download-AnduinOS.html",
            SeoMetadataExtractor.GetCanonicalHtmlRelativePath(@"Install\Download-AnduinOS.md"));
        Assert.AreEqual("Skills/Introduction.html",
            SeoMetadataExtractor.GetCanonicalHtmlRelativePath("/Skills/Introduction.MD"));
    }

    [TestMethod]
    public void FitToSeoLimit_PrefersCompleteSentenceOverEllipsisTruncation()
    {
        const string input =
            "Configure Samba file sharing on Linux with SMB permissions, firewall rules, and user accounts. " +
            "Additional troubleshooting notes cover Windows discovery, domain policies, and client mount options in detail.";

        var result = SeoMetadataExtractor.FitToSeoLimit(input);

        Assert.AreEqual(
            "Configure Samba file sharing on Linux with SMB permissions, firewall rules, and user accounts.",
            result);
        Assert.IsFalse(result.EndsWith('…'));
    }

    [TestMethod]
    public void FitToSeoLimit_DoesNotSplitOnVersionNumbersOrDottedAbbreviations()
    {
        const string input =
            "Upgrade from version 2.0 to 2.1 safely (e.g. via apt) while preserving home directories and system packages. " +
            "This second sentence pushes the total length far past one hundred sixty characters to verify clean sentence splitting.";

        var result = SeoMetadataExtractor.FitToSeoLimit(input);

        Assert.AreEqual(
            "Upgrade from version 2.0 to 2.1 safely (e.g. via apt) while preserving home directories and system packages.",
            result);
    }

    [TestMethod]
    public void FitToSeoLimit_TrimsAtCjkSentenceBoundary()
    {
        var sentence1 = new string('中', 60) + "。";
        var sentence2 = new string('文', 120) + "。";

        var result = SeoMetadataExtractor.FitToSeoLimit(sentence1 + sentence2);

        Assert.AreEqual(sentence1, result);
        Assert.IsFalse(result.EndsWith('…'));
    }

    [TestMethod]
    public void FitToSeoLimit_FallsBackToWordBoundaryWhenNoSentenceBoundaryFits()
    {
        var longSingleSentence = string.Join(' ', Enumerable.Repeat("configuration", 20)) + ".";

        var result = SeoMetadataExtractor.FitToSeoLimit(longSingleSentence);

        Assert.IsLessThanOrEqualTo(160, result.Length);
        Assert.IsTrue(result.EndsWith('…'));
    }

    [TestMethod]
    public void ExtractFirstImageUrlFromHtml_SkipsSvgAndDataUriAndResolvesRelativeRasterImage()
    {
        const string html = """
                            <p><img src="data:image/png;base64,AAAA" alt="inline" /></p>
                            <p><img src="/download/doc-images/logo.svg?v=1" alt="vector" /></p>
                            <p><img class="img-fluid" src="/download/doc-images/screenshot.png" alt="screenshot" /></p>
                            """;

        var image = SeoMetadataExtractor.ExtractFirstImageUrlFromHtml(html, "https://docs.anduinos.com");

        Assert.AreEqual("https://docs.anduinos.com/download/doc-images/screenshot.png", image);
    }

    [TestMethod]
    public void BuildSocialMeta_UsesLargeImageForDocScreenshotAndSummaryForLogoFallback()
    {
        var withScreenshot = SeoMetadataExtractor.BuildSocialMeta(
            type: "article",
            title: "Install Guide",
            description: "Guide description",
            url: "https://docs.anduinos.com/Install/Guide.html",
            siteName: "AnduinOS Docs",
            renderedHtml: "<p><img src=\"/download/doc-images/step1.png\" /></p>",
            configuredLogoUrl: "/download/project-logo/logo.png",
            baseUrl: "https://docs.anduinos.com");

        Assert.AreEqual("summary_large_image", withScreenshot.TwitterCard);
        Assert.AreEqual("https://docs.anduinos.com/download/doc-images/step1.png", withScreenshot.ImageUrl);

        var svgLogoFallback = SeoMetadataExtractor.BuildSocialMeta(
            type: "website",
            title: "AnduinOS Docs",
            description: "Docs home",
            url: "https://docs.anduinos.com/",
            siteName: "AnduinOS Docs",
            renderedHtml: "<p>Text only</p>",
            configuredLogoUrl: "/logo.svg",
            baseUrl: "https://docs.anduinos.com");

        Assert.AreEqual("summary", svgLogoFallback.TwitterCard);
        Assert.AreEqual("https://docs.anduinos.com/apple-touch-icon.png", svgLogoFallback.ImageUrl);
    }

    [TestMethod]
    public void BuildSocialMeta_UsesDefaultSocialImageWithLargeCardWhenDocumentHasNoRasterImage()
    {
        var textOnlyWithDefault = SeoMetadataExtractor.BuildSocialMeta(
            type: "article",
            title: "Release Notes",
            description: "Release notes summary",
            url: "https://docs.anduinos.com/Release-Notes/2.0.8.html",
            siteName: "AnduinOS Docs",
            renderedHtml: "<p><img src=\"/download/doc-images/logo.svg\" />Text only</p>",
            configuredLogoUrl: "/logo.svg",
            baseUrl: "https://docs.anduinos.com",
            defaultSocialImageUrl: "/download/social-image/og-docs.png");

        Assert.AreEqual("summary_large_image", textOnlyWithDefault.TwitterCard);
        Assert.AreEqual("https://docs.anduinos.com/download/social-image/og-docs.png", textOnlyWithDefault.ImageUrl);

        var withDocScreenshot = SeoMetadataExtractor.BuildSocialMeta(
            type: "article",
            title: "Install Guide",
            description: "Guide description",
            url: "https://docs.anduinos.com/Install/Guide.html",
            siteName: "AnduinOS Docs",
            renderedHtml: "<p><img src=\"/download/doc-images/step1.png\" /></p>",
            configuredLogoUrl: "/logo.svg",
            baseUrl: "https://docs.anduinos.com",
            defaultSocialImageUrl: "https://www.anduinos.com/images/og/og-home.png");

        Assert.AreEqual("summary_large_image", withDocScreenshot.TwitterCard);
        Assert.AreEqual("https://docs.anduinos.com/download/doc-images/step1.png", withDocScreenshot.ImageUrl);

        var svgDefaultIgnored = SeoMetadataExtractor.BuildSocialMeta(
            type: "website",
            title: "AnduinOS Docs",
            description: "Docs home",
            url: "https://docs.anduinos.com/",
            siteName: "AnduinOS Docs",
            renderedHtml: "<p>Text only</p>",
            configuredLogoUrl: "/logo.svg",
            baseUrl: "https://docs.anduinos.com",
            defaultSocialImageUrl: "/download/social-image/vector.svg");

        Assert.AreEqual("summary", svgDefaultIgnored.TwitterCard);
        Assert.AreEqual("https://docs.anduinos.com/apple-touch-icon.png", svgDefaultIgnored.ImageUrl);
    }

    [TestMethod]
    public void ResolveConfiguredImageUrl_SupportsSafeExternalUrlsAndStorageRelativePaths()
    {
        Assert.IsNull(SeoMetadataExtractor.ResolveConfiguredImageUrl("   ", _ => "/download/unused"));
        Assert.AreEqual(
            "https://www.anduinos.com/images/og/og-home.png",
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                " https://www.anduinos.com/images/og/og-home.png ",
                _ => throw new AssertFailedException("Should not invoke storage resolver for https URL.")));
        Assert.AreEqual(
            "/images/og-home.png",
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                "/images/og-home.png",
                _ => throw new AssertFailedException("Should not invoke storage resolver for rooted URL.")));
        Assert.AreEqual(
            "https://docs.anduinos.com/download/social-image/card.png",
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                "social-image/card.png",
                path => $"https://docs.anduinos.com/download/{path}"));
        Assert.IsNull(
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                "//evil.example/card.png",
                _ => throw new AssertFailedException("Should reject protocol-relative URLs without invoking storage resolver.")));
        Assert.IsNull(
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                "javascript:alert(1)",
                _ => throw new AssertFailedException("Should reject non-http schemes without invoking storage resolver.")));
        Assert.IsNull(
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                "data:image/png;base64,AAAA",
                _ => throw new AssertFailedException("Should reject data URIs without invoking storage resolver.")));
        Assert.IsNull(
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                "ftp://evil.example/card.png",
                _ => throw new AssertFailedException("Should reject ftp URLs without invoking storage resolver.")));
        Assert.IsNull(
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                "https://evil.example/logo.svg",
                _ => throw new AssertFailedException("Should reject SVG URLs without invoking storage resolver.")));
        Assert.IsNull(
            SeoMetadataExtractor.ResolveConfiguredImageUrl(
                "social-image/logo.svg",
                _ => throw new AssertFailedException("Should reject SVG storage paths without invoking storage resolver.")));
    }
}
