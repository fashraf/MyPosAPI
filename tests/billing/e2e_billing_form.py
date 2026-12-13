#!/usr/bin/env python3
"""Subscription payments through Moyasar's form on our page (cards / mada, Apple Pay, STC Pay), the payment timeline,
receipt numbers, the key test and the Apple Pay domain file. API on :5301 with MOYASAR_BASE_URL=http://127.0.0.1:5393
(a fake Moyasar runs here). Money is never taken from the browser: the payment is fetched from Moyasar and must be
for this invoice, the exact amount, in SAR, and not used before."""
import base64, json, subprocess, sys, threading, urllib.request, uuid
from http.server import BaseHTTPRequestHandler, HTTPServer

API = "http://127.0.0.1:5301"
SK = "sk_test_" + uuid.uuid4().hex
PK = "pk_test_" + uuid.uuid4().hex
WH = "wh_" + uuid.uuid4().hex
payments = {}
class Fake(BaseHTTPRequestHandler):
    def _send(self, code, obj):
        out = json.dumps(obj).encode(); self.send_response(code); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(out)
    def do_GET(self):
        if self.headers.get("Authorization") != "Basic " + base64.b64encode((SK + ":").encode()).decode():
            return self._send(401, {"type": "authentication_error", "message": "Invalid authorization credentials"})
        path = self.path.split("?")[0]
        if path == "/v1/payments": return self._send(200, {"payments": [], "meta": {}})
        pid = path.rsplit("/", 1)[-1]
        self._send(200, payments[pid]) if pid in payments else self._send(404, {"type": "record_not_found", "message": "Object not found"})
    def log_message(self, *a): pass
threading.Thread(target=HTTPServer(("127.0.0.1", 5393), Fake).serve_forever, daemon=True).start()

def payment(form, status="paid", method="creditcard", amount=None, invoice=None, currency="SAR"):
    """What Moyasar's form would create in the browser (the fake keeps it, as Moyasar would)."""
    pid = str(uuid.uuid4())
    src = {"creditcard": {"type": "creditcard", "company": "mada", "name": "QA Buyer", "number": "4201-32XX-XXXX-1010", "gateway_id": "moyasar_cc_x",
                          "reference_number": "125478454231", "token": "token_secret_should_not_be_kept", "message": "APPROVED" if status == "paid" else "Insufficient funds",
                          "authorization_code": "A1B2C3", "transaction_url": None},
           "applepay": {"type": "applepay", "company": "visa", "number": "4111-11XX-XXXX-1111", "reference_number": "500011112222", "message": "APPROVED", "authorization_code": "AP0001"},
           "stcpay": {"type": "stcpay", "mobile": "0555555555", "reference_number": "stc_778899", "message": "Paid", "cashier_id": "1"}}[method]
    meta = {"nazad_invoice": str(invoice)} if invoice else form["metadata"]
    payments[pid] = {"id": pid, "status": status, "amount": amount or form["amount"], "fee": 115, "currency": currency, "description": form["description"],
                     "metadata": meta, "source": src, "invoice_id": None}
    return pid

fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {str(detail)[:400]}")); fails += 0 if ok else 1
def call(method, path, body=None, token=None, raw=False):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            d = r.read(); return r.status, (d.decode() if raw else json.loads(d or b"null"))
    except urllib.error.HTTPError as e:
        d = e.read()
        try: return e.code, json.loads(d or b"null")
        except ValueError: return e.code, d
def sql(db, q): return subprocess.run(["sudo", "-u", "postgres", "psql", "-d", db, "-Atc", q], capture_output=True, text=True).stdout.strip()

at = call("POST", "/api/sa/auth/login", {"email": "admin@possa.local", "password": "Script@2026", "otp": "1234"})[1]["accessToken"]
l = call("POST", "/api/auth/login", {"identifier": "khalid@najd.sa", "password": "Nazad@1234"})[1]
ct = call("POST", "/api/auth/verify", {"challengeId": l["challengeId"], "code": "1234"})[1]["accessToken"]
sql("MYPOS_CONTROL", "update control.billing_invoice set status = 'cancelled' where tenant_id = 1 and status = 'pending'")
call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Free", "reason": "QA form payments start on Free"}, at)
ASSOC = "7B227073704964223A2231453935" + uuid.uuid4().hex.upper()

