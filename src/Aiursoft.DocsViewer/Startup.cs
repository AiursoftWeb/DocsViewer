using Aiursoft.CSTools.Tools;
using Aiursoft.Canon.TaskQueue;
using Aiursoft.Canon.BackgroundJobs;
using Aiursoft.Canon.ScheduledTasks;
using Aiursoft.DbTools.Switchable;
using Aiursoft.Scanner;
using Aiursoft.DocsViewer.Configuration;
using Aiursoft.WebTools;
using Aiursoft.WebTools.Abstractions.Models;
using Aiursoft.DocsViewer.InMemory;
using Aiursoft.DocsViewer.MySql;
using Aiursoft.DocsViewer.Services.Authentication;
using Aiursoft.DocsViewer.Services.BackgroundJobs;
using Aiursoft.DocsViewer.Sqlite;
using Aiursoft.DocsViewer.Services;
using Aiursoft.UiStack.Layout;
using Aiursoft.UiStack.Navigation;
using Aiursoft.GptClient.Services;
using Aiursoft.AgentKit;
using Aiursoft.AgentKit.AgentRunner;
using Aiursoft.DocsViewer.Services.Agents;
using Aiursoft.Dotlang.Shared;
using Aiursoft.GitRunner;
using Microsoft.AspNetCore.Mvc.Razor;
using Aiursoft.ClickhouseLoggerProvider;
using Newtonsoft.Json;
using Newtonsoft.Json.Serialization;
using System.Diagnostics.CodeAnalysis;
using Ganss.Xss;

namespace Aiursoft.DocsViewer;

