using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Infrastructure.Serialization;

namespace LeadRadar.Infrastructure.Rendering;

/// <summary>
/// Renders a structured, AOT-safe JSON digest using <see cref="LeadRadarJsonContext"/>.
/// </summary>
public sealed class JsonDigestRenderer : IDigestRenderer
{
    /// <inheritdoc />
    public string Format => "json";

    /// <inheritdoc />
    public string Render(IReadOnlyList<Lead> leads, ScanRun? latestRun, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(leads);

        var runDto = latestRun is null
            ? null
            : new DigestScanRunDto(
                latestRun.RunId,
                latestRun.CompletedAt,
                latestRun.SignalsIngested,
                latestRun.LeadsUpserted,
                latestRun.SuppressedSkipped,
                latestRun.NewLeadsCount,
                latestRun.ScoreJumpCount);

        var leadDtos = leads.Select(l => new DigestLeadDto(
            Domain: l.Domain.Value,
            CompanyName: l.CompanyName,
            Status: l.Status.ToString(),
            OfferTrack: OfferTrackMetadata.GetSlug(l.OfferTrack),
            Score: l.Score.Total,
            LastScoreDelta: l.LastScoreDelta,
            IsNewSinceLastRun: l.IsNewSinceLastRun,
            NextFollowUpAt: l.NextFollowUpAt,
            TechStackTags: [.. l.TechStackTags],
            HypothesisBullets: [.. l.Brief.HypothesisBullets],
            DraftSubject: l.Draft.Subject,
            DraftBody: l.Draft.Body,
            RecipientEmail: l.Draft.RecipientEmail,
            Citations: l.Citations.Select(c => new DigestCitationDto(c.SourceKind.ToString(), c.Title, c.SourceUrl, c.ObservedAt, c.Excerpt)).ToList(),
            Contacts: l.Contacts.Select(c => new DigestContactDto(c.Name, c.Email, c.ProfileUrl, c.Source.ToString(), c.Confidence.ToString())).ToList())).ToList();

        var doc = new DigestExportDocumentDto(generatedAt, leadDtos.Count, runDto, leadDtos);
        return JsonSerializer.Serialize(doc, LeadRadarJsonContext.Default.DigestExportDocumentDto);
    }
}
