using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// The menu a client sees follows its kind of business (control.tenant.business_type). menu_json keeps only the owner's
/// own choices on top of those defaults: {"kitchen":false,"collection":true}. Idempotent.
/// </summary>
[Migration(9, "Control: menu by business type")]
public sealed class C0009_MenuByType : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("tenant").Column("menu_json").Exists())
            Alter.Table("tenant").InSchema("control").AddColumn("menu_json").AsString(4000).Nullable();
    }

    public override void Down() { }
}
