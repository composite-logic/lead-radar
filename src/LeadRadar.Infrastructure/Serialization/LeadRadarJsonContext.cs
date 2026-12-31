using System;
using System.Collections.Generic;
using System.Text.Json.Serialization;
using LeadRadar.Core.Playbook;

namespace LeadRadar.Infrastructure.Serialization;

/// <summary>AOT- and trim-safe System.Text.Json source-generation context for all API DTOs, playbooks, benchmarks, and exports.</summary>
[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    WriteIndented = false)]
[JsonSerializable(typeof(RadarPlaybook))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(IReadOnlyList<string>))]
[JsonSerializable(typeof(GoldenBenchmarkFileDto))]
[JsonSerializable(typeof(HnSearchResponseDto))]
[JsonSerializable(typeof(GitHubIssueSearchResponseDto))]
[JsonSerializable(typeof(GitHubOrgDto))]
[JsonSerializable(typeof(GitHubUserDto))]
[JsonSerializable(typeof(GreenhouseJobsResponseDto))]
[JsonSerializable(typeof(List<LeverPostingDto>))]
[JsonSerializable(typeof(AshbyJobBoardResponseDto))]
[JsonSerializable(typeof(StatuspageIncidentsResponseDto))]
[JsonSerializable(typeof(DigestExportDocumentDto))]
public sealed partial class LeadRadarJsonContext : JsonSerializerContext;

/// <summary>Serialized benchmark file schema for <c>benchmarks/golden-signals.json</c>.</summary>
public sealed record GoldenBenchmarkFileDto(
    int Version,
    int MinQualifyingScore,
    DateTimeOffset ReferenceUtcNow,
    List<GoldenBenchmarkCaseDto> Cases);

/// <summary>Single serialized golden benchmark case.</summary>
public sealed record GoldenBenchmarkCaseDto(
    string CaseId,
    string Description,
    bool ExpectedQualify,
    string? ExpectedOfferTrack,
    List<GoldenBenchmarkSignalDto> Signals);

/// <summary>Single serialized raw signal inside a golden benchmark case.</summary>
public sealed record GoldenBenchmarkSignalDto(
    string ExternalId,
    string SourceKind,
    string CompanyName,
    string Domain,
    string SourceUrl,
    string Title,
    string BodyText,
    int DaysAgo,
    bool HasVerifiedOrgProfile = false,
    int? OpenAiAwsRoleCount = null,
    string? SalaryBandHint = null);

/// <summary>HN Algolia search response DTO.</summary>
public sealed record HnSearchResponseDto(List<HnHitDto>? Hits);

/// <summary>HN Algolia hit DTO.</summary>
public sealed record HnHitDto(
    [property: JsonPropertyName("objectID")] string? ObjectId,
    string? Author,
    string? Title,
    string? Url,
    [property: JsonPropertyName("comment_text")] string? CommentText,
    [property: JsonPropertyName("story_text")] string? StoryText,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("parent_id")] long? ParentId = null);

/// <summary>GitHub Search Issues response DTO.</summary>
public sealed record GitHubIssueSearchResponseDto(List<GitHubIssueItemDto>? Items);

/// <summary>GitHub issue search hit DTO.</summary>
public sealed record GitHubIssueItemDto(
    long Id,
    [property: JsonPropertyName("html_url")] string? HtmlUrl,
    [property: JsonPropertyName("repository_url")] string? RepositoryUrl,
    string? Title,
    string? Body,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    GitHubUserSummaryDto? User);

/// <summary>GitHub user summary nested inside an issue item.</summary>
public sealed record GitHubUserSummaryDto(
    string? Login,
    [property: JsonPropertyName("html_url")] string? HtmlUrl);

/// <summary>GitHub Organization API response DTO.</summary>
public sealed record GitHubOrgDto(
    string? Login,
    string? Name,
    string? Blog,
    string? Email);

/// <summary>GitHub User API response DTO.</summary>
public sealed record GitHubUserDto(
    string? Login,
    string? Name,
    string? Email,
    string? Company,
    string? Blog,
    [property: JsonPropertyName("html_url")] string? HtmlUrl);

/// <summary>Greenhouse public job board API response DTO.</summary>
public sealed record GreenhouseJobsResponseDto(List<GreenhouseJobDto>? Jobs);

/// <summary>Greenhouse job item DTO.</summary>
public sealed record GreenhouseJobDto(
    long Id,
    string? Title,
    [property: JsonPropertyName("absolute_url")] string? AbsoluteUrl,
    [property: JsonPropertyName("updated_at")] DateTimeOffset? UpdatedAt,
    string? Content);

/// <summary>Lever public postings API item DTO.</summary>
public sealed record LeverPostingDto(
    string? Id,
    string? Text,
    string? HostedUrl,
    string? DescriptionPlain,
    long? CreatedAt);

/// <summary>Ashby public job board API response DTO.</summary>
public sealed record AshbyJobBoardResponseDto(List<AshbyJobDto>? Jobs);

/// <summary>Ashby job item DTO.</summary>
public sealed record AshbyJobDto(
    string? Id,
    string? Title,
    string? JobUrl,
    DateTimeOffset? PublishedAt,
    string? DescriptionPlain);

/// <summary>Atlassian Statuspage public incidents API response DTO.</summary>
public sealed record StatuspageIncidentsResponseDto(List<StatuspageIncidentDto>? Incidents);

/// <summary>Atlassian Statuspage incident DTO.</summary>
public sealed record StatuspageIncidentDto(
    string? Id,
    string? Name,
    string? Status,
    string? Impact,
    string? Shortlink,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt);

/// <summary>JSON export document root DTO.</summary>
public sealed record DigestExportDocumentDto(
    DateTimeOffset GeneratedAt,
    int LeadCount,
    DigestScanRunDto? LatestRun,
    List<DigestLeadDto> Leads);

/// <summary>JSON export scan-run metadata DTO.</summary>
public sealed record DigestScanRunDto(
    string RunId,
    DateTimeOffset CompletedAt,
    int SignalsIngested,
    int LeadsUpserted,
    int SuppressedSkipped,
    int NewLeadsCount,
    int ScoreJumpCount);

/// <summary>JSON export lead DTO.</summary>
public sealed record DigestLeadDto(
    string Domain,
    string CompanyName,
    string Status,
    string OfferTrack,
    int Score,
    int LastScoreDelta,
    bool IsNewSinceLastRun,
    DateTimeOffset? NextFollowUpAt,
    List<string> TechStackTags,
    List<string> HypothesisBullets,
    string DraftSubject,
    string DraftBody,
    string? RecipientEmail,
    List<DigestCitationDto> Citations,
    List<DigestContactDto> Contacts);

/// <summary>JSON export citation DTO.</summary>
public sealed record DigestCitationDto(
    string SourceKind,
    string Title,
    string SourceUrl,
    DateTimeOffset ObservedAt,
    string Excerpt);

/// <summary>JSON export public contact DTO.</summary>
public sealed record DigestContactDto(
    string? Name,
    string? Email,
    string? ProfileUrl,
    string Source,
    string Confidence);
