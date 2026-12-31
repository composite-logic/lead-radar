using System;
using System.Collections.Generic;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Playbook;
using LeadRadar.Core.Scoring;
using Xunit;

namespace LeadRadar.Tests;

public sealed class DomainAndScoringTests
{
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Theory]
    [InlineData("https://www.acme.io/careers?utm_source=hn", "acme.io")]
    [InlineData("http://blog.acme.io/2026/aws-costs", "acme.io")]
    [InlineData("status.acme.io", "acme.io")]
    [InlineData("https://WWW.ACME.CO.UK/about", "acme.co.uk")]
    [InlineData("engineering.metricflow.ai/", "metricflow.ai")]
    public void CompanyDomain_NormalizesValidCompanyUrls(string raw, string expected)
    {
        var ok = CompanyDomain.TryParse(raw, out var domain);
        Assert.True(ok);
        Assert.NotNull(domain);
        Assert.Equal(expected, domain.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("localhost")]
    [InlineData("127.0.0.1")]
    [InlineData("192.168.1.10")]
    [InlineData("https://gmail.com")]
    [InlineData("https://github.com/acme/repo")]
    [InlineData("https://acme.github.io")]
    [InlineData("https://medium.com/@someone")]
    [InlineData("https://my-app.vercel.app")]
    [InlineData("https://boards.greenhouse.io/acme")]
    [InlineData("https://news.ycombinator.com/item?id=123")]
    [InlineData("https://www.linkedin.com/company/acme")]
    public void CompanyDomain_RejectsGenericHostsAndIpLiterals(string raw)
    {
        var ok = CompanyDomain.TryParse(raw, out var domain);
        Assert.False(ok);
        Assert.Null(domain);
    }

    [Theory]
    [InlineData("security@acme.io", true)]
    [InlineData("noreply@acme.io", true)]
    [InlineData("no-reply@acme.io", true)]
    [InlineData("support@acme.io", true)]
    [InlineData("info@acme.io", true)]
    [InlineData("privacy@acme.io", true)]
    [InlineData("cto@acme.io", false)]
    [InlineData("founders@acme.io", false)]
    [InlineData("jane.doe@acme.io", false)]
    public void PublicContact_FiltersRoleAndAbuseMailboxes(string email, bool expectedRejected)
    {
        Assert.Equal(expectedRejected, PublicContact.IsRoleOrAbuseInbox(email));
    }

    [Fact]
    public void LeadStatusTransitions_PreservesHumanTriageAndValidatesDismissedRules()
    {
        Assert.False(LeadStatusTransitions.IsHumanTriaged(LeadStatus.New));
        Assert.True(LeadStatusTransitions.IsHumanTriaged(LeadStatus.Reviewed));
        Assert.True(LeadStatusTransitions.IsHumanTriaged(LeadStatus.Contacted));
        Assert.True(LeadStatusTransitions.IsHumanTriaged(LeadStatus.Dismissed));

        Assert.True(LeadStatusTransitions.CanTransition(LeadStatus.New, LeadStatus.Drafted));
        Assert.True(LeadStatusTransitions.CanTransition(LeadStatus.Contacted, LeadStatus.Snoozed));
        Assert.False(LeadStatusTransitions.CanTransition(LeadStatus.Dismissed, LeadStatus.Contacted));
        Assert.True(LeadStatusTransitions.CanTransition(LeadStatus.Dismissed, LeadStatus.Reviewed));
    }

    [Fact]
    public void ScoringEngine_ExcludesFaangEduGovAndRecruitingAgencies()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var engine = new IcpScoringEngine(DefaultPlaybook.Create(), new FixedTimeProvider(now));

        var faang = new RawSignal(
            "gh-1",
            SignalSourceKind.GitHubIssue,
            "Meta",
            CompanyDomain.Parse("meta.com"),
            "https://github.com/facebook/repo/issues/1",
            "Runaway LLM agent loop and AWS Bedrock throttling",
            "Token spike on AWS Bedrock agents",
            now.AddDays(-2),
            HasVerifiedOrgProfile: true);

        var edu = faang with { ExternalId = "gh-2", CompanyName = "MIT", Domain = CompanyDomain.Parse("mit.edu") };
        var agency = faang with
        {
            ExternalId = "hn-3",
            SourceKind = SignalSourceKind.HackerNewsHiring,
            CompanyName = "Apex Talent Partners",
            Domain = CompanyDomain.Parse("apextalent.io"),
            BodyText = "Hiring on behalf of our client for AWS AI Engineer — retained search staffing agency"
        };

        var (faangScore, _) = engine.Evaluate([faang]);
        var (eduScore, _) = engine.Evaluate([edu]);
        var (agencyScore, _) = engine.Evaluate([agency]);

        Assert.True(faangScore.IsExcluded);
        Assert.Equal(0, faangScore.Total);
        Assert.True(eduScore.IsExcluded);
        Assert.True(agencyScore.IsExcluded);
    }

    [Fact]
    public void ScoringEngine_RewardsCoOccurrenceAndCrossSourceTriangulationOverSingleBuzzword()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var engine = new IcpScoringEngine(DefaultPlaybook.Create(), new FixedTimeProvider(now));
        var domain = CompanyDomain.Parse("vectorops.io");

        var weakSingleBuzzword = new RawSignal(
            "hn-weak",
            SignalSourceKind.HackerNewsPain,
            "VectorOps",
            domain,
            "https://news.ycombinator.com/item?id=100",
            "We launched an AI feature",
            "Check out our new AI product launch",
            now.AddDays(-3));

        var strongGitHub = new RawSignal(
            "gh-strong",
            SignalSourceKind.GitHubIssue,
            "VectorOps",
            domain,
            "https://github.com/vectorops/agent-runtime/issues/42",
            "Runaway LangGraph agent loop causing AWS Bedrock token spike",
            "Tool call loop hit infinite retries and spiked our LLM bill and DynamoDB throttling in production.",
            now.AddDays(-2),
            HasVerifiedOrgProfile: true);

        var strongAts = new RawSignal(
            "ats-strong",
            SignalSourceKind.AtsJobBoard,
            "VectorOps",
            domain,
            "https://boards.greenhouse.io/vectorops/jobs/999",
            "Staff AI Platform Engineer (AWS / FinOps / Agent Guardrails)",
            "Hiring Staff Platform Engineer to control AWS Bedrock spend, Lambda concurrency, and AI margin.",
            now.AddDays(-1),
            OpenAiAwsRoleCount: 3,
            SalaryBandHint: "$210k-$250k");

        var (weakScore, _) = engine.Evaluate([weakSingleBuzzword]);
        var (singleStrongScore, _) = engine.Evaluate([strongGitHub]);
        var (triangulatedScore, offerTrack) = engine.Evaluate([strongGitHub, strongAts]);

        Assert.True(weakScore.Total < 35, $"Weak buzzword scored {weakScore.Total}");
        Assert.True(singleStrongScore.CoOccurrenceBonus > 0);
        Assert.True(triangulatedScore.TriangulationBonus > 0);
        Assert.True(triangulatedScore.Total > singleStrongScore.Total);
        Assert.True(triangulatedScore.Total >= 75, $"Triangulated lead scored {triangulatedScore.Total}");
        Assert.Contains("AWS", triangulatedScore.MatchedTechTags);
        Assert.Contains("Bedrock", triangulatedScore.MatchedTechTags);
        Assert.Contains("LangGraph", triangulatedScore.MatchedTechTags);
        Assert.Equal(OfferTrack.MeterHoldShadowPilot, offerTrack);
    }

    [Fact]
    public void ScoringEngine_AppliesRecencyDecayForStaleSignals()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var engine = new IcpScoringEngine(DefaultPlaybook.Create(), new FixedTimeProvider(now));
        var domain = CompanyDomain.Parse("cloudscale.io");

        var fresh = new RawSignal(
            "s-1",
            SignalSourceKind.HackerNewsHiring,
            "CloudScale",
            domain,
            "https://news.ycombinator.com/item?id=1",
            "Senior AWS FinOps & Lambda Platform Engineer",
            "Cutting NAT Gateway bloat, CloudWatch log cost, and AWS Bedrock spend across serverless microservices.",
            now.AddDays(-5),
            HasVerifiedOrgProfile: true);

        var stale = fresh with { ExternalId = "s-2", ObservedAt = now.AddDays(-95) };

        var (freshScore, _) = engine.Evaluate([fresh]);
        var (staleScore, _) = engine.Evaluate([stale]);

        Assert.Equal(1.0, freshScore.RecencyMultiplier);
        Assert.Equal(0.15, staleScore.RecencyMultiplier);
        Assert.True(freshScore.Total > staleScore.Total + 20);
    }
}
