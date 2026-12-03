using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// ZATCA phase 2, per branch: the business profile (once), one device (EGS unit) per branch with its key, certificates
/// and invoice chain, every signed document with where it stands with ZATCA, and a log of every call to ZATCA.
/// </summary>
[Migration(2026120401, "ZATCA phase 2 per branch")]
public sealed class M2026120401_ZatcaPhase2 : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("core").Table("zatca_profile").Exists())
            Create.Table("zatca_profile").InSchema("core")
                .WithColumn("profile_id").AsInt32().PrimaryKey("pk_zatca_profile")          // always 1
                .WithColumn("details_json").AsString(int.MaxValue).NotNullable()           // seller names, VAT, CR, industry, 0 % reason
                .WithColumn("opted_out").AsBoolean().NotNullable().WithDefaultValue(false)  // "we are not registered with ZATCA"
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(120).Nullable();

        if (!Schema.Schema("core").Table("zatca_unit").Exists())
        {
            Create.Table("zatca_unit").InSchema("core")
                .WithColumn("branch_id").AsInt64().PrimaryKey("pk_zatca_unit")              // one device per branch
                .WithColumn("environment").AsString(20).NotNullable()                       // sandbox | simulation | production
                .WithColumn("invoice_types").AsString(4).NotNullable()                      // 0100 simplified, 1000 standard, 1100 both
                .WithColumn("details_json").AsString(int.MaxValue).NotNullable()            // address, device name, serial
                .WithColumn("step").AsString(20).NotNullable()                              // details | compliance | checks | live
                .WithColumn("private_key_enc").AsString(int.MaxValue).Nullable()
                .WithColumn("csr_pem").AsString(int.MaxValue).Nullable()
                .WithColumn("compliance_json_enc").AsString(int.MaxValue).Nullable()
                .WithColumn("production_json_enc").AsString(int.MaxValue).Nullable()
                .WithColumn("cert_expires_at_utc").AsDateTime2().Nullable()
                .WithColumn("checks_json").AsString(int.MaxValue).Nullable()                // compliance check results
                .WithColumn("icv").AsInt64().NotNullable().WithDefaultValue(0)              // last invoice counter used
                .WithColumn("last_hash").AsString(100).Nullable()                           // previous invoice hash (PIH)
                .WithColumn("live_since_utc").AsDateTime2().Nullable()
                .WithColumn("last_error_en").AsString(2000).Nullable()
                .WithColumn("last_error_ar").AsString(2000).Nullable()
                .WithColumn("failed_step").AsString(20).Nullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(120).Nullable();
        }

        if (!Schema.Schema("sales").Table("zatca_document").Exists())
        {
            Create.Table("zatca_document").InSchema("sales")
                .WithColumn("doc_id").AsInt64().PrimaryKey("pk_zatca_document").Identity()
                .WithColumn("doc_type").AsString(20).NotNullable()                          // invoice | credit_note
                .WithColumn("doc_no").AsInt64().NotNullable()                               // invoice no. or credit note no.
                .WithColumn("sale_id").AsInt64().NotNullable()
                .WithColumn("branch_id").AsInt64().NotNullable()
                .WithColumn("environment").AsString(20).NotNullable()
                .WithColumn("invoice_kind").AsString(12).NotNullable()                      // simplified | standard
                .WithColumn("uuid").AsString(40).Nullable()
                .WithColumn("icv").AsInt64().Nullable()
                .WithColumn("pih").AsString(100).Nullable()
                .WithColumn("hash").AsString(100).Nullable()
                .WithColumn("qr").AsString(int.MaxValue).Nullable()
                .WithColumn("xml").AsString(int.MaxValue).Nullable()
                .WithColumn("cleared_xml").AsString(int.MaxValue).Nullable()
                .WithColumn("source_json").AsString(int.MaxValue).Nullable()                // what was signed from (to sign later)
                .WithColumn("status").AsString(20).NotNullable()                            // unsigned | queued | sending | retrying | reported | cleared | warning | rejected | blocked
                .WithColumn("attempts").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("next_attempt_at_utc").AsDateTime2().Nullable()
                .WithColumn("issued_at_utc").AsDateTime2().NotNullable()
                .WithColumn("signed_at_utc").AsDateTime2().Nullable()
                .WithColumn("sent_at_utc").AsDateTime2().Nullable()
                .WithColumn("answered_at_utc").AsDateTime2().Nullable()
                .WithColumn("zatca_status").AsString(40).Nullable()                         // REPORTED, CLEARED, NOT_REPORTED …
                .WithColumn("warnings_json").AsString(int.MaxValue).Nullable()
                .WithColumn("errors_json").AsString(int.MaxValue).Nullable()
                .WithColumn("side").AsString(20).Nullable()                                 // ours | zatca | network | setup
                .WithColumn("message_en").AsString(2000).Nullable()
                .WithColumn("message_ar").AsString(2000).Nullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable();
            Create.Index("ux_zatca_document_doc").OnTable("zatca_document").InSchema("sales")
                .OnColumn("doc_type").Ascending().OnColumn("doc_no").Ascending().WithOptions().Unique();
            Create.Index("ix_zatca_document_status").OnTable("zatca_document").InSchema("sales")
                .OnColumn("status").Ascending().OnColumn("next_attempt_at_utc").Ascending();
            Create.Index("ix_zatca_document_branch").OnTable("zatca_document").InSchema("sales")
                .OnColumn("branch_id").Ascending().OnColumn("doc_id").Descending();
        }

        if (!Schema.Schema("core").Table("zatca_log").Exists())
        {
            Create.Table("zatca_log").InSchema("core")
                .WithColumn("log_id").AsInt64().PrimaryKey("pk_zatca_log").Identity()
                .WithColumn("at_utc").AsDateTime2().NotNullable()
                .WithColumn("branch_id").AsInt64().Nullable()
                .WithColumn("doc_id").AsInt64().Nullable()
                .WithColumn("doc_ref").AsString(60).Nullable()
                .WithColumn("action").AsString(30).NotNullable()                            // csid | check | production | report | clear | test | sign | setup
                .WithColumn("environment").AsString(20).Nullable()
                .WithColumn("method").AsString(10).Nullable()
                .WithColumn("url").AsString(400).Nullable()
                .WithColumn("request_text").AsString(int.MaxValue).Nullable()
                .WithColumn("response_text").AsString(int.MaxValue).Nullable()
                .WithColumn("http_status").AsInt32().Nullable()
                .WithColumn("duration_ms").AsInt32().Nullable()
                .WithColumn("outcome").AsString(12).NotNullable()                           // ok | warning | error
                .WithColumn("side").AsString(20).Nullable()
                .WithColumn("message_en").AsString(2000).Nullable()
                .WithColumn("message_ar").AsString(2000).Nullable()
                .WithColumn("actor").AsString(120).Nullable();
            Create.Index("ix_zatca_log_at").OnTable("zatca_log").InSchema("core").OnColumn("at_utc").Descending();
            Create.Index("ix_zatca_log_doc").OnTable("zatca_log").InSchema("core").OnColumn("doc_id").Ascending();
        }
    }

    public override void Down()
    {
        Delete.Table("zatca_log").InSchema("core");
        Delete.Table("zatca_document").InSchema("sales");
        Delete.Table("zatca_unit").InSchema("core");
        Delete.Table("zatca_profile").InSchema("core");
    }
}
