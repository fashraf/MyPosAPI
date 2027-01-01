using System.Globalization;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using PosApi.Data.Seeding;
using PosApi.Features.Catalog;
using SqlKata.Execution;

namespace PosApi.Features.Sales;

/// <summary>
/// Returns. The till works out the lines and amounts (same rules as the sale); the server checks nothing is returned
/// twice, assigns the credit note number (500001+), ties a cash refund to the open day, puts stock back and marks the
/// invoice returned or partly returned, all in one transaction.
/// </summary>
public static class CreditNoteEndpoints
{
    public sealed record ReturnBody(JsonObject Note, string? IdempotencyKey);

    public static void MapCreditNoteEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sales").WithTags("Returns").RequireRateLimiting("standard");
        g.MapPost("/{saleId:long}/returns", IssueAsync).RequireAuthorization(PermissionPolicy.For("sales.refund"));
        g.MapGet("/credit-notes", ListAsync).RequireAuthorization(PermissionPolicy.For("sales.view"));
    }

    private static async Task<IResult> ListAsync(IDb db, DateOnly? from, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var since = (from ?? DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-90))).ToDateTime(TimeOnly.MinValue);
        var rows = await db.Query(conn).Query("sales.credit_note").Where("issued_at_utc", ">=", since)
            .OrderByDesc("note_no").Limit(5000).GetAsync(cancellationToken: ct);
        return Results.Ok(rows.Cast<IDictionary<string, object?>>().Select(Doc));
    }

    /// <summary>A note's refunds by method: its "refunds" list, or the whole total by its one method.</summary>
    private static List<(string Method, long Amount)> Parts(JsonObject? note, string method, long total)
    {
        var list = (note?["refunds"] as JsonArray)?.OfType<JsonObject>()
            .Select(r => (TenantSeeder.S(r, "method") ?? "cash", L(r, "amountH"))).Where(r => r.Item2 > 0).ToList();
        return list is { Count: > 0 } ? list : [(method, total)];
    }

    private static async Task<IResult> IssueAsync(long saleId, ReturnBody body, IDb db, INumberSeries numbers, ICurrentUser user,
        PosApi.Features.Zatca.ZatcaService zatca, CancellationToken ct)
    {
        long? zatcaDocId = null;
        var note = body?.Note;
        if (body is null || note is null)
            return Error(422, "nothing_to_return", "Choose at least one item to return.", "اختر صنفًا واحدًا على الأقل للإرجاع.");
        var refund = TenantSeeder.S(note, "refundMethod") ?? "cash";
        var reason = TenantSeeder.S(note, "reason") ?? "other";
        if (note["lines"] is not JsonArray lines || lines.Count == 0)
            return Error(422, "nothing_to_return", "Choose at least one item to return.", "اختر صنفًا واحدًا على الأقل للإرجاع.");
        try
        {
            var result = await db.InTransactionAsync(async (conn, tx) =>
            {
                var q = db.Query(conn);
                if (!string.IsNullOrWhiteSpace(body.IdempotencyKey))
                {
                    var replay = (await q.Query("sales.credit_note").Where("idempotency_key", body.IdempotencyKey).GetAsync(tx))
                        .Cast<IDictionary<string, object?>>().FirstOrDefault();
                    if (replay is not null) return Doc(replay);
                }
                var saleRow = (await q.Query("sales.sale").Where("sale_id", saleId).GetAsync(tx)).Cast<IDictionary<string, object?>>().FirstOrDefault()
                    ?? throw new Rule(404, "not_found", "That sale was not found.", "لم يتم العثور على الفاتورة.");
                if ((string)saleRow["status"]! == "voided")
                    throw new Rule(409, "sale_voided", "A cancelled sale has nothing left to return.", "لا يوجد ما يُرجع من فاتورة ملغاة.");
                var sale = CatalogEndpoints.Parse(saleRow["document_json"]) ?? new JsonObject();
                var branchId = Convert.ToInt64(saleRow["branch_id"]);

                /* What is left to return, per sale line, after every earlier credit note. */
                var sold = (sale["lines"] as JsonArray ?? new JsonArray()).OfType<JsonObject>()
                    .ToDictionary(l => TenantSeeder.S(l, "id") ?? "", l => l);
                var already = new Dictionary<string, decimal>();
                foreach (var prev in (await q.Query("sales.credit_note").Where("sale_id", saleId).Select("document_json").GetAsync(tx)).Cast<IDictionary<string, object?>>())
                    foreach (var pl in (CatalogEndpoints.Parse(prev["document_json"])?["lines"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                    {
                        var k = TenantSeeder.S(pl, "saleLineId") ?? "";
                        already[k] = already.GetValueOrDefault(k) + Dec(pl, "quantity");
                    }
                foreach (var line in lines.OfType<JsonObject>())
                {
                    var key = TenantSeeder.S(line, "saleLineId") ?? "";
                    if (!sold.TryGetValue(key, out var s))
                        throw new Rule(422, "unknown_line", "That line is not part of this invoice.", "هذا السطر ليس من هذه الفاتورة.");
                    if (Dec(line, "quantity") <= 0 || Dec(line, "quantity") + already.GetValueOrDefault(key) > Dec(s, "quantity"))
                        throw new Rule(422, "over_return", "You cannot return more than was sold and not already returned.", "لا يمكن إرجاع أكثر مما بيع ولم يُرجع.");
                }

                /* NQA-04: what is returned is checked here, never taken on trust from the till: something to refund, no more
                   than is left on the invoice, and each method gets back at most what was paid with it (5 card + 20 cash
                   paid: at most 5 to card and 20 in cash), after every earlier note. */
                var noteTotal = L(note, "totalH");
                if (noteTotal <= 0)
                    throw new Rule(422, "nothing_to_refund", "There is nothing to refund: choose at least one item to return.", "لا يوجد ما يُسترد: اختر صنفًا واحدًا على الأقل.");
                var paidBy = new Dictionary<string, long>();
                foreach (var p in (sale["payments"] as JsonArray ?? new JsonArray()).OfType<JsonObject>())
                {
                    var m = TenantSeeder.S(p, "method") ?? "cash";
                    paidBy[m] = paidBy.GetValueOrDefault(m) + L(p, "amountH");
                }
                var saleTotal = L(sale, "totalH");
                long refundedBefore = 0;
                foreach (var prev in (await q.Query("sales.credit_note").Where("sale_id", saleId).Select("document_json", "refund_method", "total_h").GetAsync(tx)).Cast<IDictionary<string, object?>>())
                {
                    refundedBefore += Convert.ToInt64(prev["total_h"]);
                    foreach (var (m, a) in Parts(CatalogEndpoints.Parse(prev["document_json"]), (string?)prev["refund_method"] ?? "cash", Convert.ToInt64(prev["total_h"])))
                        paidBy[m] = Math.Max(0, paidBy.GetValueOrDefault(m) - a);
                }
                if (saleTotal > 0 && refundedBefore + noteTotal > saleTotal)
                    throw new Rule(422, "over_refund", "This would refund more than is left on the invoice.", "هذا يسترد أكثر من المتبقي في الفاتورة.");
                var parts = Parts(note, refund, noteTotal);
                if (parts.Sum(x => x.Amount) != noteTotal)
                    throw new Rule(422, "refund_mismatch", "The refund parts do not add up to the amount returned.", "أجزاء الاسترداد لا تساوي المبلغ المرتجع.");
                foreach (var (m, a) in parts)
                    if (a > paidBy.GetValueOrDefault(m))
                        throw new Rule(422, "refund_over_method",
                            $"Only {(paidBy.GetValueOrDefault(m) / 100m).ToString("0.00", CultureInfo.InvariantCulture)} was paid by {m} and not yet refunded.",
                            $"المدفوع بطريقة {m} ولم يُسترد بعد {(paidBy.GetValueOrDefault(m) / 100m).ToString("0.00", CultureInfo.InvariantCulture)} فقط.");
                var cashBack = parts.Where(x => x.Method == "cash").Sum(x => x.Amount);
                refund = parts.OrderByDescending(x => x.Amount).First().Method;

                /* A cash refund comes out of today's drawer, so the restaurant must be open. */
                object? open = await q.Query("sales.restaurant_session").Where("branch_id", branchId).Where("status", "open").Select("session_id").FirstOrDefaultAsync(tx);
                long? sessionId = open is null ? null : Convert.ToInt64(((IDictionary<string, object?>)open)["session_id"]);
                if (cashBack > 0 && sessionId is null)
                    throw new Rule(409, "restaurant_closed", "Open the restaurant to give a cash refund.", "افتح المطعم لإرجاع مبلغ نقدي.");

                var noteNo = await numbers.NextAsync(conn, tx, "credit_note");
                var now = DateTime.UtcNow;
                var iso = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                var doc = (JsonObject)note.DeepClone();
                doc["id"] = noteNo.ToString(CultureInfo.InvariantCulture); doc["noteNumber"] = noteNo.ToString(CultureInfo.InvariantCulture);
                doc["saleId"] = saleId.ToString(CultureInfo.InvariantCulture); doc["saleInvoiceNumber"] = saleId.ToString(CultureInfo.InvariantCulture);
                doc["sessionId"] = sessionId?.ToString(CultureInfo.InvariantCulture); doc["issuedAt"] = iso; doc["createdAt"] = iso; doc["updatedAt"] = iso;
                doc["issuedBy"] = TenantSeeder.S(note, "issuedBy") ?? user.Username;

                /* ZATCA: a business that charges VAT signs the credit note with the branch's device (or prints phase 1). */
                if (sale["zatca"] is JsonObject)
                {
                    var stamp = await zatca.StampAsync(q, tx, branchId, "credit_note", noteNo, saleId, sale, doc,
                        Convert.ToInt64(saleRow["invoice_no"]).ToString(CultureInfo.InvariantCulture), now, L(note, "totalH"), L(note, "taxH"), ct);
                    doc["zatca"] = PosApi.Features.Zatca.ZatcaService.StampJson(stamp);
                    zatcaDocId = stamp.DocId;
                }

                await q.Query("sales.credit_note").InsertAsync(new Dictionary<string, object?>
                {
                    ["note_no"] = noteNo, ["sale_id"] = saleId, ["session_id"] = sessionId, ["branch_id"] = branchId, ["refund_method"] = refund, ["cash_refund_h"] = cashBack,
                    ["subtotal_h"] = L(note, "subtotalH"), ["tax_h"] = L(note, "taxH"), ["total_h"] = L(note, "totalH"), ["reason"] = reason,
                    ["issued_by"] = TenantSeeder.S(doc, "issuedBy"), ["idempotency_key"] = body.IdempotencyKey,
                    ["document_json"] = doc.ToJsonString(), ["issued_at_utc"] = now,
                }, tx);

                /* Returned goods go back on the shelf (items that track stock) — except what cannot be sold again.
                   OPS-P0-02: a damaged item was refunded but never became saleable: it comes back in and is written off
                   in the same step (both movements kept, so the history shows it), never silently added to stock. The
                   till may also say per line ("disposition": restock | write_off). */
                foreach (var line in lines.OfType<JsonObject>())
                {
                    var s = sold[TenantSeeder.S(line, "saleLineId")!];
                    if (!long.TryParse(TenantSeeder.S(s, "itemId"), out var itemId)) continue;
                    var qty = Dec(line, "quantity");
                    var disposition = TenantSeeder.S(line, "disposition") ?? (reason == "damaged" ? "write_off" : "restock");
                    await PosApi.Features.Catalog.StockLedger.MoveAsync(q, tx, itemId, qty, "return", $"CN-{noteNo}", null, null, now);
                    if (disposition == "write_off")
                        await PosApi.Features.Catalog.StockLedger.MoveAsync(q, tx, itemId, -qty, "write_off", $"CN-{noteNo}", "Returned damaged — not resaleable", null, now);
                }

                foreach (var line in lines.OfType<JsonObject>())
                {
                    var k = TenantSeeder.S(line, "saleLineId")!;
                    already[k] = already.GetValueOrDefault(k) + Dec(line, "quantity");
                }
                var fully = sold.All(kv => already.GetValueOrDefault(kv.Key) >= Dec(kv.Value, "quantity"));
                var status = fully ? "returned" : "partially_returned";
                sale["status"] = status; sale["updatedAt"] = iso;
                await q.Query("sales.sale").Where("sale_id", saleId).UpdateAsync(new Dictionary<string, object?>
                    { ["status"] = status, ["document_json"] = sale.ToJsonString(), ["updated_at_utc"] = now }, tx);
                return doc;
            }, ct);
            zatca.SendSoon(zatcaDocId, user.Username);
            return Results.Ok(result);
        }
        catch (Rule r)
        {
            return Error(r.Status, r.Code, r.Message, r.MessageAr);
        }
    }

    internal static JsonObject Doc(IDictionary<string, object?> r) => CatalogEndpoints.Parse(r["document_json"]) ?? new JsonObject();

    private static decimal Dec(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<decimal>(out var d) ? d : 0m;
    private static long L(JsonObject o, string k) => o[k] is JsonValue v && v.TryGetValue<long>(out var d) ? d : o[k] is JsonValue v2 && v2.TryGetValue<double>(out var f) ? (long)Math.Round(f) : 0L;

    private static IResult Error(int status, string code, string en, string ar) => Results.Json(ApiError.Create(code, en, ar), statusCode: status);

    private sealed class Rule(int status, string code, string message, string messageAr) : Exception(message)
    {
        public int Status { get; } = status;
        public string Code { get; } = code;
        public string MessageAr { get; } = messageAr;
    }
}
