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
/// Sanctioned Hacker News Algolia API source discovering top-level "Who is hiring?" posts and recent AWS/AI cost pain discussions.
/// </summary>
public sealed partial class HnAlgoliaSignalSource : ISignalSource
{
    private const string AlgoliaBase = "https://hn.algolia.com/api/v1";

    private static readonly string[] PainSearchPhrases =
    [
        "\"runaway agent\"",
        "\"aws bill\"",
        "\"amazon bedrock\"",
        "langgraph",
        "\"nat gateway\"",
        "\"llm cost\""
    ];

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

        HnSearchResponseDto? storyList;
        try
        {
            storyList = JsonSerializer.Deserialize(storyListResponse.Body, LeadRadarJsonContext.Default.HnSearchResponseDto);
        }
        catch (JsonException ex)
        {
            warnings.Add($"HN whoishiring JSON parse failed: {ex.Message}");
            return;
        }

        var hiringStory = storyList?.Hits?.Find(h =>
            h.Title is not null &&
            h.Title.Contains("Who is hiring?", StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(h.ObjectId));

        if (hiringStory?.ObjectId is null)
        {
            return;
        }

        _ = long.TryParse(hiringStory.ObjectId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var storyIdLong);
        var maxPages = Math.Clamp((request.Limit + 99) / 100, 1, 3);
        var addedFromHiring = 0;

        for (var page = 0; page < maxPages && addedFromHiring < request.Limit; page++)
        {
            var hitsPerPage = Math.Clamp(request.Limit, 1, 100);
            var commentsUri = new Uri(
                $"{AlgoliaBase}/search_by_date?tags=comment,story_{Uri.EscapeDataString(hiringStory.ObjectId)}&hitsPerPage={hitsPerPage}&page={page}");
            var commentsResponse = await _httpClient.GetStringAsync(commentsUri, cancellationToken: cancellationToken);
            if (commentsResponse.StatusCode != HttpStatusCode.OK)
            {
                warnings.Add($"HN comments lookup returned HTTP {(int)commentsResponse.StatusCode}.");
                break;
            }

            HnSearchResponseDto? comments;
            try
            {
                comments = JsonSerializer.Deserialize(commentsResponse.Body, LeadRadarJsonContext.Default.HnSearchResponseDto);
            }
            catch (JsonException ex)
            {
                warnings.Add($"HN comments JSON parse failed: {ex.Message}");
                break;
            }

            if (comments?.Hits is null || comments.Hits.Count == 0)
            {
                break;
            }

            foreach (var hit in comments.Hits)
            {
                if (string.IsNullOrWhiteSpace(hit.ObjectId) || string.IsNullOrWhiteSpace(hit.CommentText))
                {
                    continue;
                }

                // Skip nested replies so only top-level company job postings are parsed.
                if (storyIdLong > 0 && hit.ParentId.HasValue && hit.ParentId.Value != storyIdLong)
                {
                    continue;
                }

                var createdAt = hit.CreatedAt ?? DateTimeOffset.MinValue;
                if (createdAt < request.SinceUtc)
                {
                    continue;
                }

                var hrefUrls = ExtractHrefUrls(hit.CommentText);
                var plainText = StripHtml(hit.CommentText);
                if (!TryExtractCompanyAndDomain(plainText, hrefUrls, out var companyName, out var domain) || domain is null)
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

                addedFromHiring++;
                if (addedFromHiring >= request.Limit)
                {
                    break;
                }
            }

            if (comments.Hits.Count < hitsPerPage)
            {
                break;
            }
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
        var perPhraseLimit = Math.Clamp(request.Limit / PainSearchPhrases.Length + 2, 3, 25);
        var addedFromPain = 0;

        foreach (var phrase in PainSearchPhrases)
        {
            if (addedFromPain >= request.Limit)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var uri = new Uri(
                $"{AlgoliaBase}/search_by_date?query={Uri.EscapeDataString(phrase)}&tags=(story,comment)&numericFilters=created_at_i>{sinceEpoch}&hitsPerPage={perPhraseLimit}");

            var response = await _httpClient.GetStringAsync(uri, cancellationToken: cancellationToken);
            if (response.StatusCode != HttpStatusCode.OK)
            {
                warnings.Add($"HN pain search ({phrase}) returned HTTP {(int)response.StatusCode}.");
                continue;
            }

            HnSearchResponseDto? parsed;
            try
            {
                parsed = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.HnSearchResponseDto);
            }
            catch (JsonException ex)
            {
                warnings.Add($"HN pain JSON parse failed ({phrase}): {ex.Message}");
                continue;
            }

            if (parsed?.Hits is null)
            {
                continue;
            }

            foreach (var hit in parsed.Hits)
            {
                if (string.IsNullOrWhiteSpace(hit.ObjectId) || !seenIds.Add(hit.ObjectId))
                {
                    continue;
                }

                var createdAt = hit.CreatedAt ?? DateTimeOffset.MinValue;
                if (createdAt < request.SinceUtc)
                {
                    continue;
                }

                var rawBody = hit.CommentText ?? hit.StoryText ?? hit.Title ?? string.Empty;
                var hrefUrls = ExtractHrefUrls(rawBody);
                var plainText = StripHtml(rawBody);
                CompanyDomain? domain = null;

                if (!string.IsNullOrWhiteSpace(hit.Url) && CompanyDomain.TryParse(hit.Url, out var urlDomain))
                {
                    domain = urlDomain;
                }
                else if (TryExtractCompanyAndDomain(plainText, hrefUrls, out _, out var textDomain))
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
                    ObservedAt: createdAt,
                    Contact: TryExtractDirectEmailContact(plainText, domain, hit.Author)));

                addedFromPain++;
                if (addedFromPain >= request.Limit)
                {
                    break;
                }
            }
        }
    }

    /// <summary>
    /// Strips script/style blocks and real HTML tags while preserving math comparisons (e.g., <c>latency &lt; 50ms</c>) and handling entity-encoded HTML cleanly.
    /// </summary>
    internal static string StripHtml(string html, bool decodeBeforeStripping = false)
    {
        if (string.IsNullOrWhiteSpace(html))
        {
            return string.Empty;
        }

        var working = decodeBeforeStripping ? WebUtility.HtmlDecode(html) : html;
        working = ScriptStyleRegex().Replace(working, " ");
        working = HtmlBreakRegex().Replace(working, "\n");
        working = HtmlTagRegex().Replace(working, " ");
        return WebUtility.HtmlDecode(working).Trim();
    }

    internal static List<string> ExtractHrefUrls(string html)
    {
        var urls = new List<string>();
        if (string.IsNullOrWhiteSpace(html))
        {
            return urls;
        }

        foreach (Match match in HrefRegex().Matches(html))
        {
            var raw = WebUtility.HtmlDecode(match.Groups[1].Value).Trim();
            if (!string.IsNullOrWhiteSpace(raw))
            {
                urls.Add(raw);
            }
        }

        return urls;
    }

    private static bool TryExtractCompanyAndDomain(
        string plainText,
        IReadOnlyList<string> hrefUrls,
        out string companyName,
        out CompanyDomain? domain)
    {
        companyName = string.Empty;
        domain = null;

        // 1. Prefer explicit anchor href URLs preserved before HTML stripping.
        foreach (var href in hrefUrls)
        {
            if (CompanyDomain.TryParse(href, out var parsed) && parsed is not null)
            {
                domain = parsed;
                break;
            }
        }

        // 2. Fall back to plain-text URLs.
        if (domain is null)
        {
            foreach (Match match in UrlRegex().Matches(plainText))
            {
                if (CompanyDomain.TryParse(match.Value, out var parsed) && parsed is not null)
                {
                    domain = parsed;
                    break;
                }
            }
        }

        // 3. Fall back to explicit corporate email domains when no URL was listed.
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

    [GeneratedRegex(@"<(script|style)\b[^>]*>[\s\S]*?</\1>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex ScriptStyleRegex();

    [GeneratedRegex(@"<(?:p|br|div|li)\b[^>]*>", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex HtmlBreakRegex();

    [GeneratedRegex(@"</?[a-zA-Z!][^\n>]*>", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex HtmlTagRegex();

    [GeneratedRegex(@"href\s*=\s*[""'](https?://[^""']+)[""']", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex HrefRegex();

    [GeneratedRegex(@"https?://[^\s<>""'\)\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex UrlRegex();

    [GeneratedRegex(@"[a-zA-Z0-9._%+\-]+@[a-zA-Z0-9.\-]+\.[a-zA-Z]{2,}", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex EmailRegex();

    [GeneratedRegex(@"\$\d{2,3}(?:,\d{3}|[kK])\s*(?:-|–|\bto\b)\s*\$?\d{2,3}(?:,\d{3}|[kK])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex SalaryRegex();
}
