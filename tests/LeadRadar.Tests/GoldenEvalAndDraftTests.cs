using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Playbook;
using LeadRadar.Core.Scoring;
using Xunit;

namespace LeadRadar.Tests;

public sealed class GoldenEvalAndDraftTests
{
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    [Fact]
    public async Task DeterministicBriefAndOutreachDraft_PinExactEvidenceAndStayPeerToPeer()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var domain = CompanyDomain.Parse("finopsai.io");
        var citation = new EvidenceCitation(
            "gh-99",
            SignalSourceKind.GitHubIssue,
            "https://github.com/finopsai/runtime/issues/99",
            "Runaway agent tool loop causing Bedrock 429s and token spike",
            "Retrying tool calls looped 80 times and burned $400 on Bedrock in one hour.",
            now.AddDays(-2),
            ["runaway agent", "token spike", "Bedrock"],
            ["AWS", "Bedrock", "Python"]);

        var contact = new PublicContact(
            "Alex Rivera",
            "alex@finopsai.io",
            "https://github.com/arivera",
            ContactSource.GitHubAuthorProfile,
            ContactConfidence.VerifiedPublic);

        var score = new LeadScore(
            Total: 86,
            PainScore: 30,
            CoOccurrenceBonus: 15,
            TriangulationBonus: 10,
            IcpFitScore: 21,
            OfferFitScore: 10,
            RecencyMultiplier: 1.0,
            IsExcluded: false,
            ExclusionReason: null,
            MatchedTechTags: ["AWS", "Bedrock", "Python"],
            MatchedRuleNames: ["AgentLoopPain", "AwsAiCoOccurrence"]);

        var synthesizer = new DeterministicBriefSynthesizer();
        var brief = await synthesizer.SynthesizeAsync(
            "FinOpsAI",
            domain,
            OfferTrack.MeterHoldShadowPilot,
            score,
            [citation],
            CancellationToken.None);

        Assert.Equal(3, brief.HypothesisBullets.Count);
        Assert.False(brief.IsAiSynthesized);
        Assert.Contains(brief.HypothesisBullets, b => b.Contains("https://github.com/finopsai/runtime/issues/99", StringComparison.Ordinal));

        var draft = OutreachDraftBuilder.Build(
            "FinOpsAI",
            domain,
            OfferTrack.MeterHoldShadowPilot,
            score,
            brief,
            [citation],
            [contact]);

        Assert.Equal("alex@finopsai.io", draft.RecipientEmail);
        Assert.StartsWith("Hi Alex,", draft.Body, StringComparison.Ordinal);
        Assert.Contains("Joshua Karr", draft.Body, StringComparison.Ordinal);
        Assert.Contains("Composite Logic", draft.Body, StringComparison.Ordinal);
        Assert.DoesNotContain("I hope this email finds you well", draft.Body, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("synergy", draft.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("https://github.com/finopsai/runtime/issues/99", draft.CitedUrls);
    }

    [Fact]
    public void GoldenEvalRunner_MeasuresPrecisionRecallAndZeroFalsePositives()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var engine = new IcpScoringEngine(DefaultPlaybook.Create(), new FixedTimeProvider(now));

        var cases = new List<GoldenSignalCase>
        {
            new(
                CaseId: "pos-meterhold",
                Description: "Mid-market startup with runaway LangGraph loop on AWS Bedrock",
                ExpectedQualify: true,
                ExpectedOfferTrack: OfferTrack.MeterHoldShadowPilot,
                Signals:
                [
                    new RawSignal(
                        "c1",
                        SignalSourceKind.GitHubIssue,
                        "LoopGuard Target",
                        CompanyDomain.Parse("loopguardtarget.io"),
                        "https://github.com/loopguardtarget/agents/issues/12",
                        "Runaway LangGraph agent loop spiked OpenAI and Bedrock token bill",
                        "Infinite tool call retry storm burned budget with no hard spend cap on AWS.",
                        now.AddDays(-3),
                        HasVerifiedOrgProfile: true)
                ]),
            new(
                CaseId: "pos-diagnostic",
                Description: "SaaS team bleeding AWS NAT Gateway and CloudWatch costs",
                ExpectedQualify: true,
                ExpectedOfferTrack: OfferTrack.AiMarginDiagnostic,
                Signals:
                [
                    new RawSignal(
                        "c2",
                        SignalSourceKind.HackerNewsHiring,
                        "BillingPulse",
                        CompanyDomain.Parse("billingpulse.io"),
                        "https://news.ycombinator.com/item?id=555",
                        "Staff Cloud FinOps Engineer (AWS Lambda / NAT Gateway / DynamoDB)",
                        "Looking for a Staff AWS FinOps engineer to slash NAT Gateway bloat, CloudWatch log cost, and Lambda bill shock.",
                        now.AddDays(-4),
                        HasVerifiedOrgProfile: true)
                ]),
            new(
                CaseId: "neg-faang",
                Description: "Hyperscaler must be excluded",
                ExpectedQualify: false,
                ExpectedOfferTrack: null,
                Signals:
                [
                    new RawSignal(
                        "c3",
                        SignalSourceKind.GitHubIssue,
                        "NVIDIA",
                        CompanyDomain.Parse("nvidia.com"),
                        "https://github.com/nvidia/repo/issues/1",
                        "Runaway agent loop on AWS Bedrock",
                        "Token spike and DynamoDB throttling",
                        now.AddDays(-1),
                        HasVerifiedOrgProfile: true)
                ]),
            new(
                CaseId: "neg-agency",
                Description: "Recruiting agency must be excluded",
                ExpectedQualify: false,
                ExpectedOfferTrack: null,
                Signals:
                [
                    new RawSignal(
                        "c4",
                        SignalSourceKind.HackerNewsHiring,
                        "TalentBridge",
                        CompanyDomain.Parse("talentbridge.io"),
                        "https://news.ycombinator.com/item?id=556",
                        "Hiring AWS AI Engineer on behalf of our client",
                        "Recruiting firm seeking Staff AI Platform Engineer for retained search client.",
                        now.AddDays(-2))
                ])
        };

        var report = GoldenEvalRunner.Run(engine, cases, minQualifyingScore: 45);

        Assert.Equal(4, report.TotalCases);
        Assert.Equal(1.0, report.Precision);
        Assert.Equal(1.0, report.Recall);
        Assert.Equal(0, report.FalsePositives);
        Assert.Equal(1.0, report.OfferAccuracy);
        Assert.True(report.Passed);
    }
}
