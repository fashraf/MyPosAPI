namespace PosApi.Features.Billing;

/// <summary>
/// Why a subscription payment did not go through, whose side the problem is on, and the quick fix: for Ayn (support)
/// and, in plain words, for the business owner in POSMAIN.
///
/// Sides: customer (typed something wrong, cancelled, no money), bank (the card's bank refused or is down), setup
/// (our Moyasar settings: keys, test mode, methods, Apple Pay domains), moyasar (Moyasar answered with an error or
/// timed out), nazad (our own check refused it: wrong amount, payment for another invoice), none (not a failure).
/// </summary>
public sealed record Diagnosis(string Code, string Side, string Title, string Why, string Fix, string CustomerEn, string CustomerAr, bool Retry);

public static class PaymentDiagnosis
{
    /// <param name="message">Moyasar's message (source.message or the error text).</param>
    /// <param name="responseCode">The bank's ISO 8583 response code when Moyasar gives one (source.response_code).</param>
    /// <param name="method">creditcard, applepay, stcpay.</param>
    /// <param name="testMode">The secret key in use is a test key.</param>
    /// <param name="realCard">Moyasar knows the card's bank (issuer_name): a real card, not a test number.</param>
    /// <param name="httpStatus">Status of our call to Moyasar, when the failure is a call.</param>
    public static Diagnosis Explain(string? message, string? responseCode = null, string? method = null, bool testMode = false,
        bool realCard = false, int? httpStatus = null)
    {
        var m = (message ?? "").Trim();
        var low = m.ToLowerInvariant();
        bool Has(params string[] words) => words.Any(w => low.Contains(w, StringComparison.Ordinal));

        /* Our own call to Moyasar. */
        if (httpStatus == 401 || Has("refused the secret key", "invalid authorization credentials"))
            return Of("key_refused", testMode);
        if (httpStatus is >= 500 || Has("did not answer in time", "could not be reached"))
            return Of("moyasar_down", testMode);

        /* Our own checks (these protect money: never a customer's fault). */
        if (Has("is not for invoice"))
            return Of("other_invoice", testMode);
        if (Has("already used for another invoice"))
            return Of("payment_reused", testMode);
        if (Has("but the invoice is", "paid amount does not match"))
            return Of("amount_mismatch", testMode);

        /* STC Pay. */
        if (Has("invalid otp", "otp is invalid", "wrong otp"))
            return Of("otp_wrong", testMode);
        if (Has("otp expired", "otp has expired", "expired otp"))
            return Of("otp_expired", testMode);
        if (Has("cannot be confirmed, payment status failed"))
            return Of("retry_after_fail", testMode);

        /* 3-D Secure (the bank's verification page). */
        if (Has("3-d secure", "3ds", "authentication failed", "authentication was not", "cardholder not authenticated", "abandoned"))
            return Of("3ds_failed", testMode);

        /* Bank answer codes (ISO 8583, as Moyasar passes them). */
        var code = (responseCode ?? "").Trim();
        if ((code is "14" or "56" || Has("invalid card", "card not found", "no card record")) && testMode && realCard)
            return Of("real_card_in_test", testMode);
        if (code is "14" or "56" || Has("invalid card", "card not found", "no card record", "invalid card number"))
            return Of("card_invalid", testMode);
        if (code is "51" || Has("insufficient funds", "not sufficient funds"))
            return Of("no_funds", testMode);
        if (code is "54" || Has("expired card", "card expired"))
            return Of("card_expired", testMode);
        if (code is "55" || Has("incorrect pin"))
            return Of("pin_wrong", testMode);
        if (code is "61" or "65" || Has("exceeds", "limit exceeded", "withdrawal limit"))
            return Of("limit", testMode);
        if (code is "57" or "62" or "58" || Has("not permitted", "restricted card", "not allowed"))
            return Of("not_permitted", testMode);
        if (code is "05" || Has("do not honor", "do not honour"))
            return Of("do_not_honor", testMode);
        if (code is "91" or "96" or "68" || Has("issuer unavailable", "system malfunction", "timeout"))
            return Of("bank_down", testMode);

        /* Setup. */
        if (Has("domain", "merchant validation", "apple pay is not"))
            return Of("applepay_setup", testMode);
        if (Has("not enabled", "not activated", "unsupported", "not supported"))
            return Of("method_off", testMode);

        if (Has("declined"))
            return Of("declined", testMode);
        return Of("unknown", testMode);
    }

