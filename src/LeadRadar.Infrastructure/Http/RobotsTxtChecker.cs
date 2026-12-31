using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Ports;

namespace LeadRadar.Infrastructure.Http;

/// <summary>
/// RFC 9309-inspired per-host cached <c>robots.txt</c> checker using iterative O(P*T) wildcard matching (immune to ReDoS and StackOverflow).
/// </summary>
public sealed class RobotsTxtChecker : IRobotsPolicyChecker
{
    private const string BotToken = "compositelogic-leadradar";
    private const int MaxRulesPerHost = 256;
    private const int MaxPatternLength = 512;
    private static readonly TimeSpan SuccessCacheTtl = TimeSpan.FromHours(1);
    private static readonly TimeSpan ErrorCacheTtl = TimeSpan.FromMinutes(5);

    private readonly SafePublicHttpClient _httpClient;
    private readonly TimeProvider _timeProvider;
    private readonly ConcurrentDictionary<string, CachedPolicy> _cache = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Initializes a new <see cref="RobotsTxtChecker"/>.</summary>
    public RobotsTxtChecker(SafePublicHttpClient httpClient, TimeProvider timeProvider)
    {
        ArgumentNullException.ThrowIfNull(httpClient);
        ArgumentNullException.ThrowIfNull(timeProvider);

        _httpClient = httpClient;
        _timeProvider = timeProvider;
    }

    /// <inheritdoc />
    public async Task<bool> IsAllowedAsync(Uri targetUri, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(targetUri);

        var authorityKey = $"{targetUri.Scheme}://{targetUri.Authority}";
        var now = _timeProvider.GetUtcNow();

        if (!_cache.TryGetValue(authorityKey, out var cached) || cached.ExpiresAt <= now)
        {
            var (policy, ttl) = await FetchPolicyAsync(targetUri, cancellationToken);
            cached = new CachedPolicy(policy, now + ttl);
            _cache[authorityKey] = cached;
        }

        return cached.Policy.IsPathAllowed(targetUri.PathAndQuery);
    }

