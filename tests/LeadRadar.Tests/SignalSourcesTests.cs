using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Infrastructure.Http;
using LeadRadar.Infrastructure.Sources;
using Xunit;

namespace LeadRadar.Tests;

public sealed class SignalSourcesTests
{
    private sealed class StubDnsResolver : IDnsResolver
    {
        public Task<IPAddress[]> ResolveAsync(string host, CancellationToken cancellationToken) =>
            Task.FromResult<IPAddress[]>([IPAddress.Parse("93.184.216.34")]);
    }

    private sealed class StubMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }

    [Fact]
    public async Task HnAlgoliaSignalSource_ParsesHiringThreadDomainSalaryAndDirectEmail()
    {
        using var handler = new StubMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("author_whoishiring", StringComparison.Ordinal))
            {
                return Json("""{"hits":[{"objectID":"42000001","title":"Ask HN: Who is hiring? (December 2026)","created_at":"2026-12-01T16:00:00Z"}]}""");
            }

            if (url.Contains("story_42000001", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "hits": [
                    {
                      "objectID": "42000123",
                      "author": "vfounder",
                      "created_at": "2026-12-28T10:00:00Z",
                      "comment_text": "VectorOps | Staff AWS &amp; LangGraph AI Engineer | Remote US | $200k-$240k | https://vectorops.io<p>We run production AWS Bedrock agents and need help fixing runaway token loops and NAT Gateway costs. Reach out directly to founder@vectorops.io or security@vectorops.io."
                    }
                  ]
                }
                """);
            }

            return Json("""{"hits":[]}""");
        });

        using var http = new SafePublicHttpClient(handler, new StubDnsResolver());
        var source = new HnAlgoliaSignalSource(http);

        var batch = await source.FetchAsync(
            new SignalFetchRequest(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 10, []),
            CancellationToken.None);

        Assert.Empty(batch.Warnings);
        Assert.Single(batch.Signals);
        var signal = batch.Signals[0];
        Assert.Equal(SignalSourceKind.HackerNewsHiring, signal.SourceKind);
        Assert.Equal("vectorops.io", signal.Domain.Value);
        Assert.Equal("VectorOps", signal.CompanyName);
        Assert.Equal("$200k-$240k", signal.SalaryBandHint);
        Assert.NotNull(signal.Contact);
        Assert.Equal("founder@vectorops.io", signal.Contact.Email);
        Assert.Equal(ContactSource.HnDirectEmail, signal.Contact.Source);
    }

    [Fact]
    public async Task GitHubSignalSource_HandlesRateLimitGracefully_AndResolvesOrgDomainWhileFilteringHobbyists()
    {
        var hit429 = false;
        using var handler = new StubMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("/search/issues", StringComparison.Ordinal))
            {
                if (url.Contains("bedrock", StringComparison.OrdinalIgnoreCase) && !hit429)
                {
                    hit429 = true;
                    var limited = new HttpResponseMessage(HttpStatusCode.TooManyRequests);
                    limited.Headers.Add("X-RateLimit-Remaining", "0");
                    return limited;
                }

                return Json("""
                {
                  "items": [
                    {
                      "id": 9001,
                      "html_url": "https://github.com/acme-agents/runtime/issues/42",
                      "repository_url": "https://api.github.com/repos/acme-agents/runtime",
                      "title": "Runaway agent loop burning LLM token budget on AWS",
                      "body": "Tool retries spiked our Bedrock and OpenAI spend.",
                      "created_at": "2026-12-27T12:00:00Z",
                      "user": { "login": "jdoe", "html_url": "https://github.com/jdoe" }
                    },
                    {
                      "id": 9002,
                      "html_url": "https://github.com/solo-dev/toy/issues/1",
                      "repository_url": "https://api.github.com/repos/solo-dev/toy",
                      "title": "Runaway agent loop test",
                      "body": "Hobby project",
                      "created_at": "2026-12-27T12:00:00Z",
                      "user": { "login": "solo-dev", "html_url": "https://github.com/solo-dev" }
                    }
                  ]
                }
                """);
            }

            if (url.EndsWith("/orgs/acme-agents", StringComparison.Ordinal))
            {
                return Json("""{"login":"acme-agents","name":"Acme Agents Inc","blog":"https://www.acmeagents.ai","email":"cto@acmeagents.ai"}""");
            }

            if (url.EndsWith("/orgs/solo-dev", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            if (url.EndsWith("/users/jdoe", StringComparison.Ordinal))
            {
                return Json("""{"login":"jdoe","name":"Jane Doe","email":"jane@acmeagents.ai","html_url":"https://github.com/jdoe"}""");
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new SafePublicHttpClient(handler, new StubDnsResolver());
        var source = new GitHubSignalSource(http, token: "test-token");

        var batch = await source.FetchAsync(
            new SignalFetchRequest(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 10, []),
            CancellationToken.None);

        Assert.NotEmpty(batch.Warnings); // Captured 429 warning without crashing!
        Assert.Single(batch.Signals); // Solo hobby repo excluded; Org repo kept!
        var signal = batch.Signals[0];
        Assert.Equal("acmeagents.ai", signal.Domain.Value);
        Assert.Equal("Acme Agents Inc", signal.CompanyName);
        Assert.True(signal.HasVerifiedOrgProfile);
        Assert.Equal("jane@acmeagents.ai", signal.Contact?.Email);
    }

    [Fact]
    public async Task RssWatchlistSignalSource_ParsesAtomAndRssFeedsSafely()
    {
        using var handler = new StubMessageHandler(req =>
        {
            if (req.RequestUri!.AbsolutePath == "/robots.txt")
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """
                    <?xml version="1.0" encoding="utf-8"?>
                    <rss version="2.0">
                      <channel>
                        <title>MetricFlow Engineering</title>
                        <item>
                          <title>How we tamed AWS NAT Gateway and Bedrock latency spikes</title>
                          <link>https://blog.metricflow.ai/aws-bedrock-costs</link>
                          <pubDate>Mon, 28 Dec 2026 12:00:00 GMT</pubDate>
                          <description>Our LangGraph agents hit 429 rate limits and high AWS bill shock.</description>
                        </item>
                      </channel>
                    </rss>
                    """,
                    Encoding.UTF8,
                    "application/rss+xml")
            };
        });

        using var http = new SafePublicHttpClient(handler, new StubDnsResolver());
        var robots = new RobotsTxtChecker(http, TimeProvider.System);
        var source = new RssWatchlistSignalSource(http, robots);

        var batch = await source.FetchAsync(
            new SignalFetchRequest(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero), 10, ["https://blog.metricflow.ai/rss.xml"]),
            CancellationToken.None);

        Assert.Single(batch.Signals);
        Assert.Equal("metricflow.ai", batch.Signals[0].Domain.Value);
        Assert.Equal(SignalSourceKind.RssWatchlist, batch.Signals[0].SourceKind);
    }

    private static HttpResponseMessage Json(string payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
}
