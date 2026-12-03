using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// ZATCA permissions on the server: zatca.view (the ZATCA pages, documents and log) and zatca.manage (connect branches,
/// send, test). Owner and manager get both, the accountant gets view. Safe to run twice.
/// </summary>
[Migration(2026120402, "ZATCA permissions")]
public sealed class M2026120402_ZatcaPermissions : Migration
{
    private static readonly (string Key, string Action)[] Keys = [("zatca.view", "view"), ("zatca.manage", "manage")];
    private static readonly (string Role, string Key)[] Grants =
    [
        ("rol_owner", "zatca.view"), ("rol_owner", "zatca.manage"), ("rol_manager", "zatca.view"), ("rol_manager", "zatca.manage"),
        ("rol_accountant", "zatca.view"),
    ];

    public override void Up()
    {
        /* Fixed constants only (no input reaches this SQL). */
        foreach (var (key, action) in Keys)
            Execute.Sql(string.Concat("INSERT INTO core.permission (permission_key, module, action, sensitivity) SELECT '", key, "', 'zatca', '", action,
                "', 'financial' WHERE NOT EXISTS (SELECT 1 FROM core.permission WHERE permission_key = '", key, "')"));
        foreach (var (role, key) in Grants)
            Execute.Sql(string.Concat("INSERT INTO core.role_permission (role_id, permission_key) SELECT '", role, "', '", key,
                "' WHERE EXISTS (SELECT 1 FROM core.role WHERE role_id = '", role, "') AND NOT EXISTS (SELECT 1 FROM core.role_permission WHERE role_id = '",
                role, "' AND permission_key = '", key, "')"));
    }

    public override void Down()
    {
        Execute.Sql("DELETE FROM core.role_permission WHERE permission_key IN ('zatca.view', 'zatca.manage')");
        Execute.Sql("DELETE FROM core.permission WHERE permission_key IN ('zatca.view', 'zatca.manage')");
    }
}