    private async Task<(RobotsPolicy Policy, TimeSpan Ttl)> FetchPolicyAsync(Uri targetUri, CancellationToken cancellationToken)
    {
        var robotsUri = new Uri($"{targetUri.Scheme}://{targetUri.Authority}/robots.txt");
        try
        {
            var response = await _httpClient.GetStringAsync(robotsUri, cancellationToken: cancellationToken);
            if ((int)response.StatusCode is >= 400 and < 500)
            {
                return (RobotsPolicy.AllowAll, SuccessCacheTtl);
            }

            if ((int)response.StatusCode >= 500)
            {
                return (RobotsPolicy.DisallowAll, ErrorCacheTtl);
            }

            return (RobotsPolicy.Parse(response.Body, BotToken), SuccessCacheTtl);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (SsrfBlockedException)
        {
            throw;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return (RobotsPolicy.DisallowAll, ErrorCacheTtl);
        }
    }

    private sealed record CachedPolicy(RobotsPolicy Policy, DateTimeOffset ExpiresAt);

    private sealed class RobotsPolicy
    {
        public static readonly RobotsPolicy AllowAll = new([], allowByDefault: true);
        public static readonly RobotsPolicy DisallowAll = new([], allowByDefault: false);

        private readonly List<RobotsRule> _rules;
        private readonly bool _allowByDefault;

        private RobotsPolicy(List<RobotsRule> rules, bool allowByDefault)
        {
            _rules = rules;
            _allowByDefault = allowByDefault;
        }

        public bool IsPathAllowed(string pathAndQuery)
        {
            if (!_allowByDefault)
            {
                return false;
            }

            if (_rules.Count == 0)
            {
                return true;
            }

            var path = string.IsNullOrEmpty(pathAndQuery) ? "/" : pathAndQuery;
            RobotsRule? bestMatch = null;

            foreach (var rule in _rules)
            {
                if (!Matches(rule.Pattern, path))
                {
                    continue;
                }

                if (bestMatch is null ||
                    rule.Pattern.Length > bestMatch.Pattern.Length ||
                    (rule.Pattern.Length == bestMatch.Pattern.Length && rule.Allow && !bestMatch.Allow))
                {
                    bestMatch = rule;
                }
            }

            return bestMatch?.Allow ?? true;
        }

        public static RobotsPolicy Parse(string content, string botToken)
        {
            var specificRules = new List<RobotsRule>();
            var wildcardRules = new List<RobotsRule>();

            var matchedSpecificGroup = false;
            var inSpecificGroup = false;
            var inWildcardGroup = false;
            var sawRuleInGroup = false;

            foreach (var rawLine in content.Split('\n'))
            {
                var line = rawLine.Trim();
                var commentIndex = line.IndexOf('#', StringComparison.Ordinal);
                if (commentIndex >= 0)
                {
                    line = line[..commentIndex].Trim();
                }

                var colonIndex = line.IndexOf(':', StringComparison.Ordinal);
                if (colonIndex <= 0)
                {
                    continue;
                }

                var directive = line[..colonIndex].Trim();
                var value = line[(colonIndex + 1)..].Trim();

                if (directive.Equals("User-agent", StringComparison.OrdinalIgnoreCase))
                {
                    if (string.IsNullOrEmpty(value))
                    {
                        continue;
                    }

                    if (sawRuleInGroup)
                    {
                        inSpecificGroup = false;
                        inWildcardGroup = false;
                        sawRuleInGroup = false;
                    }

                    if (value.Equals("*", StringComparison.Ordinal))
                    {
                        inWildcardGroup = true;
                    }
                    else if (botToken.StartsWith(value, StringComparison.OrdinalIgnoreCase))
                    {
                        inSpecificGroup = true;
                        matchedSpecificGroup = true;
                    }
                }
                else if (directive.Equals("Disallow", StringComparison.OrdinalIgnoreCase) ||
                         directive.Equals("Allow", StringComparison.OrdinalIgnoreCase))
                {
                    sawRuleInGroup = true;
                    if (string.IsNullOrEmpty(value) || value.Length > MaxPatternLength)
                    {
                        continue;
                    }

                    var isAllow = directive.Equals("Allow", StringComparison.OrdinalIgnoreCase);
                    if (inSpecificGroup && specificRules.Count < MaxRulesPerHost)
                    {
                        specificRules.Add(new RobotsRule(value, isAllow));
                    }
                    else if (inWildcardGroup && wildcardRules.Count < MaxRulesPerHost)
                    {
                        wildcardRules.Add(new RobotsRule(value, isAllow));
                    }
                }
            }

            // Per RFC 9309, if a specific bot group matched (even with empty Disallow = allow all), do NOT fall back to '*'.
            var activeRules = matchedSpecificGroup ? specificRules : wildcardRules;
            return new RobotsPolicy(activeRules, allowByDefault: true);
        }

        /// <summary>
        /// Iterative two-pointer wildcard matcher (O(P*T) worst-case, zero recursion, zero exponential backtracking).
        /// </summary>
        private static bool Matches(string pattern, string path)
        {
            var anchorEnd = pattern.EndsWith('$');
            var pLen = anchorEnd ? pattern.Length - 1 : pattern.Length;
            var tLen = path.Length;

            int pi = 0, ti = 0;
            int starPi = -1, starTi = -1;

            while (ti < tLen)
            {
                if (pi < pLen && pattern[pi] == '*')
                {
                    while (pi < pLen && pattern[pi] == '*')
                    {
                        pi++;
                    }

                    starPi = pi;
                    starTi = ti;
                    if (pi == pLen)
                    {
                        return true;
                    }
                }
                else if (pi < pLen && pattern[pi] == path[ti])
                {
                    pi++;
                    ti++;
                    if (pi == pLen && !anchorEnd)
                    {
                        return true;
                    }
                }
                else if (starPi != -1)
                {
                    starTi++;
                    ti = starTi;
                    pi = starPi;
                }
                else
                {
                    return false;
                }
            }

            while (pi < pLen && pattern[pi] == '*')
            {
                pi++;
            }

            return pi == pLen;
        }
    }

    private sealed record RobotsRule(string Pattern, bool Allow);
}
