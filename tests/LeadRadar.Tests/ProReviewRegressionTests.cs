using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Cli;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Playbook;
using LeadRadar.Core.Ports;
using LeadRadar.Core.Scoring;
using LeadRadar.Infrastructure.Enrichment;
using LeadRadar.Infrastructure.Http;
using LeadRadar.Infrastructure.Persistence;
using LeadRadar.Infrastructure.Rendering;
using LeadRadar.Infrastructure.Sources;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LeadRadar.Tests;

/// <summary>
/// Regression suite pinning all P0/P1 findings from the Principal .NET Code Review.
/// </summary>
public sealed class ProReviewRegressionTests : IDisposable
{
    private readonly string _tempDir;

    public ProReviewRegressionTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lead-radar-reg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    private sealed class StubDnsResolver(IReadOnlyDictionary<string, IPAddress[]> map) : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult(map.TryGetValue(host, out var ips) ? ips : [IPAddress.Parse("93.184.216.34")]);
    }

    private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Theory]
    [InlineData("64:ff9b::169.254.169.254", false)]   // NAT64 RFC 6052
    [InlineData("64:ff9b:1::1", false)]               // NAT64 local-use RFC 8215
    [InlineData("2002:a9fe:a9fe::1", false)]          // 6to4 embedding IMDS
    [InlineData("::127.0.0.1", false)]                // Deprecated IPv4-compatible
    [InlineData("::ffff:0:169.254.169.254", false)]   // IPv4-translated
    [InlineData("2001:db8::1", false)]                // Documentation
    [InlineData("2001::1", false)]                    // Teredo
    [InlineData("3fff::1", false)]                    // Documentation RFC 9637
    [InlineData("192.88.99.1", false)]                // 6to4 Relay Anycast
    [InlineData("2606:4700:4700::1111", true)]        // Cloudflare public IPv6
    public void IpAddressSecurity_BlocksIpv6Nat64_6to4_AndReservedSubranges(string ipText, bool expectedAllowed)
    {
        Assert.Equal(expectedAllowed, IpAddressSecurity.IsPublicRoutable(IPAddress.Parse(ipText)));
    }

    [Fact]
    public async Task SafePublicHttpClient_StripsSensitiveHeadersOnHttpsToHttpDowngrade_AndBlocksBracketedIpv6Loopback()
    {
        string? seenAuthOnSecondHop = null;
        string? seenCookieOnSecondHop = null;
        using var handler = new StubMessageHandler(req =>
        {
            if (req.RequestUri!.Scheme == "https")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("http://api.example.com/downgraded");
                return redirect;
            }

            seenAuthOnSecondHop = req.Headers.Authorization?.ToString();
            seenCookieOnSecondHop = req.Headers.Contains("Cookie") ? "present" : null;
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("ok") };
        });

        using var client = new SafePublicHttpClient(handler, new StubDnsResolver(new Dictionary<string, IPAddress[]>()));

        await Assert.ThrowsAsync<SsrfBlockedException>(() =>
            client.GetStringAsync(new Uri("http://[::1]/secret"), cancellationToken: CancellationToken.None));

        var headers = new Dictionary<string, string>
        {
            ["Authorization"] = "Bearer secret-token",
            ["Cookie"] = "session=xyz"
        };

        var resp = await client.GetStringAsync(new Uri("https://api.example.com/start"), headers, "etag-1", CancellationToken.None);
        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Null(seenAuthOnSecondHop);
        Assert.Null(seenCookieOnSecondHop);
    }

    [Fact]
    public async Task RobotsTxtChecker_ResistsAdversarialWildcardBacktracking_AndRespectsSpecificGroupEmptyDisallow()
    {
        using var handler = new StubMessageHandler(req =>
        {
            if (req.RequestUri!.Host == "evil-robots.example.com")
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("User-agent: *\nDisallow: /*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*a*b$\n")
                };
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    User-agent:
                    Disallow: /should-not-hijack

                    User-agent: CompositeLogic-LeadRadar
                    Disallow:

                    User-agent: *
                    Disallow: /
                    """)
            };
        });

        using var client = new SafePublicHttpClient(handler, new StubDnsResolver(new Dictionary<string, IPAddress[]>()));
        var checker = new RobotsTxtChecker(client, TimeProvider.System);

        var sw = Stopwatch.StartNew();
        var allowedEvil = await checker.IsAllowedAsync(
            new Uri("https://evil-robots.example.com/" + new string('a', 60)),
            CancellationToken.None);
        sw.Stop();

        Assert.True(allowedEvil);
        Assert.True(sw.ElapsedMilliseconds < 500, $"Backtracking took {sw.ElapsedMilliseconds}ms");

        // Explicit specific bot group with empty Disallow overrides '*' Disallow: /
        Assert.True(await checker.IsAllowedAsync(new Uri("https://good-robots.example.com/blog/rss.xml"), CancellationToken.None));
    }

    [Fact]
    public void IcpExclusionAndTechTags_BlockFaangSubdomains_MalformedDomains_AndFalseTechTags()
    {
        Assert.False(CompanyDomain.TryParse("acme..io", out _));
        Assert.False(CompanyDomain.TryParse("bucket.s3.amazonaws.com", out _));

        var policy = new IcpExclusionPolicy(DefaultPlaybook.Create());
        var now = DateTimeOffset.UtcNow;

        foreach (var sub in new[] { "research.google.com", "developer.nvidia.com", "ai.meta.com", "labs.openai.com" })
        {
            var domain = CompanyDomain.Parse(sub);
            var (excluded, _) = policy.Evaluate(domain, []);
            Assert.True(excluded, $"Expected FAANG subdomain '{sub}' to be excluded.");
        }

        var engine = new IcpScoringEngine(DefaultPlaybook.Create(), new FixedTimeProvider(now));
        var signal = new RawSignal(
            "t-1",
            SignalSourceKind.HackerNewsPain,
            "CloudTest",
            CompanyDomain.Parse("cloudtest.io"),
            "https://cloudtest.io/post",
            "Ready to go live on cloudflare.net",
            "We are ready to go live and serve assets via edge.cloudflare.net",
            now);

        var (score, _) = engine.Evaluate([signal]);
        Assert.DoesNotContain("Go", score.MatchedTechTags);
        Assert.DoesNotContain(".NET", score.MatchedTechTags);
    }

    [Fact]
    public void AtsAndHtmlAndOutreach_HandleEntityEncodedGreenhouse_WordBoundaries_AndCleanHooks()
    {
        var decoded = HnAlgoliaSignalSource.StripHtml("&lt;p&gt;Latency &lt; 50ms on AWS Bedrock&lt;/p&gt;", decodeBeforeStripping: true);
        Assert.Contains("Latency < 50ms on AWS Bedrock", decoded, StringComparison.Ordinal);
        Assert.DoesNotContain("<p>", decoded, StringComparison.Ordinal);

        Assert.False(AtsBoardClient.IsRelevantRole("Customer Support Agent", "Please do not misread customer tickets"));
        Assert.True(AtsBoardClient.IsRelevantRole("Staff AI Platform Engineer", "Own AWS Bedrock AI agents and SRE reliability"));

        var citation = new EvidenceCitation(
            "ats-1",
            SignalSourceKind.AtsJobBoard,
            "https://boards.greenhouse.io/ojin/jobs/1",
            "Greenhouse ATS: 2 open AWS/AI engineering role(s) (Staff Platform Engineer)",
            "Own AWS Bedrock",
            DateTimeOffset.UtcNow,
            ["aws"],
            ["AWS"]);

        var score = new LeadScore(70, 25, 10, 10, 15, 10, 1.0, false, null, ["AWS"], ["Rule"]);
        var brief = new PainBrief(["B1", "B2", "B3"], "Angle", false);
        var draft = OutreachDraftBuilder.Build("Ojin", CompanyDomain.Parse("ojin.ai"), OfferTrack.ProductionAiUnlockSprint, score, brief, [citation], []);

        Assert.DoesNotContain("Greenhouse ATS:", draft.Body, StringComparison.Ordinal);
        Assert.Contains("Staff Platform Engineer", draft.Body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SqliteRepository_ClearsStaleDeltasOnNextScan_AndProtectsHumanTriageFromLostUpdates()
    {
        var dbPath = Path.Combine(_tempDir, "delta-race.db");
        using var repo = new SqliteLeadRepository(dbPath);
        await repo.InitializeAsync(CancellationToken.None);

        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var alpha = CompanyDomain.Parse("alpha.io");
        var beta = CompanyDomain.Parse("beta.io");

        var score = new LeadScore(75, 30, 10, 10, 15, 10, 1.0, false, null, ["AWS"], ["R1"]);
        var brief = new PainBrief(["B1", "B2", "B3"], "Angle", false);
        var draft = new OutreachDraft(null, null, "Subj", "Body", OfferTrack.ProductionAiUnlockSprint, []);

        var alphaLead = Lead.CreateNew(alpha, "Alpha", OfferTrack.ProductionAiUnlockSprint, score, brief, draft, [], [], now);
        await repo.UpsertScannedLeadAsync(alphaLead, CancellationToken.None);

        // Concurrent human triage marks Alpha as Contacted
        var triagedAlpha = alphaLead.ApplyTriage(LeadStatus.Contacted, "Sent Gmail", now.AddDays(5), DismissalReason.None, now);
        await repo.UpdateTriageAsync(triagedAlpha, null, CancellationToken.None);

        // Stale scan snapshot (still Status=New!) runs UpsertScannedLeadAsync -> MUST NOT revert Contacted!
        var staleScanSnapshot = alphaLead with { Score = score with { Total = 80 } };
        await repo.UpsertScannedLeadAsync(staleScanSnapshot, CancellationToken.None);

        var afterRace = await repo.GetByDomainAsync(alpha, CancellationToken.None);
        Assert.NotNull(afterRace);
        Assert.Equal(LeadStatus.Contacted, afterRace.Status);
        Assert.Equal("Sent Gmail", afterRace.Notes);
        Assert.Equal(80, afterRace.Score.Total);

        // Next ScanRun touches ONLY beta.io -> alpha.io stale NEW/delta flags MUST reset atomically!
        var betaLead = Lead.CreateNew(beta, "Beta", OfferTrack.AiMarginDiagnostic, score, brief, draft, [], [], now.AddDays(1));
        await repo.UpsertScannedLeadAsync(betaLead, CancellationToken.None);

        var run2 = new ScanRun("run-2", now.AddDays(1), now.AddDays(1), ["hn"], 1, 1, 0, 1, 0, [], []);
        await repo.SaveScanRunAsync(run2, [beta.Value], CancellationToken.None);

        var alphaAfterRun2 = await repo.GetByDomainAsync(alpha, CancellationToken.None);
        Assert.NotNull(alphaAfterRun2);
        Assert.False(alphaAfterRun2.IsNewSinceLastRun);
        Assert.Equal(0, alphaAfterRun2.LastScoreDelta);

        var deltaOnly = await repo.QueryAsync(new LeadQuery(OnlySinceLastRun: true), CancellationToken.None);
        Assert.Single(deltaOnly);
        Assert.Equal("beta.io", deltaOnly[0].Domain.Value);
    }

    [Fact]
    public async Task SourcesAndCli_UseValidApiQueries_RejectMissingFlagValues_AndNeutralizeBomAndFences()
    {
        var seenUrls = new List<string>();
        using var handler = new StubMessageHandler(req =>
        {
            seenUrls.Add(req.RequestUri!.AbsoluteUri);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("""{"hits":[],"items":[]}""", Encoding.UTF8, "application/json")
            };
        });

        using var http = new SafePublicHttpClient(handler, new StubDnsResolver(new Dictionary<string, IPAddress[]>()));

        var hn = new HnAlgoliaSignalSource(http);
        await hn.FetchAsync(new SignalFetchRequest(DateTimeOffset.UtcNow.AddDays(-7), 5, []), CancellationToken.None);
        Assert.DoesNotContain(seenUrls, u => u.Contains("+OR+", StringComparison.Ordinal) || u.Contains("%20OR%20", StringComparison.Ordinal));

        seenUrls.Clear();
        var gh = new GitHubSignalSource(http, "tok");
        await gh.FetchAsync(new SignalFetchRequest(DateTimeOffset.UtcNow.AddDays(-7), 5, []), CancellationToken.None);
        Assert.All(seenUrls, u => Assert.Contains("advanced_search=true", u, StringComparison.Ordinal));

        // CLI missing non-boolean option value must fail instead of coercing to "true".
        var dbPath = Path.Combine(_tempDir, "cli-err.db");
        await using var provider = ServiceRegistration.BuildServiceProvider(o => o.DatabasePath = dbPath);
        using var stdout = new StringWriter();
        using var stderr = new StringWriter();
        var router = new CliCommandRouter(provider, stdout, stderr);
        var exitCode = await router.ExecuteAsync(["export", "--html"], CancellationToken.None);
        Assert.Equal(1, exitCode);
        Assert.Contains("requires a value", stderr.ToString(), StringComparison.OrdinalIgnoreCase);

        // BOM CSV formula injection & Markdown code-fence breakout
        Assert.Equal("\"'\uFEFF=CMD()\"", CsvDigestRenderer.EscapeCell("\uFEFF=CMD()"));

        var now = DateTimeOffset.UtcNow;
        var tricky = Lead.CreateNew(
            CompanyDomain.Parse("fence.io"),
            "Fence\n## Injected",
            OfferTrack.AiMarginDiagnostic,
            new LeadScore(60, 25, 10, 0, 15, 10, 1.0, false, null, ["AWS"], ["R1"]),
            new PainBrief(["B1", "B2", "B3"], "Angle", false),
            new OutreachDraft(null, null, "Subj", "Line1\n```evil\nLine2", OfferTrack.AiMarginDiagnostic, []),
            [],
            [],
            now);

        var md = new MarkdownDigestRenderer().Render([tricky], null, now);
        Assert.DoesNotContain("\n```evil", md, StringComparison.Ordinal);
        Assert.DoesNotContain("\n## Injected", md, StringComparison.Ordinal);
    }

    public void Dispose()
    {
        SqliteConnection.ClearAllPools();
        if (Directory.Exists(_tempDir))
        {
            Directory.Delete(_tempDir, recursive: true);
        }
    }
}
