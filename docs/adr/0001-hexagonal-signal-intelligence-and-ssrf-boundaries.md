# ADR-0001: Hexagonal Signal Intelligence, DNS-Rebinding SSRF Boundaries, and CI-Gated Scoring Evals

- **Status:** Accepted
- **Date:** 2026-12-30
- **Author:** Joshua Karr, Composite Logic LLC

## Context

Outbound B2B technical prospecting tools routinely fail in one of four predictable ways:

1. **Fragile scraping & ToS violations:** Headless browser scrapers break weekly against SPA markup changes and CAPTCHA/bot walls.
2. **SSRF & memory exhaustion:** Enriching untrusted third-party company domains over HTTP exposes the host to DNS-rebinding attacks against loopback, RFC1918 networks, and cloud metadata endpoints (`169.254.169.254`), as well as unbounded payload OOMs.
3. **Single-keyword buzzword noise:** Naive substring matching floods triage queues with hyperscalers, universities, recruiting agencies, and generic "AI launch" posts—and tuning keyword weights manually introduces silent regressions.
4. **Lost triage state & autonomous spam:** Stateless scripts re-alert previously contacted or dismissed companies, while autonomous cold-email senders destroy domain deliverability.

## Decision

We architect `composite-logic/lead-radar` as a **zero-cost (`$0.00/mo`), strict `.NET 10` (LTS) Hexagonal CLI** with the following enforced invariants:

1. **Zero-Dependency Pure Core (`LeadRadar.Core`):**
   - Zero third-party NuGet references (enforced by automated `ArchitectureGuardTests`).
   - Owns canonical `CompanyDomain`, `LeadStatus` transition rules, `PublicContact` role-inbox filtering, `RadarPlaybook`, word-boundary + co-occurrence + cross-source triangulation `IcpScoringEngine`, offline `DeterministicBriefSynthesizer`, peer-to-peer `OutreachDraftBuilder`, `GoldenEvalRunner`, narrow ISP ports, and the bounded `Channel<RawSignal>` `ScanSignalsUseCase`.

2. **Sanctioned Public APIs Only (Zero Browser Scraping):**
   - **Hacker News Algolia API** (`Who is hiring?` + pain threads, extracting direct corporate emails published by hiring managers).
   - **GitHub REST Search & Organizations API** (ETag + rate-limit header awareness; filters out personal hobby repos lacking GitHub Org attribution).
   - **Official Public ATS JSON Boards** (Greenhouse, Lever, Ashby) for live year-round AWS/AI/FinOps job req counts and salary bands.
   - **Atlassian Statuspage JSON** (`status.<domain>/api/v2/incidents.json`) and **`robots.txt`-compliant RSS/Atom feeds** parsed with `DtdProcessing.Prohibit` and `XmlResolver = null` (XXE-proof).

3. **Defense-in-Depth SSRF Pinning (`SafePublicHttpClient`):**
   - Validates every resolved IP address **inside `SocketsHttpHandler.ConnectCallback`** and connects TCP sockets directly to the validated `IPAddress`, eliminating DNS-check-to-connect TOCTOU rebinding races.
   - Blocks loopback, RFC1918, CGNAT (`100.64.0.0/10`), link-local/IMDS (`169.254.0.0/16`), IPv4-mapped IPv6 (`::ffff:*`), IPv6 ULA (`fc00::/7`), link-local (`fe80::/10`), multicast, and non-`http`/`https` schemes.
   - Disables `AllowAutoRedirect`, re-validating every redirect hop (max 3), stripping cross-host `Authorization` headers, and enforcing a `1 MB` streaming byte cap via `HttpCompletionOption.ResponseHeadersRead`.

4. **WAL SQLite State Preservation & Persistent Suppressions (`SqliteLeadRepository`):**
   - Parameterized `Microsoft.Data.Sqlite` in WAL mode with `busy_timeout = 5000` and serialized transactional writes.
   - Re-scans merge newly discovered citations/contacts and compute `ScanRun` deltas (`NEW`, `SCORE_JUMP`) while **never overwriting** human `LeadStatus`, `Notes`, or `NextFollowUpAt`.
   - Dismissed agencies/non-ICP domains persisted in `suppressions` are skipped on all subsequent scans.

5. **CI-Gated Precision/Recall Evaluation (`benchmarks/golden-signals.json`):**
   - Every CI run executes `lead-radar eval` against a 20-case labeled golden dataset, failing the build if any FAANG/agency/edu/hype false positive qualifies (`FP > 0`), recall drops below `95%`, or offer-track accuracy drops below `90%`.

6. **Strict Human-in-the-Loop Outreach & Native AOT / Full IL Trim Safety:**
   - Zero autonomous sending; outputs a self-contained obsidian/cyan HTML workbench with strict `WebUtility.HtmlEncode` XSS encoding, `http`/`https`-only URL sanitization, and 1-click Gmail Copy buttons, plus RFC 4180 formula-neutralized CSV.
   - Zero reflection JSON (`LeadRadarJsonContext`), verified in CI with `PublishTrimmed=true`, `TrimMode=full`, and `TreatWarningsAsErrors=true`.

## Consequences

- **Positive:** `$0.00/mo` operating cost, deterministic offline usability, auditable security posture, zero flaking browser scrapers, and repeatable precision/recall regression protection.
- **Trade-offs:** Companies without public GitHub orgs, HN posts, public ATS boards, Statuspage, or RSS feeds require explicit `import-domains` seeding; optional LLM brief refinement (`IChatClient`) is intentionally off by default until opted in.
