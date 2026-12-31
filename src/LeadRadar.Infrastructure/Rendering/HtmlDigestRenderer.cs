using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net;
using System.Text;
using LeadRadar.Core.Domain;
using LeadRadar.Core.Ports;

namespace LeadRadar.Infrastructure.Rendering;

/// <summary>
/// Renders a self-contained obsidian/cyan Composite Logic dark-mode HTML dashboard with zero external CDNs, strict XSS encoding, Monday delta badges, and 1-click Gmail Copy buttons.
/// </summary>
public sealed class HtmlDigestRenderer : IDigestRenderer
{
    /// <inheritdoc />
    public string Format => "html";

    /// <inheritdoc />
    public string Render(IReadOnlyList<Lead> leads, ScanRun? latestRun, DateTimeOffset generatedAt)
    {
        ArgumentNullException.ThrowIfNull(leads);
        var sb = new StringBuilder(16384);

        var newCount = leads.Count(l => l.IsNewSinceLastRun);
        var jumpCount = leads.Count(l => !l.IsNewSinceLastRun && l.LastScoreDelta >= 10);
        var dueCount = leads.Count(l => l.NextFollowUpAt.HasValue && l.NextFollowUpAt.Value <= generatedAt && l.Status != LeadStatus.Dismissed);

        sb.Append("""
            <!DOCTYPE html>
            <html lang="en">
            <head>
            <meta charset="utf-8">
            <meta http-equiv="Content-Security-Policy" content="default-src 'none'; style-src 'unsafe-inline'; script-src 'unsafe-inline';">
            <meta name="viewport" content="width=device-width, initial-scale=1">
            <title>Composite Logic — Lead Radar Digest</title>
            <style>
              :root { --bg:#0B101B; --card:#111827; --border:#1F2A44; --text:#E2E8F0; --muted:#94A3B8; --cyan:#22D3EE; --green:#34D399; --amber:#FBBF24; --rose:#FB7185; }
              * { box-sizing:border-box; }
              body { margin:0; font-family:ui-sans-serif,system-ui,-apple-system,Segoe UI,Roboto,sans-serif; background:var(--bg); color:var(--text); line-height:1.5; padding:24px; }
              .wrap { max-width:1180px; margin:0 auto; }
              header { display:flex; flex-wrap:wrap; justify-content:space-between; align-items:center; gap:16px; border-bottom:1px solid var(--border); padding-bottom:18px; margin-bottom:20px; }
              .brand { font-size:1.35rem; font-weight:700; letter-spacing:0.02em; }
              .brand span { color:var(--cyan); }
              .meta { color:var(--muted); font-size:0.85rem; }
              .stats { display:grid; grid-template-columns:repeat(auto-fit,minmax(160px,1fr)); gap:12px; margin-bottom:20px; }
              .stat { background:var(--card); border:1px solid var(--border); border-radius:10px; padding:12px 14px; }
              .stat .k { color:var(--muted); font-size:0.75rem; text-transform:uppercase; letter-spacing:0.06em; }
              .stat .v { font-size:1.5rem; font-weight:700; color:var(--cyan); margin-top:2px; }
              .filters { display:flex; flex-wrap:wrap; gap:8px; margin-bottom:18px; align-items:center; }
              .pill { background:#151F32; color:var(--text); border:1px solid var(--border); border-radius:999px; padding:6px 12px; font-size:0.82rem; cursor:pointer; }
              .pill.active { border-color:var(--cyan); color:var(--cyan); background:#0F2438; }
              input.search { background:var(--card); color:var(--text); border:1px solid var(--border); border-radius:8px; padding:7px 12px; font-size:0.85rem; min-width:220px; margin-left:auto; }
              .card { background:var(--card); border:1px solid var(--border); border-radius:12px; padding:18px; margin-bottom:14px; }
              .card-top { display:flex; flex-wrap:wrap; justify-content:space-between; gap:12px; align-items:flex-start; }
              .title-row { display:flex; flex-wrap:wrap; align-items:center; gap:8px; }
              .company { font-size:1.1rem; font-weight:700; color:#F8FAFC; }
              .domain { color:var(--cyan); text-decoration:none; font-size:0.9rem; }
              .score { font-size:1.15rem; font-weight:800; color:var(--bg); background:var(--cyan); padding:4px 10px; border-radius:8px; }
              .badge { font-size:0.72rem; font-weight:700; padding:2px 8px; border-radius:999px; border:1px solid var(--border); text-transform:uppercase; letter-spacing:0.04em; }
              .badge.new { background:#064E3B; color:var(--green); border-color:#059669; }
              .badge.jump { background:#451A03; color:var(--amber); border-color:#D97706; }
              .badge.due { background:#4C0519; color:var(--rose); border-color:#E11D48; }
              .badge.offer { background:#0E2A47; color:var(--cyan); border-color:#0284C7; }
              .badge.status { background:#1E293B; color:var(--muted); }
              .chips { display:flex; flex-wrap:wrap; gap:6px; margin:10px 0; }
              .chip { font-size:0.75rem; background:#0F172A; border:1px solid var(--border); color:#CBD5E1; padding:2px 8px; border-radius:6px; }
              .contact { font-size:0.85rem; color:var(--green); margin:6px 0; }
              ul.bullets { margin:10px 0; padding-left:18px; color:#CBD5E1; font-size:0.9rem; }
              ul.bullets li { margin-bottom:4px; }
              .actions { display:flex; flex-wrap:wrap; gap:8px; margin-top:12px; }
              .btn { background:#0E2A47; color:var(--cyan); border:1px solid #0284C7; border-radius:8px; padding:6px 12px; font-size:0.82rem; font-weight:600; cursor:pointer; }
              .btn:hover { background:#133B63; }
              details { margin-top:12px; border-top:1px solid var(--border); padding-top:10px; }
              summary { cursor:pointer; color:var(--muted); font-size:0.84rem; font-weight:600; }
              .cit { margin-top:8px; padding:8px 10px; background:#0D1424; border:1px solid var(--border); border-radius:8px; font-size:0.83rem; }
              .cit a { color:var(--cyan); word-break:break-all; }
              pre.draft { white-space:pre-wrap; background:#0A1020; border:1px solid var(--border); padding:10px; border-radius:8px; font-size:0.82rem; color:#CBD5E1; margin-top:8px; }
            </style>
            </head>
            <body>
            <div class="wrap">
            """);

        sb.Append("<header><div><div class=\"brand\">COMPOSITE LOGIC <span>// LEAD RADAR</span></div>");
        sb.Append("<div class=\"meta\">Generated ");
        sb.Append(Encode(generatedAt.ToUniversalTime().ToString("yyyy-MM-dd HH:mm 'UTC'", CultureInfo.InvariantCulture)));
        if (latestRun is not null)
        {
            sb.Append(" &middot; Last scan ");
            sb.Append(Encode(latestRun.RunId));
            sb.Append(" (");
            sb.Append(latestRun.SignalsIngested.ToString(CultureInfo.InvariantCulture));
            sb.Append(" signals)");
        }
        sb.Append("</div></div><div class=\"meta\">Human-in-the-loop Gmail outreach workbench &middot; $0.00/mo</div></header>");

        sb.Append("<div class=\"stats\">");
        AppendStat(sb, "Qualified Leads", leads.Count.ToString(CultureInfo.InvariantCulture));
        AppendStat(sb, "New Since Last Run", newCount.ToString(CultureInfo.InvariantCulture));
        AppendStat(sb, "Score Jumps (+10)", jumpCount.ToString(CultureInfo.InvariantCulture));
        AppendStat(sb, "Follow-Ups Due", dueCount.ToString(CultureInfo.InvariantCulture));
        sb.Append("</div>");

        sb.Append("""
            <div class="filters">
              <button class="pill active" data-filter="all">All</button>
              <button class="pill" data-filter="delta">Delta Only (NEW / JUMP)</button>
              <button class="pill" data-filter="meterhold">MeterHold Pilot</button>
              <button class="pill" data-filter="sprint">$15k AI Sprint</button>
              <button class="pill" data-filter="diagnostic">$2.5k Diagnostic</button>
              <input class="search" id="searchBox" type="search" placeholder="Filter company, domain, tech...">
            </div>
            <div id="leadList">
            """);

        foreach (var lead in leads)
        {
            var offerSlug = OfferTrackMetadata.GetSlug(lead.OfferTrack);
            var isDelta = lead.IsNewSinceLastRun || lead.LastScoreDelta >= 10;
            var isDue = lead.NextFollowUpAt.HasValue && lead.NextFollowUpAt.Value <= generatedAt && lead.Status != LeadStatus.Dismissed;
            var searchBlob = $"{lead.CompanyName} {lead.Domain.Value} {string.Join(' ', lead.TechStackTags)} {offerSlug} {lead.Status}";

            sb.Append("<article class=\"card\" data-offer=\"");
            sb.Append(Encode(offerSlug));
            sb.Append("\" data-delta=\"");
            sb.Append(isDelta ? "1" : "0");
            sb.Append("\" data-search=\"");
            sb.Append(Encode(searchBlob.ToLowerInvariant()));
            sb.Append("\">");

            sb.Append("<div class=\"card-top\"><div><div class=\"title-row\">");
            sb.Append("<span class=\"company\">").Append(Encode(lead.CompanyName)).Append("</span>");
            sb.Append("<a class=\"domain\" href=\"").Append(Encode(SanitizeHref($"https://{lead.Domain.Value}"))).Append("\" target=\"_blank\" rel=\"noopener noreferrer\">")
              .Append(Encode(lead.Domain.Value)).Append("</a>");

            if (lead.IsNewSinceLastRun)
            {
                sb.Append("<span class=\"badge new\">NEW</span>");
            }
            else if (lead.LastScoreDelta >= 10)
            {
                sb.Append("<span class=\"badge jump\">&#8593; +").Append(lead.LastScoreDelta.ToString(CultureInfo.InvariantCulture)).Append("</span>");
            }

            if (isDue)
            {
                sb.Append("<span class=\"badge due\">FOLLOW-UP DUE</span>");
            }

            sb.Append("<span class=\"badge offer\">").Append(Encode(OfferTrackMetadata.GetDisplayName(lead.OfferTrack))).Append("</span>");
            sb.Append("<span class=\"badge status\">").Append(Encode(lead.Status.ToString())).Append("</span>");
            sb.Append("</div>");

            if (!string.IsNullOrWhiteSpace(lead.Draft.RecipientEmail))
            {
                sb.Append("<div class=\"contact\">Public Contact: ");
                if (!string.IsNullOrWhiteSpace(lead.Draft.RecipientName))
                {
                    sb.Append(Encode(lead.Draft.RecipientName)).Append(" &lt;");
                    sb.Append(Encode(lead.Draft.RecipientEmail)).Append("&gt;");
                }
                else
                {
                    sb.Append(Encode(lead.Draft.RecipientEmail));
                }
                sb.Append("</div>");
            }

            sb.Append("</div><div class=\"score\">").Append(lead.Score.Total.ToString(CultureInfo.InvariantCulture)).Append("/100</div></div>");

            if (lead.TechStackTags.Count > 0)
            {
                sb.Append("<div class=\"chips\">");
                foreach (var tag in lead.TechStackTags)
                {
                    sb.Append("<span class=\"chip\">").Append(Encode(tag)).Append("</span>");
                }
                sb.Append("</div>");
            }

            sb.Append("<ul class=\"bullets\">");
            foreach (var bullet in lead.Brief.HypothesisBullets)
            {
                sb.Append("<li>").Append(Encode(bullet)).Append("</li>");
            }
            sb.Append("</ul>");

            sb.Append("<div class=\"actions\">");
            sb.Append("<button class=\"btn copy-btn\" type=\"button\" data-copy=\"").Append(Encode(lead.Draft.Subject)).Append("\">Copy Subject</button>");
            sb.Append("<button class=\"btn copy-btn\" type=\"button\" data-copy=\"").Append(Encode(lead.Draft.Body)).Append("\">Copy Body</button>");
            if (!string.IsNullOrWhiteSpace(lead.Draft.RecipientEmail))
            {
                sb.Append("<button class=\"btn copy-btn\" type=\"button\" data-copy=\"").Append(Encode(lead.Draft.RecipientEmail)).Append("\">Copy Email</button>");
            }
            sb.Append("</div>");

            sb.Append("<details><summary>Evidence Citations (").Append(lead.Citations.Count.ToString(CultureInfo.InvariantCulture))
              .Append(") &amp; Gmail Draft Preview</summary>");

            foreach (var cit in lead.Citations)
            {
                sb.Append("<div class=\"cit\"><strong>[").Append(Encode(cit.SourceKind.ToString())).Append("]</strong> ")
                  .Append(Encode(cit.Title)).Append(" (").Append(Encode(cit.ObservedAt.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))).Append(")<br>");
                var safeHref = SanitizeHref(cit.SourceUrl);
                if (safeHref != "#")
                {
                    sb.Append("<a href=\"").Append(Encode(safeHref)).Append("\" target=\"_blank\" rel=\"noopener noreferrer\">").Append(Encode(safeHref)).Append("</a><br>");
                }
                sb.Append("<span>").Append(Encode(cit.Excerpt)).Append("</span></div>");
            }

            sb.Append("<pre class=\"draft\">Subject: ").Append(Encode(lead.Draft.Subject)).Append("\n\n").Append(Encode(lead.Draft.Body)).Append("</pre>");
            sb.Append("</details></article>");
        }

