using System;
using LeadRadar.Core.Domain;
using LeadRadar.Infrastructure.Rendering;
using Xunit;

namespace LeadRadar.Tests;

public sealed class DigestRenderersSecurityTests
{
    private static Lead CreateHostileLead()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var domain = CompanyDomain.Parse("eviltest.io");
        var citation = new EvidenceCitation(
            "xss-1",
            SignalSourceKind.GitHubIssue,
            "javascript:alert(1)",
            "=CMD|' /C calc'!A0 <script>alert('xss')</script>",
            "Body with <img src=x onerror=alert(1)> and +SUM(A1:A2)",
            now,
            ["runaway agent"],
            ["AWS", "Bedrock"]);

        var score = new LeadScore(88, 35, 15, 10, 18, 10, 1.0, false, null, ["AWS", "Bedrock"], ["Rule1"]);
        var brief = new PainBrief(["<script>evil()</script>", "Bullet 2", "Bullet 3"], "Angle", false);
        var draft = new OutreachDraft(
            "cto@eviltest.io",
            "Sam <script>",
            "=HYPERLINK(\"http://evil\") <script>alert(2)</script>",
            "Hi Sam,\n<script>alert(3)</script>",
            OfferTrack.MeterHoldShadowPilot,
            ["javascript:alert(1)", "https://github.com/eviltest/repo/issues/1"]);

        return Lead.CreateNew(domain, "=2+2 <script>bad</script>", OfferTrack.MeterHoldShadowPilot, score, brief, draft, [citation], [], now);
    }

    [Fact]
    public void HtmlDigestRenderer_NeutralizesScriptTagsAndJavascriptUrls_AndIncludesGmailCopyButtons()
    {
        var lead = CreateHostileLead();
        var renderer = new HtmlDigestRenderer();
        var html = renderer.Render([lead], null, new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));

        Assert.DoesNotContain("<script>alert(", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script>evil()", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("<script>bad</script>", html, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("href=\"javascript:", html, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Copy Subject", html, StringComparison.Ordinal);
        Assert.Contains("Copy Body", html, StringComparison.Ordinal);
        Assert.Contains("NEW", html, StringComparison.Ordinal);
    }

    [Fact]
    public void CsvDigestRenderer_NeutralizesFormulaInjectionPrefixes()
    {
        var lead = CreateHostileLead();
        var renderer = new CsvDigestRenderer();
        var csv = renderer.Render([lead], null, new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));

        Assert.Contains("\"'=2+2 <script>bad</script>\"", csv, StringComparison.Ordinal);
        Assert.Contains("\"'=HYPERLINK", csv, StringComparison.Ordinal);
    }

    [Fact]
    public void MarkdownAndJsonRenderers_ProduceValidOutput()
    {
        var lead = CreateHostileLead();
        var md = new MarkdownDigestRenderer().Render([lead], null, new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));
        var json = new JsonDigestRenderer().Render([lead], null, new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero));

        Assert.Contains("eviltest.io", md, StringComparison.Ordinal);
        Assert.Contains("\"leads\"", json, StringComparison.Ordinal);
        Assert.Contains("\"domain\":\"eviltest.io\"", json, StringComparison.Ordinal);
    }
}
