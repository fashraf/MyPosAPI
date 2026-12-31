using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// RBAC-01: some roles held grants the role editor cannot show (the server-side names sales.refund, kitchen.update and
/// inventory.restock). The person could do something the screen said they could not. Each such grant becomes the
/// visible permission it stands for (the same power, now shown and editable); the hidden one is removed. Overrides too.
/// Behaviour is unchanged: the server already treats the visible one as granting the hidden one. Idempotent.
/// </summary>
[Migration(2026123101, "RBAC: full permission catalog; hidden alias grants become the visible permission")]
public sealed class M2026123101_VisibleGrants : Migration
{
    private static readonly (string Hidden, string Visible)[] Map =
    [
        ("sales.refund", "sales.return"),
        ("kitchen.update", "kitchen.bump"),
        ("inventory.restock", "inventory.purchase_entry"),
    ];

    /// <summary>The whole permission catalog (96 ids). Older client databases were created from a snapshot holding only
    /// the ids some role used, so the role editor could not save a newly listed permission there ("unknown permission").</summary>
    private static readonly (string Key, string Module, string Action, string Sensitivity)[] Catalog =
    [
        ("audit.performance", "audit", "performance", "general"),
        ("audit.view", "audit", "view", "personal"),
        ("bill_builder.edit", "bill_builder", "edit", "general"),
        ("bill_builder.view", "bill_builder", "view", "general"),
        ("branches.create", "branches", "create", "general"),
        ("branches.edit", "branches", "edit", "general"),
        ("branches.view", "branches", "view", "general"),
        ("catalog.activate", "products", "activate", "general"),
        ("company.edit", "company", "edit", "general"),
        ("company.view", "company", "view", "general"),
        ("customers.create", "customers", "create", "general"),
        ("customers.credit", "customers", "credit", "financial"),
        ("customers.delete", "customers", "delete", "general"),
        ("customers.edit", "customers", "edit", "general"),
        ("customers.view", "customers", "view", "general"),
        ("dashboard.view", "dashboard", "view", "general"),
        ("devices.command", "devices", "command", "general"),
        ("devices.discover", "devices", "discover", "general"),
        ("devices.manage", "devices", "manage", "general"),
        ("devices.view", "devices", "view", "general"),
        ("discounts.approve", "discounts", "approve", "financial"),
        ("discounts.create", "discounts", "create", "general"),
        ("discounts.delete", "discounts", "delete", "general"),
        ("discounts.edit", "discounts", "edit", "general"),
        ("discounts.view", "discounts", "view", "general"),
        ("finance.commission", "finance", "commission", "financial"),
        ("finance.commission_rules", "finance", "commission_rules", "general"),
        ("finance.expenses", "finance", "expenses", "financial"),
        ("finance.ledger", "finance", "ledger", "financial"),
        ("finance.payroll", "finance", "payroll", "financial"),
        ("finance.reverse", "finance", "reverse", "financial"),
        ("finance.view", "finance", "view", "financial"),
        ("inventory.adjust", "inventory", "adjust", "general"),
        ("inventory.purchase_entry", "inventory", "purchase_entry", "financial"),
        ("inventory.restock", "inventory", "restock", "general"),
        ("inventory.stocktake", "inventory", "stocktake", "general"),
        ("inventory.view", "inventory", "view", "general"),
        ("kitchen.bump", "kitchen", "bump", "general"),
        ("kitchen.update", "kitchen", "update", "general"),
        ("kitchen.view", "kitchen", "view", "general"),
        ("pos.apply_discount", "pos", "apply_discount", "general"),
        ("pos.create_sale", "pos", "create_sale", "general"),
        ("pos.open_drawer", "pos", "open_drawer", "financial"),
        ("pos.override_price", "pos", "override_price", "financial"),
        ("pos.return_sale", "pos", "return_sale", "financial"),
        ("pos.view", "pos", "view", "general"),
        ("pos.void_sale", "pos", "void_sale", "financial"),
        ("products.create", "products", "create", "general"),
        ("products.delete", "products", "delete", "general"),
        ("products.edit", "products", "edit", "general"),
        ("products.view", "products", "view", "general"),
        ("reports.audit", "reports", "audit", "general"),
        ("reports.custom_create", "reports", "custom_create", "general"),
        ("reports.custom_manage", "reports", "custom_manage", "general"),
        ("reports.export", "reports", "export", "general"),
        ("reports.history", "reports", "history", "general"),
        ("reports.schedule", "reports", "schedule", "general"),
        ("reports.view", "reports", "view", "financial"),
        ("restaurant.cash_movement.create", "restaurant", "cash_movement.create", "financial"),
        ("restaurant.cash_movement.view", "restaurant", "cash_movement.view", "financial"),
        ("restaurant.session.approve_discrepancy", "restaurant", "session.approve_discrepancy", "financial"),
        ("restaurant.session.close", "restaurant", "session.close", "general"),
        ("restaurant.session.open", "restaurant", "session.open", "general"),
        ("restaurant.session.reconcile", "restaurant", "session.reconcile", "general"),
        ("restaurant.session.reopen", "restaurant", "session.reopen", "general"),
        ("restaurant.session.view", "restaurant", "session.view", "general"),
        ("restaurant.session.view_history", "restaurant", "session.view_history", "general"),
        ("restaurant.session.view_reports", "restaurant", "session.view_reports", "general"),
        ("roles.create", "roles", "create", "personal"),
        ("roles.delete", "roles", "delete", "general"),
        ("roles.edit", "roles", "edit", "personal"),
        ("roles.view", "roles", "view", "personal"),
        ("sales.refund", "sales", "refund", "financial"),
        ("sales.reprint", "sales", "reprint", "general"),
        ("sales.return", "sales", "return", "financial"),
        ("sales.view", "sales", "view", "general"),
        ("sales.view_details", "sales", "view_details", "general"),
        ("sales.void", "sales", "void", "financial"),
        ("settings.edit", "settings", "edit", "general"),
        ("settings.view", "settings", "view", "general"),
        ("shifts.manage", "shifts", "manage", "general"),
        ("shifts.view", "shifts", "view", "general"),
        ("users.assign_branches", "users", "assign_branches", "general"),
        ("users.create", "users", "create", "personal"),
        ("users.delete", "users", "delete", "personal"),
        ("users.disable", "users", "disable", "personal"),
        ("users.edit", "users", "edit", "personal"),
        ("users.override", "users", "override", "general"),
        ("users.view", "users", "view", "personal"),
        ("vendors.create", "vendors", "create", "general"),
        ("vendors.delete", "vendors", "delete", "general"),
        ("vendors.edit", "vendors", "edit", "general"),
        ("vendors.pay", "vendors", "pay", "financial"),
        ("vendors.view", "vendors", "view", "general"),
        ("zatca.manage", "zatca", "manage", "financial"),
        ("zatca.view", "zatca", "view", "financial")
    ];

