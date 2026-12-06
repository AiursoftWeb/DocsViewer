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
}
