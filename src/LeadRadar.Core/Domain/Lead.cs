using System;
using System.Collections.Generic;
using System.Linq;

namespace LeadRadar.Core.Domain;

/// <summary>
/// Canonical company prospect aggregate consolidating multi-source signals, citations, contacts, score, brief, and human triage state.
/// </summary>
public sealed record Lead(
    CompanyDomain Domain,
    string CompanyName,
    LeadStatus Status,
    DismissalReason DismissalReason,
    string? Notes,
    DateTimeOffset? NextFollowUpAt,
    OfferTrack OfferTrack,
    LeadScore Score,
    PainBrief Brief,
    OutreachDraft Draft,
    IReadOnlyList<EvidenceCitation> Citations,
    IReadOnlyList<PublicContact> Contacts,
    IReadOnlyList<string> TechStackTags,
    DateTimeOffset FirstSeenAt,
    DateTimeOffset LastSeenAt,
    int LastScoreDelta,
    bool IsNewSinceLastRun)
{
    /// <summary>
    /// Creates a newly discovered lead in <see cref="LeadStatus.New"/> state.
    /// </summary>
    public static Lead CreateNew(
        CompanyDomain domain,
        string companyName,
        OfferTrack offerTrack,
        LeadScore score,
        PainBrief brief,
        OutreachDraft draft,
        IReadOnlyList<EvidenceCitation> citations,
        IReadOnlyList<PublicContact> contacts,
        DateTimeOffset observedAt)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentException.ThrowIfNullOrWhiteSpace(companyName);
        ArgumentNullException.ThrowIfNull(score);
        ArgumentNullException.ThrowIfNull(brief);
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(citations);
        ArgumentNullException.ThrowIfNull(contacts);

        return new Lead(
            Domain: domain,
            CompanyName: companyName.Trim(),
            Status: LeadStatus.New,
            DismissalReason: DismissalReason.None,
            Notes: null,
            NextFollowUpAt: null,
            OfferTrack: offerTrack,
            Score: score,
            Brief: brief,
            Draft: draft,
            Citations: citations,
            Contacts: contacts,
            TechStackTags: score.MatchedTechTags,
            FirstSeenAt: observedAt,
            LastSeenAt: observedAt,
            LastScoreDelta: score.Total,
            IsNewSinceLastRun: true);
    }

    /// <summary>
    /// Merges newly computed scoring, citations, contacts, brief, and draft onto an existing lead while strictly preserving human triage state.
    /// </summary>
    public Lead MergeRefresh(
        string companyName,
        OfferTrack offerTrack,
        LeadScore newScore,
        PainBrief newBrief,
        OutreachDraft newDraft,
        IReadOnlyList<EvidenceCitation> mergedCitations,
        IReadOnlyList<PublicContact> mergedContacts,
        DateTimeOffset seenAt)
    {
        ArgumentNullException.ThrowIfNull(newScore);
        ArgumentNullException.ThrowIfNull(newBrief);
        ArgumentNullException.ThrowIfNull(newDraft);
        ArgumentNullException.ThrowIfNull(mergedCitations);
        ArgumentNullException.ThrowIfNull(mergedContacts);

        var resolvedName = string.IsNullOrWhiteSpace(CompanyName) || CompanyName.Equals(Domain.Value, StringComparison.OrdinalIgnoreCase)
            ? companyName.Trim()
            : CompanyName;

        var delta = newScore.Total - Score.Total;
        var mergedTech = newScore.MatchedTechTags
            .Concat(TechStackTags)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(t => t, StringComparer.OrdinalIgnoreCase)
            .ToList();

        return this with
        {
            CompanyName = resolvedName,
            OfferTrack = offerTrack,
            Score = newScore,
            Brief = newBrief,
            Draft = newDraft,
            Citations = mergedCitations,
            Contacts = mergedContacts,
            TechStackTags = mergedTech,
            LastSeenAt = seenAt > LastSeenAt ? seenAt : LastSeenAt,
            LastScoreDelta = delta,
            IsNewSinceLastRun = false
        };
    }

    /// <summary>
    /// Applies an explicit human triage status change with optional note, follow-up date (or explicit clear), and dismissal reason.
    /// </summary>
    public Lead ApplyTriage(
        LeadStatus newStatus,
        string? note,
        DateTimeOffset? nextFollowUpAt,
        DismissalReason dismissalReason,
        DateTimeOffset updatedAt,
        bool clearFollowUp = false)
    {
        if (!LeadStatusTransitions.CanTransition(Status, newStatus))
        {
            throw new InvalidOperationException(
                $"Cannot transition lead '{Domain.Value}' from {Status} to {newStatus}. Reopen to Reviewed first.");
        }

        var resolvedReason = newStatus == LeadStatus.Dismissed
            ? (dismissalReason == DismissalReason.None ? DismissalReason.Other : dismissalReason)
            : DismissalReason.None;

        var resolvedFollowUp = newStatus == LeadStatus.Dismissed || clearFollowUp
            ? null
            : (nextFollowUpAt ?? NextFollowUpAt);
        var resolvedNotes = note is not null ? note.Trim() : Notes;

        return this with
        {
            Status = newStatus,
            DismissalReason = resolvedReason,
            Notes = resolvedNotes,
            NextFollowUpAt = resolvedFollowUp
        };
    }
}
