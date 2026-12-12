using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Subscriptions paid through Moyasar: plans with feature keys and price versions (a customer keeps the price they
/// signed up at while they keep renewing), invoices sent to Moyasar, coupons, per-client discounts, and reminder
/// rules with a log so each reminder goes out once. Existing clients are moved onto the new plans by
/// BillingLaunch at start-up (once). Idempotent.
/// </summary>
[Migration(15, "Control: billing (plans, prices, invoices, coupons, discounts, reminders)")]
public sealed class C0015_Billing : Migration
{
    public override void Up()
    {
        var plan = Schema.Schema("control").Table("plan");
        if (!plan.Column("name_ar").Exists()) Alter.Table("plan").InSchema("control").AddColumn("name_ar").AsString(120).Nullable();
        if (!plan.Column("feature_keys").Exists()) Alter.Table("plan").InSchema("control").AddColumn("feature_keys").AsString(2000).Nullable();
        if (!plan.Column("description").Exists()) Alter.Table("plan").InSchema("control").AddColumn("description").AsString(400).Nullable();
        if (!plan.Column("description_ar").Exists()) Alter.Table("plan").InSchema("control").AddColumn("description_ar").AsString(400).Nullable();
        if (!plan.Column("is_public").Exists()) Alter.Table("plan").InSchema("control").AddColumn("is_public").AsBoolean().NotNullable().WithDefaultValue(false);

        var tenant = Schema.Schema("control").Table("tenant");
        if (!tenant.Column("locked_price_h").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("locked_price_h").AsInt64().Nullable();
        if (!tenant.Column("locked_cycle").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("locked_cycle").AsString(10).Nullable();
        if (!tenant.Column("discount_pct").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("discount_pct").AsDecimal(5, 2).Nullable();
        if (!tenant.Column("discount_price_h").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("discount_price_h").AsInt64().Nullable();
        if (!tenant.Column("discount_ends_utc").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("discount_ends_utc").AsDateTime2().Nullable();
        if (!tenant.Column("discount_note").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("discount_note").AsString(300).Nullable();

        if (!Schema.Schema("control").Table("plan_price").Exists())
            Create.Table("plan_price").InSchema("control")
                .WithColumn("price_id").AsInt64().PrimaryKey("pk_plan_price").Identity()
                .WithColumn("plan_code").AsString(40).NotNullable()
                .WithColumn("monthly_h").AsInt64().Nullable()
                .WithColumn("annual_h").AsInt64().Nullable()
                .WithColumn("effective_from_utc").AsDateTime2().NotNullable()
                .WithColumn("created_by").AsString(200).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable();

        if (!Schema.Schema("control").Table("billing_invoice").Exists())
        {
            Create.Table("billing_invoice").InSchema("control")
                .WithColumn("invoice_id").AsInt64().PrimaryKey("pk_billing_invoice").Identity()
                .WithColumn("tenant_id").AsInt64().NotNullable()
                .WithColumn("plan_code").AsString(40).NotNullable()
                .WithColumn("cycle").AsString(10).NotNullable()                       // monthly | annual
                .WithColumn("list_price_h").AsInt64().NotNullable()                   // price before any discount
                .WithColumn("locked_price_h").AsInt64().NotNullable()                 // the price this customer keeps
                .WithColumn("client_discount_h").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("coupon_code").AsString(40).Nullable()
                .WithColumn("coupon_discount_h").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("credit_h").AsInt64().NotNullable().WithDefaultValue(0)   // unused days of the plan being replaced
                .WithColumn("bonus_days").AsInt32().NotNullable().WithDefaultValue(0) // credit left after paying for the new plan, as days on it
                .WithColumn("amount_h").AsInt64().NotNullable()                       // what the customer pays
                .WithColumn("status").AsString(20).NotNullable()                      // pending | paid | expired | failed | cancelled
                .WithColumn("callback_token").AsString(64).NotNullable()
                .WithColumn("moyasar_invoice_id").AsString(80).Nullable()
                .WithColumn("moyasar_url").AsString(400).Nullable()
                .WithColumn("moyasar_payment_id").AsString(80).Nullable()
                .WithColumn("period_start_utc").AsDateTime2().Nullable()
                .WithColumn("period_end_utc").AsDateTime2().Nullable()
                .WithColumn("created_by").AsString(200).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("paid_at_utc").AsDateTime2().Nullable()
                .WithColumn("error").AsString(500).Nullable();
            Create.Index("ix_billing_invoice_tenant").OnTable("billing_invoice").InSchema("control").OnColumn("tenant_id");
            Create.Index("ix_billing_invoice_moyasar").OnTable("billing_invoice").InSchema("control").OnColumn("moyasar_invoice_id");
        }

        if (!Schema.Schema("control").Table("coupon").Exists())
            Create.Table("coupon").InSchema("control")
                .WithColumn("code").AsString(40).PrimaryKey("pk_coupon")
                .WithColumn("kind").AsString(10).NotNullable()                        // percent | amount
                .WithColumn("value").AsDecimal(12, 2).NotNullable()                   // percent, or SAR
                .WithColumn("plans").AsString(400).Nullable()                         // JSON list; empty = every paid plan
                .WithColumn("cycles").AsString(40).Nullable()                         // JSON list; empty = both
                .WithColumn("starts_utc").AsDateTime2().Nullable()
                .WithColumn("expires_utc").AsDateTime2().Nullable()
                .WithColumn("max_uses").AsInt32().Nullable()
                .WithColumn("used").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("once_per_client").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("is_active").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("note").AsString(300).Nullable()
                .WithColumn("created_by").AsString(200).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable();

        if (!Schema.Schema("control").Table("coupon_use").Exists())
            Create.Table("coupon_use").InSchema("control")
                .WithColumn("use_id").AsInt64().PrimaryKey("pk_coupon_use").Identity()
                .WithColumn("code").AsString(40).NotNullable()
                .WithColumn("tenant_id").AsInt64().NotNullable()
                .WithColumn("invoice_id").AsInt64().NotNullable()
                .WithColumn("discount_h").AsInt64().NotNullable()
                .WithColumn("at_utc").AsDateTime2().NotNullable();

        if (!Schema.Schema("control").Table("reminder_rule").Exists())
            Create.Table("reminder_rule").InSchema("control")
                .WithColumn("rule_id").AsInt64().PrimaryKey("pk_reminder_rule").Identity()
                .WithColumn("kind").AsString(30).NotNullable()                        // trial_ending | expiring | expired | sales_cap | no_login
                .WithColumn("offset_value").AsInt32().NotNullable()                   // days before/after, %, or days without sign-in
                .WithColumn("channels").AsString(100).NotNullable()                   // JSON: email, sms, ayn
                .WithColumn("enabled").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("title_en").AsString(200).NotNullable()
                .WithColumn("title_ar").AsString(200).NotNullable()
                .WithColumn("body_en").AsString(1000).NotNullable()
                .WithColumn("body_ar").AsString(1000).NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable();

        if (!Schema.Schema("control").Table("reminder_log").Exists())
        {
            Create.Table("reminder_log").InSchema("control")
                .WithColumn("log_id").AsInt64().PrimaryKey("pk_reminder_log").Identity()
                .WithColumn("rule_id").AsInt64().NotNullable()
                .WithColumn("tenant_id").AsInt64().NotNullable()
                .WithColumn("period_key").AsString(60).NotNullable()                  // once per rule, client and period
                .WithColumn("channels").AsString(200).Nullable()                      // what was sent, with results
                .WithColumn("at_utc").AsDateTime2().NotNullable();
            Create.Index("ux_reminder_log").OnTable("reminder_log").InSchema("control")
                .OnColumn("rule_id").Ascending().OnColumn("tenant_id").Ascending().OnColumn("period_key").Ascending().WithOptions().Unique();
        }
    }

    public override void Down()
    {
        Delete.Table("reminder_log").InSchema("control");
        Delete.Table("reminder_rule").InSchema("control");
        Delete.Table("coupon_use").InSchema("control");
        Delete.Table("coupon").InSchema("control");
        Delete.Table("billing_invoice").InSchema("control");
        Delete.Table("plan_price").InSchema("control");
    }
}
