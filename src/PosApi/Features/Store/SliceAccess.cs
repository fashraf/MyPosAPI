using System.Text.Json.Nodes;

namespace PosApi.Features.Store;

/// <summary>
/// RBAC-01: who may read and change each module kept in the shared store. Before, any signed-in account could read and
/// overwrite any module here (the ledger, payroll, roles, settings) straight through the API, whatever the screens allowed.
///
/// <list type="bullet">
/// <item>Settings-type modules (users and roles, company, tax, settings, discounts rules, printers, expenses…) can only be
/// changed by someone holding a permission for that module.</item>
/// <item>Money modules (ledger, payroll, expenses, periods) can only be read by someone whose job touches money; a kitchen
/// or external support account sees none of them.</item>
/// <item>The ledger is append-only for everyone: an entry, once posted, keeps its lines, amounts, kind and date for ever
/// and is never deleted. Only "View ledger" may re-label an entry's source (the audited repair), and only the owner may
/// clear the whole ledger (the "start fresh" tool).</item>
/// <item>Payroll: a sale adds commission entries; only payroll/commission permissions may change rules, runs or existing
/// entries.</item>
/// </list>
/// The rules use the account's permissions at the moment of the save (<see cref="PosApi.Auth.LivePermissions"/>).
/// </summary>
public static class SliceAccess
{
    public sealed record Problem(string Code, string En, string Ar);

    /* Every permission whose work posts to the books (a sale, a return, a collection, a payment, an expense…). */
    private static readonly string[] Posting =
    [
        "pos.create_sale", "pos.void_sale", "pos.return_sale", "sales.return", "sales.void", "sales.refund", "customers.credit",
        "finance.expenses", "finance.ledger", "finance.reverse", "finance.payroll", "finance.commission", "vendors.pay",
        "inventory.purchase_entry", "inventory.restock", "shifts.manage", "restaurant.cash_movement.create",
        "restaurant.session.open", "restaurant.session.close", "restaurant.session.reconcile", "restaurant.session.approve_discrepancy",
    ];

    private static readonly string[] MoneyRead =
    [
        .. Posting, "finance.view", "reports.view", "dashboard.view", "shifts.view", "restaurant.session.view",
        "restaurant.cash_movement.view", "restaurant.session.view_reports", "restaurant.session.view_history",
    ];

    private static readonly HashSet<string> MoneySlices = new(StringComparer.OrdinalIgnoreCase) { "ledger", "payroll", "expenses", "recurring", "periods" };

