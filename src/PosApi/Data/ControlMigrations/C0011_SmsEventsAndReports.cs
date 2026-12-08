using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// 1. control.messaging_profile.sms_events: which actions send an SMS (comma list; empty = the defaults), so SMS are
///    spent only where Ayn wants them.
/// 2. control.report_schedule: the platform summary email Ayn sends on a schedule (recipients, first send, repeat).
/// 3. control.message_log: emails and SMS sent for the platform itself (sign-up code, welcome, reports, Ayn tests),
///    which have no client database to be logged in.
/// Idempotent.
/// </summary>
[Migration(11, "Control: SMS per action, scheduled platform report")]
public sealed class C0011_SmsEventsAndReports : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("messaging_profile").Column("sms_events").Exists())
            Alter.Table("messaging_profile").InSchema("control").AddColumn("sms_events").AsString(400).Nullable();

        if (!Schema.Schema("control").Table("report_schedule").Exists())
            Create.Table("report_schedule").InSchema("control")
                .WithColumn("schedule_id").AsInt32().PrimaryKey("pk_report_schedule").Identity()
                .WithColumn("name").AsString(120).NotNullable()
                .WithColumn("recipients").AsString(1000).NotNullable()            // comma-separated emails
                .WithColumn("first_run_at_utc").AsDateTime2().NotNullable()       // the time of day (and date) it starts
                .WithColumn("repeat_hours").AsInt32().NotNullable()               // 1, 6, 12, 24, 168 …
                .WithColumn("enabled").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("next_run_at_utc").AsDateTime2().NotNullable()
                .WithColumn("last_run_at_utc").AsDateTime2().Nullable()
                .WithColumn("last_status").AsString(20).Nullable()                // sent | failed
                .WithColumn("last_error").AsString(1000).Nullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable();

        if (!Schema.Schema("control").Table("message_log").Exists())
            Create.Table("message_log").InSchema("control")
                .WithColumn("message_id").AsInt64().PrimaryKey("pk_message_log").Identity()
                .WithColumn("channel").AsString(10).NotNullable()
                .WithColumn("event").AsString(40).NotNullable()
                .WithColumn("recipient").AsString(200).NotNullable()
                .WithColumn("subject").AsString(300).Nullable()
                .WithColumn("status").AsString(20).NotNullable()
                .WithColumn("provider").AsString(30).Nullable()
                .WithColumn("error").AsString(2000).Nullable()
                .WithColumn("reference").AsString(100).Nullable()
                .WithColumn("duration_ms").AsInt32().NotNullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable().Indexed("ix_message_log_created");
    }

    public override void Down()
    {
        Delete.Table("message_log").InSchema("control");
        Delete.Table("report_schedule").InSchema("control");
        Delete.Column("sms_events").FromTable("messaging_profile").InSchema("control");
    }
}
