using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Silent health reports from every till, phone and browser (one row per client + device): what it runs, storage,
/// orders waiting offline, how the API answers it, recent errors. Ayn can ask a device for a fresh report (ping).
/// </summary>
[Migration(7, "Control: device health")]
public sealed class C0007_DeviceHealth : Migration
{
    public override void Up()
    {
        Create.Table("device_health").InSchema("control")
            .WithColumn("tenant_id").AsInt64().NotNullable()
            .WithColumn("device_id").AsString(64).NotNullable()
            .WithColumn("channel").AsString(20).Nullable()          // app | web
            .WithColumn("device_name").AsString(160).Nullable()
            .WithColumn("app_version").AsString(30).Nullable()
            .WithColumn("web_version").AsString(30).Nullable()
            .WithColumn("user_name").AsString(160).Nullable()
            .WithColumn("report_json").AsString(int.MaxValue).Nullable()
            .WithColumn("first_seen_utc").AsDateTime2().NotNullable()
            .WithColumn("last_seen_utc").AsDateTime2().NotNullable()
            .WithColumn("ping_requested_utc").AsDateTime2().Nullable()
            .WithColumn("ping_answered_utc").AsDateTime2().Nullable();
        Create.PrimaryKey("pk_device_health").OnTable("device_health").WithSchema("control").Columns("tenant_id", "device_id");
        Create.Index("ix_device_health_seen").OnTable("device_health").InSchema("control").OnColumn("last_seen_utc");
    }

    public override void Down() => Delete.Table("device_health").InSchema("control");
}
