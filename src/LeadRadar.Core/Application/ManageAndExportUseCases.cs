using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;

namespace LeadRadar.Core.Application;

/// <summary>
/// Manages querying, daily action queue (<c>due</c>), triage status updates, and permanent domain suppressions.
/// </summary>
public sealed class ManageLeadUseCase
{
    private readonly ILeadRepository _repository;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new <see cref="ManageLeadUseCase"/>.</summary>
    public ManageLeadUseCase(ILeadRepository repository, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _repository = repository;
        _timeProvider = timeProvider;
    }

    /// <summary>Queries leads matching optional status, offer, score, and delta filters.</summary>
    public async Task<IReadOnlyList<Lead>> ListAsync(LeadQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        await _repository.InitializeAsync(cancellationToken);
        return await _repository.QueryAsync(query, cancellationToken);
    }

    /// <summary>Returns overdue follow-ups and hot untriaged leads requiring human action today.</summary>
    public async Task<IReadOnlyList<Lead>> GetDueAsync(int maxHotNewLeads, CancellationToken cancellationToken)
    {
        await _repository.InitializeAsync(cancellationToken);
        return await _repository.GetDueAsync(_timeProvider.GetUtcNow(), Math.Clamp(maxHotNewLeads, 1, 50), cancellationToken);
    }

    /// <summary>Fetches a single lead by domain.</summary>
    public async Task<Lead?> GetByDomainAsync(CompanyDomain domain, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        await _repository.InitializeAsync(cancellationToken);
        return await _repository.GetByDomainAsync(domain, cancellationToken);
    }

    /// <summary>Updates human triage status, note, optional follow-up days, and optional permanent domain suppression.</summary>
    public async Task<Lead> UpdateStatusAsync(
        CompanyDomain domain,
        LeadStatus newStatus,
        string? note,
        int? followUpDays,
        DismissalReason dismissalReason,
        bool addSuppression,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        await _repository.InitializeAsync(cancellationToken);

        var existing = await _repository.GetByDomainAsync(domain, cancellationToken)
            ?? throw new KeyNotFoundException($"No lead found for domain '{domain.Value}'.");

        var now = _timeProvider.GetUtcNow();
        if (followUpDays.HasValue && followUpDays.Value < 0)
        {
            throw new ArgumentException("Option '--follow-up-days' must be >= 0 (use 0 to clear).", nameof(followUpDays));
        }

        var clearFollowUp = followUpDays == 0;
        DateTimeOffset? nextFollowUp = followUpDays.HasValue && followUpDays.Value > 0
            ? now.AddDays(followUpDays.Value)
            : null;

        var updated = existing.ApplyTriage(newStatus, note, nextFollowUp, dismissalReason, now, clearFollowUp);
        SuppressionEntry? suppression = null;

        if (addSuppression || (newStatus == LeadStatus.Dismissed && dismissalReason is DismissalReason.Agency or DismissalReason.FaangOrEnterprise))
        {
            var reason = dismissalReason == DismissalReason.None ? DismissalReason.Other : dismissalReason;
            suppression = new SuppressionEntry(domain.Value, reason, now, note);
        }

        await _repository.UpdateTriageAsync(updated, suppression, cancellationToken);
        return updated;
    }
}

/// <summary>
/// Exports filtered leads and latest scan-run delta via registered <see cref="IDigestRenderer"/> adapters.
/// </summary>
public sealed class ExportDigestUseCase
{
    private readonly ILeadRepository _repository;
    private readonly Dictionary<string, IDigestRenderer> _renderers;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new <see cref="ExportDigestUseCase"/>.</summary>
    public ExportDigestUseCase(
        ILeadRepository repository,
        IEnumerable<IDigestRenderer> renderers,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(renderers);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _repository = repository;
        _renderers = renderers.ToDictionary(r => r.Format, StringComparer.OrdinalIgnoreCase);
        _timeProvider = timeProvider;
    }

    /// <summary>Renders matching leads across one or more formats from a single consistent database snapshot.</summary>
    public async Task<IReadOnlyDictionary<string, (string Content, int LeadCount)>> RenderManyAsync(
        IEnumerable<string> formats,
        LeadQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(formats);
        ArgumentNullException.ThrowIfNull(query);

        var requested = formats.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        foreach (var fmt in requested)
        {
            if (!_renderers.ContainsKey(fmt))
            {
                throw new ArgumentException($"Unsupported export format '{fmt}'.", nameof(formats));
            }
        }

        await _repository.InitializeAsync(cancellationToken);
        var leads = await _repository.QueryAsync(query, cancellationToken);
        var latestRun = await _repository.GetLatestScanRunAsync(cancellationToken);
        var now = _timeProvider.GetUtcNow();

        var results = new Dictionary<string, (string Content, int LeadCount)>(StringComparer.OrdinalIgnoreCase);
        foreach (var fmt in requested)
        {
            results[fmt] = (_renderers[fmt].Render(leads, latestRun, now), leads.Count);
        }

        return results;
    }

    /// <summary>Renders matching leads in the requested format (<c>html</c>, <c>md</c>, <c>json</c>, <c>csv</c>).</summary>
    public async Task<(string Content, int LeadCount)> RenderAsync(
        string format,
        LeadQuery query,
        CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(format);
        var rendered = await RenderManyAsync([format], query, cancellationToken);
        return rendered[format];
    }
}
