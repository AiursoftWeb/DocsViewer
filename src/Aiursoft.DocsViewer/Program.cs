using System.Diagnostics.CodeAnalysis;
using Aiursoft.ClickhouseLoggerProvider;
using Aiursoft.DbTools;
using Aiursoft.DocsViewer.Entities;
using static Aiursoft.WebTools.Extends;

namespace Aiursoft.DocsViewer;

[ExcludeFromCodeCoverage]
public abstract class Program
{
    public static async Task Main(string[] args)
    {
        var app = await AppAsync<Startup>(args, plugins: Startup.BuildPlugins());
        await app.Services.InitLoggingTableAsync();
        await app.UpdateDbAsync<DocsViewerDbContext>();
        await app.SeedAsync();
        await app.CopyAvatarFileAsync();
        await app.WarmUpEmbeddingCacheAsync();
        await app.RunAsync();
    }
}
