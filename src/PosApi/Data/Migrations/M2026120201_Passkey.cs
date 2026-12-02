using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// Quick sign-in on the till: the person types their username or mobile, then a 4-digit passkey. Stored hashed (per
/// person, like the password). Five wrong tries lock the passkey for 15 minutes.
/// </summary>
[Migration(2026120201, "Passkey sign-in")]
public sealed class M2026120201_Passkey : Migration
{
    public override void Up()
    {
        var t = Schema.Schema("core").Table("app_user");
        if (!t.Column("passkey_hash").Exists()) Alter.Table("app_user").InSchema("core").AddColumn("passkey_hash").AsString(200).Nullable();
        if (!t.Column("passkey_salt").Exists()) Alter.Table("app_user").InSchema("core").AddColumn("passkey_salt").AsString(64).Nullable();
        if (!t.Column("passkey_failures").Exists()) Alter.Table("app_user").InSchema("core").AddColumn("passkey_failures").AsInt32().NotNullable().WithDefaultValue(0);
        if (!t.Column("passkey_locked_until_utc").Exists()) Alter.Table("app_user").InSchema("core").AddColumn("passkey_locked_until_utc").AsDateTime2().Nullable();
    }

    public override void Down()
    {
        Delete.Column("passkey_locked_until_utc").Column("passkey_failures").Column("passkey_salt").Column("passkey_hash").FromTable("app_user").InSchema("core");
    }
}
