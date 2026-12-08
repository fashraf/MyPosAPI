using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Text;
using PosApi.Data;
using SqlKata.Execution;
using PosApi.Tenancy;

namespace PosApi.Features.Reports;

/// <summary>One client's figures for the report window.</summary>
public sealed record ClientReportRow(long TenantId, string Name, bool Reachable, long Sales, long SalesH, long Logins, long FailedLogins,
    long Requests, long ServerErrors, long AvgMs, long MaxMs, long SlowRequests, long ZatcaAccepted, long ZatcaWarnings, long ZatcaProblems);

/// <summary>The whole platform for the report window.</summary>
public sealed record PlatformReportData(DateTime FromUtc, DateTime ToUtc, int Clients, int Active, int Trial, int Suspended, long NewSignups,
    long PlatformErrors, long OpenErrors, double? AvgCpu, double? MaxCpu, double? AvgMemory, List<ClientReportRow> Rows, long BuildMs)
{
    public long Sales => Rows.Sum(r => r.Sales);
    public long SalesH => Rows.Sum(r => r.SalesH);
    public long Logins => Rows.Sum(r => r.Logins);
    public long FailedLogins => Rows.Sum(r => r.FailedLogins);
    public long Requests => Rows.Sum(r => r.Requests);
    public long ServerErrors => Rows.Sum(r => r.ServerErrors);
    public long SlowRequests => Rows.Sum(r => r.SlowRequests);
    public long AvgMs => Requests == 0 ? 0 : (long)Math.Round(Rows.Sum(r => (double)r.AvgMs * r.Requests) / Requests);
    public long Issues => PlatformErrors + ServerErrors + Rows.Sum(r => r.ZatcaProblems) + Rows.Count(r => !r.Reachable);
}

/// <summary>
/// Builds the platform summary Ayn emails on a schedule: sales, sign-ins, issues and API speed for a window,
/// per client and in total. Each client's database is read in parallel with a timeout, so one slow client never stops it.
/// </summary>
public sealed class PlatformReport(ControlStore control, IDb db)
{
    private static readonly TimeSpan PerClient = TimeSpan.FromSeconds(10);

