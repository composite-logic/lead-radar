using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Application;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Playbook;
using LeadRadar.Core.Ports;
using LeadRadar.Core.Scoring;
using Xunit;

namespace LeadRadar.Tests;

public sealed class PipelineAndUseCasesTests
{
    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }

    private sealed class FakeSignalSource(
        string name,
        IReadOnlyList<RawSignal>? signals = null,
        Exception? failure = null) : ISignalSource
    {
        public string Name => name;

        public Task<SignalSourceBatch> FetchAsync(SignalFetchRequest request, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (failure is not null)
            {
                throw failure;
            }

            return Task.FromResult(new SignalSourceBatch(signals ?? [], []));
        }
    }

    private sealed class FakeEnricher(IReadOnlyDictionary<string, IReadOnlyList<RawSignal>> byDomain) : ICompanyEnricher
    {
        public Task<IReadOnlyList<RawSignal>> EnrichAsync(
            CompanyDomain domain,
            string? companyHint,
            CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(
                byDomain.TryGetValue(domain.Value, out var list) ? list : (IReadOnlyList<RawSignal>)[]);
        }
    }

    private sealed class InMemoryLeadRepository : ILeadRepository
    {
        private readonly Dictionary<string, Lead> _leads = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> _suppressions = new(StringComparer.OrdinalIgnoreCase);
        private readonly List<ScanRun> _runs = [];

        public Task InitializeAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task<Lead?> GetByDomainAsync(CompanyDomain domain, CancellationToken cancellationToken) =>
            Task.FromResult(_leads.TryGetValue(domain.Value, out var lead) ? lead : null);

        public Task<IReadOnlyList<Lead>> QueryAsync(LeadQuery query, CancellationToken cancellationToken)
        {
            IEnumerable<Lead> results = _leads.Values;
            if (query.MinScore.HasValue)
            {
                results = results.Where(l => l.Score.Total >= query.MinScore.Value);
            }

            if (query.Statuses is { Count: > 0 })
            {
                results = results.Where(l => query.Statuses.Contains(l.Status));
            }

            if (query.OfferTrack.HasValue)
            {
                results = results.Where(l => l.OfferTrack == query.OfferTrack.Value);
            }

            if (query.OnlySinceLastRun)
            {
                results = results.Where(l => l.IsNewSinceLastRun || l.LastScoreDelta >= 10);
            }

            return Task.FromResult<IReadOnlyList<Lead>>(results.OrderByDescending(l => l.Score.Total).ToList());
        }

        public Task<IReadOnlyList<Lead>> GetDueAsync(DateTimeOffset asOf, int maxHotNewLeads, CancellationToken cancellationToken)
        {
            var dueFollowUps = _leads.Values
                .Where(l => l.NextFollowUpAt.HasValue && l.NextFollowUpAt.Value <= asOf && l.Status != LeadStatus.Dismissed)
                .OrderBy(l => l.NextFollowUpAt);

            var hotNew = _leads.Values
                .Where(l => l.Status == LeadStatus.New && l.Score.Total >= 55)
                .OrderByDescending(l => l.Score.Total)
                .Take(maxHotNewLeads);

            return Task.FromResult<IReadOnlyList<Lead>>(dueFollowUps.Concat(hotNew).DistinctBy(l => l.Domain.Value).ToList());
        }

        public Task UpsertScannedLeadAsync(Lead lead, CancellationToken cancellationToken)
        {
            if (_leads.TryGetValue(lead.Domain.Value, out var existing))
            {
                _leads[lead.Domain.Value] = lead with
                {
                    Status = existing.Status,
                    DismissalReason = existing.DismissalReason,
                    Notes = existing.Notes,
                    NextFollowUpAt = existing.NextFollowUpAt
                };
            }
            else
            {
                _leads[lead.Domain.Value] = lead;
            }

            return Task.CompletedTask;
        }

        public Task UpdateTriageAsync(Lead lead, SuppressionEntry? suppression, CancellationToken cancellationToken)
        {
            _leads[lead.Domain.Value] = lead;
            if (suppression is not null)
            {
                _suppressions.Add(suppression.Pattern);
            }

            return Task.CompletedTask;
        }

        public Task<bool> IsSuppressedAsync(CompanyDomain domain, CancellationToken cancellationToken) =>
            Task.FromResult(_suppressions.Contains(domain.Value));

        public Task AddSuppressionAsync(SuppressionEntry entry, CancellationToken cancellationToken)
        {
            _suppressions.Add(entry.Pattern);
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<SuppressionEntry>> ListSuppressionsAsync(CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<SuppressionEntry>>(_suppressions.Select(p => new SuppressionEntry(p, DismissalReason.Agency, DateTimeOffset.UtcNow, null)).ToList());

        public Task SaveScanRunAsync(ScanRun run, IReadOnlyCollection<string> touchedDomains, CancellationToken cancellationToken)
        {
            var touched = new HashSet<string>(touchedDomains, StringComparer.OrdinalIgnoreCase);
            foreach (var key in _leads.Keys.ToList())
            {
                if (!touched.Contains(key))
                {
                    _leads[key] = _leads[key] with { IsNewSinceLastRun = false, LastScoreDelta = 0 };
                }
            }

            _runs.Add(run);
            return Task.CompletedTask;
        }

        public Task<ScanRun?> GetLatestScanRunAsync(CancellationToken cancellationToken) =>
            Task.FromResult(_runs.LastOrDefault());
    }

    [Fact]
    public async Task ScanSignalsUseCase_IsolatesSourceFailures_SkipsSuppressed_AndPreservesHumanStatus()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var repo = new InMemoryLeadRepository();
        await repo.AddSuppressionAsync(new SuppressionEntry("noisy-agency.io", DismissalReason.Agency, now, "agency"), CancellationToken.None);

        var acmeDomain = CompanyDomain.Parse("acme-ai.io");
        var existingLead = Lead.CreateNew(
            acmeDomain,
            "Acme AI",
            OfferTrack.ProductionAiUnlockSprint,
            new LeadScore(50, 20, 10, 0, 15, 5, 1.0, false, null, ["AWS"], ["RuleA"]),
            new PainBrief(["Bullet 1", "Bullet 2", "Bullet 3"], "Angle", false),
            new OutreachDraft(null, null, "Subj", "Body", OfferTrack.ProductionAiUnlockSprint, []),
            [],
            [],
            now.AddDays(-5));
        var contactedLead = existingLead.ApplyTriage(LeadStatus.Contacted, "Sent Touch 1", now.AddDays(3), DismissalReason.None, now.AddDays(-2));
        await repo.UpsertScannedLeadAsync(contactedLead, CancellationToken.None);

        var goodSource = new FakeSignalSource("hn",
        [
            new RawSignal(
                "hn-1",
                SignalSourceKind.HackerNewsHiring,
                "Acme AI",
                acmeDomain,
                "https://news.ycombinator.com/item?id=101",
                "Staff AWS Bedrock & LangGraph Agent Platform Engineer",
                "Solving runaway agent loops, token spikes, and NAT Gateway costs on AWS.",
                now.AddDays(-1),
                new PublicContact("Sam", "sam@acme-ai.io", null, ContactSource.HnDirectEmail, ContactConfidence.VerifiedPublic),
                HasVerifiedOrgProfile: true),
            new RawSignal(
                "hn-suppressed",
                SignalSourceKind.HackerNewsHiring,
                "Noisy Agency",
                CompanyDomain.Parse("noisy-agency.io"),
                "https://news.ycombinator.com/item?id=102",
                "AWS AI Engineer",
                "Runaway agent token spike",
                now.AddDays(-1))
        ]);

        var failingSource = new FakeSignalSource("github", failure: new InvalidOperationException("Simulated 429"));
        var enricher = new FakeEnricher(new Dictionary<string, IReadOnlyList<RawSignal>>(StringComparer.OrdinalIgnoreCase)
        {
            ["acme-ai.io"] =
            [
                new RawSignal(
                    "ats-acme-1",
                    SignalSourceKind.AtsJobBoard,
                    "Acme AI",
                    acmeDomain,
                    "https://boards.greenhouse.io/acme-ai/jobs/1",
                    "Principal AWS FinOps & AI Infrastructure Engineer",
                    "Reduce AWS Bedrock and Lambda spend while building deterministic AI guardrails.",
                    now,
                    OpenAiAwsRoleCount: 2,
                    SalaryBandHint: "$220k-$260k")
            ]
        });

        var useCase = new ScanSignalsUseCase(
            [goodSource, failingSource],
            enricher,
            repo,
            new IcpScoringEngine(DefaultPlaybook.Create(), clock),
            new DeterministicBriefSynthesizer(),
            clock);

        var run = await useCase.ExecuteAsync(
            new ScanOptions(Sources: ["hn", "github"], EnrichDomains: true, SinceDays: 30, MinScore: 40, LimitPerSource: 25),
            CancellationToken.None);

        Assert.Single(run.SourceWarnings);
        Assert.Contains("github", run.SourceWarnings[0], StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, run.SuppressedSkipped);
        Assert.Equal(1, run.LeadsUpserted);

        var updated = await repo.GetByDomainAsync(acmeDomain, CancellationToken.None);
        Assert.NotNull(updated);
        Assert.Equal(LeadStatus.Contacted, updated.Status); // Human status preserved!
        Assert.Equal("Sent Touch 1", updated.Notes);
        Assert.Equal(now.AddDays(3), updated.NextFollowUpAt);
        Assert.True(updated.Score.Total > 70);
        Assert.True(updated.LastScoreDelta >= 20);
        Assert.Equal(2, updated.Citations.Count); // HN + ATS merged!
        Assert.Contains(updated.Contacts, c => c.Email == "sam@acme-ai.io");
    }

    [Fact]
    public async Task ScanSignalsUseCase_RespectsCancellationCleanly()
    {
        var now = new DateTimeOffset(2026, 12, 30, 12, 0, 0, TimeSpan.Zero);
        var clock = new FixedTimeProvider(now);
        var repo = new InMemoryLeadRepository();
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var useCase = new ScanSignalsUseCase(
            [new FakeSignalSource("hn")],
            new FakeEnricher(new Dictionary<string, IReadOnlyList<RawSignal>>()),
            repo,
            new IcpScoringEngine(DefaultPlaybook.Create(), clock),
            new DeterministicBriefSynthesizer(),
            clock);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => useCase.ExecuteAsync(new ScanOptions(["hn"], false, 30, 40, 10), cts.Token));
    }
}