    /// <summary>The texts for a stored reason code (the timeline and invoices keep only the code).</summary>
    public static Diagnosis Of(string? code, bool testMode = false)
    {
        var d = All.TryGetValue(code ?? "", out var found) ? found : All["unknown"];
        return d.Code == "otp_wrong" && testMode
            ? d with { Why = "The code typed in the STC Pay step was wrong. In test mode use the test code from Moyasar's docs, not a real SMS." }
            : d;
    }

    static readonly Dictionary<string, Diagnosis> All = new()
    {
        ["key_refused"] = new("key_refused", "setup", "Moyasar refused our secret key",
                "The secret key saved in Ayn is wrong, cut short, from the other mode, or limited to another server IP in Moyasar.",
                "Ayn → Billing → Moyasar & rules → Remove keys, paste the full keys again, Save keys, Test connection. In Moyasar, check Allowed IPs.",
                "Online payment is unavailable right now. We have been told; please try again later.", "الدفع الإلكتروني غير متاح حالياً. تم إبلاغنا، يرجى المحاولة لاحقاً.", false),
        ["moyasar_down"] = new("moyasar_down", "moyasar", "Moyasar did not answer",
                "Moyasar's service timed out or returned a server error. The payment may still complete.",
                "Wait a minute, then press Check with Moyasar on the payment. If it repeats, check status.moyasar.com.",
                "The payment service is slow. Please wait a moment and check again.", "خدمة الدفع بطيئة. انتظر قليلاً ثم تحقق مرة أخرى.", true),
        ["other_invoice"] = new("other_invoice", "nazad", "Payment belongs to another invoice",
                "The payment's metadata or description names a different invoice. Nothing was activated.",
                "Open the other invoice in Ayn; if the customer paid the wrong one, activate by hand (Set plan) with a reason.",
                "This payment could not be matched. Please contact us.", "تعذر مطابقة هذه الدفعة. يرجى التواصل معنا.", false),
        ["payment_reused"] = new("payment_reused", "nazad", "Payment already used",
                "This Moyasar payment already paid another invoice. Nothing was activated twice.",
                "No action unless the customer complains; check the other invoice.", "This payment was already used.", "تم استخدام هذه الدفعة من قبل.", false),
        ["amount_mismatch"] = new("amount_mismatch", "nazad", "Paid amount differs from the invoice",
                "Moyasar's amount or currency is not the invoice's. Nothing was activated.",
                "Refund the payment in Moyasar, or activate by hand if the difference was agreed.",
                "The amount paid does not match. Please contact us.", "المبلغ المدفوع غير مطابق. يرجى التواصل معنا.", false),
        ["otp_wrong"] = new("otp_wrong", "customer", "Wrong STC Pay code",
                "The customer typed the wrong STC Pay code from the SMS.",
                "Pay again and type the new code from the SMS carefully (it expires in a few minutes).",
                "The STC Pay code was wrong. Please try again with the new code from the SMS.", "رمز STC Pay غير صحيح. أعد المحاولة بالرمز الجديد من الرسالة.", true),
        ["otp_expired"] = new("otp_expired", "customer", "STC Pay code expired", "The STC Pay code was typed too late.",
                "Pay again and type the code within the time shown.", "The STC Pay code expired. Please try again.", "انتهت صلاحية رمز STC Pay. أعد المحاولة.", true),
        ["retry_after_fail"] = new("retry_after_fail", "customer", "Second try on a failed payment",
                "The form tried to confirm a payment that had already failed (a repeat press). Harmless.",
                "None. The customer starts a new payment.", "This attempt already failed. Please start a new payment.", "هذه المحاولة فشلت مسبقاً. ابدأ دفعة جديدة.", true),
        ["3ds_failed"] = new("3ds_failed", "customer", "Bank verification not completed",
                "The customer did not finish the bank's verification (OTP from the bank), closed it, or typed it wrong.",
                "Pay again and complete the bank's verification page.",
                "The bank verification was not completed. Please try again.", "لم يكتمل تحقق البنك. يرجى المحاولة مرة أخرى.", true),
        ["real_card_in_test"] = new("real_card_in_test", "setup", "Real card used in test mode",
                "Our Moyasar keys are TEST keys, and test mode only accepts Moyasar's test card numbers. The bank never saw this card.",
                "To test: use Moyasar's test cards (e.g. 4111 1111 1111 1111). To take real money: switch Ayn to the LIVE keys.",
                "Online payment is in test mode. Please contact us.", "الدفع الإلكتروني في وضع الاختبار. يرجى التواصل معنا.", false),
        ["card_invalid"] = new("card_invalid", "customer", "Card number not recognised",
                "The bank does not recognise this card (typo in the number, an old card, or a card not enabled for online payments).",
                "Check the card number and expiry, or use another card. Prepaid cards often need online payments switched on in the bank's app.",
                "The card was not recognised. Check the number or use another card.", "لم يتم التعرف على البطاقة. تحقق من الرقم أو استخدم بطاقة أخرى.", true),
        ["no_funds"] = new("no_funds", "customer", "Not enough money on the card", "The card's balance or limit is too low for this amount.",
                "Top up the card or use another one.", "Not enough balance on the card. Use another card or top up.", "الرصيد غير كافٍ. استخدم بطاقة أخرى أو اشحن البطاقة.", true),
        ["card_expired"] = new("card_expired", "customer", "Card expired", "The card's expiry date has passed or was typed wrong.",
                "Check the expiry date or use another card.", "The card has expired. Use another card.", "البطاقة منتهية. استخدم بطاقة أخرى.", true),
        ["pin_wrong"] = new("pin_wrong", "customer", "Wrong PIN or code", "The bank refused the PIN or security code.",
                "Try again carefully or use another card.", "Wrong card code. Please try again.", "رمز البطاقة غير صحيح. أعد المحاولة.", true),
        ["limit"] = new("limit", "customer", "Card limit reached", "The card's daily or online limit is reached.",
                "Raise the limit in the bank's app, try tomorrow, or use another card.", "Your card's limit is reached. Use another card.", "تم بلوغ حد البطاقة. استخدم بطاقة أخرى.", true),
        ["not_permitted"] = new("not_permitted", "bank", "Bank blocks this kind of payment",
                "The card's bank does not allow online or this merchant type (often prepaid or new cards).",
                "Enable online payments in the bank's app, or use another card.", "Your bank blocked this payment. Enable online payments or use another card.", "رفض البنك هذه العملية. فعّل الدفع الإلكتروني أو استخدم بطاقة أخرى.", true),
        ["do_not_honor"] = new("do_not_honor", "bank", "Bank declined without a reason",
                "The card's bank refused the payment (often its fraud check).", "Call the bank or use another card.",
                "Your bank declined the payment. Contact your bank or use another card.", "رفض البنك الدفع. تواصل مع البنك أو استخدم بطاقة أخرى.", true),
        ["bank_down"] = new("bank_down", "bank", "Card's bank unavailable", "The bank's system did not answer.",
                "Wait a few minutes and try again.", "Your bank is not responding. Please try again in a few minutes.", "البنك لا يستجيب. أعد المحاولة بعد دقائق.", true),
        ["applepay_setup"] = new("applepay_setup", "setup", "Apple Pay not set up for this address",
                "The address the customer paid from is not registered under Apple Pay Domains in Moyasar.",
                "Moyasar → Settings → Apple Pay Domains: add this address and validate; paste the file in Ayn.",
                "Apple Pay is not available here yet. Please use mada or a card.", "Apple Pay غير متاح هنا حالياً. استخدم مدى أو البطاقة.", false),
        ["method_off"] = new("method_off", "setup", "Payment method not enabled", "This method or card network is not enabled on our Moyasar account.",
                "Enable it in Moyasar (or ask Moyasar support), or untick it in Ayn → How customers pay.",
                "This payment method is unavailable. Please use another one.", "طريقة الدفع غير متاحة. استخدم طريقة أخرى.", false),
        ["declined"] = new("declined", "bank", "Declined by the bank", "The bank declined it (see the bank code in the payment).",
                "Try another card; if many customers see this, check the Moyasar dashboard.", "The payment was declined. Please use another card.", "تم رفض الدفع. استخدم بطاقة أخرى.", true),
        ["unknown"] = new("unknown", "moyasar", "Payment not completed", "Moyasar's message is shown in the payment's steps.",
            "Open the payment in the Moyasar dashboard with the payment id shown here.", "The payment did not go through. Please try again.", "لم تتم عملية الدفع. يرجى المحاولة مرة أخرى.", true),
    };

    /// <summary>Plain words for each side, for tables.</summary>
    public static string SideName(string side) => side switch
    {
        "customer" => "Customer", "bank" => "Card's bank", "setup" => "Our setup", "moyasar" => "Moyasar", "nazad" => "Nazad check", _ => side,
    };
}
