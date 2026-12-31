using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Cli;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using Xunit;

namespace LeadRadar.Tests;

public sealed class CliIntegrationTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public CliIntegrationTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lead-radar-cli-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "leads.db");
    }

    private sealed class StubSignalSource(IReadOnlyList<RawSignal> signals) : ISignalSource
    {
        public string Name => "hn";
        public Task<SignalSourceBatch> FetchAsync(SignalFetchRequest request, CancellationToken cancellationToken) =>
            Task.FromResult(new SignalSourceBatch(signals, []));
    }

    private sealed class EmptyEnricher : ICompanyEnricher
    {
        public Task<IReadOnlyList<RawSignal>> EnrichAsync(CompanyDomain domain, string? companyHint, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RawSignal>>([]);
    }

    [Fact]
    public void ServiceRegistration_ValidateOnStart_FailsOnInvalidOptions()
    {
        Assert.Throws<OptionsValidationException>(() =>
            ServiceRegistration.BuildServiceProvider(o =>
            {
                o.DatabasePath = " ";
            }));

        Assert.Throws<OptionsValidationException>(() =>
            ServiceRegistration.BuildServiceProvider(o =>
            {
                o.DatabasePath = _dbPath;
                o.PlaybookPath = Path.Combine(_tempDir, "does-not-exist.json");
            }));
    }

    [Fact]
    public async Task EvalCommand_PassesCheckedIn20CaseGoldenBenchmarkWithZeroFalsePositives()
    {
        var repoRoot = FindRepoRoot();
        var benchmarkPath = Path.Combine(repoRoot, "benchmarks", "golden-signals.json");

        await using var provider = ServiceRegistration.BuildServiceProvider(o => o.DatabasePath = _dbPath);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var router = new CliCommandRouter(provider, stdout, stderr);

        var exitCode = await router.ExecuteAsync(["eval", "--benchmark", benchmarkPath], CancellationToken.None);

        Assert.Equal(0, exitCode);
        var output = stdout.ToString();
        Assert.Contains("Cases: 20", output, StringComparison.Ordinal);
        Assert.Contains("FP: 0", output, StringComparison.Ordinal);
        Assert.Contains("Gate: PASS", output, StringComparison.Ordinal);
    }

    [Fact]
    public async Task EndToEndWorkflow_ScanListShowDraftStatusDueExportAndSuppressionWorkTogether()
    {
        var now = DateTimeOffset.UtcNow;
        var stubSignals = new List<RawSignal>
        {
            new(
                "hn-501",
                SignalSourceKind.HackerNewsHiring,
                "ApexAgents",
                CompanyDomain.Parse("apexagents.io"),
                "https://news.ycombinator.com/item?id=501",
                "Staff AWS Bedrock & LangGraph Agent Engineer | $210k-$250k",
                "Solving runaway agent tool loops, token spikes, and DynamoDB throttling on AWS.",
                now.AddDays(-2),
                new PublicContact("Jordan Cole", "jordan@apexagents.io", null, ContactSource.HnDirectEmail, ContactConfidence.VerifiedPublic),
                SalaryBandHint: "$210k-$250k",
                HasVerifiedOrgProfile: true)
        };

        await using var provider = ServiceRegistration.BuildServiceProvider(
            o => o.DatabasePath = _dbPath,
            services =>
            {
                for (var i = services.Count - 1; i >= 0; i--)
                {
                    if (services[i].ServiceType == typeof(ISignalSource) || services[i].ServiceType == typeof(ICompanyEnricher))
                    {
                        services.RemoveAt(i);
                    }
                }

                services.AddSingleton<ISignalSource>(new StubSignalSource(stubSignals));
                services.AddSingleton<ICompanyEnricher>(new EmptyEnricher());
            });

        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var router = new CliCommandRouter(provider, stdout, stderr);

        // 1. Scan
        Assert.Equal(0, await router.ExecuteAsync(["scan", "--sources", "hn", "--no-enrich"], CancellationToken.None));
        Assert.Contains("1 leads upserted (1 new", stdout.ToString(), StringComparison.Ordinal);

        // 2. List & Draft & Show
        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await router.ExecuteAsync(["list", "--since-last-run"], CancellationToken.None));
        Assert.Contains("apexagents.io", stdout.ToString(), StringComparison.Ordinal);

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await router.ExecuteAsync(["draft", "apexagents.io"], CancellationToken.None));
        Assert.Contains("jordan@apexagents.io", stdout.ToString(), StringComparison.Ordinal);
        Assert.Contains("Hi Jordan,", stdout.ToString(), StringComparison.Ordinal);

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await router.ExecuteAsync(["show", "apexagents.io"], CancellationToken.None));
        Assert.Contains("ApexAgents", stdout.ToString(), StringComparison.Ordinal);

        // 3. Status + follow-up + export
        Assert.Equal(0, await router.ExecuteAsync(["status", "apexagents.io", "contacted", "--note", "Sent via Gmail", "--follow-up-days", "5"], CancellationToken.None));

        var htmlOut = Path.Combine(_tempDir, "out", "leads.html");
        var csvOut = Path.Combine(_tempDir, "out", "leads.csv");
        var mdOut = Path.Combine(_tempDir, "out", "leads.md");
        var jsonOut = Path.Combine(_tempDir, "out", "leads.json");
        Assert.Equal(0, await router.ExecuteAsync(["export", "--html", htmlOut, "--csv", csvOut, "--md", mdOut, "--json", jsonOut], CancellationToken.None));

        Assert.True(File.Exists(htmlOut));
        Assert.True(File.Exists(csvOut));
        Assert.True(File.Exists(mdOut));
        Assert.True(File.Exists(jsonOut));

        // 4. Import domains + permanent suppression
        var domainsFile = Path.Combine(_tempDir, "targets.txt");
        await File.WriteAllTextAsync(domainsFile, "targetone.io,Target One\n# comment\ninvalid_host\n");
        Assert.Equal(0, await router.ExecuteAsync(["import-domains", domainsFile, "--no-enrich"], CancellationToken.None));

        Assert.Equal(0, await router.ExecuteAsync(["status", "targetone.io", "dismissed", "--reason", "agency", "--block"], CancellationToken.None));

        stdout.GetStringBuilder().Clear();
        Assert.Equal(0, await router.ExecuteAsync(["due"], CancellationToken.None));
        Assert.Equal(0, await router.ExecuteAsync(["--help"], CancellationToken.None));
    }

    public void Dispose()
    {
        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }

    private static string FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "LeadRadar.sln")))
            {
                return dir.FullName;
            }

            dir = dir.Parent;
        }

        throw new InvalidOperationException("Could not locate LeadRadar.sln.");
    }
}
