using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// POSMAIN → Reports: saved custom reports, schedules, and the history of every run (with the file it produced).
/// Indexes so a report over a long period stays fast, and the reporting permissions. Add-only; safe to run twice.
/// </summary>
[Migration(2026122901, "Reports: custom reports, schedules, run history, permissions")]
public sealed class M2026122901_Reports : Migration
{
    private static readonly (string Key, string Action, string Sensitivity)[] Keys =
    [
        ("reports.view", "view", "financial"), ("reports.export", "export", "general"),
        ("reports.custom_create", "custom_create", "general"), ("reports.custom_manage", "custom_manage", "general"),
        ("reports.schedule", "schedule", "general"), ("reports.history", "history", "general"), ("reports.audit", "audit", "general"),
    ];

    private static readonly (string Role, string Key)[] Grants =
    [
        ("rol_owner", "reports.view"), ("rol_owner", "reports.export"), ("rol_owner", "reports.custom_create"), ("rol_owner", "reports.custom_manage"),
        ("rol_owner", "reports.schedule"), ("rol_owner", "reports.history"), ("rol_owner", "reports.audit"),
        ("rol_manager", "reports.view"), ("rol_manager", "reports.export"), ("rol_manager", "reports.custom_create"), ("rol_manager", "reports.custom_manage"),
        ("rol_manager", "reports.schedule"), ("rol_manager", "reports.history"),
        ("rol_accountant", "reports.view"), ("rol_accountant", "reports.export"), ("rol_accountant", "reports.custom_create"), ("rol_accountant", "reports.history"),
        ("rol_supervisor", "reports.view"), ("rol_supervisor", "reports.history"),
        ("rol_inventory", "reports.view"),
    ];

