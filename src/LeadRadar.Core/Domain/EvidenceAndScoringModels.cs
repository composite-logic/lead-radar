using System;
using System.Collections.Generic;

namespace LeadRadar.Core.Domain;

/// <summary>
/// Immutable, URL-pinned evidence snippet justifying a lead's score and outreach hypothesis.
/// </summary>
public sealed record EvidenceCitation(
    string SignalExternalId,
    SignalSourceKind SourceKind,
    string SourceUrl,
    string Title,
    string Excerpt,
    DateTimeOffset ObservedAt,
    IReadOnlyList<string> MatchedKeywords,
    IReadOnlyList<string> TechStackTags,
    string? FullText = null,
    bool HasVerifiedOrgProfile = false,
    int? OpenAiAwsRoleCount = null,
    string? SalaryBandHint = null);

/// <summary>
/// Transparent, deterministic score breakdown for an evaluated company lead.
/// </summary>
public sealed record LeadScore(
    int Total,
    int PainScore,
    int CoOccurrenceBonus,
    int TriangulationBonus,
    int IcpFitScore,
    int OfferFitScore,
    double RecencyMultiplier,
    bool IsExcluded,
    string? ExclusionReason,
    IReadOnlyList<string> MatchedTechTags,
    IReadOnlyList<string> MatchedRuleNames);

/// <summary>
/// Evidence-pinned 3-bullet hypothesis of pain for pre-outreach human review.
/// </summary>
public sealed record PainBrief(
    IReadOnlyList<string> HypothesisBullets,
    string RecommendedAngle,
    bool IsAiSynthesized);

/// <summary>
/// Human-reviewable peer-to-peer outreach draft ready to copy into Gmail Compose.
/// </summary>
public sealed record OutreachDraft(
    string? RecipientEmail,
    string? RecipientName,
    string Subject,
    string Body,
    OfferTrack OfferTrack,
    IReadOnlyList<string> CitedUrls);

/// <summary>
/// Normalized raw signal ingested from a public source or domain enricher before deduplication and scoring.
/// </summary>
public sealed record RawSignal(
    string ExternalId,
    SignalSourceKind SourceKind,
    string CompanyName,
    CompanyDomain Domain,
    string SourceUrl,
    string Title,
    string BodyText,
    DateTimeOffset ObservedAt,
    PublicContact? Contact = null,
    string? GitHubOrgLogin = null,
    int? OpenAiAwsRoleCount = null,
    string? SalaryBandHint = null,
    bool HasVerifiedOrgProfile = false);
