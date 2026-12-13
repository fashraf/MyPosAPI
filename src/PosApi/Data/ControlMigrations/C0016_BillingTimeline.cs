using FluentMigrator;

namespace PosApi.Data.ControlMigrations;

/// <summary>
/// Subscription payments, step by step: every request we send to Moyasar and its answer, every webhook, the customer's
/// return from the payment page, checks and errors, each with the ids from both sides (our invoice and receipt number,
/// Moyasar's invoice and payment ids, the card network's reference and authorisation code). Plus the receipt number
/// and payment details on the invoice itself. Idempotent.
/// </summary>
[Migration(16, "Control: billing payment timeline, receipt numbers, payment method details")]
public sealed class C0016_BillingTimeline : Migration
{
    public override void Up()
    {
        var inv = Schema.Schema("control").Table("billing_invoice");
        void Add(string name, System.Action<FluentMigrator.Builders.Alter.Table.IAlterTableColumnAsTypeSyntax> type)
        {
            if (!inv.Column(name).Exists()) type(Alter.Table("billing_invoice").InSchema("control").AddColumn(name));
        }
        Add("receipt_no", c => c.AsInt64().Nullable());                 // our receipt number, 800001 and up, given when paid
        Add("checkout_mode", c => c.AsString(10).Nullable());           // form (cards / mada / Apple Pay / STC Pay on our page) | invoice (Moyasar's page)
        Add("payment_method", c => c.AsString(20).Nullable());          // creditcard | applepay | stcpay
        Add("card_brand", c => c.AsString(30).Nullable());              // mada | visa | mastercard | amex
        Add("card_masked", c => c.AsString(40).Nullable());             // 4111-11XX-XXXX-1111 as Moyasar gives it
        Add("gateway_reference", c => c.AsString(80).Nullable());       // the bank's reference number (RRN)
        Add("auth_code", c => c.AsString(40).Nullable());
        Add("fee_h", c => c.AsInt64().Nullable());
        Add("last_message", c => c.AsString(500).Nullable());           // Moyasar's last message (e.g. "Insufficient funds")

        /* Not unique at the index (SQL Server allows one NULL only); the number is given inside the paying transaction. */
        if (!Schema.Schema("control").Table("billing_invoice").Index("ix_billing_invoice_receipt").Exists())
            Create.Index("ix_billing_invoice_receipt").OnTable("billing_invoice").InSchema("control").OnColumn("receipt_no");
        if (!Schema.Schema("control").Table("billing_invoice").Index("ix_billing_invoice_payment").Exists())
            Create.Index("ix_billing_invoice_payment").OnTable("billing_invoice").InSchema("control").OnColumn("moyasar_payment_id");

        if (!Schema.Schema("control").Table("billing_event").Exists())
        {
            Create.Table("billing_event").InSchema("control")
                .WithColumn("event_id").AsInt64().PrimaryKey("pk_billing_event").Identity()
                .WithColumn("invoice_id").AsInt64().Nullable()
                .WithColumn("tenant_id").AsInt64().Nullable()
                .WithColumn("at_utc").AsDateTime2().NotNullable()
                .WithColumn("side").AsString(12).NotNullable()          // nazad | moyasar | customer
                .WithColumn("kind").AsString(40).NotNullable()          // checkout.created, moyasar.request, moyasar.response, customer.returned, webhook, activated, error …
                .WithColumn("ok").AsBoolean().NotNullable().WithDefaultValue(true)
                .WithColumn("http_status").AsInt32().Nullable()
                .WithColumn("moyasar_invoice_id").AsString(80).Nullable()
                .WithColumn("moyasar_payment_id").AsString(80).Nullable()
                .WithColumn("payment_status").AsString(20).Nullable()
                .WithColumn("payment_method").AsString(20).Nullable()
                .WithColumn("card_brand").AsString(30).Nullable()
                .WithColumn("card_masked").AsString(40).Nullable()
                .WithColumn("gateway_reference").AsString(80).Nullable()
                .WithColumn("auth_code").AsString(40).Nullable()
                .WithColumn("amount_h").AsInt64().Nullable()
                .WithColumn("message").AsString(500).Nullable()
                .WithColumn("detail").AsString(8000).Nullable()         // the request or answer, secrets removed
                .WithColumn("actor").AsString(200).Nullable();
            Create.Index("ix_billing_event_invoice").OnTable("billing_event").InSchema("control").OnColumn("invoice_id");
            Create.Index("ix_billing_event_at").OnTable("billing_event").InSchema("control").OnColumn("at_utc");
        }
    }

    public override void Down() { }
}
