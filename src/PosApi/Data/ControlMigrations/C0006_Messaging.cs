using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Email (SMTP) and SMS accounts, set in Ayn. Row 0 = the platform default; a row per client either follows the
/// default or has its own account. Passwords and API keys are stored encrypted.
/// </summary>
[Migration(6, "Control: messaging accounts")]
public sealed class C0006_Messaging : Migration
{
    public override void Up()
    {
        Create.Table("messaging_profile").InSchema("control")
            .WithColumn("tenant_id").AsInt64().PrimaryKey("pk_messaging_profile")      // 0 = platform default
            .WithColumn("use_default").AsBoolean().NotNullable().WithDefaultValue(true)
            .WithColumn("email_enabled").AsBoolean().NotNullable().WithDefaultValue(false)
            .WithColumn("smtp_host").AsString(200).Nullable()
            .WithColumn("smtp_port").AsInt32().Nullable()
            .WithColumn("smtp_security").AsString(20).Nullable()                    // ssl | starttls | none
            .WithColumn("smtp_user").AsString(200).Nullable()
            .WithColumn("smtp_password_enc").AsString(2000).Nullable()
            .WithColumn("from_email").AsString(200).Nullable()
            .WithColumn("from_name").AsString(200).Nullable()
            .WithColumn("reply_to").AsString(200).Nullable()
            .WithColumn("sms_enabled").AsBoolean().NotNullable().WithDefaultValue(false)
            .WithColumn("sms_provider").AsString(30).Nullable()                     // taqnyat | unifonic | msegat
            .WithColumn("sms_sender").AsString(50).Nullable()
            .WithColumn("sms_user").AsString(100).Nullable()
            .WithColumn("sms_key_enc").AsString(2000).Nullable()
            .WithColumn("updated_at_utc").AsDateTime2().NotNullable()
            .WithColumn("updated_by").AsString(100).Nullable();
    }

    public override void Down() => Delete.Table("messaging_profile").InSchema("control");
}
