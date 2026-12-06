using Aiursoft.Canon;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.DocsViewer.Entities;
using Aiursoft.DocsViewer.Services;
using Aiursoft.DocsViewer.Services.BackgroundJobs;
using Aiursoft.GptClient.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;

namespace Aiursoft.DocsViewer.Tests;

[TestClass]
public class GenerateSeoMetadataJobTests
{
    private static readonly HttpClient SharedHttpClient = new();

    private sealed class SqliteTestContext(DbContextOptions<SqliteTestContext> options)
        : DocsViewerDbContext(options)
    {
    }

    private sealed class StubGenerateSeoMetadataJob(
        DocsViewerDbContext db,
        GlobalSettingsService settingsService,
        Func<string, string, string?, string?> aiHandler)
        : GenerateSeoMetadataJob(
            db,
            settingsService,
            new RetryEngine(NullLogger<RetryEngine>.Instance),
            new ChatClient(SharedHttpClient, NullLogger<ChatClient>.Instance),
            NullLogger<GenerateSeoMetadataJob>.Instance)
    {
        public int AiCallCount { get; private set; }

        protected override Task<string?> GenerateDescriptionWithAiAsync(string title, string markdown, string? culture)
        {
            AiCallCount++;
            return Task.FromResult(aiHandler(title, markdown, culture));
        }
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

    private GlobalSettingsService CreateSettingsService(DocsViewerDbContext db)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>())
            .Build();
        return new GlobalSettingsService(
            db,
            config,
            null!,
            _cache,
            new EphemeralDataProtectionProvider(),
            NullLogger<GlobalSettingsService>.Instance);
    }

    [TestMethod]
    public async Task ExecuteAsync_WithoutAi_PopulatesAndRefreshesStaleDescriptionsOnly()
    {
        var t1 = new DateTime(2026, 12, 5, 10, 0, 0, DateTimeKind.Utc);
        var t2 = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);

        await using (var db = new SqliteTestContext(_dbOptions))
        {
            db.Documents.AddRange(
                new Document
                {
                    Title = "Fresh Doc",
                    Category = "Install",
                    FilePath = "Install/Fresh.md",
                    Content = "# Fresh Doc\n\nInstall AnduinOS 2.0 LTS cleanly on your laptop.",
                    SourceCulture = "en-US",
                    FileLastModified = t1
                },
                new Document
                {
                    Title = "Already Current",
                    Category = "Install",
                    FilePath = "Install/Current.md",
                    Content = "# Current\n\nBody text.",
                    SourceCulture = "en-US",
                    FileLastModified = t1,
                    MetaDescription = "Existing curated description.",
                    LastSeoGeneratedAt = t2
                },
                new Document
                {
                    Title = "Deleted Doc",
                    Category = "Install",
                    FilePath = "Install/Deleted.md",
                    Content = "# Deleted\n\nShould be skipped.",
                    IsDeleted = true,
                    FileLastModified = t1
                });
            await db.SaveChangesAsync();

            var freshDoc = await db.Documents.FirstAsync(d => d.Title == "Fresh Doc");
            db.LocalizedDocuments.Add(new LocalizedDocument
            {
                DocumentId = freshDoc.Id,
                Culture = "zh-CN",
                LocalizedTitle = "全新文档",
                LocalizedContent = "# 全新文档\n\n在笔记本电脑上全新安装 AnduinOS 2.0 LTS。",
                LastLocalizedAt = t1
            });
            await db.SaveChangesAsync();
        }

        await using (var db = new SqliteTestContext(_dbOptions))
        {
            var settings = CreateSettingsService(db);
            var job = new StubGenerateSeoMetadataJob(db, settings, (_, _, _) => "SHOULD NOT CALL AI");
            await job.ExecuteAsync();

            Assert.AreEqual(0, job.AiCallCount);
            var fresh = await db.Documents.FirstAsync(d => d.Title == "Fresh Doc");
            var current = await db.Documents.FirstAsync(d => d.Title == "Already Current");
            var deleted = await db.Documents.IgnoreQueryFilters().FirstAsync(d => d.Title == "Deleted Doc");
            var zh = await db.LocalizedDocuments.FirstAsync(ld => ld.Culture == "zh-CN");

            Assert.AreEqual("Install AnduinOS 2.0 LTS cleanly on your laptop.", fresh.MetaDescription);
            Assert.IsGreaterThan(DateTime.MinValue, fresh.LastSeoGeneratedAt);
            Assert.AreEqual("Existing curated description.", current.MetaDescription);
            Assert.IsNull(deleted.MetaDescription);
            Assert.AreEqual("在笔记本电脑上全新安装 AnduinOS 2.0 LTS。", zh.LocalizedMetaDescription);
            Assert.IsGreaterThan(DateTime.MinValue, zh.LastSeoGeneratedAt);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_WithAi_NormalizesOutputPassesThroughSourceCultureAndRetriesOnFailure()
    {
        var t1 = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        await using (var db = new SqliteTestContext(_dbOptions))
        {
            db.GlobalSettings.AddRange(
                new GlobalSetting { Key = SettingsMap.OpenAiInstance, Value = "https://ai.example/v1/chat/completions" },
                new GlobalSetting { Key = SettingsMap.OpenAiLocalizationModel, Value = "test-model" });

            var doc = new Document
            {
                Title = "NVIDIA Drivers",
                Category = "Install",
                FilePath = "Install/Nvidia.md",
                Content = "# NVIDIA Drivers\n\nInstall proprietary NVIDIA GPU drivers.",
                SourceCulture = "en-US",
                FileLastModified = t1
            };
            db.Documents.Add(doc);
            await db.SaveChangesAsync();

            db.LocalizedDocuments.AddRange(
                new LocalizedDocument
                {
                    DocumentId = doc.Id,
                    Culture = "en-US",
                    LocalizedTitle = doc.Title,
                    LocalizedContent = doc.Content,
                    LastLocalizedAt = t1
                },
                new LocalizedDocument
                {
                    DocumentId = doc.Id,
                    Culture = "ja-JP",
                    LocalizedTitle = "NVIDIA ドライバ",
                    LocalizedContent = "# NVIDIA ドライバ\n\nNVIDIA GPU ドライバをインストールします。",
                    LastLocalizedAt = t1
                });
            await db.SaveChangesAsync();
        }

        await using (var db = new SqliteTestContext(_dbOptions))
        {
            var settings = CreateSettingsService(db);
            var job = new StubGenerateSeoMetadataJob(db, settings, (_, _, culture) =>
                culture == "ja-JP"
                    ? null // Simulate transient AI error on ja-JP
                    : "Meta Description: \"Install and configure NVIDIA proprietary GPU drivers on AnduinOS 2.0 LTS.\"");

            await job.ExecuteAsync();

            // 1 call for source doc + 0 calls for en-US pass-through + 1 call for ja-JP
            Assert.AreEqual(2, job.AiCallCount);

            var doc = await db.Documents.FirstAsync();
            var en = await db.LocalizedDocuments.FirstAsync(ld => ld.Culture == "en-US");
            var ja = await db.LocalizedDocuments.FirstAsync(ld => ld.Culture == "ja-JP");

            Assert.AreEqual("Install and configure NVIDIA proprietary GPU drivers on AnduinOS 2.0 LTS.", doc.MetaDescription);
            Assert.AreEqual(doc.MetaDescription, en.LocalizedMetaDescription);
            Assert.IsNull(ja.LocalizedMetaDescription);
            Assert.AreEqual(DateTime.MinValue, ja.LastSeoGeneratedAt);
        }
    }
}
