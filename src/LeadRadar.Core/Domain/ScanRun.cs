using System;
using System.Collections.Generic;

namespace LeadRadar.Core.Domain;

/// <summary>
/// Kind of notable change observed for a company during a scan run.
/// </summary>
public enum ScanDeltaKind
{
    /// <summary>Company was discovered for the first time in this scan run.</summary>
    NewLead = 0,

    /// <summary>Existing company jumped in score by at least 10 points.</summary>
    ScoreJump = 1,

    /// <summary>Existing company gained new corroborating evidence citations.</summary>
    NewEvidence = 2
}

/// <summary>
/// Individual delta event recorded during a scan run for Monday-morning delta digests.
/// </summary>
public sealed record ScanRunEvent(
    CompanyDomain Domain,
    ScanDeltaKind DeltaKind,
    int PreviousScore,
    int NewScore,
    string Summary);

/// <summary>
/// Audit summary persisted for each <c>lead-radar scan</c> execution.
/// </summary>
public sealed record ScanRun(
    string RunId,
    DateTimeOffset StartedAt,
    DateTimeOffset CompletedAt,
    IReadOnlyList<string> SourcesRequested,
    int SignalsIngested,
    int LeadsUpserted,
    int SuppressedSkipped,
    int NewLeadsCount,
    int ScoreJumpCount,
    IReadOnlyList<string> SourceWarnings,
    IReadOnlyList<ScanRunEvent> Events);

/// <summary>
/// Persistent suppression record ensuring dismissed agencies or non-ICP domains stay filtered on future scans.
/// </summary>
public sealed record SuppressionEntry(
    string Pattern,
    DismissalReason Reason,
    DateTimeOffset CreatedAt,
    string? Note);
