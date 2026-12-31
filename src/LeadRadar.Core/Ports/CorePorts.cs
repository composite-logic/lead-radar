using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;

namespace LeadRadar.Core.Ports;

/// <summary>
/// Query parameters passed to an <see cref="ISignalSource"/> during a scan run.
/// </summary>
public sealed record SignalFetchRequest(
    DateTimeOffset SinceUtc,
    int Limit,
    IReadOnlyList<string> WatchlistFeeds);

/// <summary>
/// Batch of normalized raw signals and non-fatal warnings emitted by an <see cref="ISignalSource"/>.
/// </summary>
public sealed record SignalSourceBatch(
    IReadOnlyList<RawSignal> Signals,
    IReadOnlyList<string> Warnings);

/// <summary>
/// Narrow ISP port representing a single sanctioned public signal source (HN, GitHub, RSS, etc.).
/// </summary>
public interface ISignalSource
{
    /// <summary>Short lowercase source name used in CLI filtering (e.g., <c>hn</c>, <c>github</c>, <c>rss</c>).</summary>
    string Name { get; }

    /// <summary>Fetches recent public signals without throwing on transient rate limits whenever partial results exist.</summary>
    Task<SignalSourceBatch> FetchAsync(SignalFetchRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// Enriches a canonical <see cref="CompanyDomain"/> with public ATS job boards, Statuspage JSON, and engineering feeds.
/// </summary>
public interface ICompanyEnricher
{
    /// <summary>Fetches corroborating public signals for a single company domain.</summary>
    Task<IReadOnlyList<RawSignal>> EnrichAsync(
        CompanyDomain domain,
        string? companyHint,
        CancellationToken cancellationToken);
}

/// <summary>
/// Synthesizes a grounded 3-bullet hypothesis of pain from verified citations.
/// </summary>
public interface IBriefSynthesizer
{
    /// <summary>Produces a <see cref="PainBrief"/> from observed company evidence.</summary>
    Task<PainBrief> SynthesizeAsync(
        string companyName,
        CompanyDomain domain,
        OfferTrack offerTrack,
        LeadScore score,
        IReadOnlyList<EvidenceCitation> citations,
        CancellationToken cancellationToken);
}

/// <summary>
/// Evaluates per-host <c>robots.txt</c> permissions before polite public HTTP enrichment.
/// </summary>
public interface IRobotsPolicyChecker
{
    /// <summary>Returns <see langword="true"/> if the given URL is permitted under the target host's <c>robots.txt</c>.</summary>
    Task<bool> IsAllowedAsync(Uri targetUri, CancellationToken cancellationToken);
}

/// <summary>
/// Filter criteria for querying persisted leads.
/// </summary>
public sealed record LeadQuery(
    int? MinScore = null,
    IReadOnlyList<LeadStatus>? Statuses = null,
    OfferTrack? OfferTrack = null,
    bool OnlySinceLastRun = false,
    int? Limit = null);

/// <summary>
/// Persistence port for leads, suppressions, and scan-run delta history.
/// </summary>
public interface ILeadRepository
{
    /// <summary>Ensures database schema and migrations are applied idempotently.</summary>
    Task InitializeAsync(CancellationToken cancellationToken);

    /// <summary>Retrieves a single persisted lead by its canonical domain.</summary>
    Task<Lead?> GetByDomainAsync(CompanyDomain domain, CancellationToken cancellationToken);

    /// <summary>Queries leads matching the specified filters ordered by descending score.</summary>
    Task<IReadOnlyList<Lead>> QueryAsync(LeadQuery query, CancellationToken cancellationToken);

    /// <summary>Returns overdue follow-ups plus top untriaged high-score leads for daily action.</summary>
    Task<IReadOnlyList<Lead>> GetDueAsync(DateTimeOffset asOf, int maxHotNewLeads, CancellationToken cancellationToken);

    /// <summary>Idempotently inserts or updates a scanned lead without overwriting concurrent human triage columns.</summary>
    Task UpsertScannedLeadAsync(Lead lead, CancellationToken cancellationToken);

    /// <summary>Atomically updates human triage status, notes, follow-up date, and optional permanent domain suppression.</summary>
    Task UpdateTriageAsync(Lead lead, SuppressionEntry? suppression, CancellationToken cancellationToken);

    /// <summary>Returns <see langword="true"/> when the domain matches a persisted suppression rule.</summary>
    Task<bool> IsSuppressedAsync(CompanyDomain domain, CancellationToken cancellationToken);

    /// <summary>Persists a permanent domain suppression entry.</summary>
    Task AddSuppressionAsync(SuppressionEntry entry, CancellationToken cancellationToken);

    /// <summary>Lists all active suppression entries.</summary>
    Task<IReadOnlyList<SuppressionEntry>> ListSuppressionsAsync(CancellationToken cancellationToken);

    /// <summary>Records an executed scan run, its delta events, and atomically clears stale delta flags on leads untouched by this run.</summary>
    Task SaveScanRunAsync(ScanRun run, IReadOnlyCollection<string> touchedDomains, CancellationToken cancellationToken);

    /// <summary>Returns the most recent scan run, if any.</summary>
    Task<ScanRun?> GetLatestScanRunAsync(CancellationToken cancellationToken);
}

/// <summary>
/// Renders a list of leads and optional latest scan-run delta into a specific export format (HTML, Markdown, JSON, CSV).
/// </summary>
public interface IDigestRenderer
{
    /// <summary>Format identifier (e.g., <c>html</c>, <c>md</c>, <c>json</c>, <c>csv</c>).</summary>
    string Format { get; }

    /// <summary>Renders the digest payload.</summary>
    string Render(IReadOnlyList<Lead> leads, ScanRun? latestRun, DateTimeOffset generatedAt);
}
