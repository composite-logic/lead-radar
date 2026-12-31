using System;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Infrastructure.Enrichment;
using LeadRadar.Infrastructure.Http;
using Xunit;

namespace LeadRadar.Tests;

public sealed class AtsAndDomainEnricherTests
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
    public async Task PublicDomainEnricher_ExtractsGreenhouseAtsJobsAndRecentStatuspageIncidents()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        using var handler = new StubMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("boards-api.greenhouse.io/v1/boards/acme/jobs", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "jobs": [
                    {
                      "id": 101,
                      "title": "Staff AI Platform Engineer (AWS Bedrock / LangGraph)",
                      "absolute_url": "https://boards.greenhouse.io/acme/jobs/101",
                      "updated_at": "2026-12-27T10:00:00Z",
                      "content": "Own AWS Bedrock agent guardrails, Lambda concurrency, and FinOps. Compensation: $215,000 - $255,000."
                    },
                    {
                      "id": 102,
                      "title": "Senior Cloud FinOps & Infrastructure Engineer (AWS)",
                      "absolute_url": "https://boards.greenhouse.io/acme/jobs/102",
                      "updated_at": "2026-12-26T10:00:00Z",
                      "content": "Reduce NAT Gateway and CloudWatch spend."
                    },
                    {
                      "id": 103,
                      "title": "Account Executive",
                      "absolute_url": "https://boards.greenhouse.io/acme/jobs/103",
                      "updated_at": "2026-12-25T10:00:00Z",
                      "content": "Enterprise sales role."
                    }
                  ]
                }
                """);
            }

            if (url.Contains("status.acme.io/api/v2/incidents.json", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "incidents": [
                    {
                      "id": "inc-77",
                      "name": "Elevated 429 rate limits and inference latency spike on AI API",
                      "status": "resolved",
                      "impact": "major",
                      "shortlink": "https://status.acme.io/incidents/inc-77",
                      "created_at": "2026-12-24T15:00:00Z"
                    }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new SafePublicHttpClient(handler, new StubDnsResolver());
        var robots = new RobotsTxtChecker(http, TimeProvider.System);
        var atsClient = new AtsBoardClient(http);
        var enricher = new PublicDomainEnricher(http, robots, atsClient, new FixedTimeProvider(now));

        var signals = await enricher.EnrichAsync(CompanyDomain.Parse("acme.io"), "Acme", CancellationToken.None);

        Assert.Contains(signals, s =>
            s.SourceKind == SignalSourceKind.AtsJobBoard &&
            s.OpenAiAwsRoleCount == 2 &&
            s.SalaryBandHint is not null);

        Assert.Contains(signals, s =>
            s.SourceKind == SignalSourceKind.StatuspageIncident &&
            s.Title.Contains("429 rate limits", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task AtsBoardClient_FallsBackToLeverAndAshbyWhenGreenhouseReturns404()
    {
        using var handler = new StubMessageHandler(req =>
        {
            var url = req.RequestUri!.AbsoluteUri;
            if (url.Contains("api.ashbyhq.com/posting-api/job-board/metricflow", StringComparison.Ordinal))
            {
                return Json("""
                {
                  "jobs": [
                    {
                      "id": "ash-1",
                      "title": "Principal LLM Infrastructure & AWS Engineer",
                      "jobUrl": "https://jobs.ashbyhq.com/metricflow/ash-1",
                      "publishedAt": "2026-12-28T09:00:00Z",
                      "descriptionPlain": "Scaling AWS Lambda, DynamoDB, and AI agents with cost guardrails."
                    }
                  ]
                }
                """);
            }

            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new SafePublicHttpClient(handler, new StubDnsResolver());
        var atsClient = new AtsBoardClient(http);
        var signal = await atsClient.TryFetchBoardSignalAsync(CompanyDomain.Parse("metricflow.ai"), "MetricFlow", CancellationToken.None);

        Assert.NotNull(signal);
        Assert.Equal(SignalSourceKind.AtsJobBoard, signal.SourceKind);
        Assert.Equal(1, signal.OpenAiAwsRoleCount);
        Assert.Contains("Ashby", signal.Title, StringComparison.OrdinalIgnoreCase);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private static HttpResponseMessage Json(string payload) =>
        new(HttpStatusCode.OK) { Content = new StringContent(payload, Encoding.UTF8, "application/json") };
}
