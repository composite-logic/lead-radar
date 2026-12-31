using System;
using System.Collections.Generic;
using System.Net;

namespace LeadRadar.Core.Domain;

/// <summary>
/// Canonical corporate domain value object used to deduplicate and attribute leads across sources.
/// </summary>
public sealed record CompanyDomain : IComparable<CompanyDomain>
{
    private static readonly HashSet<string> GenericOrPlatformDomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "gmail.com", "yahoo.com", "outlook.com", "hotmail.com", "live.com", "icloud.com",
        "proton.me", "protonmail.com", "fastmail.com", "aol.com", "hey.com",
        "github.com", "github.io", "githubusercontent.com", "gitlab.com", "gitlab.io", "bitbucket.org",
        "medium.com", "substack.com", "dev.to", "hashnode.dev", "wordpress.com", "blogspot.com",
        "notion.so", "notion.site", "coda.io", "airtable.com", "loom.com", "figma.com",
        "vercel.app", "netlify.app", "herokuapp.com", "fly.dev", "render.com", "railway.app",
        "pages.dev", "workers.dev", "web.app", "firebaseapp.com", "azurewebsites.net", "cloudfront.net",
        "linkedin.com", "x.com", "twitter.com", "youtube.com", "youtu.be", "reddit.com", "facebook.com",
        "instagram.com", "threads.net", "bsky.app", "mastodon.social", "discord.gg", "discord.com",
        "ycombinator.com", "greenhouse.io", "lever.co", "ashbyhq.com", "workable.com", "breezy.hr",
        "icims.com", "myworkdayjobs.com", "smartrecruiters.com", "jobvite.com", "rippling.com",
        "angel.co", "wellfound.com", "crunchbase.com", "glassdoor.com", "indeed.com", "ziprecruiter.com",
        "forms.gle", "typeform.com", "calendly.com", "cal.com", "bit.ly", "t.co", "tinyurl.com", "lnkd.in",
        "npmjs.com", "pypi.org", "nuget.org", "crates.io", "docker.com", "hub.docker.com",
        "stackoverflow.com", "stackexchange.com", "wikipedia.org", "arxiv.org", "huggingface.co",
        "amazonaws.com", "windows.net", "googleusercontent.com", "atlassian.net"
    };

    private static readonly HashSet<string> StrippableSubdomains = new(StringComparer.OrdinalIgnoreCase)
    {
        "www", "blog", "engineering", "eng", "tech", "status", "careers", "jobs", "docs", "app", "api", "dev", "mail", "apply", "hire"
    };

    private static readonly HashSet<string> TwoPartPublicSuffixes = new(StringComparer.OrdinalIgnoreCase)
    {
        "co.uk", "org.uk", "ac.uk", "com.au", "net.au", "co.nz", "co.jp", "co.in", "co.il", "com.br", "com.sg", "com.mx", "co.za"
    };

    private CompanyDomain(string value)
    {
        Value = value;
    }

    /// <summary>
    /// Normalized lowercase corporate domain (for example, <c>acme.io</c>).
    /// </summary>
    public string Value { get; }

    /// <summary>
    /// Suggested ATS job-board slug derived from the leading domain label.
    /// </summary>
    public string SuggestedAtsSlug
    {
        get
        {
            var dotIndex = Value.IndexOf('.', StringComparison.Ordinal);
            return dotIndex > 0 ? Value[..dotIndex] : Value;
        }
    }

    /// <summary>
    /// Attempts to normalize a raw URL, email, or hostname into a canonical <see cref="CompanyDomain"/>.
    /// </summary>
    public static bool TryParse(string? rawInput, out CompanyDomain? domain)
    {
        domain = null;
        if (string.IsNullOrWhiteSpace(rawInput))
        {
            return false;
        }

        var trimmed = rawInput.Trim().TrimEnd('/', '.', ',', ';', ')', ']', '>');
        if (trimmed.Length == 0)
        {
            return false;
        }

        // Allow passing an email address directly (extract domain part).
        var atIndex = trimmed.LastIndexOf('@');
        if (atIndex >= 0 && !trimmed.Contains("://", StringComparison.Ordinal))
        {
            trimmed = trimmed[(atIndex + 1)..];
        }

        string? host = null;
        if (trimmed.Contains("://", StringComparison.Ordinal))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out var uri) &&
                (uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase) ||
                 uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase)))
            {
                host = uri.IdnHost;
            }
        }
        else
        {
            var slashIndex = trimmed.IndexOfAny(['/', '?', '#']);
            var candidate = slashIndex >= 0 ? trimmed[..slashIndex] : trimmed;
            if (Uri.TryCreate($"https://{candidate}", UriKind.Absolute, out var synthetic))
            {
                host = synthetic.IdnHost;
            }
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            return false;
        }

        host = host.Trim('.').ToLowerInvariant();
        if (host.Length is < 4 or > 253)
        {
            return false;
        }

        if (IPAddress.TryParse(host, out _))
        {
            return false;
        }

        var labels = host.Split('.', StringSplitOptions.None);
        if (labels.Length < 2)
        {
            return false;
        }

        foreach (var label in labels)
        {
            if (label.Length is < 1 or > 63 || label.StartsWith('-') || label.EndsWith('-'))
            {
                return false;
            }

            foreach (var ch in label)
            {
                if (!char.IsAsciiLetterOrDigit(ch) && ch != '-')
                {
                    return false;
                }
            }
        }

        var tld = labels[^1];
        if (tld.Length < 2 || !char.IsAsciiLetter(tld[0]))
        {
            return false;
        }

        // Reject known generic platforms (exact match or subdomain of them, e.g., acme.github.io, boards.greenhouse.io, docs.google.com).
        if (IsGenericOrPlatformHost(labels, host))
        {
            return false;
        }

        // Strip common functional prefixes (www., blog., status., careers., engineering.) while keeping registrable root intact.
        var suffixLabelCount = IsTwoPartSuffix(labels) ? 2 : 1;
        var startIndex = 0;
        while (labels.Length - startIndex > suffixLabelCount + 1 &&
               StrippableSubdomains.Contains(labels[startIndex]))
        {
            startIndex++;
        }

        var normalized = startIndex == 0 ? host : string.Join('.', labels, startIndex, labels.Length - startIndex);
        if (GenericOrPlatformDomains.Contains(normalized))
        {
            return false;
        }

        domain = new CompanyDomain(normalized);
        return true;
    }

    /// <summary>
    /// Parses a raw URL, email, or hostname into a <see cref="CompanyDomain"/> or throws <see cref="ArgumentException"/>.
    /// </summary>
    public static CompanyDomain Parse(string rawInput)
    {
        if (!TryParse(rawInput, out var domain) || domain is null)
        {
            throw new ArgumentException($"Invalid or non-corporate domain: '{rawInput}'.", nameof(rawInput));
        }

        return domain;
    }

    /// <inheritdoc />
    public int CompareTo(CompanyDomain? other)
    {
        return other is null ? 1 : string.Compare(Value, other.Value, StringComparison.Ordinal);
    }

    /// <summary>Less-than ordinal comparison.</summary>
    public static bool operator <(CompanyDomain? left, CompanyDomain? right) =>
        left is null ? right is not null : left.CompareTo(right) < 0;

    /// <summary>Less-than-or-equal ordinal comparison.</summary>
    public static bool operator <=(CompanyDomain? left, CompanyDomain? right) =>
        left is null || left.CompareTo(right) <= 0;

    /// <summary>Greater-than ordinal comparison.</summary>
    public static bool operator >(CompanyDomain? left, CompanyDomain? right) =>
        left is not null && left.CompareTo(right) > 0;

    /// <summary>Greater-than-or-equal ordinal comparison.</summary>
    public static bool operator >=(CompanyDomain? left, CompanyDomain? right) =>
        left is null ? right is null : left.CompareTo(right) >= 0;

    /// <inheritdoc />
    public override string ToString() => Value;

    private static bool IsTwoPartSuffix(string[] labels)
    {
        if (labels.Length < 3)
        {
            return false;
        }

        var tail = $"{labels[^2]}.{labels[^1]}";
        return TwoPartPublicSuffixes.Contains(tail);
    }

    private static bool IsGenericOrPlatformHost(string[] labels, string fullHost)
    {
        if (GenericOrPlatformDomains.Contains(fullHost))
        {
            return true;
        }

        // Explicitly disallow hosted docs/services on hyperscaler subdomains while allowing base enterprise domains
        // (e.g., google.com, amazon.com) to be explicitly excluded by IcpExclusionPolicy.
        if (fullHost is "docs.google.com" or "drive.google.com" or "sites.google.com" or "aws.amazon.com" or "console.aws.amazon.com")
        {
            return true;
        }

        if (labels.Length >= 2)
        {
            var lastTwo = $"{labels[^2]}.{labels[^1]}";
            if (GenericOrPlatformDomains.Contains(lastTwo))
            {
                return true;
            }
        }

        return false;
    }
}
