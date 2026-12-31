using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Infrastructure.Persistence;
using Microsoft.Data.Sqlite;
using Xunit;

namespace LeadRadar.Tests;

public sealed class SqliteLeadRepositoryTests : IDisposable
{
    private readonly string _tempDir;
    private readonly string _dbPath;

    public SqliteLeadRepositoryTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"lead-radar-test-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
        _dbPath = Path.Combine(_tempDir, "leads.db");
    }

    [Fact]
    public async Task Repository_PersistsLeadsCitationsContactsSuppressionsScanRuns_AndDueQueue()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var repo = new SqliteLeadRepository(_dbPath);
        await repo.InitializeAsync(CancellationToken.None);

        var domain = CompanyDomain.Parse("deltaai.io");
        var citation = new EvidenceCitation(
            "gh-1",
            SignalSourceKind.GitHubIssue,
            "https://github.com/deltaai/app/issues/1",
            "Runaway agent token loop",
            "Burned $500 on AWS Bedrock",
            now.AddDays(-2),
            ["runaway agent", "bedrock"],
            ["AWS", "Bedrock"]);

        var contact = new PublicContact(
            "Maya Lin",
            "maya@deltaai.io",
            "https://github.com/mayalin",
            ContactSource.GitHubOrgEmail,
            ContactConfidence.VerifiedPublic);

        var score = new LeadScore(82, 32, 15, 10, 15, 10, 1.0, false, null, ["AWS", "Bedrock"], ["AgentLoopAndSpendCapPain"]);
        var brief = new PainBrief(["B1", "B2", "B3"], "Angle", false);
        var draft = new OutreachDraft("maya@deltaai.io", "Maya Lin", "Subj", "Body", OfferTrack.MeterHoldShadowPilot, [citation.SourceUrl]);

        var lead = Lead.CreateNew(domain, "Delta AI", OfferTrack.MeterHoldShadowPilot, score, brief, draft, [citation], [contact], now.AddDays(-3));
        var contacted = lead.ApplyTriage(LeadStatus.Contacted, "Sent Touch 1", now.AddDays(-1), DismissalReason.None, now.AddDays(-2));
        await repo.UpsertScannedLeadAsync(contacted, CancellationToken.None);

        var fetched = await repo.GetByDomainAsync(domain, CancellationToken.None);
        Assert.NotNull(fetched);
        Assert.Equal("Delta AI", fetched.CompanyName);
        Assert.Equal(LeadStatus.Contacted, fetched.Status);
        Assert.Equal("Sent Touch 1", fetched.Notes);
        Assert.Equal(82, fetched.Score.Total);
        Assert.Single(fetched.Citations);
        Assert.Single(fetched.Contacts);
        Assert.Equal("maya@deltaai.io", fetched.Contacts[0].Email);

        // Overdue follow-up appears in due queue!
        var due = await repo.GetDueAsync(now, maxHotNewLeads: 5, CancellationToken.None);
        Assert.Single(due);
        Assert.Equal("deltaai.io", due[0].Domain.Value);

        // Suppression persistence
        var noisy = CompanyDomain.Parse("staffingpro.io");
        Assert.False(await repo.IsSuppressedAsync(noisy, CancellationToken.None));
        await repo.AddSuppressionAsync(new SuppressionEntry(noisy.Value, DismissalReason.Agency, now, "agency"), CancellationToken.None);
        Assert.True(await repo.IsSuppressedAsync(noisy, CancellationToken.None));

        // ScanRun persistence
        var run = new ScanRun(
            "run-001",
            now.AddMinutes(-1),
            now,
            ["hn", "github"],
            SignalsIngested: 12,
            LeadsUpserted: 3,
            SuppressedSkipped: 1,
            NewLeadsCount: 2,
            ScoreJumpCount: 1,
            SourceWarnings: ["[github] rate limited"],
            Events: [new ScanRunEvent(domain, ScanDeltaKind.NewLead, 0, 82, "New lead")]);

        await repo.SaveScanRunAsync(run, [domain.Value], CancellationToken.None);
        var latest = await repo.GetLatestScanRunAsync(CancellationToken.None);
        Assert.NotNull(latest);
        Assert.Equal("run-001", latest.RunId);
        Assert.Equal(2, latest.NewLeadsCount);
        Assert.Single(latest.Events);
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
