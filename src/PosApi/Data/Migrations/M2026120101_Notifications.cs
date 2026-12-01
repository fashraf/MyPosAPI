using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>Per-business email and SMS notification settings, and a log of every message sent or failed.</summary>
[Migration(2026120101, "Notifications")]
public sealed class M2026120101_Notifications : Migration
{
    public override void Up()
    {
        Create.Table("notification_settings").InSchema("core")
            .WithColumn("setting_id").AsInt32().PrimaryKey("pk_notification_settings")   // always 1
            .WithColumn("settings_json").AsString(int.MaxValue).NotNullable()
            .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
            .WithColumn("updated_by").AsString(100).Nullable();

        Create.Table("notification_log").InSchema("core")
            .WithColumn("log_id").AsInt64().PrimaryKey("pk_notification_log").Identity()
            .WithColumn("channel").AsString(10).NotNullable()            // email | sms
            .WithColumn("event").AsString(40).NotNullable()              // otp | new_order | forgot_password | test
            .WithColumn("recipient").AsString(200).NotNullable()
            .WithColumn("subject").AsString(300).Nullable()
            .WithColumn("status").AsString(20).NotNullable()             // sent | failed | skipped
            .WithColumn("provider").AsString(30).Nullable()
            .WithColumn("provider_id").AsString(120).Nullable()
            .WithColumn("error").AsString(2000).Nullable()
            .WithColumn("reference").AsString(100).Nullable()            // invoice no., user, etc.
            .WithColumn("created_at_utc").AsDateTime2().NotNullable()
            .WithColumn("duration_ms").AsInt32().Nullable();
        Create.Index("ix_notification_log_created").OnTable("notification_log").InSchema("core").OnColumn("created_at_utc").Descending();
    }

    public override void Down()
    {
        Delete.Table("notification_log").InSchema("core");
        Delete.Table("notification_settings").InSchema("core");
    }
}
