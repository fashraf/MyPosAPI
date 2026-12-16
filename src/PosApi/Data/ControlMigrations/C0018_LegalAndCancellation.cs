using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Terms of use and the cancellation policy as versioned documents edited in Ayn (Arabic and English text, a ten-point
/// summary), who accepted which version and when, subscription cancellations, and refunds back to the card or wallet
/// the client paid with (numbered 900001+). Idempotent.
/// </summary>
[Migration(18, "Control: legal documents, acceptances, cancellations, refunds")]
public sealed class C0018_LegalAndCancellation : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("legal_doc").Exists())
        {
            Create.Table("legal_doc").InSchema("control")
                .WithColumn("doc_id").AsInt64().PrimaryKey("pk_legal_doc").Identity()
                .WithColumn("kind").AsString(20).NotNullable()                 // terms | cancellation
                .WithColumn("version").AsString(20).NotNullable()              // 1.0, 1.1 …
                .WithColumn("status").AsString(12).NotNullable()               // draft | published | archived
                .WithColumn("title_en").AsString(200).NotNullable()
                .WithColumn("title_ar").AsString(200).NotNullable()
                .WithColumn("body_en").AsString(int.MaxValue).NotNullable()    // simple markdown: ## headings, paragraphs, 1. lists
                .WithColumn("body_ar").AsString(int.MaxValue).NotNullable()
                .WithColumn("summary_json").AsString(int.MaxValue).Nullable()  // [{ icon, en, ar, titleEn, titleAr }] × 10
                .WithColumn("change_note").AsString(400).Nullable()
                .WithColumn("require_accept").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("published_at_utc").AsDateTime2().Nullable()
                .WithColumn("published_by").AsString(200).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable();
            Create.Index("ix_legal_doc_kind").OnTable("legal_doc").InSchema("control").OnColumn("kind").Ascending().OnColumn("status").Ascending();
        }

        if (!Schema.Schema("control").Table("legal_acceptance").Exists())
        {
            Create.Table("legal_acceptance").InSchema("control")
                .WithColumn("acceptance_id").AsInt64().PrimaryKey("pk_legal_acceptance").Identity()
                .WithColumn("tenant_id").AsInt64().NotNullable()
                .WithColumn("user_id").AsInt64().NotNullable()                 // the business user (tenant database)
                .WithColumn("username").AsString(200).Nullable()
                .WithColumn("doc_id").AsInt64().NotNullable()
                .WithColumn("kind").AsString(20).NotNullable()
                .WithColumn("version").AsString(20).NotNullable()
                .WithColumn("accepted_at_utc").AsDateTime2().NotNullable()
                .WithColumn("ip").AsString(64).Nullable()
                .WithColumn("user_agent").AsString(300).Nullable();
            Create.Index("ux_legal_acceptance").OnTable("legal_acceptance").InSchema("control")
                .OnColumn("tenant_id").Ascending().OnColumn("user_id").Ascending().OnColumn("doc_id").Ascending().WithOptions().Unique();
        }

        if (!Schema.Schema("control").Table("billing_cancellation").Exists())
        {
            Create.Table("billing_cancellation").InSchema("control")
                .WithColumn("cancel_id").AsInt64().PrimaryKey("pk_billing_cancellation").Identity()
                .WithColumn("tenant_id").AsInt64().NotNullable()
                .WithColumn("mode").AsString(12).NotNullable()                 // now | period_end
                .WithColumn("status").AsString(12).NotNullable()               // scheduled | done | undone
                .WithColumn("plan_code").AsString(40).Nullable()
                .WithColumn("cycle").AsString(10).Nullable()
                .WithColumn("reason").AsString(40).Nullable()
                .WithColumn("comment").AsString(1000).Nullable()
                .WithColumn("refund_h").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("fee_h").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("quote_json").AsString(int.MaxValue).Nullable()    // the quote the client saw and confirmed
                .WithColumn("requested_by").AsString(200).Nullable()
                .WithColumn("requested_at_utc").AsDateTime2().NotNullable()
                .WithColumn("effective_at_utc").AsDateTime2().Nullable()
                .WithColumn("undone_at_utc").AsDateTime2().Nullable();
            Create.Index("ix_billing_cancellation_tenant").OnTable("billing_cancellation").InSchema("control").OnColumn("tenant_id");
        }

        if (!Schema.Schema("control").Table("billing_refund").Exists())
        {
            Create.Table("billing_refund").InSchema("control")
                .WithColumn("refund_id").AsInt64().PrimaryKey("pk_billing_refund").Identity()
                .WithColumn("refund_no").AsInt64().Nullable()                  // 900001+ (given inside the transaction)
                .WithColumn("cancel_id").AsInt64().Nullable()
                .WithColumn("tenant_id").AsInt64().NotNullable()
                .WithColumn("invoice_id").AsInt64().NotNullable()
                .WithColumn("payment_id").AsString(80).Nullable()
                .WithColumn("method").AsString(20).Nullable()
                .WithColumn("masked").AsString(40).Nullable()
                .WithColumn("amount_h").AsInt64().NotNullable()
                .WithColumn("status").AsString(16).NotNullable()               // review | processing | refunded | failed | rejected | manual
                .WithColumn("message").AsString(500).Nullable()
                .WithColumn("decided_by").AsString(200).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("done_at_utc").AsDateTime2().Nullable();
            Create.Index("ix_billing_refund_tenant").OnTable("billing_refund").InSchema("control").OnColumn("tenant_id");
            Create.Index("ix_billing_refund_status").OnTable("billing_refund").InSchema("control").OnColumn("status");
        }

        if (!Schema.Schema("control").Table("tenant").Column("cancel_at_period_end").Exists())
            Alter.Table("tenant").InSchema("control").AddColumn("cancel_at_period_end").AsBoolean().NotNullable().WithDefaultValue(false);
        if (!Schema.Schema("control").Table("billing_invoice").Column("refunded_h").Exists())
            Alter.Table("billing_invoice").InSchema("control").AddColumn("refunded_h").AsInt64().NotNullable().WithDefaultValue(0);
    }

    public override void Down() { }
}
