using System;
using System.Collections.Generic;

namespace LeadRadar.Core.Domain;

/// <summary>
/// Origin of a structured public contact discovered via official API fields.
/// </summary>
public enum ContactSource
{
    /// <summary>Explicitly published email address in an HN "Who is hiring?" comment.</summary>
    HnDirectEmail = 0,

    /// <summary>Public organization email returned by the GitHub Organizations API.</summary>
    GitHubOrgEmail = 1,

    /// <summary>Public user profile of an issue author returned by the GitHub Users API.</summary>
    GitHubAuthorProfile = 2
}

/// <summary>
/// Confidence tier attached to a publicly discovered contact.
/// </summary>
public enum ContactConfidence
{
    /// <summary>Direct public corporate email address.</summary>
    VerifiedPublic = 0,

    /// <summary>Public GitHub profile URL without a confirmed corporate email.</summary>
    AuthorProfile = 1
}

/// <summary>
/// Structured public decision-maker or technical contact extracted strictly from sanctioned API payloads.
/// </summary>
public sealed record PublicContact(
    string? Name,
    string? Email,
    string? ProfileUrl,
    ContactSource Source,
    ContactConfidence Confidence)
{
    private static readonly HashSet<string> RejectedLocalParts = new(StringComparer.OrdinalIgnoreCase)
    {
        "security", "secops", "abuse", "noreply", "no-reply", "donotreply", "do-not-reply",
        "privacy", "legal", "dmca", "support", "help", "helpdesk", "info", "sales",
        "billing", "accounts", "postmaster", "hostmaster", "webmaster", "mailer-daemon",
        "unsubscribe", "press", "media", "compliance", "dpo", "gdpr", "feedback"
    };

    /// <summary>
    /// Returns <see langword="true"/> when an email address belongs to an abuse, security, or generic role mailbox that should never receive outbound outreach.
    /// </summary>
    public static bool IsRoleOrAbuseInbox(string? email)
    {
        if (string.IsNullOrWhiteSpace(email))
        {
            return true;
        }

        var trimmed = email.Trim();
        var atIndex = trimmed.IndexOf('@', StringComparison.Ordinal);
        if (atIndex <= 0 || atIndex == trimmed.Length - 1)
        {
            return true;
        }

        var localPart = trimmed[..atIndex];
        var plusIndex = localPart.IndexOf('+', StringComparison.Ordinal);
        if (plusIndex > 0)
        {
            localPart = localPart[..plusIndex];
        }

        return RejectedLocalParts.Contains(localPart);
    }

    /// <summary>
    /// Extracts a first name suitable for a peer greeting when available.
    /// </summary>
    public string? GetFirstName()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            return null;
        }

        var parts = Name.Trim().Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length > 0 && parts[0].Length is >= 2 and <= 24 ? parts[0] : null;
    }
}
