using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// How each print and cash-drawer opening went, for Ayn → Order &amp; print speed: done or failed, total time, the
/// time of each step (save, lookup, render, send, the app's own steps), the reason when it failed, how it was sent
/// (usb, bluetooth, network, app-sunmi…), the till and whether it was the app or a browser. All columns are new and
/// nullable, so older tills keep working. A drawer opened without a sale ("no sale") has invoice_no 0. Idempotent.
/// </summary>
[Migration(2026122701, "Print and cash drawer log details")]
public sealed class M2026122701_PrintDrawerLog : Migration
{
    public override void Up()
    {
        var t = Schema.Schema("sales").Table("order_event");
        void Add(string name, Action<FluentMigrator.Builders.Alter.Table.IAlterTableColumnAsTypeSyntax> type)
        {
            if (!t.Column(name).Exists()) type(Alter.Table("order_event").InSchema("sales").AddColumn(name));
        }
        Add("ok", c => c.AsBoolean().Nullable());
        Add("total_ms", c => c.AsInt32().Nullable());
        Add("steps_json", c => c.AsString(1000).Nullable());
        Add("error", c => c.AsString(300).Nullable());
        Add("error_code", c => c.AsString(30).Nullable());
        Add("via", c => c.AsString(20).Nullable());
        Add("reason", c => c.AsString(60).Nullable());
        Add("device_id", c => c.AsString(64).Nullable());
        Add("source", c => c.AsString(10).Nullable());
        if (!t.Index("ix_order_event_at").Exists())
            Create.Index("ix_order_event_at").OnTable("order_event").InSchema("sales").OnColumn("at_utc");
    }

    public override void Down() { }
}
