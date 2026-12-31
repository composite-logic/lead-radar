using System;
using System.Collections.Generic;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Infrastructure.Http;
using LeadRadar.Infrastructure.Serialization;
using LeadRadar.Infrastructure.Sources;
using LeadRadar.Infrastructure.Telemetry;

namespace LeadRadar.Infrastructure.Enrichment;

/// <summary>
/// Enriches a target <see cref="CompanyDomain"/> via official ATS JSON boards (Greenhouse/Lever/Ashby), Atlassian Statuspage JSON, and <c>robots.txt</c>-compliant engineering RSS/Atom feeds.
/// </summary>
public sealed class PublicDomainEnricher : ICompanyEnricher
{
    private static readonly string[] BlogFeedPaths =
    [
        "/blog/rss.xml",
        "/feed",
        "/rss.xml",
        "/atom.xml"
    ];

    private readonly SafePublicHttpClient _httpClient;
    private readonly IRobotsPolicyChecker _robotsChecker;
    private readonly AtsBoardClient _atsBoardClient;
    private readonly TimeProvider _timeProvider;

    /// <summary>Initializes a new <see cref="PublicDomainEnricher"/>.</summary>
    public PublicDomainEnricher(
        SafePublicHttpClient httpClient,
        IRobotsPolicyChecker robotsChecker,
        AtsBoardClient atsBoardClient,
        TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(robotsChecker);
        ArgumentNullException.ThrowIfNull(atsBoardClient);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _httpClient = httpClient;
        _robotsChecker = robotsChecker;
        _atsBoardClient = atsBoardClient;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<RawSignal>> EnrichAsync(
        CompanyDomain domain,
        string? companyHint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        using var activity = LeadRadarTelemetry.ActivitySource.StartActivity("enrich.domain");
        activity?.SetTag("leadradar.domain", domain.Value);

        var signals = new List<RawSignal>();
        var companyName = string.IsNullOrWhiteSpace(companyHint) ? domain.SuggestedAtsSlug : companyHint.Trim();

        // 1. Official public ATS board JSON (Greenhouse -> Lever -> Ashby)
        var atsSignal = await _atsBoardClient.TryFetchBoardSignalAsync(domain, companyName, cancellationToken);
        if (atsSignal is not null)
        {
            signals.Add(atsSignal);
        }

        // 2. Public Atlassian Statuspage JSON (recent 30-day operational stress)
        var incidents = await TryFetchStatuspageIncidentsAsync(domain, companyName, cancellationToken);
        signals.AddRange(incidents);

        // 3. Public engineering blog RSS/Atom (strictly honoring robots.txt)
        var blogSignals = await TryFetchEngineeringBlogAsync(domain, companyName, cancellationToken);
        signals.AddRange(blogSignals);

        return signals;
    }

    private async Task<List<RawSignal>> TryFetchStatuspageIncidentsAsync(
        CompanyDomain domain,
        string companyName,
        CancellationToken cancellationToken)
    {
        var results = new List<RawSignal>();
        var statusUri = new Uri($"https://status.{domain.Value}/api/v2/incidents.json");

        try
        {
            var response = await _httpClient.GetStringAsync(statusUri, cancellationToken: cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.Body))
            {
                return results;
            }

            var parsed = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.StatuspageIncidentsResponseDto);
            if (parsed?.Incidents is null)
            {
                return results;
            }

            var cutoff = _timeProvider.GetUtcNow().AddDays(-30);
            foreach (var inc in parsed.Incidents)
            {
                if (string.IsNullOrWhiteSpace(inc.Id) || string.IsNullOrWhiteSpace(inc.Name))
                {
                    continue;
                }

                // Skip planned maintenance and zero-impact informational notices.
                if (string.Equals(inc.Impact, "none", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(inc.Status, "scheduled", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!inc.CreatedAt.HasValue || inc.CreatedAt.Value < cutoff)
                {
                    continue;
                }

                var createdAt = inc.CreatedAt.Value;

                results.Add(new RawSignal(
                    ExternalId: $"status-{domain.Value}-{inc.Id}",
                    SourceKind: SignalSourceKind.StatuspageIncident,
                    CompanyName: companyName,
                    Domain: domain,
                    SourceUrl: string.IsNullOrWhiteSpace(inc.Shortlink) ? $"https://status.{domain.Value}" : inc.Shortlink,
                    Title: $"Statuspage ({inc.Impact ?? "incident"}): {inc.Name.Trim()}",
                    BodyText: $"Recent statuspage incident '{inc.Name}' (impact={inc.Impact}, status={inc.Status}).",
                    ObservedAt: createdAt));

                if (results.Count >= 3)
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Most companies do not expose a Statuspage subdomain; treat missing/unreachable as non-fatal.
        }

        return results;
    }

    private async Task<List<RawSignal>> TryFetchEngineeringBlogAsync(
        CompanyDomain domain,
        string companyName,
        CancellationToken cancellationToken)
    {
        var cutoff = _timeProvider.GetUtcNow().AddDays(-60);
        foreach (var path in BlogFeedPaths)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var feedUri = new Uri($"https://{domain.Value}{path}");

            try
            {
                if (!await _robotsChecker.IsAllowedAsync(feedUri, cancellationToken))
                {
                    continue;
                }

                var response = await _httpClient.GetStringAsync(feedUri, cancellationToken: cancellationToken);
                if (response.StatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.Body))
                {
                    continue;
                }

                var trimmed = response.Body.TrimStart();
                if (!trimmed.StartsWith('<'))
                {
                    continue;
                }

                var items = RssWatchlistSignalSource.ParseFeedXml(
                    response.Body,
                    feedUri,
                    SignalSourceKind.EngineeringBlog,
                    cutoff,
                    maxItems: 3,
                    forcedDomain: domain,
                    forcedCompanyName: companyName);

                if (items.Count > 0)
                {
                    return [.. items];
                }
            }
            catch (OperationCanceledException) { throw; }
            catch (SsrfBlockedException) { return []; }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                // Continue probing fallback public feed paths.
            }
        }

        return [];
    }
}
