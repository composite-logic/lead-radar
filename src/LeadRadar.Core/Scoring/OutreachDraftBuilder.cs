using System;
using System.Collections.Generic;
using System.Linq;
using LeadRadar.Core.Domain;

namespace LeadRadar.Core.Scoring;

/// <summary>
/// Builds concise, peer-to-peer, evidence-backed outreach drafts formatted for 1-click copy into Gmail Compose.
/// </summary>
public static class OutreachDraftBuilder
{
    /// <summary>
    /// Generates an <see cref="OutreachDraft"/> grounded strictly in the prospect's real observed citations.
    /// </summary>
    public static OutreachDraft Build(
        string companyName,
        CompanyDomain domain,
        OfferTrack offerTrack,
        LeadScore score,
        PainBrief brief,
        IReadOnlyList<EvidenceCitation> citations,
        IReadOnlyList<PublicContact> contacts)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(companyName);
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(score);
        ArgumentNullException.ThrowIfNull(brief);
        ArgumentNullException.ThrowIfNull(citations);
        ArgumentNullException.ThrowIfNull(contacts);

        var bestContact = contacts
            .OrderBy(c => c.Confidence)
            .FirstOrDefault(c => !string.IsNullOrWhiteSpace(c.Email) && !PublicContact.IsRoleOrAbuseInbox(c.Email));

        var firstName = bestContact?.GetFirstName();
        var greeting = firstName is not null ? $"Hi {firstName}," : $"Hi {companyName} engineering team,";

        var topCitation = citations.OrderByDescending(c => c.ObservedAt).FirstOrDefault();
        var stackPhrase = score.MatchedTechTags.Count > 0
            ? string.Join(" / ", score.MatchedTechTags.Take(3))
            : "AWS + AI";

        var evidenceHook = topCitation is not null
            ? topCitation.SourceKind switch
            {
                SignalSourceKind.GitHubIssue =>
                    $"Saw your GitHub thread on \"{TrimTitle(topCitation.Title)}\" ({topCitation.SourceUrl}).",
                SignalSourceKind.AtsJobBoard or SignalSourceKind.HackerNewsHiring =>
                    $"Noticed {companyName} is actively hiring around {stackPhrase} (\"{CleanHiringHookTitle(topCitation.Title)}\").",
                SignalSourceKind.StatuspageIncident =>
                    $"Noticed the recent status update on \"{TrimTitle(topCitation.Title)}\" while following {stackPhrase} teams.",
                _ =>
                    $"Read your recent post \"{TrimTitle(topCitation.Title)}\" ({topCitation.SourceUrl})."
            }
            : $"Following what {companyName} is building on {stackPhrase}.";

        var (subject, bodyCore) = offerTrack switch
        {
            OfferTrack.MeterHoldShadowPilot => (
                $"Deterministic spend caps for {companyName}'s {stackPhrase} agents",
                $"{evidenceHook}\n\n" +
                $"When agent tool loops or retries spike on {stackPhrase}, provider dashboards usually alert after the budget is already burned. " +
                $"I built MeterHold (open-source, deterministic pre-flight reservation & loop-breaker) so teams can run a zero-risk shadow check on staging traffic and see exact runaway spend before capping anything.\n\n" +
                $"Happy to share a 2-minute breakdown of how we catch retry storms and token loops on {stackPhrase}—worth a quick look?"
            ),
            OfferTrack.ProductionAiUnlockSprint => (
                $"{stackPhrase} resilience & cost guardrails at {companyName}",
                $"{evidenceHook}\n\n" +
                $"Teams scaling {stackPhrase} into production usually hit the same three walls while hiring: unbounded model retries, DynamoDB/Lambda throttling cascades, and zero per-tenant cost attribution. " +
                $"I run a fixed-scope 2-week Production AI Unlock Sprint ($15k) with Composite Logic to harden those guardrails in code before they turn into an incident or margin drag.\n\n" +
                $"Open to a 15-minute architecture swap on what's biting hardest on {stackPhrase} right now?"
            ),
            _ => (
                $"Quick AWS / AI margin question for {companyName}",
                $"{evidenceHook}\n\n" +
                $"Across mid-market {stackPhrase} stacks, NAT Gateway hairpins, CloudWatch log retention, and unthrottled model calls routinely eat 20–35% of gross margin unnoticed. " +
                $"I run a read-only $2,500 AI Margin Diagnostic that delivers a prioritized savings & resilience backlog in 5 business days with zero production risk.\n\n" +
                $"Worth sharing the read-only checklist we use on {stackPhrase} accounts?"
            )
        };

        var body = $"{greeting}\n\n{bodyCore}\n\nBest,\nJoshua Karr\nFounder & Principal Software Architect, Composite Logic LLC\nhttps://www.compositelogic.com";

        var citedUrls = citations
            .Select(c => c.SourceUrl)
            .Where(u => !string.IsNullOrWhiteSpace(u))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        return new OutreachDraft(
            RecipientEmail: bestContact is not null && !PublicContact.IsRoleOrAbuseInbox(bestContact.Email) ? bestContact.Email : null,
            RecipientName: bestContact?.Name,
            Subject: subject,
            Body: body,
            OfferTrack: offerTrack,
            CitedUrls: citedUrls);
    }

    private static string CleanHiringHookTitle(string title)
    {
        var clean = title.Trim();
        // Strip internal ATS wrapper like "Greenhouse ATS: 2 open AWS/AI engineering role(s) (Staff AI Engineer)"
        var marker = "role(s) (";
        var idx = clean.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0 && clean.EndsWith(')'))
        {
            var inner = clean[(idx + marker.Length)..^1].Trim();
            if (!string.IsNullOrWhiteSpace(inner))
            {
                return TrimTitle(inner);
            }
        }

        return TrimTitle(clean);
    }

    private static string TrimTitle(string title)
    {
        var clean = title.Trim();
        return clean.Length <= 88 ? clean : $"{clean[..87].TrimEnd()}…";
    }
}