# ------------------------------------------------------------------ Ayn: keys, methods, test connection
cfg = {"trialDays": 15, "graceHours": 24, "keepPriceDays": 7, "publishableKey": " " + PK + "\n", "returnBaseUrl": "https://pos.example.sa/",
       "checkoutMode": "form", "methods": ["creditcard", "applepay", "stcpay", "bitcoin"], "networks": ["mada", "visa", "mastercard"], "applePayLabel": "Nazad POS",
       "applePayAssociation": ASSOC}
s, r = call("PUT", "/api/sa/billing/settings", {"config": cfg, "secretKey": SK, "webhookSecret": WH}, at)
check("keys saved with spaces trimmed; secret tried with Moyasar at once", s == 200 and r["keyCheck"]["ok"] and r["config"]["publishableKey"] == PK and SK not in json.dumps(r), r)
check("unknown method dropped; mada, Visa, Mastercard kept", r["config"]["methods"] == ["creditcard", "applepay", "stcpay"] and r["config"]["networks"] == ["mada", "visa", "mastercard"], r["config"])
check("webhook and Apple Pay addresses use the public https address", r["webhookUrl"] == "https://pos.example.sa/api/sa/billing/moyasar/webhook"
      and r["applePayFileUrl"].endswith("/.well-known/apple-developer-merchantid-domain-association"), r)
s, r = call("PUT", "/api/sa/billing/settings", {"config": {**cfg, "publishableKey": "pk_live_" + "b" * 30}}, at)
check("a live publishable key with a test secret key is refused", s == 422 and "test" in r["message"] and "live" in r["message"], r)
s, r = call("PUT", "/api/sa/billing/settings", {"config": {**cfg, "methods": []}}, at)
check("at least one method is needed", s == 422, r)
s, r = call("POST", "/api/sa/billing/test-connection", {}, at)
check("Test connection: Moyasar accepts the key", r["ok"] and "accepted" in r["message"], r)
s, txt = call("GET", "/.well-known/apple-developer-merchantid-domain-association", raw=True)
check("Apple Pay domain file served without sign-in", s == 200 and txt == ASSOC, (s, str(txt)[:60]))

# ------------------------------------------------------------------ card (mada): declined, then paid
s, co = call("POST", "/api/business/billing/checkout", {"plan": "Basic", "cycle": "monthly", "returnUrl": "http://localhost:5174"}, ct)
if "form" not in co: print("checkout answered", s, co)
f = co["form"]; inv = co["invoiceId"]
check("checkout gives Moyasar's form: amount, methods, networks, our invoice in metadata and description",
      co["mode"] == "form" and f["amount"] == co["quote"]["amountH"] and f["publishableKey"] == PK and f["methods"] == ["creditcard", "applepay", "stcpay"]
      and f["metadata"]["nazad_invoice"] == inv and f"#{inv} " in f["description"] and f["callbackUrl"].endswith(f"/subscription?pay={inv}") and SK not in json.dumps(co), co)
bad = payment(f, status="failed")
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "returned", "paymentId": bad, "status": "failed", "message": "Insufficient funds"}, ct)
check("declined card: not active, Moyasar's message shown", r["status"] == "failed" and "Insufficient" in (r["error"] or ""), r)
fake_paid = payment(f, status="paid", amount=100)
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "returned", "paymentId": fake_paid, "status": "paid"}, ct)
check("a paid payment for 1 SAR (browser says paid): not active", r["status"] != "paid" and r["state"]["planCode"] == "Free" and "does not" not in "" and "1.00 SAR" in (r["error"] or ""), r)
other = payment(f, status="paid", invoice=999999)
payments[other]["description"] = "Something else"
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "returned", "paymentId": other, "status": "paid"}, ct)
check("a payment made for another invoice: refused", r["status"] != "paid" and "not for invoice" in (r["error"] or ""), r)
good = payment(f, status="paid")
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "completed", "paymentId": good, "status": "paid", "method": "creditcard"}, ct)
check("mada card paid: Basic active", r["status"] == "paid" and r["state"]["planCode"] == "Basic" and r["state"]["status"] == "active", r)
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "returned", "paymentId": good, "status": "paid"}, ct)
check("back from the payment page again: still one payment (idempotent)", r["status"] == "paid" and sql("MYPOS_CONTROL", f"select count(*) from control.payment where note like 'Nazad invoice {inv},%'") == "1", r)
s, invs = call("GET", "/api/business/billing/invoices", token=ct)
row = next(x for x in invs if x["invoiceId"] == inv)
check("invoice shows receipt number, method, mada, masked card, bank reference, authorisation code",
      int(row["receiptNo"]) > 800000 and row["method"] == "creditcard" and row["brand"] == "mada" and row["masked"] == "4201-32XX-XXXX-1010"
      and row["reference"] == "125478454231" and row["authCode"] == "A1B2C3", row)
