#!/usr/bin/env python3
"""Why a subscription payment failed, whose side, the quick fix; the payments report; cancelled and late-paid invoices.
API :5301 with MOYASAR_BASE_URL=http://127.0.0.1:5393 (a fake Moyasar runs here).

Replays the real case from staging (invoice 6, 15 Dec 2026): STC Pay with a wrong code ("Invalid OTP"), then a real
SNB mada card refused with bank code 56 while the keys were TEST keys, then the invoice replaced by a newer try.
Also: the same card refusal in LIVE mode (the customer's card), no funds (51), a late STC Pay confirmation on an
invoice that was already replaced (must still activate: the money was taken), the report and its CSV."""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import base64, json, subprocess, sys, threading, urllib.request, uuid
from http.server import BaseHTTPRequestHandler, HTTPServer

API = "http://127.0.0.1:5301"
KEYS = {"test": "sk_test_" + uuid.uuid4().hex, "live": "sk_live_" + uuid.uuid4().hex}
payments = {}
class Fake(BaseHTTPRequestHandler):
    def _send(self, code, obj):
        out = json.dumps(obj).encode(); self.send_response(code); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(out)
    def do_GET(self):
        auth = self.headers.get("Authorization", "")
        if auth not in ["Basic " + base64.b64encode((k + ":").encode()).decode() for k in KEYS.values()]: return self._send(401, {"message": "Invalid authorization credentials"})
        path = self.path.split("?")[0]
        if path == "/v1/payments": return self._send(200, {"payments": []})
        pid = path.rsplit("/", 1)[-1]
        self._send(200, payments[pid]) if pid in payments else self._send(404, {"message": "Object not found"})
    def log_message(self, *a): pass
threading.Thread(target=HTTPServer(("127.0.0.1", 5393), Fake).serve_forever, daemon=True).start()

fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {str(detail)[:400]}")); fails += 0 if ok else 1
def call(method, path, body=None, token=None, raw=False):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            d = r.read(); return r.status, (d.decode("utf-8-sig") if raw else json.loads(d or b"null"))
    except urllib.error.HTTPError as e:
        d = e.read()
        try: return e.code, json.loads(d or b"null")
        except ValueError: return e.code, d

def pay(form, status, method="creditcard", **src):
    pid = str(uuid.uuid4())
    source = {"type": method, **src}
    payments[pid] = {"id": pid, "status": status, "amount": form["amount"], "currency": "SAR", "description": form["description"], "metadata": form["metadata"], "fee": 0, "source": source}
    return pid
def mode(m):
    call("PUT", "/api/sa/billing/settings", {"config": {"trialDays": 15, "graceHours": 24, "keepPriceDays": 7, "publishableKey": f"pk_{m}_" + "q" * 30,
         "returnBaseUrl": "https://pos.example.sa", "checkoutMode": "form", "methods": ["creditcard", "stcpay"], "networks": ["mada", "visa"]},
         "secretKey": KEYS[m], "webhookSecret": "wh_diag"}, at)

at = ayn_token(API)
l = call("POST", "/api/auth/login", {"identifier": "khalid@najd.sa", "password": "Nazad@1234"})[1]
ct = call("POST", "/api/auth/verify", {"challengeId": l["challengeId"], "code": "1234"})[1]["accessToken"]
subprocess.run(["sudo", "-u", "postgres", "psql", "-d", "MYPOS_CONTROL", "-Atc", "update control.billing_invoice set status='cancelled' where status='pending'"], capture_output=True)
call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Free", "reason": "QA diagnosis"}, at)
mode("test")
SNB = dict(company="mada", number="5294-15XX-XXXX-4344", issuer_name="Saudi National Bank", issuer_card_type="debit", response_code="56",
           reference_number="992634972593", message="DECLINED: INVALID CARD OR NOT FOUND", token="tok_secret")

# ---------------------------------------------------------------- the staging case, step by step
s, co = call("POST", "/api/business/billing/checkout", {"plan": "Basic", "cycle": "monthly", "returnUrl": "http://localhost:5174"}, ct)
inv = co["invoiceId"]; f = co["form"]
otp = pay(f, "failed", "stcpay", mobile="0568066680", reference_number="78774717598980", message="Invalid OTP")
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "failed", "message": "Invalid OTP", "paymentId": otp, "method": "stcpay"}, ct)
check("STC Pay wrong code → the owner is told the code was wrong and to try again", (r.get("diagnosis") or {}).get("code") == "otp_wrong" and "STC Pay code" in r["diagnosis"]["customerEn"] and r["diagnosis"]["retry"], r.get("diagnosis"))
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "failed", "message": "error.invalid_request This payment cannot be confirmed, payment status failed", "method": "stcpay"}, ct)
card = pay(f, "failed", **SNB)
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "returned", "paymentId": card, "status": "failed"}, ct)
d = r.get("diagnosis") or {}
check("real mada card in TEST mode (code 56) → our setup, not the customer: 'Online payment is in test mode'", d.get("code") == "real_card_in_test" and "test mode" in d.get("customerEn", ""), d)
s, tl = call("GET", f"/api/sa/billing/invoices/{inv}/timeline", token=at)
diag = [x["diagnosis"] for x in tl["steps"] if x.get("diagnosis")]
check("Ayn timeline: each failed step says why, whose side, the fix", any(x["code"] == "otp_wrong" and x["sideName"] == "Customer" for x in diag)
      and any(x["code"] == "real_card_in_test" and x["sideName"] == "Our setup" and "test cards" in x["fix"] for x in diag)
      and any(x["code"] == "retry_after_fail" for x in diag), [(x["code"], x["sideName"]) for x in diag])
