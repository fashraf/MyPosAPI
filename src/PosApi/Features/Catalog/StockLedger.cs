using System.Data;
using System.Globalization;
using PosApi.Auth;
using PosApi.Common;
using PosApi.Data;
using SqlKata.Execution;

namespace PosApi.Features.Catalog;

/// <summary>
/// The one place stock changes: the item's quantity and a history row, in the caller's transaction.
/// Sales, voids, credit notes, deliveries and corrections all come through here.
/// </summary>
public static class StockLedger
{
    public sealed record Result(bool Tracked, decimal Before, decimal After, bool Refused = false);

    public static async Task<Result> MoveAsync(QueryFactory q, IDbTransaction tx, long itemId, decimal delta, string kind,
        string? reference, string? note, string? actor, DateTime now, long? unitCostH = null, bool refuseNegative = false, CancellationToken ct = default)
    {
        var row = (await q.Query("core.catalog_item").Where("item_id", itemId).Select("stock_quantity", "cost_h", "track_inventory").GetAsync(tx, cancellationToken: ct))
            .Cast<IDictionary<string, object?>>().FirstOrDefault();
        if (row is null || row["track_inventory"] is not true) return new Result(false, 0, 0);
        var before = Convert.ToDecimal(row["stock_quantity"] ?? 0m, CultureInfo.InvariantCulture);
        var after = before + delta;
        if (refuseNegative && after < 0) return new Result(true, before, after, Refused: true);
        if (refuseNegative && delta < 0)
        {
            /* Atomic: only takes the units if they are still there when the row is written (a competing sale that got there
               first leaves too few, and this one is refused instead of both going through). */
            var took = await q.Query("core.catalog_item").Where("item_id", itemId).Where("stock_quantity", ">=", -delta)
                .UpdateAsync(new Dictionary<string, object?> { ["updated_at_utc"] = now }, tx, cancellationToken: ct);
            if (took == 0) return new Result(true, before, after, Refused: true);
            var fresh = Convert.ToDecimal(await q.Query("core.catalog_item").Where("item_id", itemId).Select("stock_quantity").FirstOrDefaultAsync<decimal>(tx, cancellationToken: ct), CultureInfo.InvariantCulture);
            before = fresh; after = fresh + delta;
            if (after < 0) return new Result(true, before, after, Refused: true);
        }
        var values = new Dictionary<string, object?> { ["stock_quantity"] = after, ["updated_at_utc"] = now };
        /* A delivery re-averages the cost (what is on the shelf at its old cost plus what arrived at the new one). */
        if (unitCostH is { } unit && delta > 0 && kind == "purchase")
        {
            var oldCost = Convert.ToInt64(row["cost_h"] ?? 0L, CultureInfo.InvariantCulture);
            values["cost_h"] = before > 0 ? (long)Math.Round((before * oldCost + delta * unit) / after) : unit;
        }
        await q.Query("core.catalog_item").Where("item_id", itemId).UpdateAsync(values, tx, cancellationToken: ct);
        await q.Query("core.stock_movement").InsertAsync(new Dictionary<string, object?>
        {
            ["item_id"] = itemId, ["kind"] = kind, ["quantity"] = delta, ["balance_after"] = after, ["unit_cost_h"] = unitCostH,
            ["reference"] = Cut(reference, 80), ["note"] = Cut(note, 300), ["actor"] = Cut(actor, 120), ["occurred_at_utc"] = now,
        }, tx, cancellationToken: ct);
        return new Result(true, before, after);
    }

    private static string? Cut(string? v, int n) => string.IsNullOrWhiteSpace(v) ? null : v.Length > n ? v[..n] : v;

    public sealed record AdjustBody(string? ItemId, decimal Quantity, string? Reason, string? Note);
    public sealed record ReceiveLine(string? ItemId, decimal Quantity, long UnitCostH);
    public sealed record ReceiveBody(string? Reference, string? VendorName, List<ReceiveLine>? Lines);

    public static void Map(IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/stock").WithTags("Stock").RequireAuthorization().RequireRateLimiting("standard");
        g.MapPost("/adjust", AdjustAsync).RequireAuthorization(PermissionPolicy.For("inventory.adjust"));
        g.MapPost("/receive", ReceiveAsync).RequireAuthorization(PermissionPolicy.For("inventory.restock"));
        g.MapGet("/movements", MovementsAsync).RequireAuthorization(PermissionPolicy.For("inventory.view"));
    }