s, tl = call("GET", f"/api/business/billing/invoices/{inv}/timeline", token=ct)
kinds = [x["kind"] for x in tl]
check("timeline: created → customer → Moyasar answers → error steps → activated", kinds[0] == "checkout.created" and "customer.returned" in kinds and "customer.completed" in kinds
      and "moyasar.response" in kinds and "error" in kinds and "activated" in kinds and kinds.index("activated") > kinds.index("customer.completed"), kinds)
check("customer timeline has no raw request bodies", all(x.get("detail") is None for x in tl))
s, full = call("GET", f"/api/sa/billing/invoices/{inv}/timeline", token=at)
blob = json.dumps(full, ensure_ascii=False)
check("Ayn timeline: raw answers kept, card token and secrets removed", any(x.get("detail") for x in full["steps"]) and "token_secret_should_not_be_kept" not in blob and SK not in blob and "•••" in blob, blob[:300])
reused = call("POST", "/api/business/billing/checkout", {"plan": "Management", "cycle": "monthly", "returnUrl": "http://localhost:5174"}, ct)[1]
s, r = call("POST", f"/api/business/billing/invoices/{reused['invoiceId']}/payment", {"stage": "returned", "paymentId": good}, ct)
check("the same paid payment cannot pay a second invoice", r["status"] != "paid", r)

# ------------------------------------------------------------------ Apple Pay through the webhook (browser closed)
s, co2 = call("POST", "/api/business/billing/checkout", {"plan": "Management", "cycle": "monthly", "returnUrl": "http://localhost:5174"}, ct)
ap = payment(co2["form"], method="applepay")
s, r = call("POST", "/api/sa/billing/moyasar/webhook", {"type": "payment_paid", "secret_token": "nope", "data": payments[ap]})
check("webhook with a wrong token: refused and logged", s == 401 and sql("MYPOS_CONTROL", "select count(*) from control.billing_event where kind = 'webhook.payment_paid' and ok = false and http_status = 401") != "0", s)
s, r = call("POST", "/api/sa/billing/moyasar/webhook", {"type": "payment_paid", "secret_token": WH, "data": payments[ap]})
s2, st = call("GET", "/api/business/billing", token=ct)
check("Apple Pay paid, found by our invoice number in the payment: Management active", r["status"] == "paid" and st["planCode"] == "Management", (r, st["planCode"]))
s, invs = call("GET", "/api/business/billing/invoices", token=ct)
r2 = next(x for x in invs if x["invoiceId"] == co2["invoiceId"])
check("receipt numbers go up by one", int(r2["receiptNo"]) == int(row["receiptNo"]) + 1 and r2["method"] == "applepay", (row["receiptNo"], r2))

# ------------------------------------------------------------------ STC Pay
s, co3 = call("POST", "/api/business/billing/checkout", {"plan": "Management", "cycle": "annual", "returnUrl": "http://localhost:5174"}, ct)
sp = payment(co3["form"], method="stcpay")
s, r = call("POST", f"/api/business/billing/invoices/{co3['invoiceId']}/payment", {"stage": "returned", "paymentId": sp, "status": "paid"}, ct)
s, invs = call("GET", "/api/business/billing/invoices", token=ct)
r3 = next(x for x in invs if x["invoiceId"] == co3["invoiceId"])
check("STC Pay paid: yearly, mobile number and STC reference kept", r["status"] == "paid" and r3["method"] == "stcpay" and r3["masked"] == "0555555555" and r3["reference"] == "stc_778899", r3)

# ------------------------------------------------------------------ Ayn payment log
s, errs = call("GET", "/api/sa/billing/events?errors=true", token=at)
check("Ayn payment log lists the errors (declined, wrong amount, other invoice, refused webhook)", len(errs) >= 3 and all(x["ok"] is False for x in errs), len(errs))
s, other_tl = call("GET", f"/api/business/billing/invoices/{inv}/timeline", token=None)
check("timeline needs sign-in", s == 401, s)

call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Management", "cycle": "annual", "endsUtc": "2027-12-31T00:00:00Z", "reason": "QA reset"}, at)
print(f"\n{'ALL PASS' if not fails else f'{fails} FAILED'}"); sys.exit(1 if fails else 0)
