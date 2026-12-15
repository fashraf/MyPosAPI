using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Why a payment failed, kept with each step and on the invoice (a reason code from PaymentDiagnosis, the side whose
/// problem it is, the bank's answer code), how many times the customer tried, and why an invoice was cancelled.
/// Idempotent.
/// </summary>
[Migration(17, "Control: payment failure reasons, attempts, cancel reason")]
public sealed class C0017_PaymentDiagnosis : Migration
{
    public override void Up()
    {
        void Add(string table, string name, System.Action<FluentMigrator.Builders.Alter.Table.IAlterTableColumnAsTypeSyntax> type)
        {
            if (!Schema.Schema("control").Table(table).Column(name).Exists()) type(Alter.Table(table).InSchema("control").AddColumn(name));
        }
        Add("billing_event", "diag_code", c => c.AsString(40).Nullable());
        Add("billing_event", "diag_side", c => c.AsString(12).Nullable());
        Add("billing_event", "response_code", c => c.AsString(10).Nullable());
        Add("billing_invoice", "failure_code", c => c.AsString(40).Nullable());
        Add("billing_invoice", "failure_side", c => c.AsString(12).Nullable());
        Add("billing_invoice", "failed_at_utc", c => c.AsDateTime2().Nullable());
        Add("billing_invoice", "attempts", c => c.AsInt32().NotNullable().WithDefaultValue(0));
        Add("billing_invoice", "cancel_reason", c => c.AsString(200).Nullable());
    }

    public override void Down() { }
}
