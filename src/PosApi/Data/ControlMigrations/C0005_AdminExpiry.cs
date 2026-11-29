using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>Ayn administrators can be given an end date; after it they can no longer sign in.</summary>
[Migration(5, "Control: administrator expiry")]
public sealed class C0005_AdminExpiry : Migration
{
    public override void Up() => Alter.Table("admin_user").InSchema("control").AddColumn("expires_on").AsDate().Nullable();
    public override void Down() => Delete.Column("expires_on").FromTable("admin_user").InSchema("control");
}
