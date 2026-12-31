using System;
using System.Collections.Generic;
using System.Linq;
using System.Net;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Scoring;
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
        "llm", "ai agent", "ai agents", "llm agent", "agent runtime", "agentic", "langgraph",
        "mlops", "platform engineer", "infrastructure", "site reliability", "sre"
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
        if (domain.SuggestedAtsSlug.Length < 3)
        {
            return null;
        }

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
        try
        {
            var uri = new Uri($"https://boards-api.greenhouse.io/v1/boards/{slug}/jobs?content=true");
            var response = await _httpClient.GetStringAsync(uri, cancellationToken: cancellationToken);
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
                .Select(j => (Job: j, CleanContent: HnAlgoliaSignalSource.StripHtml(j.Content ?? string.Empty, decodeBeforeStripping: true)))
                .Where(x => IsRelevantRole(x.Job.Title, x.CleanContent))
                .ToList();

            if (matched.Count == 0)
            {
                return null;
            }

            var combinedBody = string.Join("\n", matched.Take(5).Select(x => $"{x.Job.Title}: {x.CleanContent}"));
            var newest = matched.Max(x => x.Job.UpdatedAt) ?? DateTimeOffset.UtcNow.AddDays(-21);
            var primaryUrl = matched[0].Job.AbsoluteUrl ?? $"https://boards.greenhouse.io/{slug}";
            var salary = TryExtractSalary(combinedBody);

            return new RawSignal(
                ExternalId: $"ats-greenhouse-{domain.Value}",
                SourceKind: SignalSourceKind.AtsJobBoard,
                CompanyName: companyName,
                Domain: domain,
                SourceUrl: primaryUrl,
                Title: $"Greenhouse ATS: {matched.Count} open AWS/AI engineering role(s) ({matched[0].Job.Title})",
                BodyText: combinedBody,
                ObservedAt: newest,
                OpenAiAwsRoleCount: matched.Count,
                SalaryBandHint: salary,
                HasVerifiedOrgProfile: true);
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private async Task<RawSignal?> TryLeverAsync(
        CompanyDomain domain,
        string companyName,
        string slug,
        CancellationToken cancellationToken)
    {
        try
        {
            var uri = new Uri($"https://api.lever.co/v0/postings/{slug}?mode=json");
            var response = await _httpClient.GetStringAsync(uri, cancellationToken: cancellationToken);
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
            var observedAt = newestMs is > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(newestMs.Value) : DateTimeOffset.UtcNow.AddDays(-21);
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
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    private async Task<RawSignal?> TryAshbyAsync(
        CompanyDomain domain,
        string companyName,
        string slug,
        CancellationToken cancellationToken)
    {
        try
        {
            var uri = new Uri($"https://api.ashbyhq.com/posting-api/job-board/{slug}");
            var response = await _httpClient.GetStringAsync(uri, cancellationToken: cancellationToken);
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
            var newest = matched.Max(j => j.PublishedAt) ?? DateTimeOffset.UtcNow.AddDays(-21);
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
        catch (OperationCanceledException) { throw; }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return null;
        }
    }

    internal static bool IsRelevantRole(string? title, string? description)
    {
        if (string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        if (TargetRoleSignals.Any(s => IcpScoringEngine.ContainsTerm(title, s)))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(description))
        {
            return false;
        }

        var isEngineeringTitle = IcpScoringEngine.ContainsTerm(title, "engineer") ||
                                 IcpScoringEngine.ContainsTerm(title, "architect") ||
                                 IcpScoringEngine.ContainsTerm(title, "developer");
        return isEngineeringTitle && TargetRoleSignals.Any(s => IcpScoringEngine.ContainsTerm(description, s));
    }

    private static string? TryExtractSalary(string text)
    {
        var match = SalaryBandRegex().Match(text);
        return match.Success ? match.Value.Trim() : null;
    }

    [GeneratedRegex(@"\$\d{2,3}(?:,\d{3}|[kK])\s*(?:-|–|\bto\b)\s*\$?\d{2,3}(?:,\d{3}|[kK])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 150)]
    private static partial Regex SalaryBandRegex();
}
