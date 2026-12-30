using FluentMigrator;

namespace PosApi.Data.Migrations;

/// <summary>
/// QA 2026-12-30 fixes. NQA-04: the cash part of a credit note (a refund split as it was paid, 5 card + 20 cash) so the
/// day's expected cash only counts cash handed back. Nullable: older notes fall back to refund_method / total_h.
/// Idempotent.
/// </summary>
[Migration(2026123001, "QA fixes: credit note cash part, audit times in UTC")]
public sealed class M2026123001_QaFixes : Migration
{
    public override void Up()
    {
        if (!Schema.Schema("sales").Table("credit_note").Column("cash_refund_h").Exists())
            Alter.Table("credit_note").InSchema("sales").AddColumn("cash_refund_h").AsInt64().Nullable();

        /* NQA-16 / NREP-08: audit times were written with CURRENT_TIMESTAMP, which stores the database session's local
           clock in this UTC column (screens then showed them 3 hours late). Shift what is already there to UTC once,
           using the same session time zone that wrote them; a UTC server needs nothing. New entries carry the UTC time
           from the API. */
        IfDatabase("Postgres").Execute.Sql(
            "UPDATE audit.audit_entry SET occurred_at_utc = (occurred_at_utc AT TIME ZONE current_setting('TimeZone')) AT TIME ZONE 'UTC' " +
            "WHERE current_setting('TimeZone') NOT IN ('UTC', 'Etc/UTC', 'GMT', 'Etc/GMT', 'Universal', 'Zulu')");
    }

    public override void Down() { }
}