    public async Task<PlatformReportData> BuildAsync(DateTime fromUtc, DateTime toUtc, CancellationToken ct)
    {
        var watch = Stopwatch.StartNew();
        List<IDictionary<string, object?>> tenants;
        long signups, platformErrors, openErrors;
        double? avgCpu = null, maxCpu = null, avgMem = null;
        await using (var c = await control.OpenAsync(ct))
        {
            var q = control.Query(c);
            tenants = (await q.Query("control.tenant").OrderBy("tenant_id").GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>().ToList();
            signups = await SafeCount(() => q.Query("control.signup_request").WhereNotNull("tenant_id").Where("created_at_utc", ">=", fromUtc).Where("created_at_utc", "<", toUtc), ct);
            platformErrors = await SafeCount(() => q.Query("control.error_log").Where("last_at_utc", ">=", fromUtc).Where("last_at_utc", "<", toUtc), ct);
            openErrors = await SafeCount(() => q.Query("control.error_log").Where("resolved", false), ct);
            try
            {
                var s = q.Query("control.server_sample").Where("at_utc", ">=", fromUtc).Where("at_utc", "<", toUtc);
                avgCpu = await s.Clone().AverageAsync<double?>("cpu_pct", cancellationToken: ct);
                maxCpu = await s.Clone().MaxAsync<double?>("cpu_pct", cancellationToken: ct);
                avgMem = await s.Clone().AverageAsync<double?>("memory_pct", cancellationToken: ct);
            }
            catch (Exception) { /* no samples yet */ }
        }
        var infos = tenants.Select(control.ToTenant).ToList();
        var rows = (await Task.WhenAll(infos.Select(t => ClientAsync(t, fromUtc, toUtc, ct)))).ToList();
        string Status(IDictionary<string, object?> t) => (t["status"] as string) ?? "";
        return new PlatformReportData(fromUtc, toUtc, tenants.Count, tenants.Count(t => Status(t) == "active"), tenants.Count(t => Status(t) == "trial"),
            tenants.Count(t => Status(t) == "suspended"), signups, platformErrors, openErrors,
            avgCpu is null ? null : Math.Round(avgCpu.Value, 1), maxCpu is null ? null : Math.Round(maxCpu.Value, 1), avgMem is null ? null : Math.Round(avgMem.Value, 1),
            rows.OrderByDescending(r => r.SalesH).ThenBy(r => r.Name).ToList(), watch.ElapsedMilliseconds);
    }

    private static async Task<long> SafeCount(Func<SqlKata.Query> make, CancellationToken ct)
    {
        try { return await make().CountAsync<long>(cancellationToken: ct); } catch (Exception) { return 0; }
    }

    private async Task<ClientReportRow> ClientAsync(TenantInfo tenant, DateTime from, DateTime to, CancellationToken ct)
    {
        var name = ClientMetrics.KnownNames.TryGetValue(tenant.Id, out var n) ? n.En : tenant.Slug;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(PerClient);
        try
        {
            return await Task.Run(async () =>
            {
                TenantContext.Current = tenant;
                try
                {
                    var t = cts.Token;
                    await using var conn = await db.OpenAsync(t);
                    var q = db.Query(conn);
                    async Task<long> Count(Func<SqlKata.Query> make) { try { return await make().CountAsync<long>(cancellationToken: t); } catch (Exception) { return 0; } }
                    async Task<long> Sum(Func<SqlKata.Query> make, string col) { try { return await make().SumAsync<long?>(col, cancellationToken: t) ?? 0; } catch (Exception) { return 0; } }
                    async Task<long> Avg(Func<SqlKata.Query> make, string col) { try { return (long)Math.Round(await make().AverageAsync<double?>(col, cancellationToken: t) ?? 0); } catch (Exception) { return 0; } }
                    async Task<long> Max(Func<SqlKata.Query> make, string col) { try { return await make().MaxAsync<long?>(col, cancellationToken: t) ?? 0; } catch (Exception) { return 0; } }
                    SqlKata.Query Sales() => q.Query("sales.sale").Where("status", "<>", "voided").Where("sold_at_utc", ">=", from).Where("sold_at_utc", "<", to);
                    /* The same rule as Ayn's Sign-ins tab: a sign-in is the code (or passkey) step succeeding; a failure is a wrong password or code. */
                    SqlKata.Query Logins() => q.Query("audit.audit_entry").Where("occurred_at_utc", ">=", from).Where("occurred_at_utc", "<", to).WhereNotNull("username");
                    SqlKata.Query Requests() => q.Query("audit.request_timing").Where("occurred_at_utc", ">=", from).Where("occurred_at_utc", "<", to);
                    SqlKata.Query Zatca() => q.Query("sales.zatca_document").Where("answered_at_utc", ">=", from).Where("answered_at_utc", "<", to);
                    var (en, _) = await BusinessName.ReadAsync(db, conn, t);
                    return new ClientReportRow(tenant.Id, en ?? name, true,
                        await Count(Sales), await Sum(Sales, "total_h"),
                        await Count(() => Logins().Where("action", "LOGIN").WhereIn("api_path", new[] { "/api/auth/verify", "/api/auth/passkey" })), await Count(() => Logins().Where("action", "LOGIN_FAILED")),
                        await Count(Requests), await Count(() => Requests().Where("status_code", ">=", 500)),
                        await Avg(Requests, "total_ms"), await Max(Requests, "total_ms"), await Count(() => Requests().Where("total_ms", ">=", 1000)),
                        await Count(() => Zatca().WhereIn("status", new[] { "reported", "cleared", "warning" })), await Count(() => Zatca().Where("status", "warning")),
                        await Count(() => q.Query("sales.zatca_document").WhereIn("status", new[] { "rejected", "blocked", "unsigned" })));
                }
                finally { TenantContext.Current = null; }
            }, cts.Token);
        }
        catch (Exception)
        {
            return new ClientReportRow(tenant.Id, name, false, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);
        }
    }

    /* ------------------------------------------------------------------ email */

    private static string E(string? s) => WebUtility.HtmlEncode(s ?? "");
    private static string Sar(long h) => (h / 100m).ToString("#,0.00", CultureInfo.InvariantCulture);
    private static string N(long v) => v.ToString("#,0", CultureInfo.InvariantCulture);

    public static (string Subject, string Html) Email(string name, PlatformReportData d)
    {
        var riyadh = TimeZoneInfo.FindSystemTimeZoneById("Asia/Riyadh");
        string Local(DateTime u) => TimeZoneInfo.ConvertTimeFromUtc(u, riyadh).ToString("dd MMM yyyy HH:mm", CultureInfo.InvariantCulture);
        const string td = "padding:6px 8px;border-bottom:1px solid #e5e7eb;font-size:12.5px;";
        const string th = "padding:6px 8px;border-bottom:2px solid #d1d5db;font-size:11.5px;color:#6b7280;text-align:left;text-transform:uppercase;letter-spacing:.03em;";
        string Tile(string label, string value, string? sub = null, string color = "#111827")
        {
            var under = sub is null ? "" : "<div style=\"font-size:11.5px;color:#6b7280\">" + E(sub) + "</div>";
            return "<td style=\"padding:10px 12px;border:1px solid #e5e7eb;border-radius:8px;vertical-align:top;width:25%\"><div style=\"font-size:11px;color:#6b7280;text-transform:uppercase\">"
                + E(label) + "</div><div style=\"font-size:20px;font-weight:700;color:" + color + ";margin-top:2px\">" + E(value) + "</div>" + under + "</td>";
        }
        string Cell(string html, bool right = true, string extra = "") => "<td style=\"" + td + (right ? "text-align:right;" : "") + extra + "\">" + html + "</td>";
        string Head(string text, bool right = true) => "<th style=\"" + th + (right ? "text-align:right" : "") + "\">" + text + "</th>";
        string Span(string color, string text) => "<span style=\"color:" + color + "\">" + text + "</span>";
        var issueColor = d.Issues == 0 ? "#15803d" : "#b91c1c";
        var speedColor = d.AvgMs <= 300 ? "#15803d" : d.AvgMs <= 800 ? "#b45309" : "#b91c1c";
        var cpu = d.AvgCpu is null ? "—" : d.AvgCpu.Value.ToString(CultureInfo.InvariantCulture) + "%";
        var cpuPeak = d.MaxCpu is null ? null : "peak " + d.MaxCpu.Value.ToString(CultureInfo.InvariantCulture) + "%";
        var mem = d.AvgMemory is null ? "—" : d.AvgMemory.Value.ToString(CultureInfo.InvariantCulture) + "%";
        var sb = new StringBuilder();
        sb.Append("<!doctype html><html><body style=\"margin:0;background:#f3f4f6;font-family:Segoe UI,Arial,sans-serif;color:#111827\">")
          .Append("<table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr><td align=\"center\" style=\"padding:20px 10px\">")
          .Append("<table width=\"720\" cellpadding=\"0\" cellspacing=\"0\" style=\"max-width:720px;background:#fff;border-radius:12px;overflow:hidden\">")
          .Append("<tr><td style=\"background:#1e3a8a;color:#fff;padding:18px 22px\"><div style=\"font-size:12px;opacity:.8\">Nazad · platform report</div>")
          .Append("<div style=\"font-size:20px;font-weight:700\">").Append(E(name)).Append("</div><div style=\"font-size:12.5px;opacity:.85\">")
          .Append(E(Local(d.FromUtc))).Append(" → ").Append(E(Local(d.ToUtc))).Append(" · Riyadh time</div></td></tr>")
          .Append("<tr><td style=\"padding:16px 18px\"><table width=\"100%\" cellpadding=\"0\" cellspacing=\"6\"><tr>")
          .Append(Tile("Sales", "SAR " + Sar(d.SalesH), N(d.Sales) + " invoices"))
          .Append(Tile("Sign-ins", N(d.Logins), N(d.FailedLogins) + " failed"))
          .Append(Tile("Issues", N(d.Issues), N(d.OpenErrors) + " open errors overall", issueColor))
          .Append(Tile("API speed", N(d.AvgMs) + " ms", N(d.Requests) + " calls · " + N(d.SlowRequests) + " over 1 s · " + N(d.ServerErrors) + " errors", speedColor))
          .Append("</tr><tr>")
          .Append(Tile("Clients", N(d.Clients), d.Active + " active · " + d.Trial + " trial · " + d.Suspended + " suspended"))
          .Append(Tile("New sign-ups", N(d.NewSignups)))
          .Append(Tile("Server CPU", cpu, cpuPeak))
          .Append(Tile("Server memory", mem))
          .Append("</tr></table>");
        sb.Append("<div style=\"font-size:13px;font-weight:700;margin:14px 4px 6px\">By client</div><table width=\"100%\" cellpadding=\"0\" cellspacing=\"0\"><tr>")
          .Append(Head("Client", false)).Append(Head("Sales SAR")).Append(Head("Invoices")).Append(Head("Sign-ins"))
          .Append(Head("API avg / max ms")).Append(Head("Errors")).Append(Head("ZATCA")).Append("</tr>");
        foreach (var r in d.Rows)
        {
            var z = r.ZatcaProblems > 0 ? Span("#b91c1c", N(r.ZatcaProblems) + " stuck")
                : r.ZatcaWarnings > 0 ? Span("#b45309", N(r.ZatcaAccepted) + " ✓ · " + N(r.ZatcaWarnings) + " warn") : N(r.ZatcaAccepted) + " ✓";
            var who = E(r.Name) + (r.Reachable ? "" : " " + Span("#b91c1c", "· not reachable"));
            var logins = N(r.Logins) + (r.FailedLogins > 0 ? " " + Span("#6b7280", "· " + N(r.FailedLogins) + " failed") : "");
            sb.Append("<tr>").Append(Cell(who, false)).Append(Cell(Sar(r.SalesH))).Append(Cell(N(r.Sales))).Append(Cell(logins))
              .Append(Cell(N(r.AvgMs) + " / " + N(r.MaxMs))).Append(Cell(N(r.ServerErrors), true, r.ServerErrors > 0 ? "color:#b91c1c" : "")).Append(Cell(z)).Append("</tr>");
        }
        sb.Append("</table>")
          .Append("<div style=\"font-size:11px;color:#9ca3af;margin-top:14px\">Built in ").Append(N(d.BuildMs)).Append(" ms. Change who gets this and when in Ayn → Administrator → Email reports.</div>")
          .Append("</td></tr></table></td></tr></table></body></html>");
        var subject = name + ": SAR " + Sar(d.SalesH) + " · " + N(d.Logins) + " sign-ins · " + N(d.Issues) + " issues · API " + N(d.AvgMs) + " ms";
        return (subject, sb.ToString());
    }
}
