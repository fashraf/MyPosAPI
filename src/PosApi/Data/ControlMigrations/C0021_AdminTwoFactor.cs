using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Ayn two-step sign-in: an authenticator app (TOTP) for every administrator, Google sign-in as an alternative to a
/// password, and one fixed owner account. The first administrator (lowest id) becomes the owner. Adds columns only.
/// </summary>
[Migration(21, "Control: administrators get an authenticator, Google sign-in and a fixed owner")]
public sealed class C0021_AdminTwoFactor : Migration
{
    public override void Up()
    {
        var t = Schema.Schema("control").Table("admin_user");
        if (!t.Column("totp_secret").Exists()) Alter.Table("admin_user").InSchema("control").AddColumn("totp_secret").AsString(500).Nullable();
        if (!t.Column("totp_enabled").Exists()) Alter.Table("admin_user").InSchema("control").AddColumn("totp_enabled").AsBoolean().NotNullable().WithDefaultValue(false);
        if (!t.Column("totp_last_step").Exists()) Alter.Table("admin_user").InSchema("control").AddColumn("totp_last_step").AsInt64().Nullable();
        if (!t.Column("totp_enrolled_at_utc").Exists()) Alter.Table("admin_user").InSchema("control").AddColumn("totp_enrolled_at_utc").AsDateTime2().Nullable();
        if (!t.Column("recovery_codes").Exists()) Alter.Table("admin_user").InSchema("control").AddColumn("recovery_codes").AsString(2000).Nullable();
        if (!t.Column("sign_in_method").Exists()) Alter.Table("admin_user").InSchema("control").AddColumn("sign_in_method").AsString(20).NotNullable().WithDefaultValue("password");
        if (!t.Column("google_sub").Exists()) Alter.Table("admin_user").InSchema("control").AddColumn("google_sub").AsString(100).Nullable();
        if (!t.Column("is_owner").Exists())
        {
            Alter.Table("admin_user").InSchema("control").AddColumn("is_owner").AsBoolean().NotNullable().WithDefaultValue(false);
            Execute.Sql("UPDATE control.admin_user SET is_owner = TRUE WHERE admin_id = (SELECT MIN(admin_id) FROM control.admin_user)");
        }
    }

    public override void Down()
    {
        foreach (var c in new[] { "totp_secret", "totp_enabled", "totp_last_step", "totp_enrolled_at_utc", "recovery_codes", "sign_in_method", "google_sub", "is_owner" })
            if (Schema.Schema("control").Table("admin_user").Column(c).Exists()) Delete.Column(c).FromTable("admin_user").InSchema("control");
    }
}
