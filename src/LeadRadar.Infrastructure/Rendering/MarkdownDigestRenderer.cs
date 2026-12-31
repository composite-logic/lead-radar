using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;

namespace LeadRadar.Infrastructure.Rendering;

/// <summary>
/// Renders a clean Markdown prospect dossier suitable for documentation or human review.
/// </summary>
public sealed class MarkdownDigestRenderer : IDigestRenderer
{
    /// <inheritdoc />
    public string Format => "md";

    /// <inheritdoc />
    public string Render(IReadOnlyList<Lead> leads, ScanRun? latestRun, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(leads);
        var sb = new StringBuilder(4096);
        sb.AppendLine("# Composite Logic — Lead Radar Digest");
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture, $"Generated: {generatedAt.ToUniversalTime():yyyy-MM-dd HH:mm} UTC | Leads: {leads.Count}");
        if (latestRun is not null)
        {
            sb.AppendLine(CultureInfo.InvariantCulture, $"Latest Scan: `{latestRun.RunId}` ({latestRun.SignalsIngested} signals, {latestRun.NewLeadsCount} new, {latestRun.ScoreJumpCount} score jumps)");
        }

        sb.AppendLine();

        foreach (var lead in leads)
        {
            var deltaTag = lead.IsNewSinceLastRun ? " [NEW]" : (lead.LastScoreDelta >= 10 ? $" [+{lead.LastScoreDelta}]" : string.Empty);
            sb.AppendLine(CultureInfo.InvariantCulture, $"## {SanitizeInline(lead.CompanyName)} (`{lead.Domain.Value}`) — {lead.Score.Total}/100{deltaTag}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- **Offer Track:** {OfferTrackMetadata.GetDisplayName(lead.OfferTrack)}");
            sb.AppendLine(CultureInfo.InvariantCulture, $"- **Status:** {lead.Status}");
            if (!string.IsNullOrWhiteSpace(lead.Draft.RecipientEmail))
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- **Public Contact:** {SanitizeInline(lead.Draft.RecipientName ?? "Contact")} <{SanitizeInline(lead.Draft.RecipientEmail)}>");
            }

            if (lead.TechStackTags.Count > 0)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- **Tech Stack:** {SanitizeInline(string.Join(", ", lead.TechStackTags))}");
            }

            sb.AppendLine();
            sb.AppendLine("### Hypothesis of Pain");
            foreach (var bullet in lead.Brief.HypothesisBullets)
            {
                sb.AppendLine(CultureInfo.InvariantCulture, $"- {SanitizeInline(bullet)}");
            }

            sb.AppendLine();
            sb.AppendLine("### Peer Outreach Draft");
            sb.AppendLine(CultureInfo.InvariantCulture, $"**Subject:** {SanitizeInline(lead.Draft.Subject)}");
            sb.AppendLine();
            sb.AppendLine("~~~~text");
            sb.AppendLine(SanitizeFenceBody(lead.Draft.Body));
            sb.AppendLine("~~~~");
            sb.AppendLine();
        }

        return sb.ToString();
    }

    private static string SanitizeInline(string value) =>
        value.Replace("\r", " ", StringComparison.Ordinal).Replace("\n", " ", StringComparison.Ordinal).Trim();

    private static string SanitizeFenceBody(string value) =>
        value.Replace("~~~~", "~ ~ ~ ~", StringComparison.Ordinal).Replace("```", "` ` `", StringComparison.Ordinal);
}
