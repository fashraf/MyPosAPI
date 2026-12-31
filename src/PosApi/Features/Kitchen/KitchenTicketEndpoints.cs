using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using PosApi.Data.Seeding;
using PosApi.Features.Catalog;
using SqlKata.Execution;

namespace PosApi.Features.Kitchen;

/// <summary>
/// Kitchen tickets, shared by every device. The kitchen screen's logic (statuses, item progress, routing) stays in the
/// front end; the server keeps the latest version of each ticket, keyed by its order's invoice number.
/// </summary>
public static class KitchenTicketEndpoints
{
    private static readonly object Denied = ApiError.Create("forbidden", "You do not have permission for kitchen orders.", "ليست لديك صلاحية لطلبات المطبخ.");

    public static void MapKitchenTicketEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/kitchen/tickets").WithTags("Kitchen").RequireAuthorization().RequireRateLimiting("standard");

        /* Recent tickets (default: the last 2 days), newest first. */
        g.MapGet("", async (IDb db, int? hours, ICurrentUser user, CancellationToken ct) =>
        {
            /* RBAC-01: the kitchen screen or the till (which shows order status) — nobody else. */
            if (!user.Can("kitchen.view") && !user.Can("pos.view")) return Results.Json(Denied, statusCode: 403);
            await using var conn = await db.OpenAsync(ct);
            var since = DateTime.UtcNow.AddHours(-Math.Clamp(hours ?? 48, 1, 24 * 31));
            var rows = await db.Query(conn).Query("sales.kitchen_ticket").Where("updated_at_utc", ">=", since)
                .OrderByDesc("created_at_utc").Limit(1000).GetAsync(cancellationToken: ct);
            return Results.Ok(rows.Select(r => Doc((IDictionary<string, object?>)r)));
        });

        /* Create or update one ticket with the whole ticket the device holds. */
        g.MapPut("/{invoiceNo:long}", async (long invoiceNo, JsonObject body, IDb db, INumberSeries numbers, HttpContext http, ICurrentUser user, CancellationToken ct) =>
        {
            /* RBAC-01: the till sends a new order to the kitchen; the kitchen moves it along. Anyone else is refused. */
            if (!user.Can("kitchen.update") && !user.Can("pos.create_sale")) return Results.Json(Denied, statusCode: 403);
            var status = TenantSeeder.S(body, "status") ?? "open";
            var justCompleted = false;
            if (status.Length > 20)
                return Results.Json(ApiError.Create("bad_status", "Unknown ticket status.", "حالة طلب المطبخ غير معروفة."), statusCode: 422);
            var now = DateTime.UtcNow;
            body["id"] = invoiceNo.ToString();
            body["orderNumber"] = invoiceNo.ToString();
            var outcome = await db.InTransactionAsync(async (conn, tx) =>
            {
                var q = db.Query(conn);
                if (!await q.Query("sales.sale").Where("invoice_no", invoiceNo).ExistsAsync(tx)) return 404;
                var row = new Dictionary<string, object?> { ["status"] = status, ["document_json"] = body.ToJsonString(), ["updated_at_utc"] = now };
                var before = (await q.Query("sales.kitchen_ticket").Where("invoice_no", invoiceNo).Select("status").GetAsync(tx)).Cast<IDictionary<string, object?>>().FirstOrDefault()?["status"] as string;
                justCompleted = status == "completed" && before != "completed";
                if (await q.Query("sales.kitchen_ticket").Where("invoice_no", invoiceNo).ExistsAsync(tx))
                    await q.Query("sales.kitchen_ticket").Where("invoice_no", invoiceNo).UpdateAsync(row, tx);
                else
                {
                    /* Menu deletion takes the same lock before it checks for open orders, so a new order and a deletion
                       never pass each other. */
                    await numbers.NextAsync(conn, tx, "menu_guard");
                    row["invoice_no"] = invoiceNo; row["created_at_utc"] = now;
                    await q.Query("sales.kitchen_ticket").InsertAsync(row, tx);
                }
                return 200;
            }, ct);
            if (outcome == 200 && justCompleted)
            {
                /* Handed over / delivered: tell the people who asked for it. */
                await using var c2 = await db.OpenAsync(ct);
                object? sale = await db.Query(c2).Query("sales.sale").Where("invoice_no", invoiceNo).FirstOrDefaultAsync(cancellationToken: ct);
                if (sale is not null)
                {
                    var saleDoc = PosApi.Features.Sales.SalesEndpoints.SaleDoc(PosApi.Features.Sales.RestaurantSessionEndpoints.Row(sale));
                    PosApi.Features.Notifications.Notifier.InBackground(http.RequestServices, n => n.OrderAlertAsync("delivered", saleDoc, null, CancellationToken.None));
                }
            }
            return outcome == 404
                ? Results.Json(ApiError.Create("not_found", "There is no order with that number.", "لا يوجد طلب بهذا الرقم."), statusCode: 404)
                : Results.Ok(body);
        });
    }

    private static JsonObject Doc(IDictionary<string, object?> r)
    {
        var doc = CatalogEndpoints.Parse(r["document_json"]) ?? new JsonObject();
        var no = Convert.ToInt64(r["invoice_no"]).ToString();
        doc["id"] = no; doc["orderNumber"] = no; doc["status"] = (string)r["status"]!;
        return doc;
    }
}
