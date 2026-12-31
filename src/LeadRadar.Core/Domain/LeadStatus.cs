using System;

namespace LeadRadar.Core.Domain;

/// <summary>
/// Human triage lifecycle state for a persisted prospect lead.
/// </summary>
public enum LeadStatus
{
    /// <summary>Newly discovered lead awaiting initial human review.</summary>
    New = 0,

    /// <summary>Reviewed by a human and marked worth monitoring or drafting.</summary>
    Reviewed = 1,

    /// <summary>Outreach email drafted and staged for human send.</summary>
    Drafted = 2,

    /// <summary>Human has sent outreach to this prospect.</summary>
    Contacted = 3,

    /// <summary>Temporarily deferred until a follow-up date.</summary>
    Snoozed = 4,

    /// <summary>Explicitly disqualified by a human.</summary>
    Dismissed = 5
}

/// <summary>
/// Structured reason recorded when dismissing or suppressing a non-ICP domain.
/// </summary>
public enum DismissalReason
{
    /// <summary>Not dismissed.</summary>
    None = 0,

    /// <summary>Recruiting, staffing, or consulting agency.</summary>
    Agency = 1,

    /// <summary>Hyperscaler, FAANG, or enterprise outside ICP.</summary>
    FaangOrEnterprise = 2,

    /// <summary>Too early or hobby project without budget.</summary>
    TooSmall = 3,

    /// <summary>Does not run AWS or production AI workloads.</summary>
    NotAwsOrAi = 4,

    /// <summary>Duplicate company domain.</summary>
    Duplicate = 5,

    /// <summary>Other manual disqualification reason.</summary>
    Other = 6
}

/// <summary>
/// State-machine rules governing valid human triage transitions on <see cref="LeadStatus"/>.
/// </summary>
public static class LeadStatusTransitions
{
    /// <summary>
    /// Returns <see langword="true"/> when a human has explicitly triaged the lead, so automated re-scans must never reset it.
    /// </summary>
    public static bool IsHumanTriaged(LeadStatus status) => status != LeadStatus.New;

    /// <summary>
    /// Validates whether transitioning from <paramref name="from"/> to <paramref name="to"/> is permitted.
    /// </summary>
    public static bool CanTransition(LeadStatus from, LeadStatus to)
    {
        if (from == to)
        {
            return true;
        }

        // A dismissed lead must be explicitly reopened to Reviewed before progressing into active outreach.
        if (from == LeadStatus.Dismissed)
        {
            return to == LeadStatus.Reviewed;
        }

        return true;
    }

    /// <summary>Parses a CLI status token into a <see cref="LeadStatus"/>.</summary>
    public static bool TryParseStatus(string? raw, out LeadStatus status)
    {
        return Enum.TryParse(raw?.Trim(), ignoreCase: true, out status);
    }

    /// <summary>Parses a CLI dismissal reason token into a <see cref="DismissalReason"/>.</summary>
    public static bool TryParseReason(string? raw, out DismissalReason reason)
    {
        reason = DismissalReason.None;
        if (string.IsNullOrWhiteSpace(raw))
        {
            return false;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "none":
                reason = DismissalReason.None;
                return true;
            case "agency":
                reason = DismissalReason.Agency;
                return true;
            case "faang":
            case "enterprise":
            case "faangorenterprise":
                reason = DismissalReason.FaangOrEnterprise;
                return true;
            case "too-small":
            case "toosmall":
                reason = DismissalReason.TooSmall;
                return true;
            case "not-aws":
            case "not-ai":
            case "notawsorai":
                reason = DismissalReason.NotAwsOrAi;
                return true;
            case "duplicate":
                reason = DismissalReason.Duplicate;
                return true;
            case "other":
                reason = DismissalReason.Other;
                return true;
            default:
                return false;
        }
    }
}
