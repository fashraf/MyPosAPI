using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// One stock history, on the server: every sale, return, void, delivery and correction writes a row here in the same
/// transaction that changes core.catalog_item.stock_quantity, with the balance after it. (Before, the history lived in
/// each browser and its "on hand after" figures disagreed with the real stock.)
/// </summary>
[Migration(2026120202, "Stock movements on the server")]
public sealed class M2026120202_StockMovement : Migration
{
    public override void Up()
    {
        if (Schema.Schema("core").Table("stock_movement").Exists()) return;
        Create.Table("stock_movement").InSchema("core")
            .WithColumn("movement_id").AsInt64().PrimaryKey().Identity()
            .WithColumn("item_id").AsInt64().NotNullable()
            .WithColumn("kind").AsString(20).NotNullable()
            .WithColumn("quantity").AsDecimal(18, 3).NotNullable()
            .WithColumn("balance_after").AsDecimal(18, 3).NotNullable()
            .WithColumn("unit_cost_h").AsInt64().Nullable()
            .WithColumn("reference").AsString(80).Nullable()
            .WithColumn("note").AsString(300).Nullable()
            .WithColumn("actor").AsString(120).Nullable()
            .WithColumn("occurred_at_utc").AsDateTime2().NotNullable();
        Create.Index("ix_stock_movement_item").OnTable("stock_movement").InSchema("core").OnColumn("item_id").Ascending().OnColumn("movement_id").Descending();
    }

    public override void Down() => Delete.Table("stock_movement").InSchema("core");
}
