using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace LeadRadar.Infrastructure.Telemetry;

/// <summary>
/// Pure-BCL OpenTelemetry <see cref="ActivitySource"/> and <see cref="Meter"/> instruments for observability.
/// </summary>
public static class LeadRadarTelemetry
{
    /// <summary>ActivitySource name registered for distributed tracing.</summary>
    public const string SourceName = "LeadRadar";

    /// <summary>Shared <see cref="ActivitySource"/> for scan, enrichment, and export spans.</summary>
    public static readonly ActivitySource ActivitySource = new(SourceName, "1.0.0");

    /// <summary>Shared <see cref="Meter"/> for LeadRadar counters.</summary>
    public static readonly Meter Meter = new(SourceName, "1.0.0");

    /// <summary>Counts outbound HTTP requests blocked by SSRF or private-IP guards.</summary>
    public static readonly Counter<long> SsrfBlockedCounter =
        Meter.CreateCounter<long>("leadradar.http.ssrf_blocked", description: "Outbound HTTP requests blocked by IP/scheme SSRF validation.");

    /// <summary>Counts raw public signals fetched across all sources.</summary>
    public static readonly Counter<long> SignalsFetchedCounter =
        Meter.CreateCounter<long>("leadradar.signals.fetched", description: "Normalized public signals fetched from sanctioned sources.");

    /// <summary>Counts leads persisted or updated in SQLite.</summary>
    public static readonly Counter<long> LeadsUpsertedCounter =
        Meter.CreateCounter<long>("leadradar.leads.upserted", description: "Qualified leads upserted into SQLite.");
}
