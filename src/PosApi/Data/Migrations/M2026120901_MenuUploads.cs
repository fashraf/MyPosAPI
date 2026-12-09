using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// AI menu import, per client: one row per import (a batch: photos, a PDF, an Excel file or manual rows), one row per
/// uploaded file with its whole processing log (the spec's MenuUpload_Log), the file itself, and every field a person
/// changed after the AI read it. The AI output is kept as it came back and never overwritten. Idempotent.
/// </summary>
[Migration(2026120901, "AI menu import: batches, upload log, files, corrections")]
public sealed class M2026120901_MenuUploads : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("core").Table("menu_import").Exists())
            Create.Table("menu_import").InSchema("core")
                .WithColumn("batch_id").AsInt64().PrimaryKey("pk_menu_import")
                .WithColumn("branch_id").AsInt64().Nullable()
                .WithColumn("import_type").AsString(20).NotNullable()              // product | service
                .WithColumn("method").AsString(20).NotNullable()                   // image | pdf | camera | excel | manual
                .WithColumn("status").AsString(20).NotNullable()                   // processing | review | imported | failed | cancelled
                .WithColumn("created_by").AsString(200).Nullable()
                .WithColumn("created_by_admin").AsBoolean().NotNullable().WithDefaultValue(false)
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("draft_json").AsString(int.MaxValue).Nullable()        // the review as last saved by the person
                .WithColumn("final_json").AsString(int.MaxValue).Nullable()        // exactly what was imported
                .WithColumn("result_json").AsString(int.MaxValue).Nullable()       // counts and ids created
                .WithColumn("approved_by").AsString(200).Nullable()
                .WithColumn("approved_at_utc").AsDateTime2().Nullable()
                .WithColumn("imported_at_utc").AsDateTime2().Nullable()
                .WithColumn("request_id").AsString(80).Nullable();                 // idempotency key of the confirm call

        if (!Schema.Schema("core").Table("menu_upload").Exists())
        {
            Create.Table("menu_upload").InSchema("core")
                .WithColumn("upload_id").AsInt64().PrimaryKey("pk_menu_upload")
                .WithColumn("batch_id").AsInt64().NotNullable()
                .WithColumn("file_no").AsInt32().NotNullable().WithDefaultValue(1)    // 1, 2, … within the batch
                .WithColumn("branch_id").AsInt64().Nullable()
                .WithColumn("file_id").AsString(40).NotNullable()                  // random, used in file URLs
                .WithColumn("file_name").AsString(200).NotNullable()
                .WithColumn("file_type").AsString(60).NotNullable()                // MIME type
                .WithColumn("file_size").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("page_count").AsInt32().NotNullable().WithDefaultValue(1)
                .WithColumn("import_type").AsString(20).NotNullable()
                .WithColumn("upload_method").AsString(20).NotNullable()
                .WithColumn("counts_to_allowance").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("uploaded_by").AsString(200).Nullable()
                .WithColumn("uploaded_at_utc").AsDateTime2().NotNullable()
                .WithColumn("processing_started_at_utc").AsDateTime2().Nullable()
                .WithColumn("processing_completed_at_utc").AsDateTime2().Nullable()
                .WithColumn("processing_status").AsString(20).NotNullable()        // queued | processing | ready | failed | blocked
                .WithColumn("stage").AsString(30).NotNullable()                    // uploaded … ready (real steps only)
                .WithColumn("attempts").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("claude_model").AsString(80).Nullable()
                .WithColumn("input_tokens").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("output_tokens").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("cache_read_tokens").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("cache_creation_tokens").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("estimated_cost_usd").AsDecimal(12, 6).NotNullable().WithDefaultValue(0)
                .WithColumn("actual_cost_usd").AsDecimal(12, 6).Nullable()
                .WithColumn("duration_ms").AsInt64().NotNullable().WithDefaultValue(0)
                .WithColumn("extracted_category_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("extracted_item_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("extracted_variant_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("successful_item_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("failed_item_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("manually_corrected_count").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("extraction_confidence").AsDecimal(5, 4).Nullable()    // average of what the model reported
                .WithColumn("validation_errors").AsString(int.MaxValue).Nullable()
                .WithColumn("processing_error").AsString(2000).Nullable()
                .WithColumn("approved_by").AsString(200).Nullable()
                .WithColumn("approved_at_utc").AsDateTime2().Nullable()
                .WithColumn("imported_at_utc").AsDateTime2().Nullable()
                .WithColumn("prompt_version").AsString(20).Nullable()
                .WithColumn("extraction_schema_version").AsString(20).Nullable()
                .WithColumn("request_id").AsString(80).Nullable()                  // Anthropic request id
                .WithColumn("extraction_json").AsString(int.MaxValue).Nullable()   // AI output, never changed
                .WithColumn("raw_response_json").AsString(int.MaxValue).Nullable() // the model's tool answer as returned
                .WithColumn("file_deleted").AsBoolean().NotNullable().WithDefaultValue(false);
            Create.Index("ix_menu_upload_batch").OnTable("menu_upload").InSchema("core").OnColumn("batch_id");
        }

        if (!Schema.Schema("core").Table("menu_upload_file").Exists())
            Create.Table("menu_upload_file").InSchema("core")
                .WithColumn("upload_id").AsInt64().PrimaryKey("pk_menu_upload_file")
                .WithColumn("content").AsBinary(int.MaxValue).NotNullable();

        if (!Schema.Schema("core").Table("menu_correction").Exists())
        {
            Create.Table("menu_correction").InSchema("core")
                .WithColumn("correction_id").AsInt64().PrimaryKey("pk_menu_correction")
                .WithColumn("batch_id").AsInt64().NotNullable()
                .WithColumn("upload_id").AsInt64().Nullable()
                .WithColumn("item_key").AsString(40).NotNullable()
                .WithColumn("field").AsString(60).NotNullable()                    // nameEn, nameAr, price, category, variants, …
                .WithColumn("correction_type").AsString(20).NotNullable()          // changed | added | removed
                .WithColumn("original_value").AsString(4000).Nullable()
                .WithColumn("final_value").AsString(4000).Nullable()
                .WithColumn("confidence").AsDecimal(5, 4).Nullable()
                .WithColumn("corrected_by").AsString(200).Nullable()
                .WithColumn("corrected_at_utc").AsDateTime2().NotNullable();
            Create.Index("ix_menu_correction_batch").OnTable("menu_correction").InSchema("core").OnColumn("batch_id");
        }
    }

    public override void Down()
    {
        Delete.Table("menu_correction").InSchema("core");
        Delete.Table("menu_upload_file").InSchema("core");
        Delete.Table("menu_upload").InSchema("core");
        Delete.Table("menu_import").InSchema("core");
    }
}