    public override void Up()
    {
        /* Parameterised (no SQL built from strings): one command per statement, values passed as parameters. */
        Execute.WithConnection((conn, tx) =>
        {
            void Run(string sql, params (string Name, string Value)[] args)
            {
                using var cmd = conn.CreateCommand();
                cmd.Transaction = tx;
                cmd.CommandText = sql;
                foreach (var (name, value) in args)
                {
                    var p = cmd.CreateParameter(); p.ParameterName = name; p.Value = value; cmd.Parameters.Add(p);
                }
                cmd.ExecuteNonQuery();
            }

            foreach (var (key, module, action, sensitivity) in Catalog)
                Run("INSERT INTO core.permission (permission_key, module, action, sensitivity) " +
                    "SELECT @k, @m, @a, @s WHERE NOT EXISTS (SELECT 1 FROM core.permission WHERE permission_key = @k2)",
                    ("@k", key), ("@m", module), ("@a", action), ("@s", sensitivity), ("@k2", key));

            foreach (var (hidden, visible) in Map)
            {
                Run("INSERT INTO core.role_permission (role_id, permission_key) " +
                    "SELECT rp.role_id, @v FROM core.role_permission rp WHERE rp.permission_key = @h " +
                    "AND NOT EXISTS (SELECT 1 FROM core.role_permission x WHERE x.role_id = rp.role_id AND x.permission_key = @v2)",
                    ("@v", visible), ("@h", hidden), ("@v2", visible));
                Run("DELETE FROM core.role_permission WHERE permission_key = @h", ("@h", hidden));
                Run("INSERT INTO core.user_permission_override (user_id, permission_key, effect) " +
                    "SELECT o.user_id, @v, o.effect FROM core.user_permission_override o WHERE o.permission_key = @h " +
                    "AND NOT EXISTS (SELECT 1 FROM core.user_permission_override x WHERE x.user_id = o.user_id AND x.permission_key = @v2)",
                    ("@v", visible), ("@h", hidden), ("@v2", visible));
                Run("DELETE FROM core.user_permission_override WHERE permission_key = @h", ("@h", hidden));
            }
        });
    }

    public override void Down() { }
}
