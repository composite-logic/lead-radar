using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Xml;
using System.Xml.Linq;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Infrastructure.Http;
using LeadRadar.Infrastructure.Telemetry;

namespace LeadRadar.Infrastructure.Sources;

/// <summary>
/// XXE-safe RSS 2.0 &amp; Atom watchlist source respecting <c>robots.txt</c> and SSRF IP pinning.
/// </summary>
public sealed class RssWatchlistSignalSource : ISignalSource
{
    private readonly SafePublicHttpClient _httpClient;
    private readonly IRobotsPolicyChecker _robotsChecker;

    /// <summary>Initializes a new <see cref="RssWatchlistSignalSource"/>.</summary>
    public RssWatchlistSignalSource(SafePublicHttpClient httpClient, IRobotsPolicyChecker robotsChecker)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(robotsChecker);

        _httpClient = httpClient;
        _robotsChecker = robotsChecker;
    }

    /// <inheritdoc />
    public string Name => "rss";

    /// <inheritdoc />
    public async Task<SignalSourceBatch> FetchAsync(SignalFetchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var activity = LeadRadarTelemetry.ActivitySource.StartActivity("source.rss.fetch");

        var signals = new List<RawSignal>();
        var warnings = new List<string>();

        foreach (var rawFeedUrl in request.WatchlistFeeds)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!Uri.TryCreate(rawFeedUrl, UriKind.Absolute, out var feedUri))
            {
                warnings.Add($"Invalid RSS watchlist URL '{rawFeedUrl}' skipped.");
                continue;
            }

            try
            {
                if (!await _robotsChecker.IsAllowedAsync(feedUri, cancellationToken))
                {
                    warnings.Add($"robots.txt disallows fetching feed '{feedUri}'.");
                    continue;
                }

                var response = await _httpClient.GetStringAsync(feedUri, cancellationToken: cancellationToken);
                if (response.StatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.Body))
                {
                    warnings.Add($"Feed '{feedUri}' returned HTTP {(int)response.StatusCode}.");
                    continue;
                }

                var items = ParseFeedXml(response.Body, feedUri, SignalSourceKind.RssWatchlist, request.SinceUtc, request.Limit);
                signals.AddRange(items);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex) when (ex is not OutOfMemoryException)
            {
                warnings.Add($"Feed '{feedUri}' failed: {ex.Message}");
            }
        }

        LeadRadarTelemetry.SignalsFetchedCounter.Add(signals.Count);
        return new SignalSourceBatch(signals, warnings);
    }

    /// <summary>
    /// Parses RSS 2.0 or Atom XML securely with DTDs prohibited and no external XML resolver.
    /// </summary>
    public static IReadOnlyList<RawSignal> ParseFeedXml(
        string xml,
        Uri feedUri,
        SignalSourceKind sourceKind,
        DateTimeOffset sinceUtc,
        int maxItems,
        CompanyDomain? forcedDomain = null,
        string? forcedCompanyName = null)
    {
        ArgumentNullException.ThrowIfNull(feedUri);
        if (string.IsNullOrWhiteSpace(xml))
        {
            return [];
        }

        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 1024,
            MaxCharactersInDocument = 1_048_576,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true
        };

        XDocument doc;
        using (var stringReader = new StringReader(xml))
        using (var xmlReader = XmlReader.Create(stringReader, settings))
        {
            doc = XDocument.Load(xmlReader);
        }

        var root = doc.Root;
        if (root is null)
        {
            return [];
        }

        var results = new List<RawSignal>();

        if (root.Name.LocalName.Equals("rss", StringComparison.OrdinalIgnoreCase))
        {
            var channel = root.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("channel", StringComparison.OrdinalIgnoreCase));
            var channelTitle = forcedCompanyName ?? channel?.Elements().FirstOrDefault(e => e.Name.LocalName.Equals("title", StringComparison.OrdinalIgnoreCase))?.Value?.Trim();

            foreach (var item in channel?.Elements().Where(e => e.Name.LocalName.Equals("item", StringComparison.OrdinalIgnoreCase)) ?? [])
            {
                var title = GetChildValue(item, "title");
                var link = GetChildValue(item, "link") ?? feedUri.AbsoluteUri;
                var description = GetChildValue(item, "description") ?? GetChildValue(item, "encoded") ?? string.Empty;
                var pubDateRaw = GetChildValue(item, "pubDate") ?? GetChildValue(item, "date");
                var observedAt = ParseDateOrUtcNow(pubDateRaw);

                if (observedAt < sinceUtc || string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var domain = forcedDomain;
                if (domain is null && !CompanyDomain.TryParse(link, out domain) && !CompanyDomain.TryParse(feedUri.AbsoluteUri, out domain))
                {
                    continue;
                }

                if (domain is null)
                {
                    continue;
                }

                var cleanDesc = HnAlgoliaSignalSource.StripHtml(description);
                results.Add(new RawSignal(
                    ExternalId: $"rss-{ComputeShortHash(link + "|" + title)}",
                    SourceKind: sourceKind,
                    CompanyName: string.IsNullOrWhiteSpace(channelTitle) ? domain.SuggestedAtsSlug : channelTitle,
                    Domain: domain,
                    SourceUrl: link,
                    Title: title.Trim(),
                    BodyText: string.IsNullOrWhiteSpace(cleanDesc) ? title.Trim() : cleanDesc,
                    ObservedAt: observedAt));

                if (results.Count >= maxItems)
                {
                    break;
                }
            }
        }
        else if (root.Name.LocalName.Equals("feed", StringComparison.OrdinalIgnoreCase))
        {
            var feedTitle = forcedCompanyName ?? GetChildValue(root, "title");
            foreach (var entry in root.Elements().Where(e => e.Name.LocalName.Equals("entry", StringComparison.OrdinalIgnoreCase)))
            {
                var title = GetChildValue(entry, "title");
                var link = entry.Elements()
                    .FirstOrDefault(e => e.Name.LocalName.Equals("link", StringComparison.OrdinalIgnoreCase))
                    ?.Attribute("href")?.Value
                    ?? feedUri.AbsoluteUri;
                var summary = GetChildValue(entry, "summary") ?? GetChildValue(entry, "content") ?? string.Empty;
                var updatedRaw = GetChildValue(entry, "updated") ?? GetChildValue(entry, "published");
                var observedAt = ParseDateOrUtcNow(updatedRaw);

                if (observedAt < sinceUtc || string.IsNullOrWhiteSpace(title))
                {
                    continue;
                }

                var domain = forcedDomain;
                if (domain is null && !CompanyDomain.TryParse(link, out domain) && !CompanyDomain.TryParse(feedUri.AbsoluteUri, out domain))
                {
                    continue;
                }

                if (domain is null)
                {
                    continue;
                }

                var cleanSummary = HnAlgoliaSignalSource.StripHtml(summary);
                results.Add(new RawSignal(
                    ExternalId: $"atom-{ComputeShortHash(link + "|" + title)}",
                    SourceKind: sourceKind,
                    CompanyName: string.IsNullOrWhiteSpace(feedTitle) ? domain.SuggestedAtsSlug : feedTitle,
                    Domain: domain,
                    SourceUrl: link,
                    Title: title.Trim(),
                    BodyText: string.IsNullOrWhiteSpace(cleanSummary) ? title.Trim() : cleanSummary,
                    ObservedAt: observedAt));

                if (results.Count >= maxItems)
                {
                    break;
                }
            }
        }

        return results;
    }

    private static string? GetChildValue(XElement parent, string localName) =>
        parent.Elements().FirstOrDefault(e => e.Name.LocalName.Equals(localName, StringComparison.OrdinalIgnoreCase))?.Value;

    private static DateTimeOffset ParseDateOrUtcNow(string? raw)
    {
        if (!string.IsNullOrWhiteSpace(raw) &&
            DateTimeOffset.TryParse(raw.Trim(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var parsed))
        {
            return parsed.ToUniversalTime();
        }

        return DateTimeOffset.UtcNow;
    }

    private static string ComputeShortHash(string input)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(input));
        return Convert.ToHexString(hash)[..16].ToLowerInvariant();
    }
}
