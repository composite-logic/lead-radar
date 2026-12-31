using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace LeadRadar.Cli;

/// <summary>
/// Application entry point for the <c>lead-radar</c> CLI.
/// </summary>
public static class Program
{
    /// <summary>Parses global flags, builds the validated DI container, and dispatches the CLI command.</summary>
    public static async Task<int> Main(string[] args)
    {
        ArgumentNullException.ThrowIfNull(args);

        string dbPath;
        string? playbookPath;
        try
        {
            var (_, _, options) = CliCommandRouter.ParseArgs(args);
            dbPath = options.TryGetValue("db", out var customDb) && !string.IsNullOrWhiteSpace(customDb)
                ? customDb
                : Path.Combine(".lead-radar", "leads.db");
            options.TryGetValue("playbook", out playbookPath);
        }
        catch (ArgumentException ex)
        {
            await Console.Error.WriteLineAsync($"Error: {ex.Message}");
            return 1;
        }

        var githubToken = Environment.GetEnvironmentVariable("GITHUB_TOKEN");

        using var cts = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            cts.Cancel();
        };

        try
        {
            await using var provider = ServiceRegistration.BuildServiceProvider(o =>
            {
                o.DatabasePath = dbPath;
                o.PlaybookPath = playbookPath;
                o.GitHubToken = githubToken;
            });

            var router = new CliCommandRouter(provider, Console.Out, Console.Error);
            return await router.ExecuteAsync(args, cts.Token);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            await Console.Error.WriteLineAsync($"Startup error: {ex.Message}");
            return 1;
        }
    }
}
