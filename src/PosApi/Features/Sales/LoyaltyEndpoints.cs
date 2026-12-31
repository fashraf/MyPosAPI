using System.Globalization;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Data;
using PosApi.Data.Seeding;
using SqlKata.Execution;

namespace PosApi.Features.Sales;

/// <summary>
/// K-04 loyalty, phase 1 (earn only). Points are worked out once, inside the sale's own transaction, and kept on the
/// sale document (<c>loyaltyPoints</c>): a retried or replayed sale is the same sale, so nothing is earned twice.
/// The balance and history are read from the documents themselves — earned on each paid sale, taken back by a
/// cancellation (all of it) or a return (its share) — so there is no separate balance to drift. No redemption yet.
/// Settings live in the tenant store slice "loyalty": { enabled, pointsPerSar }.
/// </summary>
public static class LoyaltyEndpoints
{
    public static void MapLoyaltyEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/loyalty/customers/{customerId}", HistoryAsync).WithTags("Loyalty")
            .RequireAuthorization(PermissionPolicy.For("customers.view"));
    }

    /// <summary>Points a sale earns: only with a customer, only when fully paid now (nothing on account), whole points.</summary>
    public static async Task<long> PointsForAsync(QueryFactory q, System.Data.Common.DbTransaction tx, JsonObject sale, long totalH, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(TenantSeeder.S(sale, "customerId")) || totalH <= 0) return 0;
        if (sale["payments"] is JsonArray pays && pays.OfType<JsonObject>().Any(p => (string?)p["method"] == "credit")) return 0;
        var row = (await q.Query("core.tenant_store").Where("slice_name", "loyalty").Select("data_json").GetAsync(tx, cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row?["data_json"] is not string json || JsonNode.Parse(json) is not JsonObject cfg) return 0;
        if (cfg["enabled"] is not JsonValue en || !en.TryGetValue<bool>(out var on) || !on) return 0;
        var rate = cfg["pointsPerSar"] is JsonValue r && r.TryGetValue<double>(out var v) && v > 0 && v <= 100 ? v : 0;
        return (long)Math.Floor(totalH / 100.0 * rate);
    }

    private sealed record Row(string Kind, long Points, long InvoiceNo, string Document, DateTime? At);
    private static DateTime? At(object? v) => v switch { DateTime d => DateTime.SpecifyKind(d, DateTimeKind.Utc), DateTimeOffset o => o.UtcDateTime, _ => null };

    private static async Task<IResult> HistoryAsync(string customerId, IDb db, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var q = db.Query(conn);
        var sales = (await q.Query("sales.sale").Where("customer_id", customerId)
                .Select("sale_id", "invoice_no", "status", "total_h", "sold_at_utc", "voided_at_utc", "document_json").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToList();
        var ids = sales.Select(s => s["sale_id"]).ToArray();
        var notes = ids.Length == 0 ? [] : (await q.Query("sales.credit_note").WhereIn("sale_id", ids)
                .Select("sale_id", "note_no", "total_h", "issued_at_utc").GetAsync(cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().ToList();
        var rows = new List<Row>();
        long balance = 0;
        foreach (var s in sales)
        {
            var doc = s["document_json"] is string j ? JsonNode.Parse(j) as JsonObject : null;
            var earned = doc?["loyaltyPoints"] is JsonValue p && p.TryGetValue<long>(out var pts) ? pts : 0;
            if (earned <= 0) continue;
            var inv = Convert.ToInt64(s["invoice_no"], CultureInfo.InvariantCulture);
            rows.Add(new Row("earned", earned, inv, inv.ToString(CultureInfo.InvariantCulture), At(s["sold_at_utc"])));
            balance += earned;
            /* Returns take back their share of the sale, never more than was earned on it. */
            var total = Convert.ToInt64(s["total_h"], CultureInfo.InvariantCulture);
            long back = 0;
            foreach (var n in notes.Where(n => Equals(Convert.ToString(n["sale_id"], CultureInfo.InvariantCulture), Convert.ToString(s["sale_id"], CultureInfo.InvariantCulture)))
                         .OrderBy(n => n["issued_at_utc"]))
            {
                var share = total > 0 ? (long)Math.Round(earned * (double)Convert.ToInt64(n["total_h"], CultureInfo.InvariantCulture) / total) : 0;
                share = Math.Min(share, earned - back);
                if (share <= 0) continue;
                back += share;
                rows.Add(new Row("returned", -share, inv, Convert.ToString(n["note_no"], CultureInfo.InvariantCulture) ?? "", At(n["issued_at_utc"])));
            }
            /* A cancellation takes back whatever is left (all of it when nothing was returned first). */
            if ((string?)s["status"] == "voided" && earned - back > 0)
            {
                rows.Add(new Row("cancelled", -(earned - back), inv, inv.ToString(CultureInfo.InvariantCulture), At(s["voided_at_utc"] ?? s["sold_at_utc"])));
                back = earned;
            }
            balance -= back;
        }
        return Results.Ok(new { customerId, balance, history = rows.OrderByDescending(r => r.At).ToList() });
    }
}
