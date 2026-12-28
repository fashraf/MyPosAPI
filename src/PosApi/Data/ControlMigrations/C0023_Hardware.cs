using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Ayn → Maintenance → Devices: the hardware register (every physical device bought: where it is, its state, its
/// warranty) and each device's history. New tables only; idempotent.
/// </summary>
[Migration(23, "Control: hardware register")]
public sealed class C0023_Hardware : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("hardware").Exists())
            Create.Table("hardware").InSchema("control")
                .WithColumn("hardware_id").AsInt64().PrimaryKey("pk_hardware").Identity()
                .WithColumn("serial").AsString(60).NotNullable().Unique("ux_hardware_serial")
                .WithColumn("name").AsString(160).NotNullable()
                .WithColumn("manufacturer").AsString(80).Nullable()
                .WithColumn("model").AsString(80).Nullable()
                .WithColumn("device_type").AsString(40).Nullable()      // Handheld, Countertop, Printer, Card terminal…
                .WithColumn("os").AsString(60).Nullable()
                .WithColumn("mac_address").AsString(17).Nullable()
                .WithColumn("imei").AsString(15).Nullable()
                .WithColumn("purchased_on").AsDate().Nullable()
                .WithColumn("warranty_ends_on").AsDate().Nullable()
                .WithColumn("status").AsString(20).NotNullable()        // available, assigned, active, suspended, retired
                .WithColumn("tenant_id").AsInt64().Nullable()
                .WithColumn("branch_name").AsString(160).Nullable()
                .WithColumn("terminal_id").AsString(64).Nullable()       // the till's device id (control.device_health)
                .WithColumn("installed_on").AsDate().Nullable()
                .WithColumn("notes").AsString(1000).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable();
        if (!Schema.Schema("control").Table("hardware_event").Exists())
            Create.Table("hardware_event").InSchema("control")
                .WithColumn("event_id").AsInt64().PrimaryKey("pk_hardware_event").Identity()
                .WithColumn("hardware_id").AsInt64().NotNullable().Indexed("ix_hardware_event_hw")
                .WithColumn("event").AsString(80).NotNullable()
                .WithColumn("detail").AsString(1000).Nullable()
                .WithColumn("actor").AsString(200).Nullable()
                .WithColumn("at_utc").AsDateTime2().NotNullable();
    }

    public override void Down() { }
}
