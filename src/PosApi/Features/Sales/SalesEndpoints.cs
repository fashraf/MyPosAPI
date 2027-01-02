using System.Globalization;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using PosApi.Features.Zatca;
using ZatcaStamp = PosApi.Features.Zatca.ZStamp;
using PosApi.Data.Seeding;
using PosApi.Features.Catalog;
using SqlKata.Execution;

namespace PosApi.Features.Sales;

/// <summary>
/// Sales on the engine-neutral layer.
///
/// POST /api/sales takes the sale the till built (lines with their options and combo parts, payments, totals) and
/// commits it in ONE transaction: the restaurant must be open for the branch; the invoice number (100001, 100002 …)
/// comes from the number series; the order number restarts at 1 for each business day; the ZATCA stamp chains to the
/// previous invoice of the branch's EGS unit; stock is reduced for items that track it. Any failure rolls back all of it.
/// A retry with the same idempotency key returns the original sale instead of a second one.
/// </summary>
public static class SalesEndpoints
{
    public static void MapSalesEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/sales").WithTags("Sales").RequireAuthorization();

        g.MapPost("", CommitAsync).RequireAuthorization(PermissionPolicy.For("pos.create_sale"));
        g.MapGet("", ListAsync).RequireAuthorization(PermissionPolicy.For("sales.view"));
        g.MapGet("/{saleId:long}", GetAsync).RequireAuthorization(PermissionPolicy.For("sales.view"));
        g.MapPost("/{saleId:long}/void", VoidAsync).RequireAuthorization(PermissionPolicy.For("sales.void"));
    }

    public sealed record CommitRequest(JsonObject Sale, string? IdempotencyKey, List<StockMove>? StockMovements);
    public sealed record StockMove(string ItemId, decimal Quantity);
    /// <param name="Restock">OPS-P0-02: false = the goods were made, used or not brought back; the void movement is followed by a
    /// write-off so the shelf count stays down. Null keeps the previous behaviour (restock) for older clients.</param>
    public sealed record VoidRequest(string Reason, string? Code, string? VoidedBy, string? ReplacedByInvoice = null, bool? Restock = null);

    private static async Task<IResult> CommitAsync(CommitRequest body, IDb db, INumberSeries numbers, ICurrentUser user, PosApi.Features.OrderLight.OrderFeed feed, HttpContext http, ZatcaService zatca, LivePermissions live, SigningKeyProvider signing, CancellationToken ct)
    {
        var sale = body.Sale;
        long? zatcaDocId = null;
        var key = body.IdempotencyKey ?? TenantSeeder.S(sale, "idempotencyKey");
        var branchId = TenantSeeder.S(sale, "branchId");
        var lines = TenantSeeder.Arr(sale, "lines").OfType<JsonObject>().ToList();
        var payments = TenantSeeder.Arr(sale, "payments").OfType<JsonObject>().ToList();
        long L(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (long)Math.Round(d) : 0;
        decimal D(JsonNode? n, string k) => n?[k] is JsonValue v && v.TryGetValue<double>(out var d) ? (decimal)d : 0m;

        /* ---- checks that need no database */
        if (string.IsNullOrWhiteSpace(branchId)) return Error(422, "branch_required", "The sale has no branch.", "لا يوجد فرع للفاتورة.");
        if (!user.CanSeeBranch(branchId)) return Error(403, "branch_forbidden", "You do not have access to this branch.", "ليست لديك صلاحية على هذا الفرع.");
        if (lines.Count == 0) return Error(422, "empty_cart", "Add at least one item before taking payment.", "أضف صنفًا واحدًا على الأقل قبل الدفع.");
        if (lines.Any(l => D(l, "quantity") <= 0)) return Error(422, "bad_quantity", "Every line needs a quantity above zero.", "يجب أن تكون كمية كل سطر أكبر من صفر.");
        var subtotal = L(sale, "subtotalH"); var tax = L(sale, "taxH"); var total = L(sale, "totalH"); var discount = L(sale, "discountH");
        if (total < 0 || tax < 0 || discount < 0) return Error(422, "bad_totals", "The totals are not valid.", "الإجماليات غير صحيحة.");
        if (Math.Abs(subtotal + tax - total) > 1) return Error(422, "bad_totals", "Subtotal plus VAT does not equal the total.", "المجموع مع الضريبة لا يساوي الإجمالي.");
        var paid = payments.Sum(p => L(p, "amountH"));
        if (paid < total) return Error(422, "insufficient_payment", "The amount paid is less than the total due.", "المبلغ المدفوع أقل من الإجمالي المستحق.");
        if (payments.Any(p => TenantSeeder.S(p, "method") == "credit") && TenantSeeder.S(sale, "customerId") is null)
            return Error(422, "customer_required", "A credit sale needs a customer on the invoice.", "البيع الآجل يحتاج إلى عميل على الفاتورة.");
        /* Credit sales are a plan feature (Management); checked here because it depends on the payment in the body. */
        if (payments.Any(p => TenantSeeder.S(p, "method") == "credit") && PosApi.Tenancy.TenantContext.Current is { } tn
            && !(await PosApi.Features.Billing.Subscriptions.ForAsync(http.RequestServices.GetRequiredService<PosApi.Tenancy.ControlStore>(), tn.Id, ct)).Has("credit_sales"))
            return Results.Json(new { code = "plan_required", feature = "credit_sales", message = "Credit sales are not in your plan. Upgrade to use them.", messageEn = "Credit sales are not in your plan. Upgrade to use them.", messageAr = "البيع الآجل غير متاح في خطتك. قم بالترقية لاستخدامه." }, statusCode: 402);

        /* DIS-01 / POS-01: discounts, approvals and price overrides are decided here, before anything is written.
           A replayed sale (same idempotency key) was checked when it was first committed. */
        if (string.IsNullOrWhiteSpace(key) || !await AlreadyCommittedAsync(db, key, ct))
            if (await SaleGuards.CheckAsync(sale, lines, db, user, live, signing, http, ct) is { } refused) return refused;

        var created = false;
        try
        {
            var doc = await db.InTransactionAsync(async (conn, tx) =>
            {
                var q = db.Query(conn);
                created = false;

                /* Same attempt sent twice (a retry after a timeout): return the original. */
                if (!string.IsNullOrWhiteSpace(key))
                {
                    object? replay = await q.Query("sales.sale").Where("idempotency_key", key).FirstOrDefaultAsync(tx);
                    if (replay is not null) return SaleDoc(RestaurantSessionEndpoints.Row(replay));
                }

                /* No business day, no order. */
                var session = await RestaurantSessionEndpoints.OpenSession(q, branchId, null, tx)
                    ?? throw new RuleException(409, "restaurant_closed", "The restaurant is closed. Open it before taking orders.", "المطعم مغلق. افتحه قبل استقبال الطلبات.");
                var sessionId = Convert.ToInt64(session["session_id"]);
                var branchKey = Convert.ToInt64(session["branch_id"]);

                var invoiceNo = await numbers.NextAsync(conn, tx, "invoice");
                var orderNo = Convert.ToInt32(session["last_order_no"]) + 1;
                await q.Query("sales.restaurant_session").Where("session_id", sessionId)
                    .UpdateAsync(new Dictionary<string, object?> { ["last_order_no"] = orderNo, ["updated_at_utc"] = DateTime.UtcNow }, tx);

                var now = DateTime.UtcNow;
                var issuedAt = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
                var invoiceNumber = invoiceNo.ToString(CultureInfo.InvariantCulture);
                /* Stock: the till sends what each line takes (a combo takes its parts); items that do not track stock are skipped.
                   NQA-01: taken before the invoice is signed, and refused when the branch does not allow negative stock (the
                   till's count is never trusted; two tills selling the last unit: one wins). A sale taken offline already
                   happened, so it is recorded whatever the stock says. */
                var allowNegative = await q.Query("core.branch_settings").Where("branch_id", branchKey).Select("allow_negative_stock")
                    .FirstOrDefaultAsync<bool?>(tx) ?? false;
                var refuse = !allowNegative && sale["offlineAt"] is null;
                var moves = body.StockMovements is { Count: > 0 }
                    ? body.StockMovements
                    : lines.Select(l => new StockMove(TenantSeeder.S(l, "itemId") ?? "", D(l, "quantity"))).ToList();
                foreach (var m in moves.GroupBy(m => m.ItemId).Select(g => new StockMove(g.Key, g.Sum(x => x.Quantity))))
                {
                    if (!long.TryParse(m.ItemId, out var stockItem) || m.Quantity <= 0) continue;
                    var moved = await StockLedger.MoveAsync(q, tx, stockItem, -m.Quantity, "sale", $"INV-{invoiceNo}", null, user.Username, now, refuseNegative: refuse);
                    if (moved.Refused)
                    {
                        var name = (await q.Query("core.catalog_item").Where("item_id", stockItem).Select("name_en", "name_ar").GetAsync(tx))
                            .Cast<IDictionary<string, object?>>().FirstOrDefault();
                        throw new RuleException(422, "insufficient_stock",
                            $"Not enough stock for {name?["name_en"]}: {moved.Before.ToString("0.###", CultureInfo.InvariantCulture)} left, {m.Quantity.ToString("0.###", CultureInfo.InvariantCulture)} in this sale.",
                            $"المخزون غير كافٍ لـ {name?["name_ar"]}: المتبقي {moved.Before.ToString("0.###", CultureInfo.InvariantCulture)} والمطلوب {m.Quantity.ToString("0.###", CultureInfo.InvariantCulture)}.");
                    }
                }

                /* ZATCA: signed by the branch's device when it is connected (phase 2), otherwise the phase 1 QR — and only
                   when the business charges VAT (WEB-06: a till that sends its tax snapshot without a stamp is not registered). */
                /* A branch connected to ZATCA is VAT-registered: it signs every sale that charges VAT, whatever the till's toggle. */
                var taxOn = sale["tax"] is not JsonObject taxSnap || taxSnap["enabled"] is not JsonValue en || !en.TryGetValue<bool>(out var enabled) || enabled;
                var stampIt = sale["zatca"] is JsonObject || sale["tax"] is null
                    || (taxOn && await q.Query("core.zatca_unit").Where("branch_id", branchKey).Where("step", "live").ExistsAsync(tx));
                ZatcaStamp? stamp = stampIt
                    ? await zatca.StampAsync(q, tx, branchKey, "invoice", invoiceNo, invoiceNo, sale, null, null, now, total, tax, ct)
                    : null;
                zatcaDocId = stamp?.DocId;

                /* The document the till keeps, with the server's numbers and stamp. */
                /* The sale's key is its invoice number: unique, numeric, 1, 2, 3 … */
                var saleId = invoiceNo;
                var document = (JsonObject)sale.DeepClone();
                document["id"] = saleId.ToString(CultureInfo.InvariantCulture); document["invoiceNumber"] = invoiceNumber; document["orderNo"] = orderNo;
                document["sessionId"] = sessionId.ToString(CultureInfo.InvariantCulture); document["status"] = "completed"; document["soldAt"] = issuedAt;
                document["createdAt"] = issuedAt; document["updatedAt"] = issuedAt;
                /* Taken offline: the device's "pending" marker ends here (the server now has it); when it was really
                   taken stays as offlineAt. */
                document.Remove("pendingSync");
                if (document["offlineAt"] is not null) document["syncedAt"] = issuedAt;
                /* Where the order was taken: what the device says (web or app, which device, which versions), plus
                   what the server saw itself. */
                var source = document["source"] as JsonObject ?? new JsonObject();
                source["ip"] = http.Connection.RemoteIpAddress?.ToString();
                source["userAgent"] ??= http.Request.Headers.UserAgent.ToString() is { Length: > 0 } ua ? (ua.Length > 300 ? ua[..300] : ua) : null;
                source["deviceId"] ??= http.Request.Headers["X-Device-Id"].ToString() is { Length: > 0 } did ? did : null;
                source["channel"] ??= (http.Request.Headers.UserAgent.ToString().Contains("NazadPOSApp", StringComparison.Ordinal) ? "app" : "web");
                document["source"] = source;
                /* "Sold by" is whoever is signed in, from the server's own user record, never what the device sends. */
                if (long.TryParse(user.UserId, NumberStyles.Integer, CultureInfo.InvariantCulture, out var sellerId))
                {
                    var sellerRow = (await q.Query("core.app_user").Where("user_id", sellerId).Select("name_en", "name_ar").GetAsync(tx))
                        .Cast<IDictionary<string, object?>>().FirstOrDefault();
                    if (sellerRow is not null)
                    {
                        document["cashierName"] = (string?)sellerRow["name_en"] ?? user.Username;
                        document["cashierNameAr"] = (string?)sellerRow["name_ar"];
                        document["soldByUserId"] = sellerId.ToString(CultureInfo.InvariantCulture);
                        sale["cashierName"] = document["cashierName"]!.DeepClone();
                    }
                }
                if (stamp is null) document.Remove("zatca");
                else document["zatca"] = ZatcaService.StampJson(stamp);
                /* K-04: loyalty points are worked out here, once, with the sale (a replay is the same sale: never twice). */
                var points = await LoyaltyEndpoints.PointsForAsync(q, tx, sale, total, ct);
                if (points > 0) document["loyaltyPoints"] = points; else document.Remove("loyaltyPoints");

                await q.Query("sales.sale").InsertAsync(new Dictionary<string, object?>
                {
                    ["sale_id"] = saleId, ["invoice_no"] = invoiceNo, ["order_no"] = orderNo, ["session_id"] = sessionId,
                    ["branch_id"] = branchKey, ["status"] = "completed", ["order_type"] = TenantSeeder.S(sale, "orderType"),
                    ["customer_id"] = TenantSeeder.S(sale, "customerId"), ["cashier_name"] = TenantSeeder.S(sale, "cashierName") ?? user.Username,
                    ["created_by_id"] = RestaurantSessionEndpoints.UserKey(user.UserId), ["item_count"] = lines.Sum(l => D(l, "quantity")),
                    ["subtotal_h"] = subtotal, ["discount_h"] = discount, ["tax_h"] = tax, ["total_h"] = total,
                    ["tendered_h"] = sale["tenderedH"] is JsonValue ? L(sale, "tenderedH") : null, ["change_h"] = L(sale, "changeH"),
                    ["idempotency_key"] = key, ["zatca_uuid"] = stamp?.Uuid ?? "", ["zatca_icv"] = stamp?.Icv ?? 0, ["zatca_pih"] = stamp?.Pih ?? "",
                    ["zatca_hash"] = stamp?.Hash ?? "", ["zatca_qr"] = stamp?.Qr ?? "", ["sold_at_utc"] = now, ["document_json"] = document.ToJsonString(),
                    ["updated_at_utc"] = now,
                }, tx);

                var lineNo = 0;
                foreach (var l in lines)
                {
                    var qty = D(l, "quantity"); var unit = L(l, "unitPriceH"); var lineDiscount = L(l, "discountH");
                    var options = string.Join(", ",
                        TenantSeeder.Arr(l, "modifiers").Select(m => TenantSeeder.S(m, "nameEn")).Concat(
                        TenantSeeder.Arr(l, "components").Select(c => TenantSeeder.S(c, "nameEn"))).Where(x => x is not null));
                    await q.Query("sales.sale_line").InsertAsync(new Dictionary<string, object?>
                    {
                        ["sale_id"] = saleId, ["line_no"] = ++lineNo, ["item_id"] = ItemKey(TenantSeeder.S(l, "itemId")),
                        ["name_ar"] = TenantSeeder.S(l, "nameAr") ?? "", ["name_en"] = TenantSeeder.S(l, "nameEn") ?? "",
                        ["quantity"] = qty, ["unit_price_h"] = unit, ["unit_cost_h"] = L(l, "unitCostH"), ["discount_h"] = lineDiscount,
                        ["line_total_h"] = (long)Math.Round(unit * qty) - lineDiscount,
                        ["options_text"] = options.Length == 0 ? null : options[..Math.Min(options.Length, 1000)],
                        ["details_json"] = l.ToJsonString(),
                    }, tx);
                }

                var paymentNo = 0;
                foreach (var p in payments)
                    await q.Query("sales.sale_payment").InsertAsync(new Dictionary<string, object?>
                    {
                        ["sale_id"] = saleId, ["payment_no"] = ++paymentNo, ["method"] = TenantSeeder.S(p, "method") ?? "cash",
                        ["amount_h"] = L(p, "amountH"), ["reference"] = TenantSeeder.S(p, "reference"),
                    }, tx);

                created = true;
                return document;
            }, ct);
            /* Announced only after the commit succeeded, and never for a replayed retry. */
            if (created)
            {
                feed.Publish(long.Parse(doc["invoiceNumber"]!.ToString()), (int)doc["orderNo"]!, L(doc, "totalH"),
                    TenantSeeder.S(doc, "branchId") ?? "", TenantSeeder.S(doc, "orderType"));
                /* "New order" email/SMS to the people the business chose — after the response, never slowing the till. */
                var alertDoc = doc.DeepClone().AsObject();
                PosApi.Features.Notifications.Notifier.InBackground(http.RequestServices, n => n.OrderAlertAsync("new", alertDoc, null, CancellationToken.None));
                /* Signed: report it to ZATCA now, after the response (the worker retries if this fails). */
                zatca.SendSoon(zatcaDocId, user.Username);
            }
            return Results.Ok(doc);
        }
        catch (RuleException r)
        {
            return Error(r.Status, r.Code, r.Message, r.MessageAr);
        }
    }

    private static async Task<IResult> ListAsync(
        IDb db, ICurrentUser user, string? branchId, string? sessionId, string? search, DateOnly? from, DateOnly? to,
        int page = 1, int pageSize = 25, CancellationToken ct = default)
    {
        var paging = new PageQuery { Page = page <= 0 ? 1 : page, MaxPageSize = 2000, PageSize = Math.Clamp(pageSize, 1, 2000) };
        await using var conn = await db.OpenAsync(ct);
        SqlKata.Query Base()
        {
            var x = db.Query(conn).Query("sales.sale");
            if (long.TryParse(branchId, out var branch)) x.Where("branch_id", branch);
            /* RBAC-01: someone limited to some branches sees only their sales, whatever branch the request names. */
            if (user.BranchIds.Count > 0) x.WhereIn("branch_id", user.BranchIds.Select(b => long.TryParse(b, out var v) ? v : -1).ToArray());
            if (long.TryParse(sessionId, out var session)) x.Where("session_id", session);
            if (from is { } f) x.Where("sold_at_utc", ">=", f.ToDateTime(TimeOnly.MinValue).AddHours(-3));
            if (to is { } t) x.Where("sold_at_utc", "<", t.AddDays(1).ToDateTime(TimeOnly.MinValue).AddHours(-3));
            if (!string.IsNullOrWhiteSpace(search) && long.TryParse(search.Trim(), out var n)) x.Where("invoice_no", n);
            return x;
        }
        var total = await Base().CountAsync<int>(cancellationToken: ct);
        var rows = await Base().OrderByDesc("sold_at_utc").Offset(paging.Offset).Limit(paging.PageSize).GetAsync(cancellationToken: ct);
        return Results.Ok(new PagedResult<JsonObject>
        {
            Items = rows.Select(RestaurantSessionEndpoints.Row).Select(SaleDoc).Select(d => Visible(d, user)).ToList(),
            Page = paging.Page, PageSize = paging.PageSize, TotalCount = total,
        });
    }

    private static async Task<IResult> GetAsync(long saleId, IDb db, ICurrentUser user, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        object? row = await db.Query(conn).Query("sales.sale").Where("sale_id", saleId).FirstOrDefaultAsync(cancellationToken: ct);
        if (row is null) return Error(404, "not_found", "That sale was not found.", "لم يتم العثور على الفاتورة.");
        var r = RestaurantSessionEndpoints.Row(row);
        if (!user.CanSeeBranch(Convert.ToString(r["branch_id"], System.Globalization.CultureInfo.InvariantCulture)))
            return Error(404, "not_found", "That sale was not found.", "لم يتم العثور على الفاتورة.");
        return Results.Ok(Visible(SaleDoc(r), user));
    }

    /// <summary>Grants that need the whole sale (its lines and payments), not only its row in the list.</summary>
    private static readonly string[] DetailGrants = ["sales.view_details", "pos.return_sale", "sales.return", "sales.void", "pos.void_sale", "sales.reprint"];

    /// <summary>RBAC-01 (Sales › View details): without it, a sale is its number, time, branch, cashier, status and totals.</summary>
    internal static JsonObject Visible(JsonObject doc, ICurrentUser user)
    {
        if (DetailGrants.Any(user.Can)) return doc;
        foreach (var k in new[] { "lines", "payments", "customerId", "customerName", "customerPhone", "customer", "tax", "zatca", "notes", "commissionLines" })
            doc.Remove(k);
        doc["detailsHidden"] = true;
        return doc;
    }

    /// <summary>Cancel a sale: it stays on record (an issued invoice is never deleted) and its stock goes back.</summary>
    private static async Task<IResult> VoidAsync(long saleId, VoidRequest body, IDb db, ICurrentUser user, HttpContext http, INumberSeries numbers, ZatcaService zatca, CancellationToken ct)
    {
        long? zatcaDocId = null;
        if (string.IsNullOrWhiteSpace(body.Reason)) return Error(422, "reason_required", "Give a reason for cancelling.", "اذكر سبب الإلغاء.");
        var actor = string.IsNullOrWhiteSpace(body.VoidedBy) ? user.Username : body.VoidedBy!;
        try
        {
            var doc = await db.InTransactionAsync(async (conn, tx) =>
            {
                var q = db.Query(conn);
                object? raw = await q.Query("sales.sale").Where("sale_id", saleId).FirstOrDefaultAsync(tx)
                    ?? throw new RuleException(404, "not_found", "That sale was not found.", "لم يتم العثور على الفاتورة.");
                var row = RestaurantSessionEndpoints.Row(raw);
                if ((string)row["status"]! == "voided") return SaleDoc(row);
                var now = DateTime.UtcNow;
                var document = CatalogEndpoints.Parse(row["document_json"]) ?? new JsonObject();
                document["status"] = "voided"; document["voidReason"] = body.Reason; document["cancelReasonCode"] = body.Code;
                document["voidedBy"] = actor; document["voidedAt"] = now.ToString("yyyy-MM-ddTHH:mm:ss.fffZ");
                /* An edit cancels the old invoice and names the new one, so every device shows "Edited → #n". */
                if (!string.IsNullOrWhiteSpace(body.ReplacedByInvoice)) document["replacedByInvoice"] = body.ReplacedByInvoice;
                object? openDay = await q.Query("sales.restaurant_session").Where("branch_id", Convert.ToInt64(row["branch_id"]))
                    .Where("status", "open").Select("session_id").FirstOrDefaultAsync(tx);
                long? voidSession = openDay is null ? null : Convert.ToInt64(((IDictionary<string, object?>)openDay)["session_id"]);
                if (voidSession is not null) document["voidSessionId"] = voidSession.Value.ToString(CultureInfo.InvariantCulture);
                /* An invoice ZATCA has (or will have) is cancelled with a credit note for its full amount. */
                if (await q.Query("sales.zatca_document").Where("doc_type", "invoice").Where("sale_id", saleId).ExistsAsync(tx))
                {
                    var noteNo = await numbers.NextAsync(conn, tx, "credit_note");
                    var stamp = await zatca.StampAsync(q, tx, Convert.ToInt64(row["branch_id"]), "credit_note", noteNo, saleId, document, null,
                        Convert.ToInt64(row["invoice_no"]).ToString(CultureInfo.InvariantCulture), now, Convert.ToInt64(row["total_h"]), Convert.ToInt64(row["tax_h"]), ct);
                    zatcaDocId = stamp.DocId;
                    if (document["zatca"] is JsonObject z) { z["cancelNoteNo"] = noteNo; z["cancelNoteQr"] = stamp.Qr; }
                }
                if (body.Restock == false) document["voidDisposition"] = "waste";
                await q.Query("sales.sale").Where("sale_id", saleId).UpdateAsync(new Dictionary<string, object?>
                {
                    ["status"] = "voided", ["void_reason"] = body.Reason, ["voided_at_utc"] = now, ["voided_by"] = actor, ["void_session_id"] = voidSession,
                    ["document_json"] = document.ToJsonString(), ["updated_at_utc"] = now,
                }, tx);
                foreach (object line in await q.Query("sales.sale_line").Where("sale_id", saleId).GetAsync(tx))
                {
                    var l = RestaurantSessionEndpoints.Row(line);
                    var itemId = Convert.ToInt64(l["item_id"]);
                    var qty = Convert.ToDecimal(l["quantity"]);
                    await StockLedger.MoveAsync(q, tx, itemId, qty, "void", $"INV-{saleId}", body.Reason, actor, now);
                    if (body.Restock == false)
                        await StockLedger.MoveAsync(q, tx, itemId, -qty, "write_off", $"INV-{saleId}", "Cancelled after it was made or handed over — not resaleable", actor, now);
                }
                return SaleDoc(RestaurantSessionEndpoints.Row(await q.Query("sales.sale").Where("sale_id", saleId).FirstAsync(tx)));
            }, ct);
            /* Cancelled, or edited (cancelled and replaced by a new invoice): tell the people who asked. */
            var voidDoc = doc.DeepClone().AsObject();
            var edited = !string.IsNullOrWhiteSpace(body.ReplacedByInvoice);
            var why = edited ? $"Replaced by invoice {body.ReplacedByInvoice}. Reason: {body.Reason}" : $"Reason: {body.Reason} (by {actor})";
            PosApi.Features.Notifications.Notifier.InBackground(http.RequestServices, n => n.OrderAlertAsync(edited ? "edited" : "cancelled", voidDoc, why, CancellationToken.None));
            zatca.SendSoon(zatcaDocId, user.Username);
            return Results.Ok(doc);
        }
        catch (RuleException r)
        {
            return Error(r.Status, r.Code, r.Message, r.MessageAr);
        }
    }

    internal static JsonObject SaleDoc(IDictionary<string, object?> r)
    {
        var doc = CatalogEndpoints.Parse(r["document_json"]) ?? new JsonObject();
        /* Columns win over the stored document. */
        doc["id"] = Convert.ToInt64(r["sale_id"]).ToString(CultureInfo.InvariantCulture); doc["invoiceNumber"] = Convert.ToInt64(r["invoice_no"]).ToString(CultureInfo.InvariantCulture);
        doc["orderNo"] = Convert.ToInt32(r["order_no"]); doc["sessionId"] = Convert.ToInt64(r["session_id"]).ToString(CultureInfo.InvariantCulture);
        doc["branchId"] = Convert.ToInt64(r["branch_id"]).ToString(CultureInfo.InvariantCulture); doc["status"] = (string)r["status"]!;
        doc["totalH"] = Convert.ToInt64(r["total_h"]); doc["taxH"] = Convert.ToInt64(r["tax_h"]);
        doc["subtotalH"] = Convert.ToInt64(r["subtotal_h"]); doc["discountH"] = Convert.ToInt64(r["discount_h"]);
        return doc;
    }

    /// <summary>Item ids are integers; a line with an id that is not a number cannot be sold.</summary>
    private static long ItemKey(string? value) =>
        long.TryParse(value, out var id) ? id : throw new RuleException(422, "unknown_item", "One of the items is not in the catalog.", "أحد الأصناف غير موجود في القائمة.");

    private static async Task<bool> AlreadyCommittedAsync(IDb db, string key, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        return await db.Query(conn).Query("sales.sale").Where("idempotency_key", key).ExistsAsync(cancellationToken: ct);
    }

    private static IResult Error(int status, string code, string en, string ar) =>
        Results.Json(ApiError.Create(code, en, ar), statusCode: status);

    private sealed class RuleException(int status, string code, string message, string messageAr) : Exception(message)
    {
        public int Status { get; } = status;
        public string Code { get; } = code;
        public string MessageAr { get; } = messageAr;
    }
}
