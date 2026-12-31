using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;

namespace LeadRadar.Core.Application;

/// <summary>
/// Deeply enriches, scores, and persists a single target company domain on demand (for example, before a discovery call).
/// </summary>
public sealed class EnrichDomainUseCase
{
    private readonly ICompanyEnricher _enricher;
    private readonly ILeadRepository _repository;
    private readonly ScanSignalsUseCase _scanUseCase;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new <see cref="EnrichDomainUseCase"/>.</summary>
    public EnrichDomainUseCase(
        ICompanyEnricher enricher,
        ILeadRepository repository,
        ScanSignalsUseCase scanUseCase,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(enricher);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(scanUseCase);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _enricher = enricher;
        _repository = repository;
        _scanUseCase = scanUseCase;
        _timeProvider = timeProvider;
    }

    /// <summary>Enriches the specified domain and returns the resulting persisted <see cref="Lead"/> (or <see langword="null"/> if excluded/suppressed).</summary>
    public async Task<Lead?> ExecuteAsync(
        CompanyDomain domain,
        string? companyHint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        await _repository.InitializeAsync(cancellationToken);

        if (await _repository.IsSuppressedAsync(domain, cancellationToken))
        {
            return null;
        }

        var now = _timeProvider.GetUtcNow();
        var enrichedSignals = await _enricher.EnrichAsync(domain, companyHint, cancellationToken);
        var signals = new List<RawSignal>(enrichedSignals);
        var resolvedName = string.IsNullOrWhiteSpace(companyHint) ? domain.SuggestedAtsSlug : companyHint.Trim();

        if (signals.Count == 0)
        {
            signals.Add(new RawSignal(
                ExternalId: $"manual-{domain.Value}",
                SourceKind: SignalSourceKind.ManualImport,
                CompanyName: resolvedName,
                Domain: domain,
                SourceUrl: $"https://{domain.Value}",
                Title: $"Target domain profile for {resolvedName}",
                BodyText: $"Manual target domain import for {domain.Value}.",
                ObservedAt: now));
        }

        var existing = await _repository.GetByDomainAsync(domain, cancellationToken);
        var outcome = await _scanUseCase.ScoreAndUpsertCompanyAsync(
            domain,
            resolvedName,
            signals,
            existing,
            minScore: 0,
            observedAt: now,
            cancellationToken);

        return outcome?.Lead;
    }
}

/// <summary>
/// Result summary for a batch target-domain import operation.
/// </summary>
public sealed record ImportDomainsResult(
    int TotalLines,
    int ImportedOrUpdated,
    int SuppressedOrExcluded,
    int InvalidLines,
    IReadOnlyList<Lead> Leads);

/// <summary>
/// Imports a newline- or CSV-delimited list of target company domains, optionally enriching each via ATS/Statuspage/RSS.
/// </summary>
public sealed class ImportDomainsUseCase
{
    private readonly EnrichDomainUseCase _enrichUseCase;
    private readonly ILeadRepository _repository;
    private readonly ScanSignalsUseCase _scanUseCase;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new <see cref="ImportDomainsUseCase"/>.</summary>
    public ImportDomainsUseCase(
        EnrichDomainUseCase enrichUseCase,
        ILeadRepository repository,
        ScanSignalsUseCase scanUseCase,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(enrichUseCase);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(scanUseCase);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _enrichUseCase = enrichUseCase;
        _repository = repository;
        _scanUseCase = scanUseCase;
        _timeProvider = timeProvider;
    }

    /// <summary>Imports raw lines (supporting <c>domain</c> or <c>domain,Company Name</c> format).</summary>
    public async Task<ImportDomainsResult> ExecuteAsync(
        IEnumerable<string> lines,
        bool enrich,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lines);
        await _repository.InitializeAsync(cancellationToken);

        var lineList = lines.ToList();
        var imported = new List<Lead>();
        var seenDomains = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int invalid = 0, skipped = 0;

        foreach (var rawLine in lineList)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var line = rawLine.Trim();
            if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
            {
                continue;
            }

            var parts = line.Split(',', 2, StringSplitOptions.TrimEntries);
            var rawDomain = parts[0];
            var companyHint = parts.Length > 1 && !string.IsNullOrWhiteSpace(parts[1]) ? parts[1] : null;

            if (!CompanyDomain.TryParse(rawDomain, out var domain) || domain is null)
            {
                invalid++;
                continue;
            }

            if (!seenDomains.Add(domain.Value))
            {
                continue;
            }

            Lead? lead;
            if (enrich)
            {
                lead = await _enrichUseCase.ExecuteAsync(domain, companyHint, cancellationToken);
            }
            else
            {
                if (await _repository.IsSuppressedAsync(domain, cancellationToken))
                {
                    skipped++;
                    continue;
                }

                var now = _timeProvider.GetUtcNow();
                var name = companyHint ?? domain.SuggestedAtsSlug;
                var manual = new RawSignal(
                    $"manual-{domain.Value}",
                    SignalSourceKind.ManualImport,
                    name,
                    domain,
                    $"https://{domain.Value}",
                    $"Target account imported: {name}",
                    $"Target company domain {domain.Value} imported for watchlist monitoring.",
                    now);
                var existing = await _repository.GetByDomainAsync(domain, cancellationToken);
                var outcome = await _scanUseCase.ScoreAndUpsertCompanyAsync(domain, name, [manual], existing, 0, now, cancellationToken);
                lead = outcome?.Lead;
            }

            if (lead is null)
            {
                skipped++;
            }
            else
            {
                imported.Add(lead);
            }
        }

        return new ImportDomainsResult(lineList.Count, imported.Count, skipped, invalid, imported);
    }
}