        sb.Append("""
            </div></div>
            <script>
            (function(){
              let activeFilter='all';
              const cards=[...document.querySelectorAll('.card')];
              const search=document.getElementById('searchBox');
              function apply(){
                const q=(search.value||'').trim().toLowerCase();
                for(const c of cards){
                  const offer=c.dataset.offer;
                  const delta=c.dataset.delta==='1';
                  const hay=c.dataset.search||'';
                  const fOk=activeFilter==='all'||(activeFilter==='delta'?delta:offer===activeFilter);
                  const sOk=!q||hay.includes(q);
                  c.style.display=(fOk&&sOk)?'':'none';
                }
              }
              document.querySelectorAll('.pill').forEach(p=>p.addEventListener('click',()=>{
                document.querySelectorAll('.pill').forEach(x=>x.classList.remove('active'));
                p.classList.add('active'); activeFilter=p.dataset.filter; apply();
              }));
              search.addEventListener('input',apply);
              document.querySelectorAll('.copy-btn').forEach(b=>{
                b.dataset.label=b.textContent;
                let timer=null;
                b.addEventListener('click',async()=>{
                  try{
                    await navigator.clipboard.writeText(b.dataset.copy||'');
                    b.textContent='Copied!';
                    if(timer) clearTimeout(timer);
                    timer=setTimeout(()=>{ b.textContent=b.dataset.label; timer=null; },1200);
                  } catch { window.prompt('Copy text:', b.dataset.copy||''); }
                });
              });
            })();
            </script>
            </body></html>
            """);

        return sb.ToString();
    }

    private static void AppendStat(StringBuilder sb, string label, string value)
    {
        sb.Append("<div class=\"stat\"><div class=\"k\">").Append(Encode(label))
          .Append("</div><div class=\"v\">").Append(Encode(value)).Append("</div></div>");
    }

    private static string Encode(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

    private static string SanitizeHref(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl))
        {
            return "#";
        }

        if (Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) &&
            (uri.Scheme.Equals("https", StringComparison.OrdinalIgnoreCase) ||
             uri.Scheme.Equals("http", StringComparison.OrdinalIgnoreCase)))
        {
            return uri.AbsoluteUri;
        }

        return "#";
    }
}