    public override void Up()
    {
        if (!Schema.Schema("reports").Exists()) Create.Schema("reports");

        if (!Schema.Schema("reports").Table("custom_report").Exists())
            Create.Table("custom_report").InSchema("reports")
                .WithColumn("report_id").AsInt64().PrimaryKey("pk_custom_report").Identity()
                .WithColumn("name").AsString(160).NotNullable()
                .WithColumn("description").AsString(600).Nullable()
                .WithColumn("source").AsString(40).NotNullable()
                .WithColumn("spec_json").AsString(int.MaxValue).NotNullable()
                .WithColumn("enabled").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("deleted").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("created_by").AsString(200).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable();

        if (!Schema.Schema("reports").Table("report_schedule").Exists())
            Create.Table("report_schedule").InSchema("reports")
                .WithColumn("schedule_id").AsInt64().PrimaryKey("pk_report_schedule").Identity()
                .WithColumn("report_kind").AsString(10).NotNullable()          // generic | custom
                .WithColumn("report_key").AsString(60).NotNullable()           // generic key or custom report id
                .WithColumn("name").AsString(160).NotNullable()
                .WithColumn("frequency").AsString(20).NotNullable()            // hours | daily | weekly | monthly
                .WithColumn("every_hours").AsInt32().Nullable()                // 1, 6, 12 or a custom interval
                .WithColumn("run_time").AsString(5).Nullable()                 // HH:mm in the schedule's time zone
                .WithColumn("days_of_week").AsString(20).Nullable()            // 0..6 (Sunday = 0), comma separated
                .WithColumn("day_of_month").AsInt32().Nullable()               // 1..31 (or the month's last day)
                .WithColumn("time_zone").AsString(60).NotNullable()
                .WithColumn("starts_on").AsDate().Nullable()
                .WithColumn("ends_on").AsDate().Nullable()
                .WithColumn("period").AsString(20).NotNullable()               // the data each run covers
                .WithColumn("branch_id").AsInt64().Nullable()
                .WithColumn("params_json").AsString(4000).Nullable()
                .WithColumn("recipients").AsString(2000).NotNullable()
                .WithColumn("format").AsString(5).NotNullable()                // pdf | xlsx
                .WithColumn("status").AsString(10).NotNullable()               // active | paused | disabled
                .WithColumn("next_run_utc").AsDateTime2().Nullable()
                .WithColumn("last_run_utc").AsDateTime2().Nullable()
                .WithColumn("last_status").AsString(20).Nullable()
                .WithColumn("owner_user").AsString(200).Nullable()
                .WithColumn("owner_permissions").AsString(4000).Nullable()     // what the creator could see, enforced on each run
                .WithColumn("owner_branches").AsString(2000).Nullable()
                .WithColumn("created_by").AsString(200).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable();
        if (!Schema.Schema("reports").Table("report_schedule").Index("ix_report_schedule_due").Exists())
            Create.Index("ix_report_schedule_due").OnTable("report_schedule").InSchema("reports").OnColumn("status").Ascending().OnColumn("next_run_utc").Ascending();

        if (!Schema.Schema("reports").Table("report_run").Exists())
            Create.Table("report_run").InSchema("reports")
                .WithColumn("run_id").AsInt64().PrimaryKey("pk_report_run").Identity()
                .WithColumn("report_kind").AsString(10).NotNullable()
                .WithColumn("report_key").AsString(60).NotNullable()
                .WithColumn("report_name").AsString(160).NotNullable()
                .WithColumn("schedule_id").AsInt64().Nullable()
                .WithColumn("trigger").AsString(10).NotNullable()              // manual | scheduled | export | print
                .WithColumn("executed_by").AsString(200).Nullable()
                .WithColumn("branch_id").AsInt64().Nullable()
                .WithColumn("period_from_utc").AsDateTime2().Nullable()
                .WithColumn("period_to_utc").AsDateTime2().Nullable()
                .WithColumn("started_at_utc").AsDateTime2().NotNullable()
                .WithColumn("duration_ms").AsInt32().NotNullable()
                .WithColumn("row_count").AsInt32().NotNullable()
                .WithColumn("status").AsString(10).NotNullable()               // success | failed
                .WithColumn("error").AsString(1000).Nullable()
                .WithColumn("format").AsString(5).Nullable()
                .WithColumn("file_name").AsString(200).Nullable()
                .WithColumn("file_bytes").AsBinary(int.MaxValue).Nullable()
                .WithColumn("email_status").AsString(10).Nullable()            // sent | partial | failed
                .WithColumn("email_detail").AsString(2000).Nullable()
                .WithColumn("params_json").AsString(4000).Nullable();
        if (!Schema.Schema("reports").Table("report_run").Index("ix_report_run_started").Exists())
            Create.Index("ix_report_run_started").OnTable("report_run").InSchema("reports").OnColumn("started_at_utc").Descending();

        /* Long periods across every branch. */
        if (!Schema.Schema("sales").Table("sale").Index("ix_sale_time").Exists())
            Create.Index("ix_sale_time").OnTable("sale").InSchema("sales").OnColumn("sold_at_utc").Descending();
        if (!Schema.Schema("sales").Table("credit_note").Index("ix_credit_note_time").Exists())
            Create.Index("ix_credit_note_time").OnTable("credit_note").InSchema("sales").OnColumn("issued_at_utc").Descending();
        if (!Schema.Schema("core").Table("stock_movement").Index("ix_stock_movement_time").Exists())
            Create.Index("ix_stock_movement_time").OnTable("stock_movement").InSchema("core").OnColumn("occurred_at_utc").Descending();

        /* Fixed constants only (no input reaches this SQL). */
        foreach (var (key, action, sensitivity) in Keys)
            Execute.Sql(string.Concat("INSERT INTO core.permission (permission_key, module, action, sensitivity) SELECT '", key, "', 'reports', '", action,
                "', '", sensitivity, "' WHERE NOT EXISTS (SELECT 1 FROM core.permission WHERE permission_key = '", key, "')"));
        foreach (var (role, key) in Grants)
            Execute.Sql(string.Concat("INSERT INTO core.role_permission (role_id, permission_key) SELECT '", role, "', '", key,
                "' WHERE EXISTS (SELECT 1 FROM core.role WHERE role_id = '", role, "') AND NOT EXISTS (SELECT 1 FROM core.role_permission WHERE role_id = '",
                role, "' AND permission_key = '", key, "')"));
    }

    public override void Down() { }
}
