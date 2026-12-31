using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Core.Scoring;

namespace LeadRadar.Core.Application;

/// <summary>
/// Bounded <see cref="Channel{T}"/> async pipeline orchestrating concurrent signal ingestion, suppression filtering, enrichment, scoring, delta computation, and SQLite upsert.
/// </summary>
public sealed class ScanSignalsUseCase
{
    private readonly IReadOnlyList<ISignalSource> _sources;
    private readonly ICompanyEnricher _enricher;
    private readonly ILeadRepository _repository;
    private readonly IcpScoringEngine _scoringEngine;
    private readonly IBriefSynthesizer _briefSynthesizer;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new <see cref="ScanSignalsUseCase"/>.
    /// </summary>
    public ScanSignalsUseCase(
        IEnumerable<ISignalSource> sources,
        ICompanyEnricher enricher,
        ILeadRepository repository,
        IcpScoringEngine scoringEngine,
        IBriefSynthesizer briefSynthesizer,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(sources);
        ArgumentNullException.ThrowIfNull(enricher);
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(scoringEngine);
        ArgumentNullException.ThrowIfNull(briefSynthesizer);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _sources = sources.ToList();
        _enricher = enricher;
        _repository = repository;
        _scoringEngine = scoringEngine;
        _briefSynthesizer = briefSynthesizer;
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Executes a complete multi-source signal scan and records a <see cref="ScanRun"/> delta summary.
    /// </summary>
    public async Task<ScanRun> ExecuteAsync(ScanOptions options, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(options);
        cancellationToken.ThrowIfCancellationRequested();

        await _repository.InitializeAsync(cancellationToken);

        var startedAt = _timeProvider.GetUtcNow();
        var runId = $"run-{startedAt.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}";
        var requestedSources = options.Sources.Count > 0
            ? options.Sources
            : _sources.Select(s => s.Name).ToList();

        var selectedSources = _sources
            .Where(s => requestedSources.Contains(s.Name, StringComparer.OrdinalIgnoreCase))
            .ToList();

        var warnings = new ConcurrentBag<string>();
        foreach (var req in requestedSources)
        {
            if (!selectedSources.Any(s => s.Name.Equals(req, StringComparison.OrdinalIgnoreCase)))
            {
                warnings.Add($"Unknown signal source '{req}' ignored.");
            }
        }

        var fetchRequest = new SignalFetchRequest(
            SinceUtc: startedAt.AddDays(-Math.Clamp(options.SinceDays, 1, 3650)),
            Limit: Math.Clamp(options.LimitPerSource, 1, 200),
            WatchlistFeeds: options.WatchlistFeeds ?? []);

        // Bounded Channel<RawSignal> decouples concurrent source producers from domain aggregation with backpressure.
        var channel = Channel.CreateBounded<RawSignal>(new BoundedChannelOptions(256)
        {
            FullMode = BoundedChannelFullMode.Wait,
            SingleReader = true,
            SingleWriter = false
        });

        using var pipelineCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var groupedByDomain = new Dictionary<CompanyDomain, List<RawSignal>>();
        var signalsIngested = 0;

        var consumerTask = Task.Run(async () =>
        {
            try
            {
                await foreach (var signal in channel.Reader.ReadAllAsync(pipelineCts.Token))
                {
                    if (signal is null || signal.Domain is null)
                    {
                        continue;
                    }

                    signalsIngested++;
                    if (!groupedByDomain.TryGetValue(signal.Domain, out var bucket))
                    {
                        bucket = [];
                        groupedByDomain[signal.Domain] = bucket;
                    }

                    bucket.Add(signal);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                channel.Writer.TryComplete(ex);
                await pipelineCts.CancelAsync();
                throw;
            }
        }, pipelineCts.Token);

        var producerTasks = selectedSources.Select(source => ProduceFromSourceAsync(source, fetchRequest, channel.Writer, warnings, pipelineCts.Token)).ToArray();

        try
        {
            await Task.WhenAll(producerTasks);
        }
        finally
        {
            channel.Writer.TryComplete();
        }

        await consumerTask;

        var events = new ConcurrentBag<ScanRunEvent>();
        var touchedDomains = new ConcurrentBag<string>();
        var suppressedSkipped = 0;
        var leadsUpserted = 0;
        var newLeadsCount = 0;
        var scoreJumpCount = 0;

        using var enrichGate = new SemaphoreSlim(Math.Clamp(options.MaxConcurrency, 1, 8));
        var domainWorkTasks = groupedByDomain.Select(async kvp =>
        {
            await enrichGate.WaitAsync(cancellationToken);
            try
            {
                var domain = kvp.Key;
                var signals = kvp.Value;

                if (await _repository.IsSuppressedAsync(domain, cancellationToken))
                {
                    Interlocked.Increment(ref suppressedSkipped);
                    return;
                }

                var companyHint = PickBestCompanyName(signals, domain);
                if (options.EnrichDomains)
                {
                    try
                    {
                        var enriched = await _enricher.EnrichAsync(domain, companyHint, cancellationToken);
                        if (enriched.Count > 0)
                        {
                            signals = [.. signals, .. enriched];
                        }
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception ex) when (ex is not OutOfMemoryException)
                    {
                        warnings.Add($"Enrichment failed for {domain.Value}: {ex.Message}");
                    }
                }

                var existing = await _repository.GetByDomainAsync(domain, cancellationToken);
                var result = await ScoreAndUpsertCompanyAsync(
                    domain,
                    companyHint,
                    signals,
                    existing,
                    options.MinScore,
                    startedAt,
                    cancellationToken);

                if (result is not null)
                {
                    touchedDomains.Add(domain.Value);
                    Interlocked.Increment(ref leadsUpserted);
                    if (result.DeltaEvent is not null)
                    {
                        events.Add(result.DeltaEvent);
                        if (result.DeltaEvent.DeltaKind == ScanDeltaKind.NewLead)
                        {
                            Interlocked.Increment(ref newLeadsCount);
                        }
                        else if (result.DeltaEvent.DeltaKind == ScanDeltaKind.ScoreJump)
                        {
                            Interlocked.Increment(ref scoreJumpCount);
                        }
                    }
                }
            }
            finally
            {
                enrichGate.Release();
            }
        }).ToArray();

        await Task.WhenAll(domainWorkTasks);

        var run = new ScanRun(
            RunId: runId,
            StartedAt: startedAt,
            CompletedAt: _timeProvider.GetUtcNow(),
            SourcesRequested: requestedSources.ToList(),
            SignalsIngested: signalsIngested,
            LeadsUpserted: leadsUpserted,
            SuppressedSkipped: suppressedSkipped,
            NewLeadsCount: newLeadsCount,
            ScoreJumpCount: scoreJumpCount,
            SourceWarnings: warnings.OrderBy(w => w, StringComparer.Ordinal).ToList(),
            Events: events.OrderByDescending(e => e.NewScore).ToList());

        await _repository.SaveScanRunAsync(run, touchedDomains.Distinct(StringComparer.OrdinalIgnoreCase).ToList(), cancellationToken);
        return run;
    }

    internal async Task<UpsertOutcome?> ScoreAndUpsertCompanyAsync(
        CompanyDomain domain,
        string companyName,
        IReadOnlyList<RawSignal> incomingSignals,
        Lead? existing,
        int minScore,
        DateTimeOffset observedAt,
        CancellationToken cancellationToken)
    {
        var dedupSignals = incomingSignals
            .GroupBy(s => $"{s.SourceKind}:{s.ExternalId}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(s => s.ObservedAt).First())
            .ToList();

        // Include previously stored citations with full persisted metadata so cross-run scoring never degrades.
        var allScoringSignals = new List<RawSignal>(dedupSignals);
        if (existing is not null)
        {
            var existingVerifiedContact = existing.Contacts
                .FirstOrDefault(c => c.Confidence == ContactConfidence.VerifiedPublic);

            var seenKeys = new HashSet<string>(
                dedupSignals.Select(s => $"{s.SourceKind}:{s.ExternalId}"),
                StringComparer.OrdinalIgnoreCase);

            foreach (var oldCit in existing.Citations)
            {
                var key = $"{oldCit.SourceKind}:{oldCit.SignalExternalId}";
                if (seenKeys.Add(key))
                {
                    allScoringSignals.Add(new RawSignal(
                        oldCit.SignalExternalId,
                        oldCit.SourceKind,
                        existing.CompanyName,
                        domain,
                        oldCit.SourceUrl,
                        oldCit.Title,
                        string.IsNullOrWhiteSpace(oldCit.FullText) ? oldCit.Excerpt : oldCit.FullText,
                        oldCit.ObservedAt,
                        Contact: existingVerifiedContact,
                        OpenAiAwsRoleCount: oldCit.OpenAiAwsRoleCount,
                        SalaryBandHint: oldCit.SalaryBandHint,
                        HasVerifiedOrgProfile: oldCit.HasVerifiedOrgProfile));
                }
            }
        }

        var (score, offerTrack) = _scoringEngine.Evaluate(allScoringSignals);
        if (score.IsExcluded)
        {
            return null;
        }

        if (existing is null && score.Total < minScore)
        {
            return null;
        }

        var newCitations = dedupSignals.Select(_scoringEngine.BuildCitation).ToList();
        var mergedCitations = (existing?.Citations ?? [])
            .Concat(newCitations)
            .GroupBy(c => $"{c.SourceKind}:{c.SignalExternalId}", StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(c => c.ObservedAt).First())
            .OrderByDescending(c => c.ObservedAt)
            .ToList();

        var mergedContacts = MergeContacts(
            (existing?.Contacts ?? []).Concat(dedupSignals.Where(s => s.Contact is not null).Select(s => s.Contact!)));

        var brief = await _briefSynthesizer.SynthesizeAsync(companyName, domain, offerTrack, score, mergedCitations, cancellationToken);
        var draft = OutreachDraftBuilder.Build(companyName, domain, offerTrack, score, brief, mergedCitations, mergedContacts);

        Lead savedLead;
        ScanRunEvent? deltaEvent = null;

        if (existing is null)
        {
            savedLead = Lead.CreateNew(domain, companyName, offerTrack, score, brief, draft, mergedCitations, mergedContacts, observedAt);
            deltaEvent = new ScanRunEvent(domain, ScanDeltaKind.NewLead, 0, score.Total, $"New lead ({OfferTrackMetadata.GetSlug(offerTrack)}): {score.Total}/100");
        }
        else
        {
            var prevCitationCount = existing.Citations.Count;
            savedLead = existing.MergeRefresh(companyName, offerTrack, score, brief, draft, mergedCitations, mergedContacts, observedAt);

            if (savedLead.LastScoreDelta >= 10)
            {
                deltaEvent = new ScanRunEvent(domain, ScanDeltaKind.ScoreJump, existing.Score.Total, score.Total, $"Score jumped +{savedLead.LastScoreDelta} ({existing.Score.Total} -> {score.Total})");
            }
            else if (mergedCitations.Count > prevCitationCount)
            {
                deltaEvent = new ScanRunEvent(domain, ScanDeltaKind.NewEvidence, existing.Score.Total, score.Total, $"Added {mergedCitations.Count - prevCitationCount} new citation(s)");
            }
        }

        await _repository.UpsertScannedLeadAsync(savedLead, cancellationToken);
        return new UpsertOutcome(savedLead, deltaEvent);
    }

    private static List<PublicContact> MergeContacts(IEnumerable<PublicContact> candidates)
    {
        var valid = candidates
            .Where(c => string.IsNullOrWhiteSpace(c.Email) || !PublicContact.IsRoleOrAbuseInbox(c.Email))
            .ToList();

        var merged = new List<PublicContact>();
        var byKey = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

        foreach (var c in valid)
        {
            var key = !string.IsNullOrWhiteSpace(c.Email)
                ? $"email:{c.Email.Trim().ToLowerInvariant()}"
                : $"profile:{c.ProfileUrl?.Trim().ToLowerInvariant() ?? c.Name?.Trim().ToLowerInvariant() ?? string.Empty}";

            if (byKey.TryGetValue(key, out var idx))
            {
                var prev = merged[idx];
                merged[idx] = prev with
                {
                    Name = !string.IsNullOrWhiteSpace(prev.Name) ? prev.Name : c.Name,
                    Email = !string.IsNullOrWhiteSpace(prev.Email) ? prev.Email : c.Email,
                    ProfileUrl = !string.IsNullOrWhiteSpace(prev.ProfileUrl) ? prev.ProfileUrl : c.ProfileUrl,
                    Confidence = c.Confidence < prev.Confidence ? c.Confidence : prev.Confidence
                };
            }
            else
            {
                byKey[key] = merged.Count;
                merged.Add(c);
            }
        }

        return merged;
    }

    private static async Task ProduceFromSourceAsync(
        ISignalSource source,
        SignalFetchRequest request,
        ChannelWriter<RawSignal> writer,
        ConcurrentBag<string> warnings,
        CancellationToken cancellationToken)
    {
        try
        {
            var batch = await source.FetchAsync(request, cancellationToken);
            foreach (var warning in batch.Warnings)
            {
                warnings.Add($"[{source.Name}] {warning}");
            }

            foreach (var signal in batch.Signals)
            {
                await writer.WriteAsync(signal, cancellationToken);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            warnings.Add($"Source '{source.Name}' failed: {ex.Message}");
        }
    }

    private static string PickBestCompanyName(IReadOnlyList<RawSignal> signals, CompanyDomain domain)
    {
        var candidate = signals
            .Select(s => s.CompanyName?.Trim())
            .FirstOrDefault(n => !string.IsNullOrWhiteSpace(n) && !n.Equals(domain.Value, StringComparison.OrdinalIgnoreCase));

        return candidate ?? domain.SuggestedAtsSlug;
    }

    internal sealed record UpsertOutcome(Lead Lead, ScanRunEvent? DeltaEvent);
}
