using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Scoring;
using LeadRadar.Infrastructure.Serialization;

namespace LeadRadar.Infrastructure.Playbook;

/// <summary>
/// Loads AOT-safe golden benchmark suites from JSON files for CI precision/recall evaluation.
/// </summary>
public static class GoldenBenchmarkLoader
{
    /// <summary>
    /// Parses a benchmark file into domain <see cref="GoldenSignalCase"/> records, reference clock, and score threshold.
    /// </summary>
    public static (IReadOnlyList<GoldenSignalCase> Cases, DateTimeOffset ReferenceUtcNow, int MinQualifyingScore) Load(string path)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        if (!File.Exists(path))
        {
            throw new FileNotFoundException($"Benchmark file not found: '{path}'.", path);
        }

        var json = File.ReadAllText(path);
        var dto = JsonSerializer.Deserialize(json, LeadRadarJsonContext.Default.GoldenBenchmarkFileDto)
            ?? throw new InvalidOperationException($"Could not deserialize benchmark file '{path}'.");

        var cases = new List<GoldenSignalCase>(dto.Cases.Count);
        foreach (var item in dto.Cases)
        {
            OfferTrack? expectedOffer = null;
            if (!string.IsNullOrWhiteSpace(item.ExpectedOfferTrack))
            {
                if (!OfferTrackMetadata.TryParse(item.ExpectedOfferTrack, out var parsedOffer))
                {
                    throw new InvalidOperationException($"Invalid ExpectedOfferTrack '{item.ExpectedOfferTrack}' in case '{item.CaseId}'.");
                }

                expectedOffer = parsedOffer;
            }

            var signals = new List<RawSignal>(item.Signals.Count);
            foreach (var s in item.Signals)
            {
                var sourceKind = Enum.TryParse<SignalSourceKind>(s.SourceKind, ignoreCase: true, out var sk)
                    ? sk
                    : throw new InvalidOperationException($"Invalid SourceKind '{s.SourceKind}' in case '{item.CaseId}'.");

                signals.Add(new RawSignal(
                    ExternalId: s.ExternalId,
                    SourceKind: sourceKind,
                    CompanyName: s.CompanyName,
                    Domain: CompanyDomain.Parse(s.Domain),
                    SourceUrl: s.SourceUrl,
                    Title: s.Title,
                    BodyText: s.BodyText,
                    ObservedAt: dto.ReferenceUtcNow.AddDays(-s.DaysAgo),
                    HasVerifiedOrgProfile: s.HasVerifiedOrgProfile,
                    OpenAiAwsRoleCount: s.OpenAiAwsRoleCount,
                    SalaryBandHint: s.SalaryBandHint));
            }

            cases.Add(new GoldenSignalCase(item.CaseId, item.Description, item.ExpectedQualify, expectedOffer, signals));
        }

        return (cases, dto.ReferenceUtcNow, dto.MinQualifyingScore);
    }
}
