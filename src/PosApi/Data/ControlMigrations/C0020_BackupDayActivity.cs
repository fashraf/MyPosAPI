using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// The daily summary also reports reads and writes: the day's first snapshot keeps PostgreSQL's row-read and
/// row-write counters (pg_stat_database) next to the insert counter. Adds nullable columns only. Idempotent.
/// </summary>
[Migration(20, "Control: backup day snapshot keeps read and write counters")]
public sealed class C0020_BackupDayActivity : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("control").Table("backup_db_day").Column("reads_at_start").Exists())
            Alter.Table("backup_db_day").InSchema("control").AddColumn("reads_at_start").AsInt64().Nullable();
        if (!Schema.Schema("control").Table("backup_db_day").Column("writes_at_start").Exists())
            Alter.Table("backup_db_day").InSchema("control").AddColumn("writes_at_start").AsInt64().Nullable();
    }

    public override void Down()
    {
        foreach (var c in new[] { "reads_at_start", "writes_at_start" })
            if (Schema.Schema("control").Table("backup_db_day").Column(c).Exists()) Delete.Column(c).FromTable("backup_db_day").InSchema("control");
    }
}
