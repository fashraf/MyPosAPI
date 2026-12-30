using System.Globalization;
using System.Text.Json.Nodes;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using PosApi.Features.Catalog;
using SqlKata.Execution;

namespace PosApi.Features.Orders;

/// <summary>
/// One order's story, oldest first: placed, printed, sent to the kitchen, started, ready, collected, cancelled or
/// edited. Built from the sale, its kitchen ticket and the order events, all in the database.
/// </summary>
public static class OrderTimelineEndpoints
{
    /// <summary>
    /// A print or drawer opening. Everything but Kind is optional, so an older till that sends only Kind and Detail
    /// (the printer name) still works and counts as done.
    /// </summary>
    public sealed record EventBody(
        string Kind, string? Detail,
        bool? Ok = null, int? Ms = null, Dictionary<string, double>? Steps = null,
        string? Error = null, string? ErrorCode = null, string? Via = null, string? Reason = null,
        string? DeviceId = null, string? Source = null);

    private static readonly HashSet<string> Kinds = new(StringComparer.Ordinal)
        { "print_receipt", "print_kitchen", "print_a4", "print_other", "drawer_open" };

    private static string? Cut(string? v, int max) => string.IsNullOrWhiteSpace(v) ? null : v.Length > max ? v[..max] : v;

    /// <summary>The row to store. Step names and values are checked: short names, sane numbers, at most 16 steps.</summary>
    internal static Dictionary<string, object?> Row(long invoiceNo, EventBody body, string actor)
    {
        string? steps = null;
        if (body.Steps is { Count: > 0 })
        {
            var clean = body.Steps
                .Where(kv => kv.Key.Length is > 0 and <= 30 && kv.Key.All(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-'))
                .Take(16)
                .ToDictionary(kv => kv.Key, kv => Math.Clamp(Math.Round(kv.Value), 0, 3_600_000));
            steps = System.Text.Json.JsonSerializer.Serialize(clean);
            if (steps.Length > 1000) steps = null;
        }
        return new Dictionary<string, object?>
        {
            ["invoice_no"] = invoiceNo, ["kind"] = body.Kind,
            ["detail"] = Cut(body.Detail, 200),
            ["actor"] = actor, ["at_utc"] = DateTime.UtcNow,
            ["ok"] = body.Ok ?? true,
            ["total_ms"] = body.Ms is null ? null : Math.Clamp(body.Ms.Value, 0, 3_600_000),
            ["steps_json"] = steps,
            ["error"] = body.Ok == false ? Cut(body.Error, 300) : null,
            ["error_code"] = body.Ok == false ? Cut(body.ErrorCode, 30) : null,
            ["via"] = Cut(body.Via, 20), ["reason"] = Cut(body.Reason, 60),
            ["device_id"] = Cut(body.DeviceId, 64),
            ["source"] = body.Source is "app" or "web" ? body.Source : null,
        };
    }

    public static void MapOrderTimelineEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/orders").WithTags("Orders").RequireAuthorization().RequireRateLimiting("standard");

        g.MapPost("/{invoiceNo:long}/events", async (long invoiceNo, EventBody body, IDb db, ICurrentUser user, CancellationToken ct) =>
        {
            if (!Kinds.Contains(body.Kind))
                return Results.Json(ApiError.Create("bad_kind", "Unknown event.", "حدث غير معروف."), statusCode: 422);
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            if (!await q.Query("sales.sale").Where("invoice_no", invoiceNo).ExistsAsync())
                return Results.Json(ApiError.Create("not_found", "There is no order with that number.", "لا يوجد طلب بهذا الرقم."), statusCode: 404);
            await q.Query("sales.order_event").InsertAsync(Row(invoiceNo, body, user.Username));
            return Results.NoContent();
        });

        /* A cash drawer opened without a sale ("no sale"): kept with order number 0, the cashier and the reason. */
        g.MapPost("/device-events", async (EventBody body, IDb db, ICurrentUser user, CancellationToken ct) =>
        {
            if (body.Kind != "drawer_open")
                return Results.Json(ApiError.Create("bad_kind", "Unknown event.", "حدث غير معروف."), statusCode: 422);
            await using var conn = await db.OpenAsync(ct);
            await db.Query(conn).Query("sales.order_event").InsertAsync(Row(0, body, user.Username));
            return Results.NoContent();
        });

        g.MapGet("/{invoiceNo:long}/timeline", async (long invoiceNo, IDb db, CancellationToken ct) =>
        {
            await using var conn = await db.OpenAsync(ct);
            var q = db.Query(conn);
            var sale = (await q.Query("sales.sale").Where("invoice_no", invoiceNo).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (sale is null)
                return Results.Json(ApiError.Create("not_found", "There is no order with that number.", "لا يوجد طلب بهذا الرقم."), statusCode: 404);

            var doc = CatalogEndpoints.Parse(sale["document_json"]) ?? new JsonObject();
            var steps = new List<Step>();
            void Add(string kind, object? at, string? detail = null, string? actor = null, bool failed = false)
            {
                var when = At(at);
                if (when is not null) steps.Add(new Step(kind, when.Value, detail, actor, failed));
            }

            Add("placed", sale["sold_at_utc"], Str(doc, "orderType"), (string?)sale["cashier_name"]);

            var ticket = (await q.Query("sales.kitchen_ticket").Where("invoice_no", invoiceNo).GetAsync(cancellationToken: ct))
                .Cast<IDictionary<string, object?>>().FirstOrDefault();
            if (ticket is not null)
            {
                var t = CatalogEndpoints.Parse(ticket["document_json"]) ?? new JsonObject();
                Add("kitchen_sent", Str(t, "createdAt") ?? (object?)ticket["created_at_utc"]);
                Add("kitchen_started", Str(t, "startedAt"));
                Add("kitchen_ready", Str(t, "readyAt"));
                Add("collected", Str(t, "collectedAt"));
                Add("kitchen_cancelled", Str(t, "cancelledAt"), Str(t, "cancelReason"));
            }

            var events = await q.Query("sales.order_event").Where("invoice_no", invoiceNo).OrderBy("at_utc").GetAsync(cancellationToken: ct);
            foreach (var e in events.Cast<IDictionary<string, object?>>())
            {
                var failed = e.TryGetValue("ok", out var okv) && okv is bool b && !b;
                var detail = (string?)e["detail"];
                if (failed) detail = $"FAILED: {e.Field("error") ?? "unknown"}{(detail is null ? "" : $" ({detail})")}";
                else if (e.Field("total_ms") is { } ms) detail = $"{detail}{(detail is null ? "" : " · ")}{Convert.ToInt32(ms)} ms";
                /* R2-08: a failed device action is marked as failed, so the screen never says "opened" for a drawer that did not. */
                Add((string)e["kind"]!, e["at_utc"], detail, (string?)e["actor"], failed);
            }

            if ((string)sale["status"]! == "voided")
                Add(Str(doc, "replacedByInvoice") is not null ? "edited" : "cancelled", sale["voided_at_utc"],
                    Str(doc, "replacedByInvoice") ?? (string?)sale["void_reason"], (string?)sale["voided_by"]);

            var ordered = steps.OrderBy(s => s.At).ToList();
            return Results.Ok(new
            {
                invoiceNo = invoiceNo.ToString(CultureInfo.InvariantCulture),
                orderNo = doc["orderNo"] is JsonValue ov && ov.TryGetValue<int>(out var on) ? on : (int?)null,
                totalH = Convert.ToInt64(sale["total_h"]),
                status = (string)sale["status"]!,
                kitchenStatus = ticket is null ? null : (string?)ticket["status"],
                steps = ordered.Select((s, i) => new
                {
                    s.Kind, atUtc = s.At, s.Detail, s.Actor, failed = s.Failed,
                    secondsFromPrevious = i == 0 ? (double?)null : Math.Round((s.At - ordered[i - 1].At).TotalSeconds),
                }),
                totalSeconds = ordered.Count > 1 ? Math.Round((ordered[^1].At - ordered[0].At).TotalSeconds) : 0,
            });
        });
    }

    private sealed record Step(string Kind, DateTime At, string? Detail, string? Actor, bool Failed = false);

    private static string? Str(JsonObject o, string key) => o[key] is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s) ? s : null;

    private static DateTime? At(object? value) => value switch
    {
        null => null,
        DateTime d => DateTime.SpecifyKind(d, DateTimeKind.Utc),
        string s when DateTime.TryParse(s, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) => DateTime.SpecifyKind(d, DateTimeKind.Utc),
        _ => null,
    };
}
