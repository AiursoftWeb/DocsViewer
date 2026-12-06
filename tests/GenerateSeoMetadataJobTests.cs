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
        Func<string, string, string?, Task<string?>> aiHandler,
        Func<string, string, string?, string, string, Task<string?>>? retryHandler = null)
        : GenerateSeoMetadataJob(
            db,
            settingsService,
            new RetryEngine(NullLogger<RetryEngine>.Instance),
            new ChatClient(SharedHttpClient, NullLogger<ChatClient>.Instance),
            NullLogger<GenerateSeoMetadataJob>.Instance)
    {
        public StubGenerateSeoMetadataJob(
            DocsViewerDbContext db,
            GlobalSettingsService settingsService,
            Func<string, string, string?, string?> syncAiHandler,
            Func<string, string, string?, string, string, string?>? syncRetryHandler = null)
            : this(
                db,
                settingsService,
                (t, m, c) => Task.FromResult(syncAiHandler(t, m, c)),
                syncRetryHandler != null
                    ? (t, m, c, d, f) => Task.FromResult(syncRetryHandler(t, m, c, d, f))
                    : null)
        {
        }

        public int AiCallCount { get; private set; }
        public int RetryCallCount { get; private set; }

        protected override Task<string?> GenerateDescriptionWithAiAsync(string title, string markdown, string? culture)
        {
            AiCallCount++;
            return aiHandler(title, markdown, culture);
        }

        protected override Task<string?> RetryDescriptionWithAiAsync(
            string title,
            string markdown,
            string? culture,
            string previousDraft,
            string feedback)
        {
            RetryCallCount++;
            return retryHandler != null
                ? retryHandler(title, markdown, culture, previousDraft, feedback)
                : aiHandler(title, markdown, culture);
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

    [TestMethod]
    public async Task ExecuteAsync_WithAi_RetriesOnWrongScriptAndFallsBackIfStillWrong()
    {
        var t1 = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        await using (var db = new SqliteTestContext(_dbOptions))
        {
            db.GlobalSettings.AddRange(
                new GlobalSetting { Key = SettingsMap.OpenAiInstance, Value = "https://ai.example/v1/chat/completions" },
                new GlobalSetting { Key = SettingsMap.OpenAiLocalizationModel, Value = "test-model" });

            var doc = new Document
            {
                Title = "Nix Store",
                Category = "Apps",
                FilePath = "Apps/Nix.md",
                Content = "# Nix Store\n\nInstall Nix package manager.",
                SourceCulture = "en-US",
                FileLastModified = t1,
                MetaDescription = "Install and configure Nix as a software store.",
                LastSeoGeneratedAt = t1.AddMinutes(5)
            };
            db.Documents.Add(doc);
            await db.SaveChangesAsync();

            db.LocalizedDocuments.AddRange(
                new LocalizedDocument
                {
                    DocumentId = doc.Id,
                    Culture = "zh-CN",
                    LocalizedTitle = "Nix 商店",
                    LocalizedContent = "# Nix 商店\n\n安装并配置 Nix 软件包管理器。",
                    LastLocalizedAt = t1
                },
                new LocalizedDocument
                {
                    DocumentId = doc.Id,
                    Culture = "ja-JP",
                    LocalizedTitle = "Nix ストア",
                    LocalizedContent = "# Nix ストア\n\nNix パッケージマネージャーをインストールして設定します。",
                    LastLocalizedAt = t1
                });
            await db.SaveChangesAsync();
        }

        await using (var db = new SqliteTestContext(_dbOptions))
        {
            var settings = CreateSettingsService(db);
            var job = new StubGenerateSeoMetadataJob(
                db,
                settings,
                syncAiHandler: (_, _, _) => "Install and configure Nix package manager cleanly on your desktop.",
                syncRetryHandler: (_, _, culture, _, _) =>
                    culture == "zh-CN"
                        ? "在桌面上安装并配置 Nix 作为软件商店，轻松管理跨平台软件包。"
                        : "Still English even after retry.");

            await job.ExecuteAsync();

            Assert.AreEqual(2, job.AiCallCount);
            Assert.AreEqual(2, job.RetryCallCount);

            var zh = await db.LocalizedDocuments.FirstAsync(ld => ld.Culture == "zh-CN");
            var ja = await db.LocalizedDocuments.FirstAsync(ld => ld.Culture == "ja-JP");

            Assert.AreEqual("在桌面上安装并配置 Nix 作为软件商店，轻松管理跨平台软件包。", zh.LocalizedMetaDescription);
            // ja-JP failed script check twice, so it fell back to deterministic Japanese extraction instead of persisting English.
            Assert.AreEqual("Nix パッケージマネージャーをインストールして設定します。", ja.LocalizedMetaDescription);
        }
    }

    [TestMethod]
    public async Task ExecuteAsync_WithAi_RetriesOnceWhenOverLengthWithoutSentenceBreak()
    {
        var t1 = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        await using (var db = new SqliteTestContext(_dbOptions))
        {
            db.GlobalSettings.AddRange(
                new GlobalSetting { Key = SettingsMap.OpenAiInstance, Value = "https://ai.example/v1/chat/completions" },
                new GlobalSetting { Key = SettingsMap.OpenAiLocalizationModel, Value = "test-model" });

            db.Documents.Add(new Document
            {
                Title = "Samba Sharing",
                Category = "Servicing",
                FilePath = "Servicing/Samba.md",
                Content = "# Samba\n\nShare files across Windows and Linux.",
                SourceCulture = "en-US",
                FileLastModified = t1
            });
            await db.SaveChangesAsync();
        }

        await using (var db = new SqliteTestContext(_dbOptions))
        {
            var settings = CreateSettingsService(db);
            var job = new StubGenerateSeoMetadataJob(
                db,
                settings,
                syncAiHandler: (_, _, _) =>
                    "Configure Samba file sharing with detailed SMB user authentication, directory permissions, firewall ports, SELinux rules, and cross-platform Windows and macOS discovery settings in your local network.",
                syncRetryHandler: (_, _, _, _, _) =>
                    "Configure Samba file sharing on Linux with SMB accounts, directory permissions, and firewall rules for Windows access.");

            await job.ExecuteAsync();

            Assert.AreEqual(1, job.AiCallCount);
            Assert.AreEqual(1, job.RetryCallCount);

            var doc = await db.Documents.FirstAsync();
            Assert.AreEqual(
                "Configure Samba file sharing on Linux with SMB accounts, directory permissions, and firewall rules for Windows access.",
                doc.MetaDescription);
            Assert.IsFalse(doc.MetaDescription!.EndsWith('…'));
        }
    }

    [TestMethod]
    public void BuildGenerationPrompt_TailorsLengthTargetsAndProtectsProperNouns()
    {
        var enPrompt = GenerateSeoMetadataJob.BuildGenerationPrompt("Samba", "Body", "en-US");
        var zhPrompt = GenerateSeoMetadataJob.BuildGenerationPrompt("Nix", "正文", "zh-CN");

        Assert.Contains("95 and 135 characters", enPrompt);
        Assert.Contains("50 and 90 characters", zhPrompt);
        Assert.Contains("Learn how to", enPrompt);
        Assert.Contains("never transliterate or invent translated brand names", enPrompt);
    }

    [TestMethod]
    public async Task ExecuteAsync_SkipsOverlappingRun_WhenPreviousRunIsActive()
    {
        var t1 = new DateTime(2026, 12, 6, 10, 0, 0, DateTimeKind.Utc);
        await using (var db = new SqliteTestContext(_dbOptions))
        {
            db.GlobalSettings.AddRange(
                new GlobalSetting { Key = SettingsMap.OpenAiInstance, Value = "https://ai.example/v1/chat/completions" },
                new GlobalSetting { Key = SettingsMap.OpenAiLocalizationModel, Value = "test-model" });
            db.Documents.Add(new Document
            {
                Title = "Concurrent SEO",
                Category = "Install",
                FilePath = "Install/Concurrent.md",
                Content = "# Concurrent\n\nBody.",
                SourceCulture = "en-US",
                FileLastModified = t1
            });
            await db.SaveChangesAsync();
        }

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        await using var db1 = new SqliteTestContext(_dbOptions);
        await using var db2 = new SqliteTestContext(_dbOptions);
        var job1 = new StubGenerateSeoMetadataJob(db1, CreateSettingsService(db1), async (_, _, _) =>
        {
            entered.TrySetResult();
            await release.Task;
            return "Complete concise SEO summary for the concurrent documentation page.";
        });
        var job2 = new StubGenerateSeoMetadataJob(db2, CreateSettingsService(db2), (_, _, _) => "Should not run");

        var run1 = job1.ExecuteAsync();
        await entered.Task;

        await job2.ExecuteAsync();
        Assert.AreEqual(0, job2.AiCallCount);

        release.SetResult();
        await run1;
        Assert.AreEqual(1, job1.AiCallCount);
    }
}