    private static IResult Problem(string field, string message) =>
        Results.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] });

    /// <summary>A correction (found, damaged, counted …): never below zero.</summary>
    private static async Task<IResult> AdjustAsync(AdjustBody body, IDb db, ICurrentUser user, CancellationToken ct)
    {
        if (!long.TryParse(body.ItemId, out var itemId)) return Problem("itemId", "Choose an item.");
        if (body.Quantity == 0) return Problem("quantity", "Enter a quantity above or below zero.");
        if (string.Equals(body.Reason, "other", StringComparison.OrdinalIgnoreCase) && string.IsNullOrWhiteSpace(body.Note))
            return Problem("note", "Describe what happened when the reason is \"Other\".");
        return await db.InTransactionAsync<IResult>(async (conn, tx) =>
        {
            var q = db.Query(conn);
            var moved = await MoveAsync(q, tx, itemId, body.Quantity, "adjustment", body.Reason, body.Note, user.Username, DateTime.UtcNow, refuseNegative: true);
            if (!moved.Tracked) return Results.Json(new { code = "not_tracked", messageEn = "This item does not track stock." }, statusCode: 409);
            if (moved.Refused)
                return Problem("quantity", $"You cannot remove more than the {moved.Before.ToString("0.###", CultureInfo.InvariantCulture)} on hand.");
            return Results.Ok(new { itemId = body.ItemId, before = moved.Before, onHand = moved.After });
        }, ct);
    }

    /// <summary>A delivery: every line raises stock and re-averages cost, all or nothing.</summary>
    private static async Task<IResult> ReceiveAsync(ReceiveBody body, IDb db, ICurrentUser user, CancellationToken ct)
    {
        var lines = body.Lines ?? [];
        if (lines.Count == 0) return Problem("lines", "Add at least one item to the delivery.");
        if (lines.Any(l => !long.TryParse(l.ItemId, out _) || l.Quantity <= 0 || l.UnitCostH < 0))
            return Problem("lines", "Every line needs an item, a quantity above zero and a cost of zero or more.");
        var reference = string.IsNullOrWhiteSpace(body.Reference) ? null : body.Reference.Trim();
        var result = await db.InTransactionAsync(async (conn, tx) =>
        {
            var q = db.Query(conn);
            var now = DateTime.UtcNow;
            var levels = new List<object>();
            foreach (var l in lines)
            {
                var moved = await MoveAsync(q, tx, long.Parse(l.ItemId!, CultureInfo.InvariantCulture), l.Quantity, "purchase", reference,
                    body.VendorName, user.Username, now, l.UnitCostH);
                levels.Add(new { itemId = l.ItemId, tracked = moved.Tracked, before = moved.Before, onHand = moved.After });
            }
            return levels;
        }, ct);
        return Results.Ok(new { reference, levels = result });
    }

    /// <summary>An item's history, newest first, with the balance after each movement.</summary>
    private static async Task<IResult> MovementsAsync(string? itemId, int? take, IDb db, CancellationToken ct)
    {
        await using var conn = await db.OpenAsync(ct);
        var query = db.Query(conn).Query("core.stock_movement").OrderByDesc("movement_id").Limit(Math.Clamp(take ?? 200, 1, 1000));
        if (long.TryParse(itemId, out var id)) query = query.Where("item_id", id);
        var rows = (await query.GetAsync(cancellationToken: ct)).Cast<IDictionary<string, object?>>();
        return Results.Ok(rows.Select(r => new
        {
            id = Convert.ToString(r["movement_id"], CultureInfo.InvariantCulture), itemId = Convert.ToString(r["item_id"], CultureInfo.InvariantCulture),
            kind = r["kind"] as string, quantity = Convert.ToDecimal(r["quantity"], CultureInfo.InvariantCulture),
            balanceAfter = Convert.ToDecimal(r["balance_after"], CultureInfo.InvariantCulture), unitCostH = r["unit_cost_h"] as long?,
            reference = r["reference"] as string, note = r["note"] as string, actor = r["actor"] as string,
            at = DateTime.SpecifyKind(Convert.ToDateTime(r["occurred_at_utc"], CultureInfo.InvariantCulture), DateTimeKind.Utc),
        }));
    }
}
