using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// One menu per kind of business, set in Ayn → Type menu: control.type_menu.menu_json = {"kitchen":false,...}.
/// Every client of that type sees that menu in POSMAIN. Idempotent.
/// </summary>
[Migration(10, "Control: menu per business type")]
public sealed class C0010_TypeMenu : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("type_menu").Exists())
            Create.Table("type_menu").InSchema("control")
                .WithColumn("business_type").AsString(40).PrimaryKey()
                .WithColumn("menu_json").AsString(4000).NotNullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable();
    }

    public override void Down() { }
}