[ExcludeFromCodeCoverage]
public class Startup : IWebStartup
{
    public void ConfigureServices(IConfiguration configuration, IWebHostEnvironment environment, IServiceCollection services)
    {
        // AppSettings.
        services.Configure<AppSettings>(configuration.GetSection("AppSettings"));
        services.AddMacroRateLimiting(options => configuration.GetSection("MacroRateLimit").Bind(options));

        // Relational database
        var (connectionString, dbType, allowCache) = configuration.GetDbSettings();
        services.AddSwitchableRelationalDatabase(
            dbType: EntryExtends.IsInUnitTests() ? "InMemory" : dbType,
            connectionString: connectionString,
            supportedDbs:
            [
                new MySqlSupportedDb(allowCache: allowCache, splitQuery: false),
                new SqliteSupportedDb(allowCache: allowCache, splitQuery: true),
                new InMemorySupportedDb()
            ]);

        services.AddLogging(builder =>
        {
            builder.AddClickhouse(options => configuration.GetSection("Logging:Clickhouse").Bind(options));
        });

        // Authentication and Authorization
        services.AddTemplateAuth(configuration);

        // Services
        services.AddMemoryCache();
        services.AddHttpClient();
        services.AddHttpClient("DocsViewerAgentModel", client => client.Timeout = TimeSpan.FromSeconds(60));
        services.AddAssemblyDependencies(typeof(Startup).Assembly);
        services.AddSingleton<NavigationState<Startup>>();
        services.AddHttpContextAccessor();
        services.AddScoped<DocumentLocalizationService>();
        services.AddScoped<ChatClient>(sp =>
        {
            var httpClient = sp.GetRequiredService<HttpClient>();
            var chatClient = new ChatClient(httpClient, sp.GetRequiredService<ILogger<ChatClient>>());
            // ChatClient sets its own default in the constructor.
            // Localization must also allow time for the gateway's inference queue.
            httpClient.Timeout = TimeSpan.FromSeconds(1000);
            return chatClient;
        });
        services.AddScoped<MarkdownShredder>();
        services.AddSingleton<DocumentEmbeddingCache>();
        services.AddSingleton<SearchRateLimiter>();
        services.AddScoped<DocumentVectorSearchService>();
        services.AddScoped<OpenAiCompatibleAgentModelClient>();
        services.AddScoped<IAgentModelClient>(sp => sp.GetRequiredService<OpenAiCompatibleAgentModelClient>());
        services.AddScoped<IAgentRunner>(sp => AgentRunnerFactory.CreateBounded(sp.GetRequiredService<IAgentModelClient>()));
        services.AddScoped<DocumentSearchAgentTool>();
        services.AddScoped<DocumentReadAgentTool>();
        services.AddScoped<IDocumentAgentToolCatalog, DocumentAgentToolCatalog>();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<AgentRequestLimiter>();
        services.AddSingleton<IDocumentConversationQueue, DocumentConversationQueue>();
        services.AddSingleton<DocumentConversationService>();
        services.AddScoped<GroundedDocumentAnswerService>();
        services.AddScoped<IDocumentTurnExecutor>(sp => sp.GetRequiredService<GroundedDocumentAnswerService>());
        services.AddScoped<DocumentTreeService>();
        services.AddScoped<IDocumentTranslationService, DocumentTranslationService>();
        services.AddScoped<DocumentMarkdownRenderer>();
        services.AddGitRunner();

        // Background job infrastructure
        services.AddTaskQueueEngine();
        services.AddScheduledTaskEngine();

        // Background jobs
        var syncRepoJob = services.RegisterBackgroundJob<SyncDocsRepoJob>();
        var indexDocsJob = services.RegisterBackgroundJob<IndexDocumentsJob>();
        var detectSourceCultureJob = services.RegisterBackgroundJob<DetectSourceCultureJob>();
        var localizeDocsJob = services.RegisterBackgroundJob<LocalizeDocumentsJob>();
        var localizeNavTitlesJob = services.RegisterBackgroundJob<LocalizeNavTitlesJob>();
        var generateSeoMetadataJob = services.RegisterBackgroundJob<GenerateSeoMetadataJob>();
        var generateEmbeddingsJob = services.RegisterBackgroundJob<GenerateEmbeddingsJob>();
        var refreshCacheJob = services.RegisterBackgroundJob<RefreshEmbeddingCacheJob>();
        var cleanupLocalizedDocsJob = services.RegisterBackgroundJob<CleanupLocalizedDocumentsJob>();
        var orphanAvatarCleanupJob = services.RegisterBackgroundJob<OrphanAvatarCleanupJob>();

        // Scheduled tasks (attach a schedule to any registered background job)
        services.RegisterScheduledTask(registration: syncRepoJob,             period: TimeSpan.FromHours(4),   startDelay: TimeSpan.FromMinutes(1),  skipIfStacked: true);
        services.RegisterScheduledTask(registration: indexDocsJob,            period: TimeSpan.FromHours(4),   startDelay: TimeSpan.FromMinutes(20), skipIfStacked: true);
        services.RegisterScheduledTask(registration: detectSourceCultureJob,  period: TimeSpan.FromHours(4),   startDelay: TimeSpan.FromMinutes(25), skipIfStacked: true);
        services.RegisterScheduledTask(registration: localizeDocsJob,         period: TimeSpan.FromMinutes(30), startDelay: TimeSpan.FromMinutes(30), skipIfStacked: true);
        services.RegisterScheduledTask(registration: localizeNavTitlesJob,    period: TimeSpan.FromMinutes(30), startDelay: TimeSpan.FromMinutes(35), skipIfStacked: true);
        services.RegisterScheduledTask(registration: generateSeoMetadataJob,  period: TimeSpan.FromMinutes(30), startDelay: TimeSpan.FromMinutes(40), skipIfStacked: true);
        services.RegisterScheduledTask(registration: generateEmbeddingsJob,   period: TimeSpan.FromMinutes(30), startDelay: TimeSpan.FromMinutes(50), skipIfStacked: true);
        services.RegisterScheduledTask(registration: refreshCacheJob,         period: TimeSpan.FromHours(8),   startDelay: TimeSpan.FromMinutes(1),  skipIfStacked: true);
        services.RegisterScheduledTask(registration: cleanupLocalizedDocsJob, period: TimeSpan.FromHours(6),   startDelay: TimeSpan.FromMinutes(55), skipIfStacked: true);

        services.RegisterScheduledTask(
            registration: orphanAvatarCleanupJob,
            period:     TimeSpan.FromHours(6),
            startDelay: TimeSpan.FromMinutes(5),
            skipIfStacked: true);

        // Add the HTML sanitizer
        services.AddSingleton(_ =>
        {
            var sanitizer = new HtmlSanitizer();
            sanitizer.AllowedTags.Add("br");
            sanitizer.AllowedAttributes.Add("class");
            sanitizer.AllowedAttributes.Add("loading");
            sanitizer.AllowedAttributes.Add("decoding");
            sanitizer.AllowedAttributes.Add("data-lucide");
            sanitizer.AllowedAttributes.Add("aria-hidden");
            return sanitizer;
        });

        // Controllers and localization
        services.AddControllersWithViews()
            .AddNewtonsoftJson(options =>
            {
                options.SerializerSettings.DateTimeZoneHandling = DateTimeZoneHandling.Utc;
                options.SerializerSettings.ContractResolver = new DefaultContractResolver();
            })
            .AddApplicationPart(typeof(Startup).Assembly)
            .AddApplicationPart(typeof(UiStackLayoutViewModel).Assembly)
            .AddViewLocalization(LanguageViewLocationExpanderFormat.Suffix)
            .AddDataAnnotationsLocalization();
    }

    public void Configure(WebApplication app)
    {
        app.UseExceptionHandler("/Error/Code500");
        app.UseStatusCodePagesWithReExecute("/Error/Code{0}");
        app.UseStaticFiles();
        app.UseMacroRateLimiting();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.MapDefaultControllerRoute();
        app.MapControllerRoute(
            name: "LegacyHtml",
            pattern: "{**path}",
            defaults: new { controller = "Documents", action = "Detail" });
    }
}
