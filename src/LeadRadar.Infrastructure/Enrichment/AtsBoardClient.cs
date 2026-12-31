using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Infrastructure.Http;
using LeadRadar.Infrastructure.Serialization;
using LeadRadar.Infrastructure.Sources;

namespace LeadRadar.Infrastructure.Enrichment;

/// <summary>
/// Queries official unauthenticated public ATS job-board JSON APIs (Greenhouse, Lever, Ashby) for live AWS/AI/FinOps engineering roles.
/// </summary>
public sealed partial class AtsBoardClient
{
    private static readonly string[] TargetRoleSignals =
    [
        "aws", "bedrock", "lambda", "finops", "cloud cost", "ai engineer", "ai platform",
        "llm", "agent", "langgraph", "mlops", "platform engineer", "infrastructure", "site reliability", "sre"
    ];

    private readonly SafePublicHttpClient _httpClient;

    /// <summary>Initializes a new <see cref="AtsBoardClient"/>.</summary>
    public AtsBoardClient(SafePublicHttpClient httpClient)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        _httpClient = httpClient;
    }

    /// <summary>
    /// Probes Greenhouse, Lever, and Ashby official public JSON boards for <paramref name="domain"/> and returns a consolidated <see cref="RawSignal"/> when relevant AI/AWS roles are open.
    /// </summary>
    public async Task<RawSignal?> TryFetchBoardSignalAsync(
        CompanyDomain domain,
        string? companyHint,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        var slug = Uri.EscapeDataString(domain.SuggestedAtsSlug);
        var companyName = string.IsNullOrWhiteSpace(companyHint) ? domain.SuggestedAtsSlug : companyHint.Trim();

        var gh = await TryGreenhouseAsync(domain, companyName, slug, cancellationToken);
        if (gh is not null)
        {
            return gh;
        }

        var lever = await TryLeverAsync(domain, companyName, slug, cancellationToken);
        if (lever is not null)
        {
            return lever;
        }

        return await TryAshbyAsync(domain, companyName, slug, cancellationToken);
    }

    private async Task<RawSignal?> TryGreenhouseAsync(
        CompanyDomain domain,
        string companyName,
        string slug,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://boards-api.greenhouse.io/v1/boards/{slug}/jobs?content=true");
        SafeHttpResponse response;
        try
        {
            response = await _httpClient.GetStringAsync(uri, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }

        if (response.StatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.Body))
        {
            return null;
        }

        var board = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.GreenhouseJobsResponseDto);
        if (board?.Jobs is null || board.Jobs.Count == 0)
        {
            return null;
        }

        var matched = board.Jobs
            .Where(j => IsRelevantRole(j.Title, j.Content))
            .ToList();

        if (matched.Count == 0)
        {
            return null;
        }

        var combinedBody = string.Join("\n", matched.Take(5).Select(j => $"{j.Title}: {HnAlgoliaSignalSource.StripHtml(j.Content ?? string.Empty)}"));
        var newest = matched.Max(j => j.UpdatedAt) ?? DateTimeOffset.UtcNow;
        var primaryUrl = matched[0].AbsoluteUrl ?? $"https://boards.greenhouse.io/{slug}";
        var salary = TryExtractSalary(combinedBody);

        return new RawSignal(
            ExternalId: $"ats-greenhouse-{domain.Value}",
            SourceKind: SignalSourceKind.AtsJobBoard,
            CompanyName: companyName,
            Domain: domain,
            SourceUrl: primaryUrl,
            Title: $"Greenhouse ATS: {matched.Count} open AWS/AI engineering role(s) ({matched[0].Title})",
            BodyText: combinedBody,
            ObservedAt: newest,
            OpenAiAwsRoleCount: matched.Count,
            SalaryBandHint: salary,
            HasVerifiedOrgProfile: true);
    }

    private async Task<RawSignal?> TryLeverAsync(
        CompanyDomain domain,
        string companyName,
        string slug,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://api.lever.co/v0/postings/{slug}?mode=json");
        SafeHttpResponse response;
        try
        {
            response = await _httpClient.GetStringAsync(uri, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }

        if (response.StatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.Body))
        {
            return null;
        }

        var postings = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.ListLeverPostingDto);
        if (postings is null || postings.Count == 0)
        {
            return null;
        }

        var matched = postings
            .Where(p => IsRelevantRole(p.Text, p.DescriptionPlain))
            .ToList();

        if (matched.Count == 0)
        {
            return null;
        }

        var combinedBody = string.Join("\n", matched.Take(5).Select(p => $"{p.Text}: {p.DescriptionPlain ?? string.Empty}"));
        var newestMs = matched.Max(p => p.CreatedAt);
        var observedAt = newestMs is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(newestMs.Value) : DateTimeOffset.UtcNow;
        var primaryUrl = matched[0].HostedUrl ?? $"https://jobs.lever.co/{slug}";
        var salary = TryExtractSalary(combinedBody);

        return new RawSignal(
            ExternalId: $"ats-lever-{domain.Value}",
            SourceKind: SignalSourceKind.AtsJobBoard,
            CompanyName: companyName,
            Domain: domain,
            SourceUrl: primaryUrl,
            Title: $"Lever ATS: {matched.Count} open AWS/AI engineering role(s) ({matched[0].Text})",
            BodyText: combinedBody,
            ObservedAt: observedAt,
            OpenAiAwsRoleCount: matched.Count,
            SalaryBandHint: salary,
            HasVerifiedOrgProfile: true);
    }

    private async Task<RawSignal?> TryAshbyAsync(
        CompanyDomain domain,
        string companyName,
        string slug,
        CancellationToken cancellationToken)
    {
        var uri = new Uri($"https://api.ashbyhq.com/posting-api/job-board/{slug}");
        SafeHttpResponse response;
        try
        {
            response = await _httpClient.GetStringAsync(uri, cancellationToken: cancellationToken);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }

        if (response.StatusCode != HttpStatusCode.OK || string.IsNullOrWhiteSpace(response.Body))
        {
            return null;
        }

        var board = JsonSerializer.Deserialize(response.Body, LeadRadarJsonContext.Default.AshbyJobBoardResponseDto);
        if (board?.Jobs is null || board.Jobs.Count == 0)
        {
            return null;
        }

        var matched = board.Jobs
            .Where(j => IsRelevantRole(j.Title, j.DescriptionPlain))
            .ToList();

        if (matched.Count == 0)
        {
            return null;
        }

        var combinedBody = string.Join("\n", matched.Take(5).Select(j => $"{j.Title}: {j.DescriptionPlain ?? string.Empty}"));
        var newest = matched.Max(j => j.PublishedAt) ?? DateTimeOffset.UtcNow;
        var primaryUrl = matched[0].JobUrl ?? $"https://jobs.ashbyhq.com/{slug}";
        var salary = TryExtractSalary(combinedBody);

        return new RawSignal(
            ExternalId: $"ats-ashby-{domain.Value}",
            SourceKind: SignalSourceKind.AtsJobBoard,
            CompanyName: companyName,
            Domain: domain,
            SourceUrl: primaryUrl,
            Title: $"Ashby ATS: {matched.Count} open AWS/AI engineering role(s) ({matched[0].Title})",
            BodyText: combinedBody,
            ObservedAt: newest,
            OpenAiAwsRoleCount: matched.Count,
            SalaryBandHint: salary,
            HasVerifiedOrgProfile: true);
    }

    private static bool IsRelevantRole(string? title, string? description)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        var titleMatches = TargetRoleSignals.Any(s => title.Contains(s, StringComparison.OrdinalIgnoreCase));
        if (titleMatches)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            return false;
        }

        var isEngineeringTitle = title.Contains("engineer", StringComparison.OrdinalIgnoreCase) ||
                                 title.Contains("architect", StringComparison.OrdinalIgnoreCase) ||
                                 title.Contains("developer", StringComparison.OrdinalIgnoreCase);
        return isEngineeringTitle && TargetRoleSignals.Any(s => description.Contains(s, StringComparison.OrdinalIgnoreCase));
    }

    private static string? TryExtractSalary(string text)
    {
        var match = SalaryBandRegex().Match(text);
        return match.Success ? match.Value.Trim() : null;
    }

    [GeneratedRegex(@"\$\d{2,3}(?:,\d{3}|[kK])(?:\s*[-–to]+\s*\$?\d{2,3}(?:,\d{3}|[kK]))?", RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex SalaryBandRegex();
}
