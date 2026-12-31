using System.Collections.Generic;

namespace LeadRadar.Core.Application;

/// <summary>
/// Execution options for a <see cref="ScanSignalsUseCase"/> run.
/// </summary>
public sealed record ScanOptions(
    IReadOnlyList<string> Sources,
    bool EnrichDomains = true,
    int SinceDays = 30,
    int MinScore = 40,
    int LimitPerSource = 50,
    IReadOnlyList<string>? WatchlistFeeds = null,
    int MaxConcurrency = 4);
