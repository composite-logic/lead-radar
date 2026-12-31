namespace LeadRadar.Core.Domain;

/// <summary>
/// Identifies the sanctioned public data source that emitted a signal or evidence item.
/// </summary>
public enum SignalSourceKind
{
    /// <summary>Hacker News "Ask HN: Who is hiring?" thread.</summary>
    HackerNewsHiring = 0,

    /// <summary>Hacker News story or technical discussion mentioning AWS/AI cost or reliability pain.</summary>
    HackerNewsPain = 1,

    /// <summary>Public GitHub issue or repository signal backed by a GitHub Organization.</summary>
    GitHubIssue = 2,

    /// <summary>Curated public RSS or Atom engineering watchlist feed.</summary>
    RssWatchlist = 3,

    /// <summary>Official public ATS job board JSON API (Greenhouse, Lever, or Ashby).</summary>
    AtsJobBoard = 4,

    /// <summary>Public Atlassian Statuspage JSON API incident or degraded-component record.</summary>
    StatuspageIncident = 5,

    /// <summary>Company engineering blog RSS/Atom entry.</summary>
    EngineeringBlog = 6,

    /// <summary>User-supplied target company domain imported via CLI.</summary>
    ManualImport = 7
}
