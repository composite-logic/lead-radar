using System;
using System.Collections.Generic;

namespace LeadRadar.Core.Playbook;

/// <summary>
/// Weighted keyword matching rule assigned to a pain signal family.
/// </summary>
public sealed record KeywordRule(
    string Name,
    string Family,
    int Weight,
    IReadOnlyList<string> Keywords);

/// <summary>
/// Bonus rule triggered when two or more distinct signal families co-occur on the same company.
/// </summary>
public sealed record CoOccurrenceRule(
    string Name,
    int Bonus,
    IReadOnlyList<string> RequiredFamilies);

/// <summary>
/// Tech-stack tag extraction rule mapping normalized display tags to case-insensitive patterns.
/// </summary>
public sealed record TechTagRule(
    string Tag,
    IReadOnlyList<string> Patterns);

/// <summary>
/// Externalizable scoring playbook controlling taxonomy keywords, co-occurrence bonuses, exclusions, and RSS watchlist feeds.
/// </summary>
public sealed record RadarPlaybook(
    string Name,
    int Version,
    int MaxPainScore,
    int MaxCoOccurrenceBonus,
    int MaxTriangulationBonus,
    int MaxIcpFitScore,
    int MaxOfferFitScore,
    IReadOnlyList<KeywordRule> KeywordRules,
    IReadOnlyList<CoOccurrenceRule> CoOccurrenceRules,
    IReadOnlyList<TechTagRule> TechTagRules,
    IReadOnlyList<string> ExcludedDomains,
    IReadOnlyList<string> ExcludedSuffixes,
    IReadOnlyList<string> AgencyPhraseExclusions,
    IReadOnlyList<string> RssWatchlistFeeds)
{
    /// <summary>
    /// Validates structural invariants on the playbook and returns any error messages.
    /// </summary>
    public IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(Name))
        {
            errors.Add("Playbook Name must be non-empty.");
        }

        if (Version < 1)
        {
            errors.Add("Playbook Version must be >= 1.");
        }

        if (MaxPainScore < 0 || MaxCoOccurrenceBonus < 0 || MaxTriangulationBonus < 0 || MaxIcpFitScore < 0 || MaxOfferFitScore < 0)
        {
            errors.Add("All playbook score component caps must be non-negative.");
        }

        var maxSum = MaxPainScore + MaxCoOccurrenceBonus + MaxTriangulationBonus + MaxIcpFitScore + MaxOfferFitScore;
        if (maxSum is < 50 or > 120)
        {
            errors.Add($"Playbook score component caps sum to {maxSum}; expected between 50 and 120.");
        }

        if (CoOccurrenceRules is null)
        {
            errors.Add("Playbook CoOccurrenceRules must not be null.");
        }

        if (TechTagRules is null)
        {
            errors.Add("Playbook TechTagRules must not be null.");
        }

        if (ExcludedDomains is null || ExcludedSuffixes is null || AgencyPhraseExclusions is null || RssWatchlistFeeds is null)
        {
            errors.Add("Playbook exclusion and feed collections must not be null.");
        }

        if (KeywordRules is null || KeywordRules.Count == 0)
        {
            errors.Add("Playbook must define at least one KeywordRule.");
        }
        else
        {
            foreach (var rule in KeywordRules)
            {
                if (string.IsNullOrWhiteSpace(rule.Name) || string.IsNullOrWhiteSpace(rule.Family))
                {
                    errors.Add("Each KeywordRule must have a non-empty Name and Family.");
                }

                if (rule.Weight <= 0)
                {
                    errors.Add($"KeywordRule '{rule.Name}' weight must be positive.");
                }

                if (rule.Keywords is null || rule.Keywords.Count == 0)
                {
                    errors.Add($"KeywordRule '{rule.Name}' must contain at least one keyword.");
                }
            }
        }

        return errors;
    }
}
