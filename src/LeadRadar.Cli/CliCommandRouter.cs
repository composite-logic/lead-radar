using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Application;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Playbook;
using LeadRadar.Core.Ports;
using LeadRadar.Core.Scoring;
using LeadRadar.Infrastructure.Playbook;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;

namespace LeadRadar.Cli;

/// <summary>
/// AOT-safe CLI router supporting all 10 Lead Radar workflows (<c>scan</c>, <c>enrich</c>, <c>import-domains</c>, <c>list</c>, <c>due</c>, <c>show</c>, <c>draft</c>, <c>status</c>, <c>export</c>, <c>eval</c>).
/// </summary>
public sealed class CliCommandRouter
{
    private readonly IServiceProvider _services;
    private readonly TextWriter _stdout;
    private readonly TextWriter _stderr;

    /// <summary>Initializes a new <see cref="CliCommandRouter"/>.</summary>
    public CliCommandRouter(IServiceProvider services, TextWriter stdout, TextWriter stderr)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(stdout);
        ArgumentNullException.ThrowIfNull(stderr);

        _services = services;
        _stdout = stdout;
        _stderr = stderr;
    }

    /// <summary>Executes the requested CLI command and returns a POSIX exit code.</summary>
    public async Task<int> ExecuteAsync(string[] args, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(args);

        try
        {
            var (command, positionals, options) = ParseArgs(args);
            if (string.IsNullOrEmpty(command) || command is "help" or "-h" or "--help" || options.ContainsKey("help"))
            {
                PrintUsage();
                return 0;
            }

            return command.ToLowerInvariant() switch
            {
                "scan" => await RunScanAsync(options, cancellationToken),
                "enrich" => await RunEnrichAsync(positionals, options, cancellationToken),
                "import-domains" => await RunImportDomainsAsync(positionals, options, cancellationToken),
                "list" => await RunListAsync(options, cancellationToken),
                "due" => await RunDueAsync(options, cancellationToken),
                "show" => await RunShowAsync(positionals, cancellationToken),
                "draft" => await RunDraftAsync(positionals, cancellationToken),
                "status" => await RunStatusAsync(positionals, options, cancellationToken),
                "export" => await RunExportAsync(options, cancellationToken),
                "eval" => RunEval(options),
                _ => UnknownCommand(command)
            };
        }
        catch (OperationCanceledException)
        {
            await _stderr.WriteLineAsync("Operation canceled.");
            return 130;
        }
        catch (Exception ex) when (ex is ArgumentException or KeyNotFoundException or IOException or InvalidOperationException or JsonException or SqliteException)
        {
            await _stderr.WriteLineAsync($"Error: {ex.Message}");
            return 1;
        }
    }

    private async Task<int> RunScanAsync(Dictionary<string, string> options, CancellationToken ct)
    {
        var sources = options.TryGetValue("sources", out var rawSources) && !string.IsNullOrWhiteSpace(rawSources)
            ? rawSources.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            : ["hn", "github"];

        var enrich = !options.ContainsKey("no-enrich");
        var sinceDays = ParseIntOption(options, "since-days", 30);
        var minScore = ParseIntOption(options, "min-score", 40);
        var limit = ParseIntOption(options, "limit", 50);

        var playbook = _services.GetRequiredService<RadarPlaybook>();
        var feeds = new List<string>(playbook.RssWatchlistFeeds);
        if (options.TryGetValue("feeds", out var feedsPath) && !string.IsNullOrWhiteSpace(feedsPath))
        {
            var lines = await File.ReadAllLinesAsync(feedsPath, ct);
            feeds.AddRange(lines.Select(l => l.Trim()).Where(l => !string.IsNullOrEmpty(l) && !l.StartsWith('#')));
        }

        var useCase = _services.GetRequiredService<ScanSignalsUseCase>();
        var run = await useCase.ExecuteAsync(
            new ScanOptions(sources, enrich, sinceDays, minScore, limit, feeds),
            ct);

        await _stdout.WriteLineAsync(
            $"Scan complete ({run.RunId}): {run.SignalsIngested} signals -> {run.LeadsUpserted} leads upserted " +
            $"({run.NewLeadsCount} new, {run.ScoreJumpCount} score jumps, {run.SuppressedSkipped} suppressed skipped).");

        foreach (var ev in run.Events.Take(10))
        {
            await _stdout.WriteLineAsync($"  [{ev.DeltaKind}] {ev.Domain.Value}: {ev.Summary}");
        }

        foreach (var warning in run.SourceWarnings)
        {
            await _stderr.WriteLineAsync($"Warning: {warning}");
        }

        return 0;
    }

    private async Task<int> RunEnrichAsync(List<string> positionals, Dictionary<string, string> options, CancellationToken ct)
    {
        if (positionals.Count < 1)
        {
            await _stderr.WriteLineAsync("Usage: lead-radar enrich <domain> [--company \"Acme Corp\"]");
            return 2;
        }

        var domain = CompanyDomain.Parse(positionals[0]);
        options.TryGetValue("company", out var companyHint);
        var useCase = _services.GetRequiredService<EnrichDomainUseCase>();
        var lead = await useCase.ExecuteAsync(domain, companyHint, ct);

        if (lead is null)
        {
            await _stdout.WriteLineAsync($"Domain '{domain.Value}' is excluded by ICP policy or permanently suppressed.");
            return 0;
        }

        PrintLeadDetail(lead);
        return 0;
    }

    private async Task<int> RunImportDomainsAsync(List<string> positionals, Dictionary<string, string> options, CancellationToken ct)
    {
        if (positionals.Count < 1)
        {
            await _stderr.WriteLineAsync("Usage: lead-radar import-domains <file> [--enrich | --no-enrich]");
            return 2;
        }

        var filePath = positionals[0];
        if (!File.Exists(filePath))
        {
            throw new FileNotFoundException($"Domains file not found: '{filePath}'.", filePath);
        }

        var enrich = !options.ContainsKey("no-enrich");
        var lines = await File.ReadAllLinesAsync(filePath, ct);
        var useCase = _services.GetRequiredService<ImportDomainsUseCase>();
        var result = await useCase.ExecuteAsync(lines, enrich, ct);

        await _stdout.WriteLineAsync(
            $"Imported/updated {result.ImportedOrUpdated} domain(s) (skipped/suppressed={result.SuppressedOrExcluded}, invalid={result.InvalidLines}).");

        foreach (var lead in result.Leads.OrderByDescending(l => l.Score.Total))
        {
            await _stdout.WriteLineAsync(
                $"  {lead.Score.Total,3}/100 | {lead.Domain.Value,-26} | {OfferTrackMetadata.GetSlug(lead.OfferTrack),-10} | {lead.CompanyName}");
        }

        return 0;
    }

    private async Task<int> RunListAsync(Dictionary<string, string> options, CancellationToken ct)
    {
        var query = BuildQuery(options);
        var useCase = _services.GetRequiredService<ManageLeadUseCase>();
        var leads = await useCase.ListAsync(query, ct);

        if (leads.Count == 0)
        {
            await _stdout.WriteLineAsync("No matching leads found.");
            return 0;
        }

        await _stdout.WriteLineAsync("SCORE | DELTA | STATUS    | OFFER      | DOMAIN                     | COMPANY");
        await _stdout.WriteLineAsync(new string('-', 94));
        foreach (var lead in leads)
        {
            var delta = lead.IsNewSinceLastRun ? "NEW  " : (lead.LastScoreDelta >= 10 ? $"+{lead.LastScoreDelta,-4}" : "     ");
            await _stdout.WriteLineAsync(
                $"{lead.Score.Total,5} | {delta} | {lead.Status,-9} | {OfferTrackMetadata.GetSlug(lead.OfferTrack),-10} | {lead.Domain.Value,-26} | {lead.CompanyName}");
        }

        return 0;
    }

    private async Task<int> RunDueAsync(Dictionary<string, string> options, CancellationToken ct)
    {
        var maxNew = ParseIntOption(options, "max-new", 5);
        var useCase = _services.GetRequiredService<ManageLeadUseCase>();
        var due = await useCase.GetDueAsync(maxNew, ct);

        if (due.Count == 0)
        {
            await _stdout.WriteLineAsync("No follow-ups due and no hot untriaged leads right now.");
            return 0;
        }

        await _stdout.WriteLineAsync($"Action Queue ({due.Count} lead(s)):");
        foreach (var lead in due)
        {
            var reason = lead.NextFollowUpAt.HasValue
                ? $"FOLLOW-UP DUE ({lead.NextFollowUpAt.Value.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)})"
                : "HOT NEW LEAD";
            await _stdout.WriteLineAsync(
                $"  [{reason}] {lead.Score.Total}/100 | {lead.Domain.Value} ({lead.CompanyName}) -> {OfferTrackMetadata.GetDisplayName(lead.OfferTrack)}");
        }

        return 0;
    }

    private async Task<int> RunShowAsync(List<string> positionals, CancellationToken ct)
    {
        if (positionals.Count < 1)
        {
            await _stderr.WriteLineAsync("Usage: lead-radar show <domain>");
            return 2;
        }

        var domain = CompanyDomain.Parse(positionals[0]);
        var useCase = _services.GetRequiredService<ManageLeadUseCase>();
        var lead = await useCase.GetByDomainAsync(domain, ct)
            ?? throw new KeyNotFoundException($"No lead found for domain '{domain.Value}'.");

        PrintLeadDetail(lead);
        return 0;
    }

    private async Task<int> RunDraftAsync(List<string> positionals, CancellationToken ct)
    {
        if (positionals.Count < 1)
        {
            await _stderr.WriteLineAsync("Usage: lead-radar draft <domain>");
            return 2;
        }

        var domain = CompanyDomain.Parse(positionals[0]);
        var useCase = _services.GetRequiredService<ManageLeadUseCase>();
        var lead = await useCase.GetByDomainAsync(domain, ct)
            ?? throw new KeyNotFoundException($"No lead found for domain '{domain.Value}'.");

        await _stdout.WriteLineAsync("=== HUMAN-REVIEW GMAIL OUTREACH DRAFT ===");
        await _stdout.WriteLineAsync($"To:      {lead.Draft.RecipientEmail ?? "(discover manually in LinkedIn / company site)"}");
        await _stdout.WriteLineAsync($"Offer:   {OfferTrackMetadata.GetDisplayName(lead.OfferTrack)}");
        await _stdout.WriteLineAsync($"Subject: {lead.Draft.Subject}");
        await _stdout.WriteLineAsync();
        await _stdout.WriteLineAsync(lead.Draft.Body);
        await _stdout.WriteLineAsync();
        await _stdout.WriteLineAsync("Verified Evidence URLs:");
        foreach (var url in lead.Draft.CitedUrls)
        {
            await _stdout.WriteLineAsync($"  - {url}");
        }

        return 0;
    }

    private async Task<int> RunStatusAsync(List<string> positionals, Dictionary<string, string> options, CancellationToken ct)
    {
        if (positionals.Count < 2)
        {
            await _stderr.WriteLineAsync("Usage: lead-radar status <domain> <new|reviewed|drafted|contacted|snoozed|dismissed> [--note \"...\"] [--follow-up-days 5] [--reason agency|faang|too-small|not-aws] [--block]");
            return 2;
        }

        var domain = CompanyDomain.Parse(positionals[0]);
        if (!LeadStatusTransitions.TryParseStatus(positionals[1], out var newStatus))
        {
            throw new ArgumentException($"Invalid status '{positionals[1]}'.");
        }

        options.TryGetValue("note", out var note);
        int? followUpDays = options.ContainsKey("follow-up-days") ? ParseIntOption(options, "follow-up-days", 5) : null;

        var reason = DismissalReason.None;
        if (options.TryGetValue("reason", out var rawReason) && !LeadStatusTransitions.TryParseReason(rawReason, out reason))
        {
            throw new ArgumentException($"Invalid dismissal reason '{rawReason}'.");
        }

        var block = options.ContainsKey("block");
        var useCase = _services.GetRequiredService<ManageLeadUseCase>();
        var updated = await useCase.UpdateStatusAsync(domain, newStatus, note, followUpDays, reason, block, ct);

        await _stdout.WriteLineAsync(
            $"Updated {updated.Domain.Value} -> {updated.Status}" +
            (updated.NextFollowUpAt.HasValue ? $" (follow-up {updated.NextFollowUpAt.Value.ToUniversalTime():yyyy-MM-dd})" : string.Empty) +
            (block ? " [PERMANENTLY SUPPRESSED]" : string.Empty));
        return 0;
    }

    private async Task<int> RunExportAsync(Dictionary<string, string> options, CancellationToken ct)
    {
        var query = BuildQuery(options);
        var useCase = _services.GetRequiredService<ExportDigestUseCase>();
        var outputs = new List<(string Format, string Path)>();

        foreach (var fmt in new[] { "html", "md", "json", "csv" })
        {
            if (options.TryGetValue(fmt, out var path) && !string.IsNullOrWhiteSpace(path))
            {
                outputs.Add((fmt, path));
            }
        }

        if (outputs.Count == 0)
        {
            outputs.Add(("html", Path.Combine("out", "leads.html")));
        }

        var renderedByFormat = await useCase.RenderManyAsync(outputs.Select(o => o.Format), query, ct);
        foreach (var (fmt, path) in outputs)
        {
            var (content, count) = renderedByFormat[fmt];
            var fullPath = Path.GetFullPath(path);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }

            await File.WriteAllTextAsync(fullPath, content, ct);
            await _stdout.WriteLineAsync($"Exported {count} lead(s) ({fmt.ToUpperInvariant()}) -> {fullPath}");
        }

        return 0;
    }

    private int RunEval(Dictionary<string, string> options)
    {
        var benchmarkPath = options.TryGetValue("benchmark", out var custom) && !string.IsNullOrWhiteSpace(custom)
            ? custom
            : Path.Combine("benchmarks", "golden-signals.json");

        var (cases, referenceNow, minScore) = GoldenBenchmarkLoader.Load(benchmarkPath);
        var playbook = _services.GetRequiredService<RadarPlaybook>();
        var engine = new IcpScoringEngine(playbook, new StaticTimeProvider(referenceNow));
        var report = GoldenEvalRunner.Run(engine, cases, minScore);

        _stdout.WriteLine($"Golden Eval ({benchmarkPath}) — Playbook: {playbook.Name} v{playbook.Version}");
        _stdout.WriteLine(
            $"  Cases: {report.TotalCases} | TP: {report.TruePositives} | TN: {report.TrueNegatives} | FP: {report.FalsePositives} | FN: {report.FalseNegatives}");
        _stdout.WriteLine(
            $"  Precision: {report.Precision:P1} | Recall: {report.Recall:P1} | Offer Accuracy: {report.OfferAccuracy:P1} | Gate: {(report.Passed ? "PASS" : "FAIL")}");

        foreach (var failed in report.Results.Where(r => !r.Passed))
        {
            _stderr.WriteLine($"  FAIL [{failed.CaseId}]: {failed.FailureReason}");
        }

        return report.Passed ? 0 : 1;
    }

    private void PrintLeadDetail(Lead lead)
    {
        _stdout.WriteLine($"{lead.CompanyName} ({lead.Domain.Value}) — {lead.Score.Total}/100 [{lead.Status}]");
        _stdout.WriteLine($"  Offer Track: {OfferTrackMetadata.GetDisplayName(lead.OfferTrack)}");
        _stdout.WriteLine($"  Breakdown:   Pain={lead.Score.PainScore} + CoOcc={lead.Score.CoOccurrenceBonus} + Triang={lead.Score.TriangulationBonus} + ICP={lead.Score.IcpFitScore} + Offer={lead.Score.OfferFitScore} (Recency x{lead.Score.RecencyMultiplier:0.00})");
        if (lead.TechStackTags.Count > 0)
        {
            _stdout.WriteLine($"  Tech Stack:  {string.Join(", ", lead.TechStackTags)}");
        }

        if (lead.Contacts.Count > 0)
        {
            foreach (var c in lead.Contacts)
            {
                _stdout.WriteLine($"  Contact:     {c.Name ?? "(unnamed)"} <{c.Email ?? "no-email"}> ({c.Source}, {c.Confidence}) {c.ProfileUrl}");
            }
        }

        _stdout.WriteLine("  Hypothesis of Pain:");
        foreach (var b in lead.Brief.HypothesisBullets)
        {
            _stdout.WriteLine($"    * {b}");
        }

        _stdout.WriteLine($"  Citations ({lead.Citations.Count}):");
        foreach (var c in lead.Citations)
        {
            _stdout.WriteLine($"    - [{c.SourceKind}] {c.Title} ({c.ObservedAt:yyyy-MM-dd}) -> {c.SourceUrl}");
        }
    }

    private static LeadQuery BuildQuery(Dictionary<string, string> options)
    {
        int? minScore = options.ContainsKey("min-score") ? ParseIntOption(options, "min-score", 0) : null;
        int? limit = options.ContainsKey("limit") ? ParseIntOption(options, "limit", 50) : null;
        var onlyDelta = options.ContainsKey("since-last-run");

        IReadOnlyList<LeadStatus>? statuses = null;
        if (options.TryGetValue("status", out var rawStatuses) && !string.IsNullOrWhiteSpace(rawStatuses))
        {
            var list = new List<LeadStatus>();
            foreach (var token in rawStatuses.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                if (!LeadStatusTransitions.TryParseStatus(token, out var st))
                {
                    throw new ArgumentException($"Invalid status filter '{token}'.");
                }

                list.Add(st);
            }

            statuses = list;
        }

        OfferTrack? offerTrack = null;
        if (options.TryGetValue("offer", out var rawOffer) && !string.IsNullOrWhiteSpace(rawOffer))
        {
            if (!OfferTrackMetadata.TryParse(rawOffer, out var parsedOffer))
            {
                throw new ArgumentException($"Invalid offer filter '{rawOffer}'. Expected diagnostic|sprint|meterhold.");
            }

            offerTrack = parsedOffer;
        }

        return new LeadQuery(minScore, statuses, offerTrack, onlyDelta, limit);
    }

    private int UnknownCommand(string command)
    {
        _stderr.WriteLine($"Unknown command '{command}'. Run 'lead-radar --help' for usage.");
        return 2;
    }

    private void PrintUsage()
    {
        _stdout.WriteLine("Composite Logic — Lead Radar (.NET 10 Signal Intelligence CLI)");
        _stdout.WriteLine();
        _stdout.WriteLine("Commands:");
        _stdout.WriteLine("  scan            [--sources hn,github,rss] [--no-enrich] [--since-days 30] [--min-score 40] [--limit 50] [--feeds <file>]");
        _stdout.WriteLine("  enrich          <domain> [--company \"Name\"]");
        _stdout.WriteLine("  import-domains  <file> [--no-enrich]");
        _stdout.WriteLine("  list            [--status new,reviewed] [--offer diagnostic|sprint|meterhold] [--min-score 40] [--since-last-run] [--limit 25]");
        _stdout.WriteLine("  due             [--max-new 5]");
        _stdout.WriteLine("  show            <domain>");
        _stdout.WriteLine("  draft           <domain>");
        _stdout.WriteLine("  status          <domain> <new|reviewed|drafted|contacted|snoozed|dismissed> [--note \"...\"] [--follow-up-days 5] [--reason ...] [--block]");
        _stdout.WriteLine("  export          [--html out/leads.html] [--md out/leads.md] [--json out/leads.json] [--csv out/leads.csv] [--since-last-run]");
        _stdout.WriteLine("  eval            [--benchmark benchmarks/golden-signals.json]");
        _stdout.WriteLine();
        _stdout.WriteLine("Global flags: --db <path>  --playbook <path>");
    }

    internal static (string Command, List<string> Positionals, Dictionary<string, string> Options) ParseArgs(string[] args)
    {
        var command = string.Empty;
        var positionals = new List<string>();
        var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < args.Length; i++)
        {
            var token = args[i];
            if (token.StartsWith("--", StringComparison.Ordinal))
            {
                var key = token[2..];
                var eqIndex = key.IndexOf('=', StringComparison.Ordinal);
                if (eqIndex > 0)
                {
                    options[key[..eqIndex]] = key[(eqIndex + 1)..];
                }
                else if (IsBooleanFlag(key))
                {
                    options[key] = "true";
                }
                else if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal))
                {
                    options[key] = args[++i];
                }
                else
                {
                    throw new ArgumentException($"Option '--{key}' requires a value.");
                }
            }
            else if (string.IsNullOrEmpty(command))
            {
                command = token;
            }
            else
            {
                positionals.Add(token);
            }
        }

        return (command, positionals, options);
    }

    private static bool IsBooleanFlag(string key) =>
        key.Equals("enrich", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("no-enrich", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("since-last-run", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("block", StringComparison.OrdinalIgnoreCase) ||
        key.Equals("help", StringComparison.OrdinalIgnoreCase);

    private static int ParseIntOption(Dictionary<string, string> options, string key, int fallback)
    {
        if (!options.TryGetValue(key, out var raw))
        {
            return fallback;
        }

        if (!int.TryParse(raw, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new ArgumentException($"Option '--{key}' requires an integer value, got '{raw}'.");
        }

        return parsed;
    }

    private sealed class StaticTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