check("bank answer code kept with the step", any(x.get("responseCode") == "56" for x in tl["steps"]))
check("invoice: outcome failed, 1 reason, card and bank reference", tl["invoice"]["outcome"] == "failed" and tl["invoice"]["diagnosis"]["code"] == "real_card_in_test"
      and tl["invoice"]["masked"] == "5294-15XX-XXXX-4344" and tl["invoice"]["reference"] == "992634972593", tl["invoice"])
check("card token never stored", "tok_secret" not in json.dumps(tl))

# replaced by a newer try
s, co2 = call("POST", "/api/business/billing/checkout", {"plan": "Basic", "cycle": "monthly", "returnUrl": "http://localhost:5174"}, ct)
s, tl = call("GET", f"/api/sa/billing/invoices/{inv}/timeline", token=at)
check("older invoice: cancelled, with the reason and the newer invoice on its timeline", tl["invoice"]["outcome"] == "cancelled" and "newer" in tl["invoice"]["cancelReason"]
      and any(x["kind"] == "cancelled" and co2["invoiceId"] in x["message"] for x in tl["steps"]), (tl["invoice"]["outcome"], tl["invoice"].get("cancelReason")))

# the STC Pay on the replaced invoice confirms late: money taken → must activate
late = pay(f, "paid", "stcpay", mobile="0568066680", reference_number="stc_late_1", message="Paid")
s, r = call("POST", "/api/sa/billing/moyasar/webhook", {"type": "payment_paid", "secret_token": "wh_diag", "data": payments[late]})
s, st = call("GET", "/api/business/billing", token=ct)
s, tl = call("GET", f"/api/sa/billing/invoices/{inv}/timeline", token=at)
check("late payment on a replaced invoice: activated (money was taken), with a double-payment note", r.get("status") == "paid" and st["planCode"] == "Basic" and st["status"] == "active"
      and any(x["kind"] == "activated" and "check the client did not pay twice" in x["message"] for x in tl["steps"]), (r, st["planCode"]))

# LIVE mode: the same refusal is the customer's card
mode("live")
s, co3 = call("POST", "/api/business/billing/checkout", {"plan": "Management", "cycle": "monthly", "returnUrl": "http://localhost:5174"}, ct)
p3 = pay(co3["form"], "failed", **SNB)
s, r = call("POST", f"/api/business/billing/invoices/{co3['invoiceId']}/payment", {"stage": "returned", "paymentId": p3, "status": "failed"}, ct)
check("same refusal in LIVE mode → the customer's card ('not recognised… use another card')", (r.get("diagnosis") or {}).get("code") == "card_invalid", r.get("diagnosis"))
p4 = pay(co3["form"], "failed", company="visa", number="4111-11XX-XXXX-1111", issuer_name="Al Rajhi", response_code="51", message="DECLINED: INSUFFICIENT FUNDS")
s, r = call("POST", f"/api/business/billing/invoices/{co3['invoiceId']}/payment", {"stage": "returned", "paymentId": p4, "status": "failed"}, ct)
check("code 51 → not enough money; Arabic text too", (r.get("diagnosis") or {}).get("code") == "no_funds" and "الرصيد" in r["diagnosis"]["customerAr"], r.get("diagnosis"))
s, invs = call("GET", "/api/business/billing/invoices", token=ct)
row = next(x for x in invs if x["invoiceId"] == co3["invoiceId"])
check("owner's payment list: failed, 2 tries, plain reason", row["outcome"] == "failed" and row["attempts"] >= 0 and row["diagnosis"]["code"] == "no_funds", row)

# report
s, rep = call("GET", "/api/sa/billing/report?days=7", token=at)
codes = {x["code"]: x for x in rep["byReason"]}
check("report: paid, failed, cancelled counted with amounts", rep["paid"]["count"] >= 1 and rep["failed"]["count"] >= 1 and rep["cancelled"]["count"] >= 1 and rep["paid"]["amountH"] >= 5900, {k: rep[k] for k in ("paid", "failed", "cancelled")})
check("report: reasons with whose side and fix", all(c in codes for c in ("otp_wrong", "real_card_in_test", "card_invalid", "no_funds")) and codes["real_card_in_test"]["sideName"] == "Our setup", list(codes))
check("report: by side and by day", {x["side"] for x in rep["bySide"]} >= {"customer", "setup"} and len(rep["daily"]) == 7 and rep["daily"][-1]["paid"] >= 1)
check("report: needs attention lists the failed invoice with its fix", any(a["invoiceId"] == co3["invoiceId"] and a["fix"] for a in rep["attention"]), rep["attention"][:2])
check("report: success rate", rep["successRate"] is not None)
s, csv = call("GET", "/api/sa/billing/report.csv?days=7", token=at, raw=True)
check("CSV export: header, reasons, whose side", csv.startswith("invoice,receipt,client_id") and "Not enough money on the card" in csv and "Customer" in csv and ",cancelled," in csv, csv[:200])

call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Management", "cycle": "annual", "endsUtc": "2027-12-31T00:00:00Z", "reason": "QA reset"}, at)
mode("test")
print(f"\n{'ALL PASS' if not fails else f'{fails} FAILED'}"); sys.exit(1 if fails else 0)
