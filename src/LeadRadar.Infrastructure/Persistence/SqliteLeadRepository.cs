using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;
using LeadRadar.Infrastructure.Serialization;
using LeadRadar.Infrastructure.Telemetry;
using Microsoft.Data.Sqlite;

namespace LeadRadar.Infrastructure.Persistence;

/// <summary>
/// AOT-safe, WAL-mode SQLite repository with atomic triage isolation, metadata-preserving citations, permanent suppressions, and exact scan-run delta resets.
/// </summary>
public sealed class SqliteLeadRepository : ILeadRepository, IDisposable
{
    private const string LeadSelectColumns = """
        domain, company_name, status, dismissal_reason, notes, next_follow_up_at,
        offer_track, score_total, score_pain, score_co_occurrence, score_triangulation,
        score_icp_fit, score_offer_fit, recency_multiplier,
        matched_tech_tags_json, matched_rules_json, brief_bullets_json, brief_angle, brief_is_ai,
        draft_recipient_email, draft_recipient_name, draft_subject, draft_body, draft_cited_urls_json,
        first_seen_at, last_seen_at, last_score_delta, is_new_since_last_run
        """;

    private readonly string _databasePath;
    private readonly string _connectionString;
    private readonly SemaphoreSlim _writeGate = new(1, 1);
    private volatile bool _initialized;

