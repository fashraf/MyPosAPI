using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>control.report_schedule.sections: what each scheduled report contains (comma list; empty = everything). Idempotent.</summary>
[Migration(12, "Control: report sections")]
public sealed class C0012_ReportSections : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("report_schedule").Column("sections").Exists())
            Alter.Table("report_schedule").InSchema("control").AddColumn("sections").AsString(600).Nullable();
    }

    public override void Down() => Delete.Column("sections").FromTable("report_schedule").InSchema("control");
}
