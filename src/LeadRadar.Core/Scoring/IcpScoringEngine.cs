using System;
using System.Collections.Generic;
using System.Linq;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Playbook;

namespace LeadRadar.Core.Scoring;

/// <summary>
/// Deterministic, zero-LLM ICP scoring engine with word-boundary matching, co-occurrence bonuses, cross-source triangulation, and recency decay.
/// </summary>
public sealed class IcpScoringEngine
{
    private readonly RadarPlaybook _playbook;
    private readonly IcpExclusionPolicy _exclusionPolicy;
    private readonly TimeProvider _timeProvider;

    /// <summary>
    /// Initializes a new <see cref="IcpScoringEngine"/>.
    /// </summary>
    public IcpScoringEngine(RadarPlaybook playbook, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(playbook);
        ArgumentNullException.ThrowIfNull(timeProvider);

        var errors = playbook.Validate();
        if (errors.Count > 0)
        {
            throw new ArgumentException($"Invalid RadarPlaybook: {string.Join("; ", errors)}", nameof(playbook));
        }

        _playbook = playbook;
        _exclusionPolicy = new IcpExclusionPolicy(playbook);
        _timeProvider = timeProvider;
    }

    /// <summary>
    /// Evaluates all signals attributed to a single <see cref="CompanyDomain"/> and returns its <see cref="LeadScore"/> and recommended <see cref="OfferTrack"/>.
    /// </summary>
    public (LeadScore Score, OfferTrack OfferTrack) Evaluate(IReadOnlyList<RawSignal> signals)
    {
        ArgumentNullException.ThrowIfNull(signals);
        if (signals.Count == 0)
        {
            throw new ArgumentException("At least one signal is required to score a lead.", nameof(signals));
        }

        var domain = signals[0].Domain;
        var (isExcluded, exclusionReason) = _exclusionPolicy.Evaluate(domain, signals);
        if (isExcluded)
        {
            return (
                new LeadScore(0, 0, 0, 0, 0, 0, 0.0, true, exclusionReason, [], []),
                OfferTrack.AiMarginDiagnostic);
        }

        var matchedFamilies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedRuleNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var matchedTechTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var rawPain = 0;

        foreach (var rule in _playbook.KeywordRules)
        {
            var matchedForRule = false;
            foreach (var signal in signals)
            {
                var combined = $"{signal.Title}\n{signal.BodyText}";
                foreach (var kw in rule.Keywords)
                {
                    if (ContainsTerm(combined, kw))
                    {
                        matchedForRule = true;
                        break;
                    }
                }

                if (matchedForRule)
                {
                    break;
                }
            }

            if (matchedForRule)
            {
                matchedFamilies.Add(rule.Family);
                matchedRuleNames.Add(rule.Name);
                rawPain += rule.Weight;
            }
        }

        // ATS job boards and Statuspage incidents contribute native domain family evidence even when terse.
        if (signals.Any(s => s.SourceKind == SignalSourceKind.AtsJobBoard && (s.OpenAiAwsRoleCount ?? 0) > 0))
        {
            matchedFamilies.Add("hiring_budget");
        }

        if (signals.Any(s => s.SourceKind == SignalSourceKind.StatuspageIncident))
        {
            matchedFamilies.Add("ops_stress");
        }

        foreach (var tagRule in _playbook.TechTagRules)
        {
            foreach (var signal in signals)
            {
                var combined = $"{signal.Title}\n{signal.BodyText}";
                if (tagRule.Patterns.Any(p => ContainsTerm(combined, p)))
                {
                    matchedTechTags.Add(tagRule.Tag);
                    break;
                }
            }
        }

        var painScore = Math.Min(_playbook.MaxPainScore, rawPain);

        var coOccurrenceBonus = 0;
        foreach (var coRule in _playbook.CoOccurrenceRules)
        {
            if (coRule.RequiredFamilies.All(f => matchedFamilies.Contains(f)))
            {
                matchedRuleNames.Add(coRule.Name);
                coOccurrenceBonus = Math.Max(coOccurrenceBonus, coRule.Bonus);
            }
        }

        coOccurrenceBonus = Math.Min(_playbook.MaxCoOccurrenceBonus, coOccurrenceBonus);

        // Cross-source triangulation rewards independent corroboration across distinct public channels.
        var distinctSourceCount = signals.Select(s => s.SourceKind).Distinct().Count();
        var triangulationBonus = distinctSourceCount switch
        {
            >= 3 => _playbook.MaxTriangulationBonus,
            2 => Math.Min(_playbook.MaxTriangulationBonus, 10),
            _ => 0
        };

        // Recency multiplier based on freshest signal observed for this company.
        var newestObservedAt = signals.Max(s => s.ObservedAt);
        var ageDays = (_timeProvider.GetUtcNow() - newestObservedAt).TotalDays;
        var recencyMultiplier = ageDays switch
        {
            <= 14 => 1.0,
            <= 30 => 0.75,
            <= 60 => 0.45,
            _ => 0.15
        };

        // ICP fit captures concrete mid-market/budget indicators without relying on paid firmographic brokers.
        var icpFit = 8; // Valid corporate domain baseline
        if (signals.Any(s => s.HasVerifiedOrgProfile || s.SourceKind == SignalSourceKind.AtsJobBoard))
        {
            icpFit += 7;
        }

        if (signals.Any(s => (s.OpenAiAwsRoleCount ?? 0) >= 2 || !string.IsNullOrWhiteSpace(s.SalaryBandHint)))
        {
            icpFit += 5;
        }

        if (signals.Count >= 2 || signals.Any(s => s.Contact is { Confidence: ContactConfidence.VerifiedPublic }))
        {
            icpFit += 5;
        }

        icpFit = Math.Min(_playbook.MaxIcpFitScore, icpFit);

        var offerTrack = RouteOfferTrack(matchedFamilies);
        var hasDirectOfferSignal = matchedFamilies.Contains("agent_cost") ||
                                   matchedFamilies.Contains("aws_finops") ||
                                   (matchedFamilies.Contains("ai_agents") && matchedFamilies.Contains("aws_stack"));
        var offerFitRaw = hasDirectOfferSignal
            ? _playbook.MaxOfferFitScore
            : (matchedFamilies.Count > 0 ? _playbook.MaxOfferFitScore / 2 : 0);

        // Apply recency decay to time-sensitive pain, co-occurrence, triangulation, and offer urgency.
        var decayedPain = (int)Math.Round(painScore * recencyMultiplier, MidpointRounding.AwayFromZero);
        var decayedCoOccurrence = (int)Math.Round(coOccurrenceBonus * recencyMultiplier, MidpointRounding.AwayFromZero);
        var decayedTriangulation = (int)Math.Round(triangulationBonus * recencyMultiplier, MidpointRounding.AwayFromZero);
        var decayedOfferFit = (int)Math.Round(offerFitRaw * recencyMultiplier, MidpointRounding.AwayFromZero);

        var total = Math.Clamp(decayedPain + decayedCoOccurrence + decayedTriangulation + icpFit + decayedOfferFit, 0, 100);

        var score = new LeadScore(
            Total: total,
            PainScore: decayedPain,
            CoOccurrenceBonus: decayedCoOccurrence,
            TriangulationBonus: decayedTriangulation,
            IcpFitScore: icpFit,
            OfferFitScore: decayedOfferFit,
            RecencyMultiplier: recencyMultiplier,
            IsExcluded: false,
            ExclusionReason: null,
            MatchedTechTags: matchedTechTags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList(),
            MatchedRuleNames: matchedRuleNames.OrderBy(r => r, StringComparer.OrdinalIgnoreCase).ToList());

        return (score, offerTrack);
    }