    /* Modules only a manager-type permission may change: slice → any of these. */
    private static readonly Dictionary<string, string[]> Writers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["access"] = ["users.create", "users.edit", "users.disable", "users.delete", "users.assign_branches", "users.override",
                      "roles.create", "roles.edit", "roles.delete", "branches.create", "branches.edit"],
        ["company"] = ["company.edit", "settings.edit", "bill_builder.edit", "zatca.manage"],
        ["tax"] = ["settings.edit", "company.edit", "zatca.manage"],
        ["currencySymbol"] = ["settings.edit", "company.edit"],
        ["loyalty"] = ["settings.edit"],
        ["discounts"] = ["discounts.create", "discounts.edit", "discounts.delete", "discounts.approve"],
        ["expenses"] = ["finance.expenses"],
        ["recurring"] = ["finance.expenses"],
        ["periods"] = ["finance.ledger", "finance.reverse"],
        ["printers"] = ["settings.edit", "devices.manage", "devices.command", "bill_builder.edit"],
        ["printGroups"] = ["settings.edit", "devices.manage", "bill_builder.edit"],
        ["devices"] = ["devices.manage", "devices.command", "devices.discover"],
        ["settings"] = ["settings.edit", "company.edit", "bill_builder.edit", "devices.manage", "zatca.manage"],
        ["ingredients"] = ["products.create", "products.edit", "products.delete", "inventory.adjust", "inventory.stocktake",
                           "inventory.purchase_entry", "inventory.restock", "pos.create_sale", "pos.return_sale", "sales.return", "pos.void_sale", "sales.void"],
        ["inventory"] = ["inventory.adjust", "inventory.stocktake", "inventory.purchase_entry", "inventory.restock",
                         "vendors.create", "vendors.edit", "vendors.delete", "vendors.pay", "products.create", "products.edit",
                         "pos.create_sale", "pos.return_sale", "sales.return", "pos.void_sale", "sales.void"],
        ["cash"] = [.. Posting, "shifts.view"],
        ["salesExtras"] = ["customers.create", "customers.edit", "customers.delete", "customers.credit", "pos.create_sale",
                           "pos.return_sale", "sales.return", "pos.void_sale", "sales.void"],
    };

    private static bool Any(IReadOnlySet<string> mine, IEnumerable<string> keys) => keys.Any(k => PosApi.Auth.LivePermissions.Grants(mine, k));

    public static bool CanRead(string slice, IReadOnlySet<string> mine) =>
        !MoneySlices.Contains(slice) || Any(mine, MoneyRead);

    public static Problem? CheckWrite(string slice, JsonNode? next, JsonNode? current, IReadOnlySet<string> mine, bool owner)
    {
        if (owner) return LedgerIntegrity(slice, next, current, owner);
        if (MoneySlices.Contains(slice) && !Any(mine, MoneyRead)) return Denied();
        if (slice.Equals("ledger", StringComparison.OrdinalIgnoreCase))
        {
            if (!Any(mine, Posting)) return Denied();
            if (LedgerIntegrity(slice, next, current, owner) is { } p) return p;
            /* Re-labelling an existing entry's source (the reconciliation repair) needs "View ledger". */
            if (ChangedExisting(next?["entries"], current?["entries"]) && !Any(mine, ["finance.ledger"])) return Denied();
            return null;
        }
        if (slice.Equals("payroll", StringComparison.OrdinalIgnoreCase))
        {
            if (Any(mine, ["finance.payroll", "finance.commission_rules", "finance.commission"])) return null;
            if (!Any(mine, Posting)) return Denied();
            /* A sale only adds commission entries (and reversals): nothing else in payroll may change. */
            foreach (var key in new[] { "rules", "runs", "posted", "runSequence" })
                if (!JsonNode.DeepEquals(next?[key], current?[key])) return Denied();
            if (ChangedExisting(next?["entries"], current?["entries"]) || Removed(next?["entries"], current?["entries"])) return Denied();
            return null;
        }
        if (Writers.TryGetValue(slice, out var any) && !Any(mine, any)) return Denied();
        return null;
    }

    /// <summary>The ledger never loses an entry and an entry's money never changes (owner included, except a full clear).</summary>
    private static Problem? LedgerIntegrity(string slice, JsonNode? next, JsonNode? current, bool owner)
    {
        if (!slice.Equals("ledger", StringComparison.OrdinalIgnoreCase)) return null;
        var after = next?["entries"] as JsonArray;
        var before = current?["entries"] as JsonArray;
        if (before is null || before.Count == 0) return null;
        if (owner && (after is null || after.Count == 0)) return null; /* the owner's "start fresh" */
        var byId = (after ?? []).OfType<JsonObject>().Where(e => e["id"] is not null).ToDictionary(e => e["id"]!.ToString());
        foreach (var old in before.OfType<JsonObject>())
        {
            var id = old["id"]?.ToString();
            if (id is null) continue;
            if (!byId.TryGetValue(id, out var now))
                return new Problem("ledger_append_only", "Journal entries cannot be deleted. Post a reversing entry instead.", "لا يمكن حذف القيود. سجّل قيدًا عكسيًا بدلًا من ذلك.");
            foreach (var field in new[] { "lines", "kind", "postedAt", "reference", "reversesEntryId", "branchId" })
                if (!JsonNode.DeepEquals(old[field], now[field]))
                    return new Problem("ledger_append_only", "A posted journal entry cannot be changed. Post a reversing entry instead.", "لا يمكن تعديل قيد مُرحّل. سجّل قيدًا عكسيًا بدلًا من ذلك.");
        }
        return null;
    }

    private static bool ChangedExisting(JsonNode? next, JsonNode? current)
    {
        if (current is not JsonArray before || next is not JsonArray after) return false;
        var byId = after.OfType<JsonObject>().Where(e => e["id"] is not null).ToDictionary(e => e["id"]!.ToString());
        return before.OfType<JsonObject>().Any(e => e["id"] is { } id && byId.TryGetValue(id.ToString(), out var now) && !JsonNode.DeepEquals(e, now));
    }

    private static bool Removed(JsonNode? next, JsonNode? current)
    {
        if (current is not JsonArray before) return false;
        var ids = (next as JsonArray ?? []).OfType<JsonObject>().Select(e => e["id"]?.ToString()).ToHashSet();
        return before.OfType<JsonObject>().Any(e => e["id"] is { } id && !ids.Contains(id.ToString()));
    }

    private static Problem Denied() =>
        new("forbidden", "You do not have permission to change this.", "ليست لديك صلاحية لتغيير هذا.");
}
