using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.BackgroundJobs;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public class LocalizeDocumentsJobTests
{
    private sealed class FakeTranslationService(Func<string, string, Task<string>>? handler = null) : IDocumentTranslationService
    {
        public List<(string Text, string Culture)> Calls { get; } = [];

        public Task<string> TranslateAsync(string text, string targetLanguage)
        {
            Calls.Add((text, targetLanguage));
            if (handler != null)
            {
                return handler(text, targetLanguage);
            }

            return Task.FromResult($"[{targetLanguage}] {text}");
        }
    }

    private sealed class SqliteTestContext(DbContextOptions<SqliteTestContext> options)
        : DocsViewerDbContext(options)
    {
    }

    private SqliteConnection _connection = null!;
    private DbContextOptions<SqliteTestContext> _dbOptions = null!;
    private IMemoryCache _cache = null!;

    [TestInitialize]
    public void Initialize()
    {
        _connection = new SqliteConnection("DataSource=:memory:");
        _connection.Open();

        _dbOptions = new DbContextOptionsBuilder<SqliteTestContext>()
            .UseSqlite(_connection)
            .Options;

        _cache = new MemoryCache(new MemoryCacheOptions());

        using var db = new SqliteTestContext(_dbOptions);
        db.Database.EnsureCreated();
    }

    [TestCleanup]
    public void Cleanup()
    {
        _connection.Close();
        _connection.Dispose();
    }

    private async Task<(LocalizeDocumentsJob Job, FakeTranslationService Translator)> CreateJobWithTranslatorAsync(
        string languages = "en-US",
        string openAiInstance = "http://localhost:11434",
        Func<string, string, Task<string>>? handler = null,
        bool seedSettings = true)
    {
        if (seedSettings)
        {
            await using var seedDb = new SqliteTestContext(_dbOptions);
            seedDb.GlobalSettings.Add(new GlobalSetting
            {
                Key = SettingsMap.LocalizationLanguages,
                Value = languages
            });
            seedDb.GlobalSettings.Add(new GlobalSetting
            {
                Key = SettingsMap.OpenAiInstance,
                Value = openAiInstance
            });
            seedDb.GlobalSettings.Add(new GlobalSetting
            {
                Key = SettingsMap.OpenAiLocalizationModel,
                Value = "test-model"
            });
            seedDb.GlobalSettings.Add(new GlobalSetting
            {
                Key = SettingsMap.OpenAiApiToken,
                Value = "test-token"
            });
            await seedDb.SaveChangesAsync();
        }

        var db = new SqliteTestContext(_dbOptions);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();

        var settings = new GlobalSettingsService(
            db, config, null!, _cache,
            new Microsoft.AspNetCore.DataProtection.EphemeralDataProtectionProvider(),
            NullLogger<GlobalSettingsService>.Instance);
        var translator = new FakeTranslationService(handler);

        var job = new LocalizeDocumentsJob(
            db,
            settings,
            translator,
            NullLogger<LocalizeDocumentsJob>.Instance);
        return (job, translator);
    }

    private async Task<LocalizeDocumentsJob> CreateJobAsync(
        string languages = "en-US",
        string openAiInstance = "http://localhost:11434")
    {
        var (job, _) = await CreateJobWithTranslatorAsync(languages, openAiInstance);
        return job;
    }

    private static async Task SeedAsync(DocsViewerDbContext db, params object[] entities)
    {
        db.AddRange(entities);
        await db.SaveChangesAsync();
    }

    private static Document CreateDocument(int id, string title, DateTime fileLastModified,
        string content = "Test content", string? sourceCulture = "zh-CN")
    {
        return new Document
        {
            Id = id,
            Title = title,
            Category = "test",
            FilePath = $"docs/test/{id}.md",
            Content = content,
            FileLastModified = fileLastModified,
            SourceCulture = sourceCulture
        };
    }

    private static LocalizedDocument CreateLocalized(int id, int documentId, string culture,
        DateTime lastLocalizedAt,
        string title = "Old translated title",
        string content = "Old translated content",
        bool isTitleStale = false)
    {
        return new LocalizedDocument
        {
            Id = id,
            DocumentId = documentId,
            Culture = culture,
            LocalizedTitle = title,
            LocalizedContent = content,
            LastLocalizedAt = lastLocalizedAt,
            IsTitleStale = isTitleStale
        };
    }

    [TestMethod]
    public async Task ExecuteAsync_ReLocalizesWhenSourceUpdated()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var lastLocalizedTime = new DateTime(2026, 6, 20, 12, 0, 0, DateTimeKind.Utc);

        var document = CreateDocument(1, "西红柿炒鸡蛋", sourceUpdateTime);
        var oldLocalized = CreateLocalized(1, 1, "en-US", lastLocalizedTime,
            title: "Old Title",
            content: "Old Content");

        var job = await CreateJobAsync(languages: "en-US");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document, oldLocalized);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var localized = await assertDb.LocalizedDocuments
            .FirstAsync(lr => lr.DocumentId == 1 && lr.Culture == "en-US");

        Assert.AreEqual("[en-US] 西红柿炒鸡蛋", localized.LocalizedTitle,
            "Title must be re-translated, not the old value.");
        Assert.AreEqual("[en-US] Test content", localized.LocalizedContent,
            "Content must be re-translated.");
        Assert.AreNotEqual(DateTime.MinValue, localized.LastLocalizedAt,
            "LastLocalizedAt must be updated to a current timestamp.");
    }

    [TestMethod]
    public async Task ExecuteAsync_SkipsDocumentWhenTranslationIsCurrent()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 20, 12, 0, 0, DateTimeKind.Utc);
        var lastLocalizedTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);

        var document = CreateDocument(1, "西红柿炒鸡蛋", sourceUpdateTime);
        var currentLocalized = CreateLocalized(1, 1, "en-US", lastLocalizedTime,
            title: "Current Title",
            content: "Current Content");

        var job = await CreateJobAsync(languages: "en-US");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document, currentLocalized);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var localized = await assertDb.LocalizedDocuments
            .FirstAsync(lr => lr.DocumentId == 1 && lr.Culture == "en-US");

        Assert.AreEqual("Current Title", localized.LocalizedTitle,
            "Title must remain unchanged when translation is already current.");
        Assert.AreEqual("Current Content", localized.LocalizedContent);
    }

    [TestMethod]
    public async Task ExecuteAsync_LocalizesNewDocumentWithNoExistingTranslation()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var document = CreateDocument(1, "新菜谱", sourceUpdateTime);

        var job = await CreateJobAsync(languages: "en-US");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var localized = await assertDb.LocalizedDocuments
            .FirstOrDefaultAsync(lr => lr.DocumentId == 1 && lr.Culture == "en-US");

        Assert.IsNotNull(localized, "A new LocalizedDocument row must be created.");
        Assert.AreEqual("[en-US] 新菜谱", localized.LocalizedTitle);
        Assert.AreNotEqual(DateTime.MinValue, localized.LastLocalizedAt,
            "LastLocalizedAt must be set after successful translation.");
    }

    [TestMethod]
    public async Task ExecuteAsync_LocalizesMultipleCultures()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var document = CreateDocument(1, "西红柿炒鸡蛋", sourceUpdateTime);

        var job = await CreateJobAsync(languages: "en-US,ja-JP");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var enRow = await assertDb.LocalizedDocuments
            .FirstOrDefaultAsync(lr => lr.DocumentId == 1 && lr.Culture == "en-US");
        var jaRow = await assertDb.LocalizedDocuments
            .FirstOrDefaultAsync(lr => lr.DocumentId == 1 && lr.Culture == "ja-JP");

        Assert.IsNotNull(enRow, "en-US translation must exist.");
        Assert.IsNotNull(jaRow, "ja-JP translation must exist.");
        Assert.AreEqual("[en-US] 西红柿炒鸡蛋", enRow.LocalizedTitle);
        Assert.AreEqual("[ja-JP] 西红柿炒鸡蛋", jaRow.LocalizedTitle);
    }

    [TestMethod]
    public async Task ExecuteAsync_SkipsWhenAiDisabled()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var document = CreateDocument(1, "西红柿炒鸡蛋", sourceUpdateTime);

        var job = await CreateJobAsync(languages: "en-US", openAiInstance: "");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var anyLocalized = await assertDb.LocalizedDocuments.AnyAsync();
        Assert.IsFalse(anyLocalized, "No localization should be created when AI is disabled.");
    }

    [TestMethod]
    public async Task ExecuteAsync_ClearsAndReTranslatesAllFieldsWhenSourceUpdated()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var lastLocalizedTime = new DateTime(2026, 6, 20, 12, 0, 0, DateTimeKind.Utc);

        var document = CreateDocument(1, "Updated Title", sourceUpdateTime,
            content: "Updated Content");
        var oldLocalized = CreateLocalized(1, 1, "en-US", lastLocalizedTime,
            title: "Stale Title",
            content: "Stale Content");

        var job = await CreateJobAsync(languages: "en-US");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document, oldLocalized);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var localized = await assertDb.LocalizedDocuments
            .FirstAsync(lr => lr.DocumentId == 1 && lr.Culture == "en-US");

        Assert.AreEqual("[en-US] Updated Title", localized.LocalizedTitle);
        Assert.AreEqual("[en-US] Updated Content", localized.LocalizedContent);
    }

    [TestMethod]
    public async Task ExecuteAsync_SkipsWhenNoLanguagesConfigured()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var document = CreateDocument(1, "西红柿炒鸡蛋", sourceUpdateTime);

        var job = await CreateJobAsync(languages: "");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var anyLocalized = await assertDb.LocalizedDocuments.AnyAsync();
        Assert.IsFalse(anyLocalized, "No localization when languages are empty.");
    }

    [TestMethod]
    public async Task ExecuteAsync_PassThrough_WhenSourceEqualsTarget()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var document = CreateDocument(1, "Original Title", sourceUpdateTime,
            content: "Original Content", sourceCulture: "en-US");

        var job = await CreateJobAsync(languages: "en-US");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var localized = await assertDb.LocalizedDocuments
            .FirstAsync(ld => ld.DocumentId == 1 && ld.Culture == "en-US");

        Assert.AreEqual("Original Title", localized.LocalizedTitle,
            "Title must be copied as-is (pass-through), not sent to AI.");
        Assert.AreEqual("Original Content", localized.LocalizedContent,
            "Content must be copied as-is (pass-through).");
        Assert.IsFalse(localized.LocalizedTitle.StartsWith("[en-US]"),
            "Fake translator prefix must NOT appear — pass-through skipped AI.");
    }

    [TestMethod]
    public async Task ExecuteAsync_SkipsWhenSourceCultureIsNull()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var document = CreateDocument(1, "Undetected Doc", sourceUpdateTime,
            sourceCulture: null!);

        var job = await CreateJobAsync(languages: "en-US");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var anyLocalized = await assertDb.LocalizedDocuments.AnyAsync();
        Assert.IsFalse(anyLocalized,
            "Documents with null SourceCulture must be skipped (awaiting detection).");
    }

    [TestMethod]
    public async Task ExecuteAsync_TranslatesWhenSourceDiffersFromTarget()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var document = CreateDocument(1, "中文标题", sourceUpdateTime,
            content: "中文内容", sourceCulture: "zh-CN");

        var job = await CreateJobAsync(languages: "en-US");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document);

        await job.ExecuteAsync();

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var localized = await assertDb.LocalizedDocuments
            .FirstAsync(ld => ld.DocumentId == 1 && ld.Culture == "en-US");

        Assert.AreEqual("[en-US] 中文标题", localized.LocalizedTitle,
            "Title must be translated when source culture differs from target.");
        Assert.AreEqual("[en-US] 中文内容", localized.LocalizedContent,
            "Content must be translated.");
    }

    [TestMethod]
    public async Task ExecuteAsync_TitleOnlyStale_RefreshesOnlyTitleAndPreservesContent()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 20, 12, 0, 0, DateTimeKind.Utc);
        var lastLocalizedTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);

        var document = CreateDocument(1, "Nextcloud", sourceUpdateTime,
            content: "Very long English body that did not change.",
            sourceCulture: "en-US");
        var enRow = CreateLocalized(1, 1, "en-US", lastLocalizedTime,
            title: "Introduction",
            content: "Very long English body that did not change.",
            isTitleStale: true);
        var zhRow = CreateLocalized(2, 1, "zh-CN", lastLocalizedTime,
            title: "简介",
            content: "未发生变化的完整中文正文。",
            isTitleStale: true);

        var (job, translator) = await CreateJobWithTranslatorAsync(languages: "en-US,zh-CN");
        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document, enRow, zhRow);

        await job.ExecuteAsync();

        // Only ONE AI call (the short title for zh-CN); zero body calls and zero en-US calls!
        Assert.HasCount(1, translator.Calls);
        Assert.AreEqual(("Nextcloud", "zh-CN"), translator.Calls[0]);

        await using var assertDb = new SqliteTestContext(_dbOptions);
        var updatedEn = await assertDb.LocalizedDocuments.FirstAsync(ld => ld.DocumentId == 1 && ld.Culture == "en-US");
        var updatedZh = await assertDb.LocalizedDocuments.FirstAsync(ld => ld.DocumentId == 1 && ld.Culture == "zh-CN");

        Assert.AreEqual("Nextcloud", updatedEn.LocalizedTitle);
        Assert.AreEqual("Very long English body that did not change.", updatedEn.LocalizedContent);
        Assert.IsFalse(updatedEn.IsTitleStale);

        Assert.AreEqual("[zh-CN] Nextcloud", updatedZh.LocalizedTitle);
        Assert.AreEqual("未发生变化的完整中文正文。", updatedZh.LocalizedContent);
        Assert.IsFalse(updatedZh.IsTitleStale);
    }

    [TestMethod]
    public async Task ExecuteAsync_SkipsOverlappingRun_WhenPreviousRunIsActive()
    {
        var sourceUpdateTime = new DateTime(2026, 6, 21, 12, 0, 0, DateTimeKind.Utc);
        var document = CreateDocument(1, "Concurrent Doc", sourceUpdateTime,
            content: "Body", sourceCulture: "en-US");

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var (job1, _) = await CreateJobWithTranslatorAsync(
            languages: "de-DE",
            handler: async (text, culture) =>
            {
                entered.TrySetResult();
                await release.Task;
                return $"[{culture}] {text}";
            });
        var (job2, translator2) = await CreateJobWithTranslatorAsync(
            languages: "de-DE",
            seedSettings: false);

        await using var seedDb = new SqliteTestContext(_dbOptions);
        await SeedAsync(seedDb, document);

        var run1 = job1.ExecuteAsync();
        await entered.Task;

        // Second overlapping run must return immediately without invoking AI.
        await job2.ExecuteAsync();
        Assert.IsEmpty(translator2.Calls);

        release.SetResult();
        await run1;
    }
}
