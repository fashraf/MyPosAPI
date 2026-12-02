using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Self sign-up, verified before anything is created:
/// - control.signup_request: what someone filled in (password already hashed, never stored as typed) and a hashed
///   emailed code. Only when the code is right is a client (its own database) created.
/// - control.tenant.created_via: where a client was made (ayn | web | app) and, for sign-ups, the request it came from.
/// - control.tenant.db_isolated: the client's database has its own login that can open only that database.
/// </summary>
[Migration(8, "Control: verified sign-up, client origin, database isolation")]
public sealed class C0008_SignUp : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("signup_request").Exists())
        {
            Create.Table("signup_request").InSchema("control")
                .WithColumn("request_id").AsString(40).PrimaryKey()
                .WithColumn("email").AsString(254).NotNullable()
                .WithColumn("phone").AsString(40).Nullable()
                .WithColumn("payload_json").AsString(int.MaxValue).NotNullable()
                .WithColumn("password_hash").AsString(200).NotNullable()
                .WithColumn("password_salt").AsString(64).NotNullable()
                .WithColumn("code_hash").AsString(200).NotNullable()
                .WithColumn("code_salt").AsString(64).NotNullable()
                .WithColumn("attempts").AsInt32().NotNullable().WithDefaultValue(0)
                .WithColumn("created_via").AsString(20).NotNullable()
                .WithColumn("ip_address").AsString(64).Nullable()
                .WithColumn("created_at_utc").AsDateTime2().NotNullable()
                .WithColumn("expires_at_utc").AsDateTime2().NotNullable()
                .WithColumn("completed_at_utc").AsDateTime2().Nullable()
                .WithColumn("superseded_at_utc").AsDateTime2().Nullable()
                .WithColumn("tenant_id").AsInt64().Nullable();
            Create.Index("ix_signup_request_email").OnTable("signup_request").InSchema("control").OnColumn("email").Ascending().OnColumn("created_at_utc").Descending();
        }
        var tenant = Schema.Schema("control").Table("tenant");
        if (!tenant.Column("created_via").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("created_via").AsString(20).Nullable();
        if (!tenant.Column("signup_request_id").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("signup_request_id").AsString(40).Nullable();
        if (!tenant.Column("db_isolated").Exists()) Alter.Table("tenant").InSchema("control").AddColumn("db_isolated").AsBoolean().NotNullable().WithDefaultValue(false);
    }

    public override void Down()
    {
        Delete.Column("db_isolated").Column("signup_request_id").Column("created_via").FromTable("tenant").InSchema("control");
        Delete.Table("signup_request").InSchema("control");
    }
}
