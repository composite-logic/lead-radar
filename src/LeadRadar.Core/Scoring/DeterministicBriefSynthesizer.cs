using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;

namespace LeadRadar.Core.Scoring;

/// <summary>
/// Offline, zero-LLM brief synthesizer that builds a grounded 3-bullet hypothesis of pain directly from verified citations.
/// </summary>
public sealed class DeterministicBriefSynthesizer : IBriefSynthesizer
{
    /// <inheritdoc />
    public Task<PainBrief> SynthesizeAsync(
        string companyName,
        CompanyDomain domain,
        OfferTrack offerTrack,
        LeadScore score,
        IReadOnlyList<EvidenceCitation> citations,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentException.ThrowIfNullOrWhiteSpace(companyName);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(score);
        ArgumentNullException.ThrowIfNull(citations);

        var primary = citations.OrderByDescending(c => c.ObservedAt).FirstOrDefault();
        var secondary = citations.OrderByDescending(c => c.ObservedAt).Skip(1).FirstOrDefault();
        var techSummary = score.MatchedTechTags.Count > 0
            ? string.Join(", ", score.MatchedTechTags.Take(5))
            : "AWS / AI cloud infrastructure";

        var bullet1 = primary is not null
            ? $"Observed signal ({primary.SourceKind}, {primary.ObservedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}): \"{primary.Title}\" — {primary.SourceUrl}"
            : $"Target domain {domain.Value} queued for AWS/AI resilience and margin review.";

        var bullet2 = secondary is not null
            ? $"Corroborating evidence ({secondary.SourceKind}, {secondary.ObservedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}): \"{secondary.Title}\" across {techSummary} ({secondary.SourceUrl})."
            : $"Stack & pain exposure: Detected {techSummary} with matched indicators [{FormatKeywords(citations)}], scoring {score.Total}/100 (co-occurrence +{score.CoOccurrenceBonus}, triangulation +{score.TriangulationBonus}).";

        var bullet3 = offerTrack switch
        {
            OfferTrack.MeterHoldShadowPilot =>
                $"Hypothesis of pain: {companyName} is exposed to unbounded agent retries or LLM token spend spikes; dropping MeterHold in shadow mode quantifies blocked loop spend before hard enforcement.",
            OfferTrack.ProductionAiUnlockSprint =>
                $"Hypothesis of pain: {companyName} is scaling production AI workloads on {techSummary} with active hiring/reliability pressure; a 2-week fixed-scope $15,000 Production AI Unlock Sprint compresses months of guardrail & resilience work.",
            _ =>
                $"Hypothesis of pain: {companyName} likely has material AWS serverless/AI margin leakage (NAT Gateway, CloudWatch, Lambda/DynamoDB, or unthrottled model calls); a $2,500 AI Margin Diagnostic pinpoints concrete savings in 5 days."
        };

        var angle = offerTrack switch
        {
            OfferTrack.MeterHoldShadowPilot =>
                "Open peer-to-peer around deterministic spend caps and loop-breakers in shadow mode (zero runtime risk).",
            OfferTrack.ProductionAiUnlockSprint =>
                "Open peer-to-peer around de-risking production AI reliability & cost guardrails while their open reqs fill.",
            _ =>
                "Open peer-to-peer with a lightweight read-only AWS & AI cost diagnostic angle focused on concrete unit-economics wins."
        };

        return Task.FromResult(new PainBrief(
            HypothesisBullets: [bullet1, bullet2, bullet3],
            RecommendedAngle: angle,
            IsAiSynthesized: false));
    }

    private static string FormatKeywords(IReadOnlyList<EvidenceCitation> citations)
    {
        var all = citations
            .SelectMany(c => c.MatchedKeywords)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Take(5)
            .ToList();

        return all.Count > 0 ? string.Join(", ", all) : "AWS/AI architecture";
    }
}
