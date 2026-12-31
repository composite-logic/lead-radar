# Composite Logic — Lead Radar (`composite-logic/lead-radar`)

[![CI](https://github.com/composite-logic/lead-radar/actions/workflows/ci.yml/badge.svg)](https://github.com/composite-logic/lead-radar/actions/workflows/ci.yml)

**A zero-cost (`$0.00/mo`), Principal-grade C# / `.NET 10` signal intelligence & prospect enrichment CLI** that surfaces warm, evidence-backed AWS FinOps, AI Agent Resilience, and MeterHold leads from 100% sanctioned public APIs—while enforcing a strict **human-in-the-loop** boundary for Gmail outreach.

---

## Why This Exists

Most outbound lead tools either scrape gated sites behind CAPTCHAs, blast hallucinated cold emails that torch domain reputation, or drown you in noisy single-keyword matches.

`lead-radar` is built around five engineering invariants:

1. **100% Sanctioned Public JSON APIs & Feeds (Zero Scraping):** Hacker News Algolia (*Who is hiring?* + pain threads), GitHub REST Search & Org API (ETag + rate-limit aware), official public ATS JSON boards (**Greenhouse**, **Lever**, **Ashby**), Atlassian Statuspage JSON, and `robots.txt`-compliant RSS/Atom feeds.
2. **Co-Occurrence & Cross-Source Triangulation Scoring + CI Eval Gate:** Eliminates buzzword noise via word-boundary matching, multi-family co-occurrence bonuses (`AWS + AI Agents + Cost/Loop Pain`), multi-source triangulation, recency decay, and a 20-case golden precision/recall benchmark (`benchmarks/golden-signals.json`) enforced in GitHub Actions CI (`0%` FAANG/agency/edu false positives).
3. **DNS-Rebinding-Safe SSRF Pinning:** `SafePublicHttpClient` validates every resolved IP **inside `SocketsHttpHandler.ConnectCallback`** and connects sockets directly to the validated IP (eliminating DNS-check-to-connect TOCTOU races), blocks loopback/RFC1918/IMDS/IPv6 local ranges, re-validates manual redirects (max 3 hops), enforces a `1 MB` streaming byte cap, and honors per-host `robots.txt`.
4. **Durable WAL SQLite State & Monday Delta Tracking:** Deduplicates multi-source evidence under canonical `CompanyDomain`, never overwrites human triage states (`Reviewed`, `Drafted`, `Contacted`, `Snoozed`, `Dismissed`), permanently suppresses noisy domains/agencies, tracks `NextFollowUpAt` (`lead-radar due`), and flags `NEW` and `↑ SCORE JUMP` deltas (`--since-last-run`).
5. **Zero-Hallucination Human-in-the-Loop Workbench:** Generates grounded 3-bullet hypotheses and peer-to-peer drafts 100% offline with zero LLM API key required (with an optional `Microsoft.Extensions.AI.IChatClient` decorator ready for `MeterHold.Sdk.Extensions.AI`), and exports a self-contained obsidian/cyan HTML dashboard with **1-click Copy Subject / Copy Body** for Gmail Web.

---

## Architecture

```mermaid
flowchart LR
  CLI["LeadRadar.Cli<br/>10 Subcommands · DI + ValidateOnStart<br/>OTel ActivitySource & Meter"] --> Core["LeadRadar.Core<br/>ZERO 3rd-party NuGet deps<br/>Domain VOs · Playbook · Scoring<br/>OutreachDraftBuilder · GoldenEval<br/>Bounded Channel Pipeline"]
  Infra["LeadRadar.Infrastructure<br/>ConnectCallback SSRF · RobotsTxt<br/>HN · GitHub · RSS · ATS/Statuspage<br/>WAL SQLite · Secure HTML/MD/JSON/CSV"] --> Core
  CLI --> Infra
```

- **`LeadRadar.Core`**: **0 third-party NuGet dependencies** (verified by `ArchitectureGuardTests`).
- **`LeadRadar.Infrastructure`**: Pure BCL + `Microsoft.Data.Sqlite` + `Microsoft.Extensions.AI.Abstractions`, 100% source-generated `System.Text.Json` (`LeadRadarJsonContext`), zero reflection, verified under full IL Trimming (`PublishTrimmed=true`, `TrimMode=full`, `TreatWarningsAsErrors=true`).
- **`LeadRadar.Cli`**: Eager `IValidateOptions<LeadRadarOptions>` + `ValidateOnStart()`, graceful `Ctrl+C` cancellation propagation, and built-in `ActivitySource("LeadRadar")` / `Meter("LeadRadar")` instrumentation.

See [ADR-0001](docs/adr/0001-hexagonal-signal-intelligence-and-ssrf-boundaries.md) for detailed architectural and security decisions.

---

## Quickstart

### Prerequisites
- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0)
- Optional: set `GITHUB_TOKEN` (increases GitHub Search API quota from 10 to 30 req/min and core API from 60 to 5,000 req/hr; `$0.00`)

### Build, Test & Run the CI Golden Eval
```bash
dotnet test LeadRadar.sln -c Release
dotnet run --project src/LeadRadar.Cli -c Release -- eval
```

### Monday Morning Workflow
```bash
# 1. Scan HN Algolia + GitHub and enrich qualified domains via Greenhouse/Lever/Ashby ATS + Statuspage + RSS
dotnet run --project src/LeadRadar.Cli -c Release -- scan --sources hn,github --since-days 30 --min-score 40

# 2. Check your daily action queue (overdue follow-ups + hottest new leads)
dotnet run --project src/LeadRadar.Cli -c Release -- due

# 3. Export the self-contained dark-mode HTML dashboard (with 1-click Gmail Copy buttons & Monday delta badges)
dotnet run --project src/LeadRadar.Cli -c Release -- export --html out/monday-digest.html --since-last-run

# 4. Inspect a prospect's full score breakdown or print a Gmail-ready draft
dotnet run --project src/LeadRadar.Cli -c Release -- show acme.io
dotnet run --project src/LeadRadar.Cli -c Release -- draft acme.io

# 5. Record human triage, schedule a 5-day follow-up, or permanently suppress a noisy agency
dotnet run --project src/LeadRadar.Cli -c Release -- status acme.io contacted --note "Sent Touch 1 via Gmail" --follow-up-days 5
dotnet run --project src/LeadRadar.Cli -c Release -- status staffingco.io dismissed --reason agency --block

# 6. Enrich a single domain before a discovery call or import a custom target account list
dotnet run --project src/LeadRadar.Cli -c Release -- enrich acme.io --company "Acme Corp"
dotnet run --project src/LeadRadar.Cli -c Release -- import-domains targets.txt
```

---

## Operating Cost

| Component | Monthly Cost |
| :--- | :---: |
| Local `.NET 10` CLI + SQLite WAL (`< 5 MB/yr`) | **$0.00** |
| HN Algolia API, GitHub REST API, Greenhouse/Lever/Ashby public JSON, Statuspage JSON, RSS | **$0.00** |
| Deterministic 3-Bullet Briefs & Peer-to-Peer Outreach Drafts | **$0.00** |
| GitHub Actions CI (Public repo) | **$0.00** |
| Optional `IChatClient` LLM refinement *(off by default)* | **$0.00** |

---

## License

MIT — © Composite Logic LLC