    /// <summary>Initializes a new <see cref="SqliteLeadRepository"/> pointing at <paramref name="databasePath"/>.</summary>
    public SqliteLeadRepository(string databasePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(databasePath);
        _databasePath = databasePath;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
            Mode = SqliteOpenMode.ReadWriteCreate,
            Cache = SqliteCacheMode.Default,
            DefaultTimeout = 5
        }.ToString();
    }

    /// <inheritdoc />
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_initialized)
        {
            return;
        }

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            if (_initialized)
            {
                return;
            }

            var directory = Path.GetDirectoryName(Path.GetFullPath(_databasePath));
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using var conn = await OpenConnectionAsync(cancellationToken);

            // Enable WAL once during initialization (after busy_timeout is already active).
            await using (var walCmd = conn.CreateCommand())
            {
                walCmd.CommandText = "PRAGMA journal_mode=WAL;";
                await walCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    CREATE TABLE IF NOT EXISTS schema_migrations (
                        version INTEGER PRIMARY KEY,
                        applied_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS leads (
                        domain TEXT PRIMARY KEY,
                        company_name TEXT NOT NULL,
                        status TEXT NOT NULL,
                        dismissal_reason TEXT NOT NULL,
                        notes TEXT NULL,
                        next_follow_up_at TEXT NULL,
                        offer_track TEXT NOT NULL,
                        score_total INTEGER NOT NULL,
                        score_pain INTEGER NOT NULL,
                        score_co_occurrence INTEGER NOT NULL,
                        score_triangulation INTEGER NOT NULL,
                        score_icp_fit INTEGER NOT NULL,
                        score_offer_fit INTEGER NOT NULL,
                        recency_multiplier REAL NOT NULL,
                        matched_tech_tags_json TEXT NOT NULL,
                        matched_rules_json TEXT NOT NULL,
                        brief_bullets_json TEXT NOT NULL,
                        brief_angle TEXT NOT NULL,
                        brief_is_ai INTEGER NOT NULL,
                        draft_recipient_email TEXT NULL,
                        draft_recipient_name TEXT NULL,
                        draft_subject TEXT NOT NULL,
                        draft_body TEXT NOT NULL,
                        draft_cited_urls_json TEXT NOT NULL,
                        first_seen_at TEXT NOT NULL,
                        last_seen_at TEXT NOT NULL,
                        last_score_delta INTEGER NOT NULL,
                        is_new_since_last_run INTEGER NOT NULL
                    );

                    CREATE INDEX IF NOT EXISTS ix_leads_score ON leads (score_total DESC);
                    CREATE INDEX IF NOT EXISTS ix_leads_status ON leads (status);
                    CREATE INDEX IF NOT EXISTS ix_leads_followup ON leads (next_follow_up_at);

                    CREATE TABLE IF NOT EXISTS evidence_citations (
                        domain TEXT NOT NULL,
                        signal_external_id TEXT NOT NULL,
                        source_kind TEXT NOT NULL,
                        source_url TEXT NOT NULL,
                        title TEXT NOT NULL,
                        excerpt TEXT NOT NULL,
                        observed_at TEXT NOT NULL,
                        matched_keywords_json TEXT NOT NULL,
                        tech_tags_json TEXT NOT NULL,
                        full_text TEXT NULL,
                        has_verified_org_profile INTEGER NOT NULL DEFAULT 0,
                        open_ai_aws_role_count INTEGER NULL,
                        salary_band_hint TEXT NULL,
                        PRIMARY KEY (domain, source_kind, signal_external_id),
                        FOREIGN KEY (domain) REFERENCES leads(domain) ON DELETE CASCADE
                    );

                    CREATE TABLE IF NOT EXISTS public_contacts (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        domain TEXT NOT NULL,
                        name TEXT NULL,
                        email TEXT NULL,
                        profile_url TEXT NULL,
                        source TEXT NOT NULL,
                        confidence TEXT NOT NULL,
                        FOREIGN KEY (domain) REFERENCES leads(domain) ON DELETE CASCADE
                    );

                    CREATE TABLE IF NOT EXISTS suppressions (
                        pattern TEXT PRIMARY KEY,
                        reason TEXT NOT NULL,
                        created_at TEXT NOT NULL,
                        note TEXT NULL
                    );

                    CREATE TABLE IF NOT EXISTS scan_runs (
                        run_id TEXT PRIMARY KEY,
                        started_at TEXT NOT NULL,
                        completed_at TEXT NOT NULL,
                        sources_json TEXT NOT NULL,
                        signals_ingested INTEGER NOT NULL,
                        leads_upserted INTEGER NOT NULL,
                        suppressed_skipped INTEGER NOT NULL,
                        new_leads_count INTEGER NOT NULL,
                        score_jump_count INTEGER NOT NULL,
                        warnings_json TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS scan_run_events (
                        id INTEGER PRIMARY KEY AUTOINCREMENT,
                        run_id TEXT NOT NULL,
                        domain TEXT NOT NULL,
                        delta_kind TEXT NOT NULL,
                        previous_score INTEGER NOT NULL,
                        new_score INTEGER NOT NULL,
                        summary TEXT NOT NULL,
                        FOREIGN KEY (run_id) REFERENCES scan_runs(run_id) ON DELETE CASCADE
                    );

                    INSERT OR IGNORE INTO schema_migrations (version, applied_at)
                    VALUES (1, $appliedAt);
                    """;
                cmd.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            // Idempotent v2 migration for databases created on v1 schema (adds full_text & scoring metadata columns).
            await ApplyV2CitationColumnsMigrationAsync(conn, cancellationToken);
            _initialized = true;
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<Lead?> GetByDomainAsync(CompanyDomain domain, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        LeadRow? row = null;

        await using (var cmd = conn.CreateCommand())
        {
            cmd.CommandText = $"SELECT {LeadSelectColumns} FROM leads WHERE domain = $domain;";
            cmd.Parameters.AddWithValue("$domain", domain.Value);
            await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
            if (await reader.ReadAsync(cancellationToken))
            {
                row = ReadLeadRow(reader);
            }
        }

        return row is null ? null : await HydrateLeadAsync(conn, row, cancellationToken);
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Lead>> QueryAsync(LeadQuery query, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(query);
        if (query.Limit is <= 0)
        {
            return [];
        }

        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();

        var clauses = new List<string>();
        if (query.MinScore.HasValue)
        {
            clauses.Add("score_total >= $minScore");
            cmd.Parameters.AddWithValue("$minScore", query.MinScore.Value);
        }

        if (query.OfferTrack.HasValue)
        {
            clauses.Add("offer_track = $offerTrack");
            cmd.Parameters.AddWithValue("$offerTrack", query.OfferTrack.Value.ToString());
        }

        if (query.OnlySinceLastRun)
        {
            clauses.Add("(is_new_since_last_run = 1 OR last_score_delta >= 10)");
        }

        if (query.Statuses is { Count: > 0 })
        {
            var statusParams = new List<string>();
            for (var i = 0; i < query.Statuses.Count; i++)
            {
                var pName = $"$st{i}";
                statusParams.Add(pName);
                cmd.Parameters.AddWithValue(pName, query.Statuses[i].ToString());
            }

            clauses.Add($"status IN ({string.Join(", ", statusParams)})");
        }

        var where = clauses.Count > 0 ? $"WHERE {string.Join(" AND ", clauses)}" : string.Empty;
        var limit = query.Limit.HasValue ? "LIMIT $limit" : string.Empty;
        if (query.Limit.HasValue)
        {
            cmd.Parameters.AddWithValue("$limit", query.Limit.Value);
        }

        cmd.CommandText = $"SELECT {LeadSelectColumns} FROM leads {where} ORDER BY score_total DESC, last_seen_at DESC {limit};";

        var rows = new List<LeadRow>();
        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            while (await reader.ReadAsync(cancellationToken))
            {
                rows.Add(ReadLeadRow(reader));
            }
        }

        var results = new List<Lead>(rows.Count);
        foreach (var row in rows)
        {
            results.Add(await HydrateLeadAsync(conn, row, cancellationToken));
        }

        return results;
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<Lead>> GetDueAsync(DateTimeOffset asOf, int maxHotNewLeads, CancellationToken cancellationToken)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);

        var rows = new List<LeadRow>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await using (var dueCmd = conn.CreateCommand())
        {
            dueCmd.CommandText = $"""
                SELECT {LeadSelectColumns} FROM leads
                WHERE next_follow_up_at IS NOT NULL
                  AND next_follow_up_at <= $asOf
                  AND status != 'Dismissed'
                ORDER BY next_follow_up_at ASC;
                """;
            dueCmd.Parameters.AddWithValue("$asOf", asOf.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            await using var reader = await dueCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = ReadLeadRow(reader);
                if (seen.Add(row.Domain))
                {
                    rows.Add(row);
                }
            }
        }

        await using (var hotCmd = conn.CreateCommand())
        {
            hotCmd.CommandText = $"""
                SELECT {LeadSelectColumns} FROM leads
                WHERE status = 'New'
                  AND score_total >= 55
                ORDER BY score_total DESC, last_seen_at DESC
                LIMIT $limit;
                """;
            hotCmd.Parameters.AddWithValue("$limit", Math.Clamp(maxHotNewLeads, 1, 50));
            await using var reader = await hotCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var row = ReadLeadRow(reader);
                if (seen.Add(row.Domain))
                {
                    rows.Add(row);
                }
            }
        }

        var leads = new List<Lead>(rows.Count);
        foreach (var row in rows)
        {
            leads.Add(await HydrateLeadAsync(conn, row, cancellationToken));
        }

        return leads;
    }

    /// <inheritdoc />
    public async Task UpsertScannedLeadAsync(Lead lead, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lead);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var tx = await BeginImmediateTransactionAsync(conn, cancellationToken);

            // Never overwrite concurrent human triage columns (status, dismissal_reason, notes, next_follow_up_at) during scans!
            await using (var upsert = conn.CreateCommand())
            {
                upsert.Transaction = tx;
                upsert.CommandText = """
                    INSERT INTO leads (
                        domain, company_name, status, dismissal_reason, notes, next_follow_up_at,
                        offer_track, score_total, score_pain, score_co_occurrence, score_triangulation,
                        score_icp_fit, score_offer_fit, recency_multiplier,
                        matched_tech_tags_json, matched_rules_json, brief_bullets_json, brief_angle, brief_is_ai,
                        draft_recipient_email, draft_recipient_name, draft_subject, draft_body, draft_cited_urls_json,
                        first_seen_at, last_seen_at, last_score_delta, is_new_since_last_run
                    ) VALUES (
                        $domain, $companyName, $status, $dismissalReason, $notes, $nextFollowUpAt,
                        $offerTrack, $scoreTotal, $scorePain, $scoreCoOcc, $scoreTriang,
                        $scoreIcp, $scoreOffer, $recency,
                        $techTagsJson, $rulesJson, $bulletsJson, $briefAngle, $briefIsAi,
                        $draftEmail, $draftName, $draftSubject, $draftBody, $draftUrlsJson,
                        $firstSeenAt, $lastSeenAt, $lastDelta, $isNew
                    )
                    ON CONFLICT(domain) DO UPDATE SET
                        company_name = excluded.company_name,
                        offer_track = excluded.offer_track,
                        score_total = excluded.score_total,
                        score_pain = excluded.score_pain,
                        score_co_occurrence = excluded.score_co_occurrence,
                        score_triangulation = excluded.score_triangulation,
                        score_icp_fit = excluded.score_icp_fit,
                        score_offer_fit = excluded.score_offer_fit,
                        recency_multiplier = excluded.recency_multiplier,
                        matched_tech_tags_json = excluded.matched_tech_tags_json,
                        matched_rules_json = excluded.matched_rules_json,
                        brief_bullets_json = excluded.brief_bullets_json,
                        brief_angle = excluded.brief_angle,
                        brief_is_ai = excluded.brief_is_ai,
                        draft_recipient_email = excluded.draft_recipient_email,
                        draft_recipient_name = excluded.draft_recipient_name,
                        draft_subject = excluded.draft_subject,
                        draft_body = excluded.draft_body,
                        draft_cited_urls_json = excluded.draft_cited_urls_json,
                        last_seen_at = excluded.last_seen_at,
                        last_score_delta = excluded.last_score_delta,
                        is_new_since_last_run = excluded.is_new_since_last_run;
                    """;

                upsert.Parameters.AddWithValue("$domain", lead.Domain.Value);
                upsert.Parameters.AddWithValue("$companyName", lead.CompanyName);
                upsert.Parameters.AddWithValue("$status", lead.Status.ToString());
                upsert.Parameters.AddWithValue("$dismissalReason", lead.DismissalReason.ToString());
                upsert.Parameters.AddWithValue("$notes", (object?)lead.Notes ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$nextFollowUpAt", lead.NextFollowUpAt.HasValue
                    ? lead.NextFollowUpAt.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                    : DBNull.Value);
                upsert.Parameters.AddWithValue("$offerTrack", lead.OfferTrack.ToString());
                upsert.Parameters.AddWithValue("$scoreTotal", lead.Score.Total);
                upsert.Parameters.AddWithValue("$scorePain", lead.Score.PainScore);
                upsert.Parameters.AddWithValue("$scoreCoOcc", lead.Score.CoOccurrenceBonus);
                upsert.Parameters.AddWithValue("$scoreTriang", lead.Score.TriangulationBonus);
                upsert.Parameters.AddWithValue("$scoreIcp", lead.Score.IcpFitScore);
                upsert.Parameters.AddWithValue("$scoreOffer", lead.Score.OfferFitScore);
                upsert.Parameters.AddWithValue("$recency", lead.Score.RecencyMultiplier);
                upsert.Parameters.AddWithValue("$techTagsJson", SerializeStrings(lead.TechStackTags));
                upsert.Parameters.AddWithValue("$rulesJson", SerializeStrings(lead.Score.MatchedRuleNames));
                upsert.Parameters.AddWithValue("$bulletsJson", SerializeStrings(lead.Brief.HypothesisBullets));
                upsert.Parameters.AddWithValue("$briefAngle", lead.Brief.RecommendedAngle);
                upsert.Parameters.AddWithValue("$briefIsAi", lead.Brief.IsAiSynthesized ? 1 : 0);
                upsert.Parameters.AddWithValue("$draftEmail", (object?)lead.Draft.RecipientEmail ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$draftName", (object?)lead.Draft.RecipientName ?? DBNull.Value);
                upsert.Parameters.AddWithValue("$draftSubject", lead.Draft.Subject);
                upsert.Parameters.AddWithValue("$draftBody", lead.Draft.Body);
                upsert.Parameters.AddWithValue("$draftUrlsJson", SerializeStrings(lead.Draft.CitedUrls));
                upsert.Parameters.AddWithValue("$firstSeenAt", lead.FirstSeenAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                upsert.Parameters.AddWithValue("$lastSeenAt", lead.LastSeenAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                upsert.Parameters.AddWithValue("$lastDelta", lead.LastScoreDelta);
                upsert.Parameters.AddWithValue("$isNew", lead.IsNewSinceLastRun ? 1 : 0);
                await upsert.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var delCit = conn.CreateCommand())
            {
                delCit.Transaction = tx;
                delCit.CommandText = "DELETE FROM evidence_citations WHERE domain = $domain;";
                delCit.Parameters.AddWithValue("$domain", lead.Domain.Value);
                await delCit.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var cit in lead.Citations)
            {
                await using var insCit = conn.CreateCommand();
                insCit.Transaction = tx;
                insCit.CommandText = """
                    INSERT OR REPLACE INTO evidence_citations (
                        domain, signal_external_id, source_kind, source_url, title, excerpt, observed_at,
                        matched_keywords_json, tech_tags_json, full_text, has_verified_org_profile,
                        open_ai_aws_role_count, salary_band_hint
                    ) VALUES (
                        $domain, $extId, $sourceKind, $sourceUrl, $title, $excerpt, $observedAt,
                        $kwJson, $techJson, $fullText, $hasOrg, $roleCount, $salaryHint
                    );
                    """;
                insCit.Parameters.AddWithValue("$domain", lead.Domain.Value);
                insCit.Parameters.AddWithValue("$extId", cit.SignalExternalId);
                insCit.Parameters.AddWithValue("$sourceKind", cit.SourceKind.ToString());
                insCit.Parameters.AddWithValue("$sourceUrl", cit.SourceUrl);
                insCit.Parameters.AddWithValue("$title", cit.Title);
                insCit.Parameters.AddWithValue("$excerpt", cit.Excerpt);
                insCit.Parameters.AddWithValue("$observedAt", cit.ObservedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                insCit.Parameters.AddWithValue("$kwJson", SerializeStrings(cit.MatchedKeywords));
                insCit.Parameters.AddWithValue("$techJson", SerializeStrings(cit.TechStackTags));
                insCit.Parameters.AddWithValue("$fullText", (object?)cit.FullText ?? DBNull.Value);
                insCit.Parameters.AddWithValue("$hasOrg", cit.HasVerifiedOrgProfile ? 1 : 0);
                insCit.Parameters.AddWithValue("$roleCount", (object?)cit.OpenAiAwsRoleCount ?? DBNull.Value);
                insCit.Parameters.AddWithValue("$salaryHint", (object?)cit.SalaryBandHint ?? DBNull.Value);
                await insCit.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var delCon = conn.CreateCommand())
            {
                delCon.Transaction = tx;
                delCon.CommandText = "DELETE FROM public_contacts WHERE domain = $domain;";
                delCon.Parameters.AddWithValue("$domain", lead.Domain.Value);
                await delCon.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var contact in lead.Contacts)
            {
                await using var insCon = conn.CreateCommand();
                insCon.Transaction = tx;
                insCon.CommandText = """
                    INSERT INTO public_contacts (domain, name, email, profile_url, source, confidence)
                    VALUES ($domain, $name, $email, $profileUrl, $source, $confidence);
                    """;
                insCon.Parameters.AddWithValue("$domain", lead.Domain.Value);
                insCon.Parameters.AddWithValue("$name", (object?)contact.Name ?? DBNull.Value);
                insCon.Parameters.AddWithValue("$email", (object?)contact.Email ?? DBNull.Value);
                insCon.Parameters.AddWithValue("$profileUrl", (object?)contact.ProfileUrl ?? DBNull.Value);
                insCon.Parameters.AddWithValue("$source", contact.Source.ToString());
                insCon.Parameters.AddWithValue("$confidence", contact.Confidence.ToString());
                await insCon.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
            LeadRadarTelemetry.LeadsUpsertedCounter.Add(1);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task UpdateTriageAsync(Lead lead, SuppressionEntry? suppression, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(lead);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var tx = await BeginImmediateTransactionAsync(conn, cancellationToken);

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    UPDATE leads
                    SET status = $status,
                        dismissal_reason = $dismissalReason,
                        notes = $notes,
                        next_follow_up_at = $nextFollowUpAt
                    WHERE domain = $domain;
                    """;
                cmd.Parameters.AddWithValue("$domain", lead.Domain.Value);
                cmd.Parameters.AddWithValue("$status", lead.Status.ToString());
                cmd.Parameters.AddWithValue("$dismissalReason", lead.DismissalReason.ToString());
                cmd.Parameters.AddWithValue("$notes", (object?)lead.Notes ?? DBNull.Value);
                cmd.Parameters.AddWithValue("$nextFollowUpAt", lead.NextFollowUpAt.HasValue
                    ? lead.NextFollowUpAt.Value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
                    : DBNull.Value);

                var rows = await cmd.ExecuteNonQueryAsync(cancellationToken);
                if (rows == 0)
                {
                    throw new KeyNotFoundException($"No lead found for domain '{lead.Domain.Value}'.");
                }
            }

            if (suppression is not null)
            {
                await using var supCmd = conn.CreateCommand();
                supCmd.Transaction = tx;
                supCmd.CommandText = """
                    INSERT OR REPLACE INTO suppressions (pattern, reason, created_at, note)
                    VALUES ($pattern, $reason, $createdAt, $note);
                    """;
                supCmd.Parameters.AddWithValue("$pattern", suppression.Pattern.Trim().ToLowerInvariant());
                supCmd.Parameters.AddWithValue("$reason", suppression.Reason.ToString());
                supCmd.Parameters.AddWithValue("$createdAt", suppression.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                supCmd.Parameters.AddWithValue("$note", (object?)suppression.Note ?? DBNull.Value);
                await supCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<bool> IsSuppressedAsync(CompanyDomain domain, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(domain);
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(1) FROM suppressions WHERE pattern = $domain OR $domain LIKE ('%.' || pattern);";
        cmd.Parameters.AddWithValue("$domain", domain.Value);
        var count = Convert.ToInt64(await cmd.ExecuteScalarAsync(cancellationToken), CultureInfo.InvariantCulture);
        return count > 0;
    }

    /// <inheritdoc />
    public async Task AddSuppressionAsync(SuppressionEntry entry, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(entry);
        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT OR REPLACE INTO suppressions (pattern, reason, created_at, note)
                VALUES ($pattern, $reason, $createdAt, $note);
                """;
            cmd.Parameters.AddWithValue("$pattern", entry.Pattern.Trim().ToLowerInvariant());
            cmd.Parameters.AddWithValue("$reason", entry.Reason.ToString());
            cmd.Parameters.AddWithValue("$createdAt", entry.CreatedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
            cmd.Parameters.AddWithValue("$note", (object?)entry.Note ?? DBNull.Value);
            await cmd.ExecuteNonQueryAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<IReadOnlyList<SuppressionEntry>> ListSuppressionsAsync(CancellationToken cancellationToken)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT pattern, reason, created_at, note FROM suppressions ORDER BY created_at DESC;";
        var results = new List<SuppressionEntry>();
        await using var reader = await cmd.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            results.Add(new SuppressionEntry(
                Pattern: reader.GetString(0),
                Reason: Enum.TryParse<DismissalReason>(reader.GetString(1), out var r) ? r : DismissalReason.Other,
                CreatedAt: DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture),
                Note: reader.IsDBNull(3) ? null : reader.GetString(3)));
        }

        return results;
    }

    /// <inheritdoc />
    public async Task SaveScanRunAsync(ScanRun run, IReadOnlyCollection<string> touchedDomains, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(run);
        ArgumentNullException.ThrowIfNull(touchedDomains);

        await _writeGate.WaitAsync(cancellationToken);
        try
        {
            await using var conn = await OpenConnectionAsync(cancellationToken);
            await using var tx = await BeginImmediateTransactionAsync(conn, cancellationToken);

            // Atomically clear stale delta markers on leads NOT touched by this completed scan run.
            await using (var resetCmd = conn.CreateCommand())
            {
                resetCmd.Transaction = tx;
                if (touchedDomains.Count == 0)
                {
                    resetCmd.CommandText = "UPDATE leads SET is_new_since_last_run = 0, last_score_delta = 0;";
                }
                else
                {
                    var paramNames = new List<string>(touchedDomains.Count);
                    var idx = 0;
                    foreach (var dom in touchedDomains)
                    {
                        var pName = $"$td{idx++}";
                        paramNames.Add(pName);
                        resetCmd.Parameters.AddWithValue(pName, dom.ToLowerInvariant());
                    }

                    resetCmd.CommandText = $"UPDATE leads SET is_new_since_last_run = 0, last_score_delta = 0 WHERE domain NOT IN ({string.Join(", ", paramNames)});";
                }

                await resetCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await using (var cmd = conn.CreateCommand())
            {
                cmd.Transaction = tx;
                cmd.CommandText = """
                    INSERT OR REPLACE INTO scan_runs (
                        run_id, started_at, completed_at, sources_json, signals_ingested,
                        leads_upserted, suppressed_skipped, new_leads_count, score_jump_count, warnings_json
                    ) VALUES (
                        $runId, $startedAt, $completedAt, $sourcesJson, $signalsIngested,
                        $leadsUpserted, $suppressedSkipped, $newLeadsCount, $scoreJumpCount, $warningsJson
                    );
                    """;
                cmd.Parameters.AddWithValue("$runId", run.RunId);
                cmd.Parameters.AddWithValue("$startedAt", run.StartedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$completedAt", run.CompletedAt.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture));
                cmd.Parameters.AddWithValue("$sourcesJson", SerializeStrings(run.SourcesRequested));
                cmd.Parameters.AddWithValue("$signalsIngested", run.SignalsIngested);
                cmd.Parameters.AddWithValue("$leadsUpserted", run.LeadsUpserted);
                cmd.Parameters.AddWithValue("$suppressedSkipped", run.SuppressedSkipped);
                cmd.Parameters.AddWithValue("$newLeadsCount", run.NewLeadsCount);
                cmd.Parameters.AddWithValue("$scoreJumpCount", run.ScoreJumpCount);
                cmd.Parameters.AddWithValue("$warningsJson", SerializeStrings(run.SourceWarnings));
                await cmd.ExecuteNonQueryAsync(cancellationToken);
            }

            foreach (var ev in run.Events)
            {
                await using var evCmd = conn.CreateCommand();
                evCmd.Transaction = tx;
                evCmd.CommandText = """
                    INSERT INTO scan_run_events (run_id, domain, delta_kind, previous_score, new_score, summary)
                    VALUES ($runId, $domain, $deltaKind, $prevScore, $newScore, $summary);
                    """;
                evCmd.Parameters.AddWithValue("$runId", run.RunId);
                evCmd.Parameters.AddWithValue("$domain", ev.Domain.Value);
                evCmd.Parameters.AddWithValue("$deltaKind", ev.DeltaKind.ToString());
                evCmd.Parameters.AddWithValue("$prevScore", ev.PreviousScore);
                evCmd.Parameters.AddWithValue("$newScore", ev.NewScore);
                evCmd.Parameters.AddWithValue("$summary", ev.Summary);
                await evCmd.ExecuteNonQueryAsync(cancellationToken);
            }

            await tx.CommitAsync(cancellationToken);
        }
        finally
        {
            _writeGate.Release();
        }
    }

    /// <inheritdoc />
    public async Task<ScanRun?> GetLatestScanRunAsync(CancellationToken cancellationToken)
    {
        await using var conn = await OpenConnectionAsync(cancellationToken);
        await using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT run_id, started_at, completed_at, sources_json, signals_ingested, leads_upserted, suppressed_skipped, new_leads_count, score_jump_count, warnings_json FROM scan_runs ORDER BY completed_at DESC LIMIT 1;";

        string runId;
        DateTimeOffset startedAt, completedAt;
        IReadOnlyList<string> sources, warnings;
        int signalsIngested, leadsUpserted, suppressedSkipped, newLeadsCount, scoreJumpCount;

        await using (var reader = await cmd.ExecuteReaderAsync(cancellationToken))
        {
            if (!await reader.ReadAsync(cancellationToken))
            {
                return null;
            }

            runId = reader.GetString(0);
            startedAt = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture);
            completedAt = DateTimeOffset.Parse(reader.GetString(2), CultureInfo.InvariantCulture);
            sources = DeserializeStrings(reader.GetString(3));
            signalsIngested = reader.GetInt32(4);
            leadsUpserted = reader.GetInt32(5);
            suppressedSkipped = reader.GetInt32(6);
            newLeadsCount = reader.GetInt32(7);
            scoreJumpCount = reader.GetInt32(8);
            warnings = DeserializeStrings(reader.GetString(9));
        }

        var events = new List<ScanRunEvent>();
        await using (var evCmd = conn.CreateCommand())
        {
            evCmd.CommandText = "SELECT domain, delta_kind, previous_score, new_score, summary FROM scan_run_events WHERE run_id = $runId ORDER BY new_score DESC;";
            evCmd.Parameters.AddWithValue("$runId", runId);
            await using var evReader = await evCmd.ExecuteReaderAsync(cancellationToken);
            while (await evReader.ReadAsync(cancellationToken))
            {
                if (CompanyDomain.TryParse(evReader.GetString(0), out var domain) && domain is not null)
                {
                    events.Add(new ScanRunEvent(
                        Domain: domain,
                        DeltaKind: Enum.TryParse<ScanDeltaKind>(evReader.GetString(1), out var k) ? k : ScanDeltaKind.NewEvidence,
                        PreviousScore: evReader.GetInt32(2),
                        NewScore: evReader.GetInt32(3),
                        Summary: evReader.GetString(4)));
                }
            }
        }

        return new ScanRun(runId, startedAt, completedAt, sources, signalsIngested, leadsUpserted, suppressedSkipped, newLeadsCount, scoreJumpCount, warnings, events);
    }

    private async Task<SqliteConnection> OpenConnectionAsync(CancellationToken cancellationToken)
    {
        var conn = new SqliteConnection(_connectionString);
        await conn.OpenAsync(cancellationToken);
        await using var pragma = conn.CreateCommand();
        // Always set busy_timeout FIRST; WAL mode is configured once during InitializeAsync.
        pragma.CommandText = "PRAGMA busy_timeout=5000; PRAGMA foreign_keys=ON;";
        await pragma.ExecuteNonQueryAsync(cancellationToken);
        return conn;
    }

    private static async Task<SqliteTransaction> BeginImmediateTransactionAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        // deferred: false issues BEGIN IMMEDIATE in Microsoft.Data.Sqlite, avoiding SQLITE_BUSY upgrade deadlocks in WAL mode.
        return await Task.FromResult(conn.BeginTransaction(deferred: false));
    }

    private static async Task ApplyV2CitationColumnsMigrationAsync(SqliteConnection conn, CancellationToken cancellationToken)
    {
        var existingCols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        await using (var pragma = conn.CreateCommand())
        {
            pragma.CommandText = "PRAGMA table_info(evidence_citations);";
            await using var reader = await pragma.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                existingCols.Add(reader.GetString(1));
            }
        }

        var alterations = new (string Column, string Sql)[]
        {
            ("full_text", "ALTER TABLE evidence_citations ADD COLUMN full_text TEXT NULL;"),
            ("has_verified_org_profile", "ALTER TABLE evidence_citations ADD COLUMN has_verified_org_profile INTEGER NOT NULL DEFAULT 0;"),
            ("open_ai_aws_role_count", "ALTER TABLE evidence_citations ADD COLUMN open_ai_aws_role_count INTEGER NULL;"),
            ("salary_band_hint", "ALTER TABLE evidence_citations ADD COLUMN salary_band_hint TEXT NULL;")
        };

        foreach (var (col, sql) in alterations)
        {
            if (!existingCols.Contains(col))
            {
                await using var alter = conn.CreateCommand();
                alter.CommandText = sql;
                await alter.ExecuteNonQueryAsync(cancellationToken);
            }
        }

        await using var mark = conn.CreateCommand();
        mark.CommandText = "INSERT OR IGNORE INTO schema_migrations (version, applied_at) VALUES (2, $appliedAt);";
        mark.Parameters.AddWithValue("$appliedAt", DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture));
        await mark.ExecuteNonQueryAsync(cancellationToken);
    }

    private static LeadRow ReadLeadRow(SqliteDataReader r) => new(
        Domain: r.GetString(0),
        CompanyName: r.GetString(1),
        Status: Enum.TryParse<LeadStatus>(r.GetString(2), out var st) ? st : LeadStatus.New,
        DismissalReason: Enum.TryParse<DismissalReason>(r.GetString(3), out var dr) ? dr : DismissalReason.None,
        Notes: r.IsDBNull(4) ? null : r.GetString(4),
        NextFollowUpAt: r.IsDBNull(5) ? null : DateTimeOffset.Parse(r.GetString(5), CultureInfo.InvariantCulture),
        OfferTrack: Enum.TryParse<OfferTrack>(r.GetString(6), out var ot) ? ot : OfferTrack.AiMarginDiagnostic,
        ScoreTotal: r.GetInt32(7),
        ScorePain: r.GetInt32(8),
        ScoreCoOcc: r.GetInt32(9),
        ScoreTriang: r.GetInt32(10),
        ScoreIcp: r.GetInt32(11),
        ScoreOffer: r.GetInt32(12),
        Recency: r.GetDouble(13),
        TechTags: DeserializeStrings(r.GetString(14)),
        Rules: DeserializeStrings(r.GetString(15)),
        BriefBullets: DeserializeStrings(r.GetString(16)),
        BriefAngle: r.GetString(17),
        BriefIsAi: r.GetInt32(18) != 0,
        DraftEmail: r.IsDBNull(19) ? null : r.GetString(19),
        DraftName: r.IsDBNull(20) ? null : r.GetString(20),
        DraftSubject: r.GetString(21),
        DraftBody: r.GetString(22),
        DraftUrls: DeserializeStrings(r.GetString(23)),
        FirstSeenAt: DateTimeOffset.Parse(r.GetString(24), CultureInfo.InvariantCulture),
        LastSeenAt: DateTimeOffset.Parse(r.GetString(25), CultureInfo.InvariantCulture),
        LastScoreDelta: r.GetInt32(26),
        IsNewSinceLastRun: r.GetInt32(27) != 0);

    private static async Task<Lead> HydrateLeadAsync(SqliteConnection conn, LeadRow row, CancellationToken cancellationToken)
    {
        var citations = new List<EvidenceCitation>();
        await using (var citCmd = conn.CreateCommand())
        {
            citCmd.CommandText = """
                SELECT signal_external_id, source_kind, source_url, title, excerpt, observed_at,
                       matched_keywords_json, tech_tags_json, full_text, has_verified_org_profile,
                       open_ai_aws_role_count, salary_band_hint
                FROM evidence_citations
                WHERE domain = $domain
                ORDER BY observed_at DESC;
                """;
            citCmd.Parameters.AddWithValue("$domain", row.Domain);
            await using var reader = await citCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                citations.Add(new EvidenceCitation(
                    SignalExternalId: reader.GetString(0),
                    SourceKind: Enum.TryParse<SignalSourceKind>(reader.GetString(1), out var sk) ? sk : SignalSourceKind.ManualImport,
                    SourceUrl: reader.GetString(2),
                    Title: reader.GetString(3),
                    Excerpt: reader.GetString(4),
                    ObservedAt: DateTimeOffset.Parse(reader.GetString(5), CultureInfo.InvariantCulture),
                    MatchedKeywords: DeserializeStrings(reader.GetString(6)),
                    TechStackTags: DeserializeStrings(reader.GetString(7)),
                    FullText: reader.IsDBNull(8) ? null : reader.GetString(8),
                    HasVerifiedOrgProfile: reader.GetInt32(9) != 0,
                    OpenAiAwsRoleCount: reader.IsDBNull(10) ? null : reader.GetInt32(10),
                    SalaryBandHint: reader.IsDBNull(11) ? null : reader.GetString(11)));
            }
        }

        var contacts = new List<PublicContact>();
        await using (var conCmd = conn.CreateCommand())
        {
            conCmd.CommandText = "SELECT name, email, profile_url, source, confidence FROM public_contacts WHERE domain = $domain;";
            conCmd.Parameters.AddWithValue("$domain", row.Domain);
            await using var reader = await conCmd.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                contacts.Add(new PublicContact(
                    Name: reader.IsDBNull(0) ? null : reader.GetString(0),
                    Email: reader.IsDBNull(1) ? null : reader.GetString(1),
                    ProfileUrl: reader.IsDBNull(2) ? null : reader.GetString(2),
                    Source: Enum.TryParse<ContactSource>(reader.GetString(3), out var src) ? src : ContactSource.HnDirectEmail,
                    Confidence: Enum.TryParse<ContactConfidence>(reader.GetString(4), out var conf) ? conf : ContactConfidence.AuthorProfile));
            }
        }

        var domain = CompanyDomain.Parse(row.Domain);
        var score = new LeadScore(
            row.ScoreTotal, row.ScorePain, row.ScoreCoOcc, row.ScoreTriang, row.ScoreIcp, row.ScoreOffer,
            row.Recency, false, null, row.TechTags, row.Rules);
        var brief = new PainBrief(row.BriefBullets, row.BriefAngle, row.BriefIsAi);
        var draft = new OutreachDraft(row.DraftEmail, row.DraftName, row.DraftSubject, row.DraftBody, row.OfferTrack, row.DraftUrls);

        return new Lead(
            domain, row.CompanyName, row.Status, row.DismissalReason, row.Notes, row.NextFollowUpAt,
            row.OfferTrack, score, brief, draft, citations, contacts, row.TechTags,
            row.FirstSeenAt, row.LastSeenAt, row.LastScoreDelta, row.IsNewSinceLastRun);
    }

    private static string SerializeStrings(IReadOnlyList<string> items) =>
        JsonSerializer.Serialize(items.ToList(), LeadRadarJsonContext.Default.ListString);

    private static List<string> DeserializeStrings(string json) =>
        JsonSerializer.Deserialize(json, LeadRadarJsonContext.Default.ListString) ?? [];

    /// <inheritdoc />
    public void Dispose() => _writeGate.Dispose();

    private sealed record LeadRow(
        string Domain, string CompanyName, LeadStatus Status, DismissalReason DismissalReason, string? Notes,
        DateTimeOffset? NextFollowUpAt, OfferTrack OfferTrack, int ScoreTotal, int ScorePain, int ScoreCoOcc,
        int ScoreTriang, int ScoreIcp, int ScoreOffer, double Recency, List<string> TechTags, List<string> Rules,
        List<string> BriefBullets, string BriefAngle, bool BriefIsAi, string? DraftEmail, string? DraftName,
        string DraftSubject, string DraftBody, List<string> DraftUrls, DateTimeOffset FirstSeenAt,
        DateTimeOffset LastSeenAt, int LastScoreDelta, bool IsNewSinceLastRun);
}
