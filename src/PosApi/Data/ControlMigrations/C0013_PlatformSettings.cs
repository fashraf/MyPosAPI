using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>control.platform_setting: small settings Ayn sets once for every client (e.g. the receipt QR size). Idempotent.</summary>
[Migration(13, "Control: platform settings")]
public sealed class C0013_PlatformSettings : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("platform_setting").Exists())
            Create.Table("platform_setting").InSchema("control")
                .WithColumn("setting_key").AsString(80).PrimaryKey("pk_platform_setting")
                .WithColumn("value").AsString(2000).NotNullable()
                .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
                .WithColumn("updated_by").AsString(200).Nullable();
    }

    public override void Down() => Delete.Table("platform_setting").InSchema("control");
}
