using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Ayn → Menu by business type → Checkout: what the till's checkout asks for per kind of business (order types,
/// customer, served by). One nullable column on control.type_menu; null = the recommendation for the type.
/// </summary>
[Migration(24, "Control: checkout rules per business type")]
public sealed class C0024_TypeCheckout : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("type_menu").Column("checkout_json").Exists())
            Alter.Table("type_menu").InSchema("control").AddColumn("checkout_json").AsString(1000).Nullable();
    }

    public override void Down() { }
}
