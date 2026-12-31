using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Infrastructure.Http;
using LeadRadar.Infrastructure.Serialization;
using LeadRadar.Infrastructure.Telemetry;

namespace LeadRadar.Infrastructure.Sources;

/// <summary>
/// Sanctioned Hacker News Algolia API source discovering the latest "Who is hiring?" thread and recent AWS/AI cost pain discussions.
/// </summary>
public sealed partial class HnAlgoliaSignalSource : ISignalSource
{
    private const string AlgoliaBase = "https://hn.algolia.com/api/v1";
    private readonly SafePublicHttpClient _httpClient;

    /// <summary>Initializes a new <see cref="HnAlgoliaSignalSource"/>.</summary>
    public HnAlgoliaSignalSource(SafePublicHttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    /// <inheritdoc />
    public string Name => "hn";

    /// <inheritdoc />
    public async Task<SignalSourceBatch> FetchAsync(SignalFetchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var activity = LeadRadarTelemetry.ActivitySource.StartActivity("source.hn.fetch");

        var signals = new List<RawSignal>();
        var warnings = new List<string>();
        var seenIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await FetchLatestWhoIsHiringAsync(request, signals, warnings, seenIds, cancellationToken);
        await FetchPainDiscussionsAsync(request, signals, warnings, seenIds, cancellationToken);

        LeadRadarTelemetry.SignalsFetchedCounter.Add(signals.Count);
        return new SignalSourceBatch(signals, warnings);
    }

    private async Task FetchLatestWhoIsHiringAsync(
        SignalFetchRequest request,
        List<RawSignal> signals,
        List<string> warnings,
        HashSet<string> seenIds,
        CancellationToken cancellationToken)
    {
        var storyListUri = new Uri($"{AlgoliaBase}/search_by_date?tags=story,author_whoishiring&hitsPerPage=5");
        var storyListResponse = await _httpClient.GetStringAsync(storyListUri, cancellationToken: cancellationToken);
        if (storyListResponse.StatusCode != HttpStatusCode.OK)
        {
            warnings.Add($"HN whoishiring lookup returned HTTP {(int)storyListResponse.StatusCode}.");
            return;
        }

        var storyList = JsonSerializer.Deserialize(storyListResponse.Body, LeadRadarJsonContext.Default.HnSearchResponseDto);
        var hiringStory = storyList?.Hits?.Find(h =>
            h.Title is not null &&
            h.Title.Contains("Who is hiring?", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(h.ObjectId));

        if (hiringStory?.ObjectId is null)
        {
            return;
        }

        var commentsUri = new Uri(
            $"{AlgoliaBase}/search_by_date?tags=comment,story_{Uri.EscapeDataString(hiringStory.ObjectId)}&hitsPerPage={Math.Clamp(request.Limit, 1, 100)}");
        var commentsResponse = await _httpClient.GetStringAsync(commentsUri, cancellationToken: cancellationToken);
        if (commentsResponse.StatusCode != HttpStatusCode.OK)
        {
            warnings.Add($"HN comments lookup returned HTTP {(int)commentsResponse.StatusCode}.");
            return;
        }

        var comments = JsonSerializer.Deserialize(commentsResponse.Body, LeadRadarJsonContext.Default.HnSearchResponseDto);
        if (comments?.Hits is null)
        {
            return;
        }

        foreach (var hit in comments.Hits)
        {
            if (string.IsNullOrWhiteSpace(hit.ObjectId) || string.IsNullOrWhiteSpace(hit.CommentText))
            {
                continue;
            }

            var createdAt = hit.CreatedAt ?? DateTimeOffset.UtcNow;
            if (createdAt < request.SinceUtc)
            {
                continue;
            }

            var plainText = StripHtml(hit.CommentText);
            if (!TryExtractCompanyAndDomain(plainText, out var companyName, out var domain) || domain is null)
            {
                continue;
            }

            if (!seenIds.Add(hit.ObjectId))
            {
                continue;
            }

            var firstLine = ExtractFirstLine(plainText);
            var contact = TryExtractDirectEmailContact(plainText, domain, hit.Author);
            var salary = TryExtractSalaryBand(plainText);

            signals.Add(new RawSignal(
                ExternalId: $"hn-{hit.ObjectId}",
                SourceKind: SignalSourceKind.HackerNewsHiring,
                CompanyName: companyName,
                Domain: domain,
                SourceUrl: $"https://news.ycombinator.com/item?id={hit.ObjectId}",
                Title: firstLine.Length <= 140 ? firstLine : $"{firstLine[..139]}…",
                BodyText: plainText,
                ObservedAt: createdAt,
                Contact: contact,
                SalaryBandHint: salary,
                HasVerifiedOrgProfile: false));
        }
    }

    private async Task FetchPainDiscussionsAsync(
        SignalFetchRequest request,
        List<RawSignal> signals,
        List<string> warnings,
        HashSet<string> seenIds,
        CancellationToken cancellationToken)
    {
        var sinceEpoch = request.SinceUtc.ToUnixTimeSeconds();
        var query = Uri.EscapeDataString("\"runaway agent\" OR \"aws bill\" OR \"bedrock\" OR \"langgraph\" OR \"nat gateway\" OR \"llm cost\"");
        var uri = new Uri(
            $"{AlgoliaBase}/search_by_date?query={query}&tags=(story,comment)&numericFilters=created_at_i>{sinceEpoch}&hitsPerPage={Math.Clamp(request.Limit, 1, 50)}");

        var response = await _httpClient.GetStringAsync(uri, cancellationToken: cancellationToken);
        if (response.StatusCode != HttpStatusCode.OK)
        {
            warnings.Add($"HN pain search returned HTTP {(int)response.StatusCode}.");
            return;
        }

        var parsed = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.HnSearchResponseDto);
        if (parsed?.Hits is null)
        {
            return;
        }

        foreach (var hit in parsed.Hits)
        {
            if (string.IsNullOrWhiteSpace(hit.ObjectId) || !seenIds.Add(hit.ObjectId))
            {
                continue;
            }

            var rawBody = hit.CommentText ?? hit.StoryText ?? hit.Title ?? string.Empty;
            var plainText = StripHtml(rawBody);
            CompanyDomain? domain = null;

            if (!string.IsNullOrWhiteSpace(hit.Url) && CompanyDomain.TryParse(hit.Url, out var urlDomain))
            {
                domain = urlDomain;
            }
            else if (TryExtractCompanyAndDomain(plainText, out _, out var textDomain))
            {
                domain = textDomain;
            }

            if (domain is null)
            {
                continue;
            }

            var title = !string.IsNullOrWhiteSpace(hit.Title) ? hit.Title.Trim() : ExtractFirstLine(plainText);
            if (string.IsNullOrWhiteSpace(title))
            {
                continue;
            }

            signals.Add(new RawSignal(
                ExternalId: $"hn-{hit.ObjectId}",
                SourceKind: SignalSourceKind.HackerNewsPain,
                CompanyName: domain.SuggestedAtsSlug,
                Domain: domain,
                SourceUrl: $"https://news.ycombinator.com/item?id={hit.ObjectId}",
                Title: title.Length <= 140 ? title : $"{title[..139]}…",
                BodyText: plainText,
                ObservedAt: hit.CreatedAt ?? DateTimeOffset.UtcNow,
                Contact: TryExtractDirectEmailContact(plainText, domain, hit.Author)));
        }
    }

    internal static string StripHtml(string html)
    {
        var withBreaks = HtmlBreakRegex().Replace(html, "\n");
        var stripped = HtmlTagRegex().Replace(withBreaks, " ");
        return WebUtility.HtmlDecode(stripped).Trim();
    }

    private static bool TryExtractCompanyAndDomain(string plainText, out string companyName, out CompanyDomain? domain)
    {
        companyName = string.Empty;
        domain = null;

        // First look for explicit URLs in the post.
        foreach (Match match in UrlRegex().Matches(plainText))
        {
            if (CompanyDomain.TryParse(match.Value, out var parsed) && parsed is not null)
            {
                domain = parsed;
                break;
            }
        }

        // Fall back to explicit corporate email domains when no URL was listed.
        if (domain is null)
        {
            foreach (Match match in EmailRegex().Matches(plainText))
            {
                if (CompanyDomain.TryParse(match.Value, out var parsed) && parsed is not null)
                {
                    domain = parsed;
                    break;
                }
            }
        }

        if (domain is null)
        {
            return false;
        }

        var firstLine = ExtractFirstLine(plainText);
        var pipeIdx = firstLine.IndexOf('|', StringComparison.Ordinal);
        if (pipeIdx is > 1 and <= 64)
        {
            var headerName = firstLine[..pipeIdx].Trim();
            var parenIdx = headerName.IndexOf('(', StringComparison.Ordinal);
            if (parenIdx > 1)
            {
                headerName = headerName[..parenIdx].Trim();
            }

            if (!string.IsNullOrWhiteSpace(headerName))
            {
                companyName = headerName;
                return true;
            }
        }

        companyName = domain.SuggestedAtsSlug;
        return true;
    }

    private static PublicContact? TryExtractDirectEmailContact(string plainText, CompanyDomain companyDomain, string? hnAuthor)
    {
        foreach (Match match in EmailRegex().Matches(plainText))
        {
            var email = match.Value.Trim().ToLowerInvariant();
            if (PublicContact.IsRoleOrAbuseInbox(email))
            {
                continue;
            }

            if (CompanyDomain.TryParse(email, out var emailDomain) &&
                emailDomain is not null &&
                emailDomain.Value.Equals(companyDomain.Value, StringComparison.OrdinalIgnoreCase))
            {
                var profileUrl = !string.IsNullOrWhiteSpace(hnAuthor)
                    ? $"https://news.ycombinator.com/user?id={Uri.EscapeDataString(hnAuthor)}"
                    : null;

                return new PublicContact(
                    Name: null,
                    Email: email,
                    ProfileUrl: profileUrl,
                    Source: ContactSource.HnDirectEmail,
                    Confidence: ContactConfidence.VerifiedPublic);
            }
        }

        return null;
    }

    private static string? TryExtractSalaryBand(string plainText)
    {
        var match = SalaryRegex().Match(plainText);
        return match.Success ? match.Value.Trim() : null;
    }

    private static string ExtractFirstLine(string text)
    {
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            var trimmed = line.Trim();
            if (!string.IsNullOrWhiteSpace(trimmed))
            {
                return trimmed;
            }
        }

        return string.Empty;
    }

    [GeneratedRegex(@"<(?:p|br|div|li)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"<[^>]+>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"https?://[^\s<>""'\)\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\$\d{2,3}(?:,\d{3}|[kK])(?:\s*[-–to]+\s*\$?\d{2,3}(?:,\d{3}|[kK]))?", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex SalaryRegex();
}
