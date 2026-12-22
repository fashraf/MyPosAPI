using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Off-server backups set in Ayn: where copies go (S3-compatible storage such as Google Cloud Storage, AWS S3, stc
/// cloud OBS, or a folder), how often every database is copied, the daily summary email, each run and each file it
/// made, and a per-day snapshot of each database's insert counter (rows inserted today). Idempotent.
/// </summary>
[Migration(19, "Control: off-server backups (targets, plan, runs, files, daily counters)")]
public sealed class C0019_Backups : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("backup_target").Exists())
        {
            Create.Table("backup_target").InSchema("control")
                .WithColumn("target_id").AsInt32().PrimaryKey("pk_backup_target").Identity()
                .WithColumn("name").AsString(120).NotNullable()
                .WithColumn("kind").AsString(12).NotNullable()                  // s3 | folder
                .WithColumn("endpoint").AsString(300).Nullable()                // https://storage.googleapis.com
                .WithColumn("region").AsString(60).Nullable()                   // auto | me-central-1 …
                .WithColumn("bucket").AsString(120).Nullable()
                .WithColumn("prefix").AsString(200).Nullable()                  // nazad/production
                .WithColumn("access_key").AsString(200).Nullable()
                .WithColumn("secret_enc").AsString(2000).Nullable()             // SecretBox, purpose "backup-target"
                .WithColumn("folder_path").AsString(400).Nullable()
                .WithColumn("keep_days").AsInt32().NotNullable().WithDefaultValue(30)
                .WithColumn("enabled").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("last_test_at_utc").AsDateTime2().Nullable()
                .WithColumn("last_test_ok").AsBoolean().Nullable()
                .WithColumn("last_test_message").AsString(1000).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable();
        }

        if (!Schema.Schema("control").Table("backup_plan").Exists())
        {
            Create.Table("backup_plan").InSchema("control")
                .WithColumn("plan_id").AsInt32().PrimaryKey("pk_backup_plan")      // always 1
                .WithColumn("enabled").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("every_minutes").AsInt32().NotNullable().WithDefaultValue(60)
                .WithColumn("recipients").AsString(2000).Nullable()             // comma-separated
                .WithColumn("summary_at_local").AsString(5).NotNullable().WithDefaultValue("23:00")   // Riyadh time
                .WithColumn("alert_on_failure").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("passphrase_enc").AsString(2000).Nullable()         // SecretBox, purpose "backup-key"
                .WithColumn("next_run_at_utc").AsDateTime2().Nullable()
                .WithColumn("next_summary_at_utc").AsDateTime2().Nullable()
                .WithColumn("last_alert_at_utc").AsDateTime2().Nullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable();
        }

        if (!Schema.Schema("control").Table("backup_run").Exists())
        {
            Create.Table("backup_run").InSchema("control")
                .WithColumn("run_id").AsInt64().PrimaryKey("pk_backup_run").Identity()
                .WithColumn("trigger").AsString(12).NotNullable()              // schedule | manual
                .WithColumn("status").AsString(12).NotNullable()               // running | ok | partial | failed
                .WithColumn("started_at_utc").AsDateTime2().NotNullable()
                .WithColumn("finished_at_utc").AsDateTime2().Nullable()
                .WithColumn("databases").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("bytes").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("folder").AsString(200).Nullable()                 // 2026/12/22/1900
                .WithColumn("error").AsString(2000).Nullable()
                .WithColumn("started_by").AsString(200).Nullable();
            Create.Index("ix_backup_run_started").OnTable("backup_run").InSchema("control").OnColumn("started_at_utc").Descending();
        }

        if (!Schema.Schema("control").Table("backup_file").Exists())
        {
            Create.Table("backup_file").InSchema("control")
                .WithColumn("file_id").AsInt64().PrimaryKey("pk_backup_file").Identity()
                .WithColumn("run_id").AsInt64().NotNullable()
                .WithColumn("tenant_id").AsInt64().Nullable()                  // null = the control database
                .WithColumn("db_name").AsString(128).NotNullable()
                .WithColumn("object_name").AsString(400).Nullable()
                .WithColumn("bytes").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("sha256").AsString(64).Nullable()
                .WithColumn("db_bytes").AsInt64().Nullable()
                .WithColumn("dump_ms").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("status").AsString(12).NotNullable()               // ok | partial | failed
                .WithColumn("uploaded").AsString(1000).Nullable()              // target ids that have it, e.g. "1,3"
                .WithColumn("error").AsString(2000).Nullable();
            Create.Index("ix_backup_file_run").OnTable("backup_file").InSchema("control").OnColumn("run_id").Ascending();
        }

        if (!Schema.Schema("control").Table("backup_db_day").Exists())
        {
            Create.Table("backup_db_day").InSchema("control")
                .WithColumn("day").AsDate().NotNullable()
                .WithColumn("db_name").AsString(128).NotNullable()
                .WithColumn("inserts_at_start").AsInt64().NotNullable()
                .WithColumn("bytes_at_start").AsInt64().Nullable()
                .WithColumn("taken_at_utc").AsDateTime2().NotNullable();
            Create.PrimaryKey("pk_backup_db_day").OnTable("backup_db_day").WithSchema("control").Columns("day", "db_name");
        }
    }

    public override void Down()
    {
        foreach (var t in new[] { "backup_db_day", "backup_file", "backup_run", "backup_plan", "backup_target" })
            if (Schema.Schema("control").Table(t).Exists()) Delete.Table(t).InSchema("control");
    }
}
