using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;

namespace LeadRadar.Infrastructure.Rendering;

/// <summary>
/// RFC 4180 CSV exporter with spreadsheet formula-injection neutralization (<c>=</c>, <c>+</c>, <c>-</c>, <c>@</c>, <c>\t</c>, <c>\r</c>).
/// </summary>
public sealed class CsvDigestRenderer : IDigestRenderer
{
    /// <inheritdoc />
    public string Format => "csv";

    /// <inheritdoc />
    public string Render(IReadOnlyList<Lead> leads, ScanRun? latestRun, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(leads);
        var sb = new StringBuilder(2048);
        sb.AppendLine("domain,company_name,score,score_delta,is_new,status,offer_track,recipient_email,tech_stack,draft_subject,top_evidence_url,next_follow_up_at");

        foreach (var lead in leads)
        {
            var topUrl = lead.Citations.Count > 0 ? lead.Citations[0].SourceUrl : string.Empty;
            var fields = new[]
            {
                lead.Domain.Value,
                lead.CompanyName,
                lead.Score.Total.ToString(CultureInfo.InvariantCulture),
                lead.LastScoreDelta.ToString(CultureInfo.InvariantCulture),
                lead.IsNewSinceLastRun ? "true" : "false",
                lead.Status.ToString(),
                OfferTrackMetadata.GetSlug(lead.OfferTrack),
                lead.Draft.RecipientEmail ?? string.Empty,
                string.Join("; ", lead.TechStackTags),
                lead.Draft.Subject,
                topUrl,
                lead.NextFollowUpAt?.ToUniversalTime().ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) ?? string.Empty
            };

            sb.AppendLine(string.Join(',', fields.Select(EscapeCell)));
        }

        return sb.ToString();
    }

    /// <summary>
    /// Neutralizes spreadsheet formula prefixes and wraps in RFC 4180 quotes.
    /// </summary>
    public static string EscapeCell(string? raw)
    {
        var value = raw ?? string.Empty;
        if (NeedsFormulaNeutralization(value))
        {
            value = "'" + value;
        }

        var escaped = value.Replace("\"", "\"\"", StringComparison.Ordinal);
        return $"\"{escaped}\"";
    }

    private static bool NeedsFormulaNeutralization(string value)
    {
        if (value.Length == 0)
        {
            return false;
        }

        if (value[0] is '=' or '+' or '-' or '@' or '\t' or '\r' or '\uFEFF')
        {
            return true;
        }

        var trimmed = value.TrimStart(' ', '\t', '\r', '\n', '\uFEFF');
        return trimmed.Length > 0 && trimmed[0] is '=' or '+' or '-' or '@';
    }
}
