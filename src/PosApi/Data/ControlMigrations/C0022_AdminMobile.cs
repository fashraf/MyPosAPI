using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>Administrators keep a mobile number (editable in Ayn → Administrators). Adds one nullable column.</summary>
[Migration(22, "Control: administrators have a mobile number")]
public sealed class C0022_AdminMobile : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("admin_user").Column("mobile").Exists())
            Alter.Table("admin_user").InSchema("control").AddColumn("mobile").AsString(30).Nullable();
    }

    public override void Down()
    {
        if (Schema.Schema("control").Table("admin_user").Column("mobile").Exists()) Delete.Column("mobile").FromTable("admin_user").InSchema("control");
    }
}
