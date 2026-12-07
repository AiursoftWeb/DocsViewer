using System.Text.Json;
using Aiursoft.DocsViewer.Models.DocumentsViewModels;
using Aiursoft.DocsViewer.Services;
using Aiursoft.UiStack.Layout;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public class DocsStructuredDataBuilderTests
{
    [TestMethod]
    public void BuildTechArticleJsonLd_EmitsValidSchemaWithContributorsAndRedactsEmail()
    {
        var json = DocsStructuredDataBuilder.BuildTechArticleJsonLd(new TechArticleStructuredData
        {
            Headline = "Download AnduinOS",
            Description = "Step-by-step guide to downloading and verifying AnduinOS ISO images.",
            CanonicalUrl = "https://docs.anduinos.com/Install/Download-AnduinOS.html",
            BaseUrl = "https://docs.anduinos.com/",
            SiteName = "AnduinOS Docs",
            PublisherName = "Aiursoft",
            PublisherUrl = "https://www.aiursoft.com",
            ArticleSection = "Install",
            InLanguage = "en-US",
            DateModified = new DateTime(2026, 12, 5, 12, 30, 0, DateTimeKind.Utc),
            Contributors =
            [
                new ContributorViewModel
                {
                    Name = "Anduin Xue",
                    Email = "private@example.com",
                    GitHubProfileUrl = "https://github.com/Anduin2017",
                    CommitCount = 12
                }
            ]
        });

        Assert.DoesNotContain("private@example.com", json, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.AreEqual("https://schema.org", root.GetProperty("@context").GetString());
        Assert.AreEqual("TechArticle", root.GetProperty("@type").GetString());
        Assert.AreEqual("Download AnduinOS", root.GetProperty("headline").GetString());
        Assert.AreEqual("Step-by-step guide to downloading and verifying AnduinOS ISO images.", root.GetProperty("description").GetString());
        Assert.AreEqual("https://docs.anduinos.com/Install/Download-AnduinOS.html", root.GetProperty("url").GetString());
        Assert.AreEqual("WebPage", root.GetProperty("mainEntityOfPage").GetProperty("@type").GetString());
        Assert.AreEqual("https://docs.anduinos.com/Install/Download-AnduinOS.html", root.GetProperty("mainEntityOfPage").GetProperty("@id").GetString());
        Assert.AreEqual("en-US", root.GetProperty("inLanguage").GetString());
        Assert.AreEqual("Install", root.GetProperty("articleSection").GetString());
        Assert.AreEqual("2026-12-05T12:30:00Z", root.GetProperty("dateModified").GetString());
        Assert.AreEqual("AnduinOS Docs", root.GetProperty("isPartOf").GetProperty("name").GetString());
        Assert.AreEqual("https://docs.anduinos.com/", root.GetProperty("isPartOf").GetProperty("url").GetString());
        Assert.AreEqual("Aiursoft", root.GetProperty("publisher").GetProperty("name").GetString());
        Assert.AreEqual("https://www.aiursoft.com", root.GetProperty("publisher").GetProperty("url").GetString());

        var authors = root.GetProperty("author");
        Assert.AreEqual(1, authors.GetArrayLength());
        Assert.AreEqual("Person", authors[0].GetProperty("@type").GetString());
        Assert.AreEqual("Anduin Xue", authors[0].GetProperty("name").GetString());
        Assert.AreEqual("https://github.com/Anduin2017", authors[0].GetProperty("url").GetString());
    }

    [TestMethod]
    public void BuildTechArticleJsonLd_OmitsInvalidPublisherUrlAndEmptyAuthors()
    {
        var json = DocsStructuredDataBuilder.BuildTechArticleJsonLd(new TechArticleStructuredData
        {
            Headline = "Quick Start",
            CanonicalUrl = "https://docs.anduinos.com/QuickStart.html",
            BaseUrl = "https://docs.anduinos.com",
            SiteName = "AnduinOS Docs",
            PublisherName = "Aiursoft",
            PublisherUrl = "javascript:alert(1)",
            DateModified = DateTime.MinValue
        });

        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        Assert.IsFalse(root.TryGetProperty("author", out _));
        Assert.IsFalse(root.TryGetProperty("dateModified", out _));
        Assert.IsFalse(root.GetProperty("publisher").TryGetProperty("url", out _));
    }

    [TestMethod]
    public void BuildBreadcrumbListJsonLd_IncludesCategoryWhenPresentAndOmitsWhenBlank()
    {
        var withCategoryJson = DocsStructuredDataBuilder.BuildBreadcrumbListJsonLd(
            baseUrl: "https://docs.anduinos.com/",
            siteName: "AnduinOS Docs",
            category: "Install & Setup",
            categoryDisplayName: "Install & Setup",
            documentTitle: "Download AnduinOS",
            canonicalUrl: "https://docs.anduinos.com/Install/Download-AnduinOS.html");

        using (var doc = JsonDocument.Parse(withCategoryJson))
        {
            var items = doc.RootElement.GetProperty("itemListElement");
            Assert.AreEqual(3, items.GetArrayLength());
            Assert.AreEqual(1, items[0].GetProperty("position").GetInt32());
            Assert.AreEqual("AnduinOS Docs", items[0].GetProperty("name").GetString());
            Assert.AreEqual("https://docs.anduinos.com/", items[0].GetProperty("item").GetString());

            Assert.AreEqual(2, items[1].GetProperty("position").GetInt32());
            Assert.AreEqual("Install & Setup", items[1].GetProperty("name").GetString());
            Assert.AreEqual("https://docs.anduinos.com/Documents/Index?category=Install%20%26%20Setup", items[1].GetProperty("item").GetString());

            Assert.AreEqual(3, items[2].GetProperty("position").GetInt32());
            Assert.AreEqual("Download AnduinOS", items[2].GetProperty("name").GetString());
            Assert.AreEqual("https://docs.anduinos.com/Install/Download-AnduinOS.html", items[2].GetProperty("item").GetString());
        }

        var withoutCategoryJson = DocsStructuredDataBuilder.BuildBreadcrumbListJsonLd(
            baseUrl: "https://docs.anduinos.com",
            siteName: null,
            category: " ",
            categoryDisplayName: null,
            documentTitle: "Overview",
            canonicalUrl: "https://docs.anduinos.com/Overview.html");

        using (var doc = JsonDocument.Parse(withoutCategoryJson))
        {
            var items = doc.RootElement.GetProperty("itemListElement");
            Assert.AreEqual(2, items.GetArrayLength());
            Assert.AreEqual("Home", items[0].GetProperty("name").GetString());
            Assert.AreEqual(2, items[1].GetProperty("position").GetInt32());
            Assert.AreEqual("Overview", items[1].GetProperty("name").GetString());
        }
    }

    [TestMethod]
    public void BuildWebSiteJsonLd_EmitsSearchActionAndSanitizesScriptTagBreakout()
    {
        var json = DocsStructuredDataBuilder.BuildWebSiteJsonLd(
            baseUrl: "https://docs.anduinos.com",
            siteName: "AnduinOS </script><script>alert(1)</script> Docs",
            description: "Official AnduinOS documentation.",
            publisherName: "Aiursoft",
            publisherUrl: "https://www.aiursoft.com");

        var sanitized = UiStackSeoViewModel.SanitizeJsonLd(json);
        Assert.DoesNotContain("</script>", sanitized, StringComparison.OrdinalIgnoreCase);

        using var doc = JsonDocument.Parse(sanitized);
        var root = doc.RootElement;
        Assert.AreEqual("WebSite", root.GetProperty("@type").GetString());
        Assert.AreEqual(
            "https://docs.anduinos.com/Documents/Search?q={search_term_string}",
            root.GetProperty("potentialAction").GetProperty("target").GetString());
    }
}
