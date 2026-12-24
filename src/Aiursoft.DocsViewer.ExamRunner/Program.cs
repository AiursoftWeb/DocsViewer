using Aiursoft.DocsViewer.ExamRunner.Configuration;
using Aiursoft.DocsViewer.ExamRunner.Execution;

if (!ExamCommandLine.TryParse(args, out var configurationPath, out var corpusDirectory))
{
    Console.Error.WriteLine("Usage: dotnet run --project src/Aiursoft.DocsViewer.ExamRunner -- --config <path> [--corpus <dir>]");
    return 1;
}

using var cancellation = new ConsoleCancellation();
try
{
    var configuration = await ExamConfigurationLoader.LoadAsync(configurationPath, cancellation.Token, corpusDirectory);
    var result = await new ExamOrchestrator().RunAsync(configuration, cancellation.Token);
    Console.WriteLine($"Document exam reports: {result.OutputDirectory}");
    return result.ExitCode;
}
catch (OperationCanceledException)
{
    Console.Error.WriteLine("Document exam was cancelled.");
    return 1;
}
catch (Exception exception)
{
    Console.Error.WriteLine($"Document exam failed: {exception.GetType().Name}");
    return 1;
}

public static class ExamCommandLine
{
    public static bool TryParse(string[] args, out string configurationPath, out string? corpusDirectory)
    {
        configurationPath = string.Empty;
        corpusDirectory = null;
        if (args is null || args.Length == 0 || args.Length % 2 != 0)
            return false;

        string? config = null;
        string? corpus = null;
        for (var i = 0; i < args.Length; i += 2)
        {
            var flag = args[i];
            var value = args[i + 1];
            if (string.IsNullOrWhiteSpace(value)) return false;
            switch (flag)
            {
                case "--config" when config is null:
                    config = value;
                    break;
                case "--corpus" when corpus is null:
                    corpus = value;
                    break;
                default:
                    return false;
            }
        }

        if (config is null) return false;
        configurationPath = config;
        corpusDirectory = corpus;
        return true;
    }
}

internal sealed class ConsoleCancellation : IDisposable
{
    private readonly CancellationTokenSource _source = new();

    public ConsoleCancellation() => Console.CancelKeyPress += OnCancelKeyPress;

    public CancellationToken Token => _source.Token;

    private void OnCancelKeyPress(object? sender, ConsoleCancelEventArgs eventArgs)
    {
        eventArgs.Cancel = true;
        _source.Cancel();
    }

    public void Dispose()
    {
        Console.CancelKeyPress -= OnCancelKeyPress;
        _source.Dispose();
    }
}
