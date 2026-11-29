using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>The business logo in its own table, so it is kept on the server whatever mode the POS runs in.</summary>
[Migration(2026112901, "Business logo")]
public sealed class M2026112901_BusinessLogo : Migration
{
    public override void Up()
    {
        Create.Table("business_logo").InSchema("core")
            .WithColumn("logo_id").AsInt32().PrimaryKey("pk_business_logo")      // always 1: one logo per business
            .WithColumn("content_type").AsString(30).NotNullable()               // image/png | image/jpeg | image/webp
            .WithColumn("data_base64").AsString(int.MaxValue).NotNullable()
            .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
            .WithColumn("updated_by").AsString(100).Nullable();
    }

    public override void Down() => Delete.Table("business_logo").InSchema("core");
}