    /// <summary>
    /// Extracts an <see cref="EvidenceCitation"/> with matched keywords and tech-stack tags for a single signal.
    /// </summary>
    public EvidenceCitation BuildCitation(RawSignal signal)
    {
        ArgumentNullException.ThrowIfNull(signal);
        var combined = $"{signal.Title}\n{signal.BodyText}";

        var keywords = new List<string>();
        foreach (var rule in _playbook.KeywordRules)
        {
            foreach (var kw in rule.Keywords)
            {
                if (ContainsTerm(combined, kw) && !keywords.Contains(kw, StringComparer.OrdinalIgnoreCase))
                {
                    keywords.Add(kw);
                }
            }
        }

        var tags = new List<string>();
        foreach (var tagRule in _playbook.TechTagRules)
        {
            if (tagRule.Patterns.Any(p => ContainsTerm(combined, p)))
            {
                tags.Add(tagRule.Tag);
            }
        }

        var excerpt = BuildExcerpt(signal.BodyText, 240);
        var preservedFullText = BuildExcerpt(signal.BodyText, 4000);
        return new EvidenceCitation(
            SignalExternalId: signal.ExternalId,
            SourceKind: signal.SourceKind,
            SourceUrl: signal.SourceUrl,
            Title: signal.Title.Trim(),
            Excerpt: excerpt,
            ObservedAt: signal.ObservedAt,
            MatchedKeywords: keywords.Take(8).ToList(),
            TechStackTags: tags.OrderBy(t => t, StringComparer.OrdinalIgnoreCase).ToList(),
            FullText: preservedFullText,
            HasVerifiedOrgProfile: signal.HasVerifiedOrgProfile,
            OpenAiAwsRoleCount: signal.OpenAiAwsRoleCount,
            SalaryBandHint: signal.SalaryBandHint);
    }

    /// <summary>
    /// Performs case-insensitive matching with ASCII word-boundary checks to prevent substring false positives.
    /// </summary>
    public static bool ContainsTerm(string text, string term)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrWhiteSpace(term))
        {
            return false;
        }

        var needle = term.Trim();
        var startsWord = char.IsAsciiLetterOrDigit(needle[0]);
        var endsWord = char.IsAsciiLetterOrDigit(needle[^1]);
        var startsDot = needle[0] == '.';
        var index = 0;

        while ((index = text.IndexOf(needle, index, StringComparison.OrdinalIgnoreCase)) >= 0)
        {
            var leftOk = startsDot
                ? index == 0 || (!char.IsAsciiLetterOrDigit(text[index - 1]) && text[index - 1] != '-' && text[index - 1] != '/')
                : !startsWord || index == 0 || !char.IsAsciiLetterOrDigit(text[index - 1]);
            var afterIndex = index + needle.Length;
            var rightOk = !endsWord || afterIndex >= text.Length || !char.IsAsciiLetterOrDigit(text[afterIndex]);

            if (leftOk && rightOk)
            {
                return true;
            }

            index++;
        }

        return false;
    }

    private static OfferTrack RouteOfferTrack(HashSet<string> families)
    {
        if (families.Contains("agent_cost"))
        {
            return OfferTrack.MeterHoldShadowPilot;
        }

        if (families.Contains("ai_agents") && (families.Contains("aws_stack") || families.Contains("hiring_budget") || families.Contains("ops_stress")))
        {
            return OfferTrack.ProductionAiUnlockSprint;
        }

        return OfferTrack.AiMarginDiagnostic;
    }

    private static string BuildExcerpt(string raw, int maxLength)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return string.Empty;
        }

        var collapsed = string.Join(' ', raw.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        if (collapsed.Length <= maxLength)
        {
            return collapsed;
        }

        return $"{collapsed[..(maxLength - 1)].TrimEnd()}…";
    }
}
