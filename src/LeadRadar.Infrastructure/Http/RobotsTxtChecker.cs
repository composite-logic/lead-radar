using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Ports;

namespace LeadRadar.Infrastructure.Http;

/// <summary>
/// RFC 9309-inspired per-host cached <c>robots.txt</c> policy checker honoring longest-match <c>Allow</c>/<c>Disallow</c> rules and wildcards.
/// </summary>
public sealed class RobotsTxtChecker : IRobotsPolicyChecker
{
    private const string BotToken = "compositelogic-leadradar";
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(1);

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
            var policy = await FetchPolicyAsync(targetUri, cancellationToken);
            cached = new CachedPolicy(policy, now + CacheTtl);
            _cache[authorityKey] = cached;
        }

        return cached.Policy.IsPathAllowed(targetUri.PathAndQuery);
    }

    private async Task<RobotsPolicy> FetchPolicyAsync(Uri targetUri, CancellationToken cancellationToken)
    {
        var robotsUri = new Uri($"{targetUri.Scheme}://{targetUri.Authority}/robots.txt");
        try
        {
            var response = await _httpClient.GetStringAsync(robotsUri, cancellationToken: cancellationToken);
            if ((int)response.StatusCode is >= 400 and < 500)
            {
                // Per RFC 9309, 4xx (including 404) means no robots restrictions apply.
                return RobotsPolicy.AllowAll;
            }

            if ((int)response.StatusCode >= 500)
            {
                // Per RFC 9309, 5xx should be treated as temporarily disallowing crawls.
                return RobotsPolicy.DisallowAll;
            }

            return RobotsPolicy.Parse(response.Body, BotToken);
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
            // Network failure fetching robots.txt fails safe (disallow crawl on that host).
            return RobotsPolicy.DisallowAll;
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
                    }
                }
                else if (directive.Equals("Disallow", StringComparison.OrdinalIgnoreCase) ||
                         directive.Equals("Allow", StringComparison.OrdinalIgnoreCase))
                {
                    sawRuleInGroup = true;
                    if (string.IsNullOrEmpty(value))
                    {
                        continue;
                    }

                    var isAllow = directive.Equals("Allow", StringComparison.OrdinalIgnoreCase);
                    if (inSpecificGroup)
                    {
                        specificRules.Add(new RobotsRule(value, isAllow));
                    }
                    else if (inWildcardGroup)
                    {
                        wildcardRules.Add(new RobotsRule(value, isAllow));
                    }
                }
            }

            var activeRules = specificRules.Count > 0 ? specificRules : wildcardRules;
            return new RobotsPolicy(activeRules, allowByDefault: true);
        }

        private static bool Matches(string pattern, string path)
        {
            var anchorEnd = pattern.EndsWith('$');
            var effective = anchorEnd ? pattern[..^1] : pattern;

            return WildcardMatch(effective, 0, path, 0, anchorEnd);
        }

        private static bool WildcardMatch(string pattern, int pi, string text, int ti, bool anchorEnd)
        {
            while (pi < pattern.Length)
            {
                if (pattern[pi] == '*')
                {
                    while (pi < pattern.Length && pattern[pi] == '*')
                    {
                        pi++;
                    }

                    if (pi == pattern.Length)
                    {
                        return true;
                    }

                    for (var k = ti; k <= text.Length; k++)
                    {
                        if (WildcardMatch(pattern, pi, text, k, anchorEnd))
                        {
                            return true;
                        }
                    }

                    return false;
                }

                if (ti >= text.Length || pattern[pi] != text[ti])
                {
                    return false;
                }

                pi++;
                ti++;
            }

            return !anchorEnd || ti == text.Length;
        }
    }

    private sealed record RobotsRule(string Pattern, bool Allow);
}
