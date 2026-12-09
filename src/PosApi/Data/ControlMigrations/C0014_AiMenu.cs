using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// AI menu import, platform side: per-client switch and limits, every Claude call's cost (reserved before the call,
/// settled after), the processing queue the background worker takes jobs from, and one-time codes for dangerous admin
/// actions (menu deletion). Idempotent.
/// </summary>
[Migration(14, "Control: AI menu import")]
public sealed class C0014_AiMenu : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("ai_menu_client").Exists())
            Create.Table("ai_menu_client").InSchema("control")
                .WithColumn("tenant_id").AsInt64().PrimaryKey("pk_ai_menu_client")
                .WithColumn("enabled").AsBoolean().Nullable()                       // null = platform default
                .WithColumn("max_uploads").AsInt32().Nullable()                     // null = platform default (12)
                .WithColumn("monthly_budget_usd").AsDecimal(12, 4).Nullable()       // null = platform default
                .WithColumn("budget_override").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("warned_month").AsString(7).Nullable()                  // yyyy-MM the 80 % warning went out
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable();

        if (!Schema.Schema("control").Table("ai_usage").Exists())
        {
            Create.Table("ai_usage").InSchema("control")
                .WithColumn("usage_id").AsInt64().PrimaryKey("pk_ai_usage").Identity()
                .WithColumn("tenant_id").AsInt64().NotNullable()
                .WithColumn("upload_id").AsInt64().Nullable()
                .WithColumn("feature").AsString(40).NotNullable()                   // menu_import
                .WithColumn("month").AsString(7).NotNullable()                      // yyyy-MM (UTC)
                .WithColumn("status").AsString(20).NotNullable()                    // reserved | settled | released
                .WithColumn("model").AsString(80).NotNullable()
                .WithColumn("reserved_usd").AsDecimal(12, 6).NotNullable().WithDefaultValue(0)
                .WithColumn("estimated_usd").AsDecimal(12, 6).NotNullable().WithDefaultValue(0)
                .WithColumn("actual_usd").AsDecimal(12, 6).Nullable()
                .WithColumn("input_tokens").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("output_tokens").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("cache_read_tokens").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("cache_creation_tokens").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("pages").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("duration_ms").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("request_id").AsString(80).Nullable()
                .WithColumn("at_utc").AsDateTime2().NotNullable();
            Create.Index("ix_ai_usage_month").OnTable("ai_usage").InSchema("control").OnColumn("month").Ascending().OnColumn("tenant_id").Ascending();
        }

        if (!Schema.Schema("control").Table("menu_job").Exists())
        {
            Create.Table("menu_job").InSchema("control")
                .WithColumn("job_id").AsInt64().PrimaryKey("pk_menu_job").Identity()
                .WithColumn("tenant_id").AsInt64().NotNullable()
                .WithColumn("upload_id").AsInt64().NotNullable()
                .WithColumn("status").AsString(20).NotNullable()                    // queued | running | done | failed
                .WithColumn("attempts").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("next_at_utc").AsDateTime2().NotNullable()
                .WithColumn("locked_until_utc").AsDateTime2().Nullable()
                .WithColumn("last_error").AsString(1000).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable();
            Create.Index("ix_menu_job_status").OnTable("menu_job").InSchema("control").OnColumn("status").Ascending().OnColumn("next_at_utc").Ascending();
        }

        if (!Schema.Schema("control").Table("admin_otp").Exists())
            Create.Table("admin_otp").InSchema("control")
                .WithColumn("otp_id").AsInt64().PrimaryKey("pk_admin_otp").Identity()
                .WithColumn("admin_email").AsString(200).NotNullable()
                .WithColumn("purpose").AsString(40).NotNullable()                   // menu_delete
                .WithColumn("scope").AsString(120).NotNullable()                    // tenant:branch
                .WithColumn("code_hash").AsString(200).NotNullable()                // SHA-256 of salt + code; the code is never stored
                .WithColumn("salt").AsString(60).NotNullable()
                .WithColumn("expires_at_utc").AsDateTime2().NotNullable()
                .WithColumn("attempts").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("used_at_utc").AsDateTime2().Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable();

        /* One row everyone locks before reserving AI spend, so two calls at once cannot both pass the last dollar. */
        if (Schema.Schema("control").Table("platform_setting").Exists())
            Execute.Sql("INSERT INTO control.platform_setting (setting_key, value, updated_at_utc) " +
                        "SELECT 'ai.budget.lock', '0', CURRENT_TIMESTAMP WHERE NOT EXISTS (SELECT 1 FROM control.platform_setting WHERE setting_key = 'ai.budget.lock')");
    }

    public override void Down()
    {
        Delete.Table("admin_otp").InSchema("control");
        Delete.Table("menu_job").InSchema("control");
        Delete.Table("ai_usage").InSchema("control");
        Delete.Table("ai_menu_client").InSchema("control");
    }
}
