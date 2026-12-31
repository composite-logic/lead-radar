using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.Net;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Infrastructure.Http;
using LeadRadar.Infrastructure.Serialization;
using LeadRadar.Infrastructure.Telemetry;

namespace LeadRadar.Infrastructure.Sources;

/// <summary>
/// Sanctioned GitHub REST Search &amp; Organization API signal source with <c>advanced_search=true</c>, ETag caching, rate-limit resilience, and verified domain attribution.
/// </summary>
public sealed class GitHubSignalSource : ISignalSource
{
    private const string GitHubApiBase = "https://api.github.com";

    private static readonly string[] SearchQueries =
    [
        "(\"runaway agent\" OR \"infinite loop\" OR \"retry storm\") (\"langgraph\" OR \"amazon bedrock\" OR \"aws bedrock\" OR \"llm\") is:issue",
        "(\"token spike\" OR \"llm cost\" OR \"spend cap\" OR \"ai bill\") (\"aws\" OR \"bedrock\" OR \"openai\" OR \"anthropic\") is:issue",
        "(\"nat gateway\" OR \"dynamodb throttling\" OR \"aws bill\") (\"aws\" OR \"finops\" OR \"cloud cost\") is:issue"
    ];

    private readonly SafePublicHttpClient _httpClient;
    private readonly string? _token;
    private readonly ConcurrentDictionary<string, string> _etagCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, GitHubOrgDto?> _orgCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, GitHubUserDto?> _userCache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Initializes a new <see cref="GitHubSignalSource"/>.</summary>
    public GitHubSignalSource(SafePublicHttpClient httpClient, string? token = null)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
        _token = string.IsNullOrWhiteSpace(token) ? null : token.Trim();
    }

    /// <inheritdoc />
    public string Name => "github";

    /// <inheritdoc />
    public async Task<SignalSourceBatch> FetchAsync(SignalFetchRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);
        using var activity = LeadRadarTelemetry.ActivitySource.StartActivity("source.github.fetch");

        var signals = new List<RawSignal>();
        var warnings = new List<string>();
        var seenIssueIds = new HashSet<long>();
        var sinceDate = request.SinceUtc.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        var perQueryLimit = Math.Clamp(request.Limit / SearchQueries.Length + 2, 3, 30);

        var headers = BuildHeaders();
        if (_token is null)
        {
            warnings.Add("GITHUB_TOKEN is not set; using unauthenticated GitHub Search rate limits (10 req/min).");
        }

        var rateLimited = false;
        foreach (var rawQuery in SearchQueries)
        {
            if (signals.Count >= request.Limit || rateLimited)
            {
                break;
            }

            cancellationToken.ThrowIfCancellationRequested();
            var fullQuery = $"{rawQuery} created:>={sinceDate}";
            var searchUri = new Uri(
                $"{GitHubApiBase}/search/issues?q={Uri.EscapeDataString(fullQuery)}&advanced_search=true&sort=created&order=desc&per_page={perQueryLimit}");

            _etagCache.TryGetValue(searchUri.AbsoluteUri, out var etag);
            var response = await _httpClient.GetStringAsync(searchUri, headers, etag, cancellationToken);

            if (response.StatusCode == HttpStatusCode.NotModified)
            {
                continue;
            }

            if (response.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests)
            {
                warnings.Add($"GitHub Search rate-limited (HTTP {(int)response.StatusCode}, remaining={response.RateLimitRemaining?.ToString(CultureInfo.InvariantCulture) ?? "0"}); preserving partial results.");
                continue;
            }

            if (response.RateLimitRemaining == 0)
            {
                warnings.Add("GitHub Search rate-limit remaining reached 0; pausing further queries.");
                rateLimited = true;
            }

            if (response.StatusCode != HttpStatusCode.OK)
            {
                warnings.Add($"GitHub Search returned HTTP {(int)response.StatusCode} for query '{rawQuery}'.");
                continue;
            }

            if (!string.IsNullOrWhiteSpace(response.ETag))
            {
                _etagCache[searchUri.AbsoluteUri] = response.ETag;
            }

            GitHubIssueSearchResponseDto? payload;
            try
            {
                payload = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.GitHubIssueSearchResponseDto);
            }
            catch (JsonException ex)
            {
                warnings.Add($"GitHub Search JSON parse failed: {ex.Message}");
                continue;
            }

            if (payload?.Items is null)
            {
                continue;
            }

            foreach (var item in payload.Items)
            {
                if (signals.Count >= request.Limit)
                {
                    break;
                }

                if (!seenIssueIds.Add(item.Id) || string.IsNullOrWhiteSpace(item.HtmlUrl) || string.IsNullOrWhiteSpace(item.Title))
                {
                    continue;
                }

                var owner = TryExtractRepoOwner(item.RepositoryUrl);
                if (string.IsNullOrWhiteSpace(owner))
                {
                    continue;
                }

                var org = await GetOrgCachedAsync(owner, headers, cancellationToken);
                if (org is null)
                {
                    continue;
                }

                if (!TryResolveOrgDomain(org, out var domain) || domain is null)
                {
                    continue;
                }

                var contact = await TryResolveContactAsync(org, item.User?.Login, domain, headers, cancellationToken);
                var companyName = !string.IsNullOrWhiteSpace(org.Name) ? org.Name.Trim() : owner;

                signals.Add(new RawSignal(
                    ExternalId: $"gh-issue-{item.Id}",
                    SourceKind: SignalSourceKind.GitHubIssue,
                    CompanyName: companyName,
                    Domain: domain,
                    SourceUrl: item.HtmlUrl,
                    Title: item.Title.Trim(),
                    BodyText: item.Body ?? item.Title,
                    ObservedAt: item.CreatedAt ?? DateTimeOffset.UtcNow,
                    Contact: contact,
                    GitHubOrgLogin: owner,
                    HasVerifiedOrgProfile: true));
            }
        }

        LeadRadarTelemetry.SignalsFetchedCounter.Add(signals.Count);
        return new SignalSourceBatch(signals, warnings);
    }

    private async Task<GitHubOrgDto?> GetOrgCachedAsync(
        string owner,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        if (_orgCache.TryGetValue(owner, out var cached))
        {
            return cached;
        }

        var uri = new Uri($"{GitHubApiBase}/orgs/{Uri.EscapeDataString(owner)}");
        var response = await _httpClient.GetStringAsync(uri, headers, cancellationToken: cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            // Only cache definitive 404s; never poison cache on transient 403/429/5xx.
            _orgCache[owner] = null;
            return null;
        }

        if (response.StatusCode != HttpStatusCode.OK)
        {
            return null;
        }

        try
        {
            var org = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.GitHubOrgDto);
            _orgCache[owner] = org;
            return org;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<GitHubUserDto?> GetUserCachedAsync(
        string login,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        if (_userCache.TryGetValue(login, out var cached))
        {
            return cached;
        }

        var uri = new Uri($"{GitHubApiBase}/users/{Uri.EscapeDataString(login)}");
        var response = await _httpClient.GetStringAsync(uri, headers, cancellationToken: cancellationToken);
        if (response.StatusCode == HttpStatusCode.NotFound)
        {
            _userCache[login] = null;
            return null;
        }

        if (response.StatusCode != HttpStatusCode.OK)
        {
            return null;
        }

        try
        {
            var user = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.GitHubUserDto);
            _userCache[login] = user;
            return user;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private async Task<PublicContact?> TryResolveContactAsync(
        GitHubOrgDto org,
        string? authorLogin,
        CompanyDomain domain,
        IReadOnlyDictionary<string, string> headers,
        CancellationToken cancellationToken)
    {
        // Only attribute an issue author as a company contact if their public corporate email matches the org domain.
        if (!string.IsNullOrWhiteSpace(authorLogin))
        {
            var user = await GetUserCachedAsync(authorLogin, headers, cancellationToken);
            if (user is not null &&
                !string.IsNullOrWhiteSpace(user.Email) &&
                !PublicContact.IsRoleOrAbuseInbox(user.Email) &&
                CompanyDomain.TryParse(user.Email, out var userEmailDomain) &&
                userEmailDomain is not null &&
                userEmailDomain.Value.Equals(domain.Value, StringComparison.OrdinalIgnoreCase))
            {
                return new PublicContact(
                    Name: user.Name,
                    Email: user.Email.Trim().ToLowerInvariant(),
                    ProfileUrl: user.HtmlUrl,
                    Source: ContactSource.GitHubAuthorProfile,
                    Confidence: ContactConfidence.VerifiedPublic);
            }
        }

        if (!string.IsNullOrWhiteSpace(org.Email) &&
            !PublicContact.IsRoleOrAbuseInbox(org.Email) &&
            CompanyDomain.TryParse(org.Email, out var orgEmailDomain) &&
            orgEmailDomain is not null &&
            orgEmailDomain.Value.Equals(domain.Value, StringComparison.OrdinalIgnoreCase))
        {
            return new PublicContact(
                Name: org.Name,
                Email: org.Email.Trim().ToLowerInvariant(),
                ProfileUrl: $"https://github.com/{org.Login}",
                Source: ContactSource.GitHubOrgEmail,
                Confidence: ContactConfidence.VerifiedPublic);
        }

        return null;
    }

    private Dictionary<string, string> BuildHeaders()
    {
        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Accept"] = "application/vnd.github+json",
            ["X-GitHub-Api-Version"] = "2022-11-28"
        };

        if (_token is not null)
        {
            headers["Authorization"] = $"Bearer {_token}";
        }

        return headers;
    }

    private static string? TryExtractRepoOwner(string? repositoryUrl)
    {
        if (string.IsNullOrWhiteSpace(repositoryUrl) || !Uri.TryCreate(repositoryUrl, UriKind.Absolute, out var uri))
        {
            return null;
        }

        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 3 && segments[0].Equals("repos", StringComparison.OrdinalIgnoreCase)
            ? segments[1]
            : null;
    }

    private static bool TryResolveOrgDomain(GitHubOrgDto org, out CompanyDomain? domain)
    {
        if (CompanyDomain.TryParse(org.Blog, out domain) && domain is not null)
        {
            return true;
        }

        if (CompanyDomain.TryParse(org.Email, out domain) && domain is not null)
        {
            return true;
        }

        domain = null;
        return false;
    }
}
