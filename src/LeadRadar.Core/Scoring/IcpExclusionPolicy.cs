using System;
using System.Collections.Generic;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Playbook;

namespace LeadRadar.Core.Scoring;

/// <summary>
/// Evaluates hard ICP disqualifiers (hyperscalers/FAANG, academic/government TLDs, and recruiting agencies).
/// </summary>
public sealed class IcpExclusionPolicy
{
    private readonly HashSet<string> _excludedDomains;
    private readonly IReadOnlyList<string> _excludedSuffixes;
    private readonly IReadOnlyList<string> _agencyPhrases;

    /// <summary>
    /// Creates an exclusion policy from the configured <see cref="RadarPlaybook"/>.
    /// </summary>
    public IcpExclusionPolicy(RadarPlaybook playbook)
    {
        ArgumentNullException.ThrowIfNull(playbook);
        _excludedDomains = new HashSet<string>(playbook.ExcludedDomains, StringComparer.OrdinalIgnoreCase);
        _excludedSuffixes = playbook.ExcludedSuffixes;
        _agencyPhrases = playbook.AgencyPhraseExclusions;
    }

    /// <summary>
    /// Checks whether the given domain or signal text triggers a hard ICP exclusion.
    /// </summary>
    public (bool IsExcluded, string? Reason) Evaluate(CompanyDomain domain, IReadOnlyList<RawSignal> signals)
    {
        ArgumentNullException.ThrowIfNull(domain);
        ArgumentNullException.ThrowIfNull(signals);

        foreach (var excluded in _excludedDomains)
        {
            if (domain.Value.Equals(excluded, StringComparison.OrdinalIgnoreCase) ||
                domain.Value.EndsWith($".{excluded}", StringComparison.OrdinalIgnoreCase))
            {
                return (true, $"Excluded enterprise/hyperscaler domain: {domain.Value}");
            }
        }

        foreach (var suffix in _excludedSuffixes)
        {
            if (domain.Value.EndsWith(suffix, StringComparison.OrdinalIgnoreCase))
            {
                return (true, $"Excluded non-commercial TLD suffix: {suffix}");
            }
        }

        foreach (var signal in signals)
        {
            var combined = $"{signal.Title}\n{signal.BodyText}";
            foreach (var phrase in _agencyPhrases)
            {
                if (combined.Contains(phrase, StringComparison.OrdinalIgnoreCase))
                {
                    return (true, $"Recruiting/staffing agency phrase detected: '{phrase}'");
                }
            }
        }

        return (false, null);
    }
}
