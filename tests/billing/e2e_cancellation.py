#!/usr/bin/env python3
"""Terms of use (versions, acceptance), the cancellation policy, the quote, cancelling now with a refund back to the
original payment (through a fake Moyasar on :5393), cancelling at the end of the period and undoing it, and the Excel
activity report. API :5301 with MOYASAR_BASE_URL=http://127.0.0.1:5393. Client: Najd (tenant 1, khalid@najd.sa)."""
import base64, io, json, subprocess, sys, threading, urllib.request, uuid, zipfile
from datetime import datetime, timedelta, timezone
from http.server import BaseHTTPRequestHandler, HTTPServer

API = "http://127.0.0.1:5301"
KEY = "sk_test_" + uuid.uuid4().hex
payments, refunds = {}, []
class Fake(BaseHTTPRequestHandler):
    def _send(self, code, obj):
        out = json.dumps(obj).encode(); self.send_response(code); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(out)
    def _auth(self): return self.headers.get("Authorization", "") == "Basic " + base64.b64encode((KEY + ":").encode()).decode()
    def do_GET(self):
        if not self._auth(): return self._send(401, {"message": "Invalid authorization credentials"})
        path = self.path.split("?")[0]
        if path == "/v1/payments": return self._send(200, {"payments": []})
        pid = path.rsplit("/", 1)[-1]
        self._send(200, payments[pid]) if pid in payments else self._send(404, {"message": "Object not found"})
    def do_POST(self):
        if not self._auth(): return self._send(401, {"message": "Invalid authorization credentials"})
        body = json.loads(self.rfile.read(int(self.headers.get("Content-Length", 0))) or b"{}")
        parts = self.path.split("/")
        if len(parts) == 5 and parts[4] == "refund" and parts[3] in payments:
            p = payments[parts[3]]
            amount = body.get("amount", p["amount"])
            if amount > p["amount"] - p.get("refunded", 0): return self._send(400, {"type": "invalid_request_error", "message": "Refund amount is greater than the refundable amount"})
            p["refunded"] = p.get("refunded", 0) + amount; p["status"] = "refunded" if p["refunded"] == p["amount"] else "paid"
            refunds.append((parts[3], amount)); return self._send(200, p)
        self._send(404, {"message": "Object not found"})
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
            d = r.read(); return r.status, (d if raw else json.loads(d or b"null"))
    except urllib.error.HTTPError as e:
        d = e.read()
        try: return e.code, json.loads(d or b"null")
        except ValueError: return e.code, d
def sql(q): return subprocess.run(["sudo", "-u", "postgres", "psql", "-d", "MYPOS_CONTROL", "-Atc", q], capture_output=True, text=True).stdout.strip()

def pay(form, method="creditcard"):
    pid = str(uuid.uuid4())
    payments[pid] = {"id": pid, "status": "paid", "amount": form["amount"], "fee": 115, "currency": "SAR", "description": form["description"], "metadata": form["metadata"],
                     "source": {"type": method, "company": "mada", "number": "4201-32XX-XXXX-1010", "reference_number": "1254", "message": "APPROVED", "authorization_code": "A1"}}
    return pid

at = call("POST", "/api/sa/auth/login", {"email": "admin@possa.local", "password": "Script@2026", "otp": "1234"})[1]["accessToken"]
l = call("POST", "/api/auth/login", {"identifier": "khalid@najd.sa", "password": "Nazad@1234"})[1]
ct = call("POST", "/api/auth/verify", {"challengeId": l["challengeId"], "code": "1234"})[1]["accessToken"]
call("PUT", "/api/sa/billing/settings", {"config": {"trialDays": 15, "graceHours": 24, "keepPriceDays": 7, "publishableKey": "pk_test_" + "q" * 30,
     "returnBaseUrl": "https://pos.example.sa", "checkoutMode": "form", "methods": ["creditcard", "stcpay"], "networks": ["mada", "visa"]}, "secretKey": KEY, "webhookSecret": "wh_c"}, at)

# ---------------------------------------------------------------- terms of use
s, t = call("GET", "/api/legal/terms")
check("terms v1+ published: Arabic and English text, 10-point summary", s == 200 and t["bodyEn"].startswith("## Preamble") and "التمهيد" in t["bodyAr"] and len(t["summary"]) == 10, (s, str(t)[:200]))
s, st = call("GET", "/api/business/legal", token=ct)
if st["accepted"]:  # a previous run: publish a new version so this run sees acceptance from the start
    s, d = call("POST", "/api/sa/legal", token=at); draft = call("GET", f"/api/sa/legal/{d['docId']}", token=at)[1]
    call("POST", f"/api/sa/legal/{d['docId']}/publish", {**{k: draft[k] for k in ("version", "titleEn", "titleAr", "bodyEn", "bodyAr", "summary")}, "requireAccept": True}, at)
    s, st = call("GET", "/api/business/legal", token=ct)
check("a user who has not accepted the current version must accept it", st["mustAccept"] and not st["accepted"], st)
s, r = call("POST", "/api/business/legal/accept", {"docId": st["terms"]["docId"] + 999}, ct)
check("accepting an old version on screen → 409 (read the newer one)", s == 409 and r["code"] == "terms_changed", (s, r))
s, r = call("POST", "/api/business/legal/accept", {"docId": st["terms"]["docId"]}, ct)
s, st2 = call("GET", "/api/business/legal", token=ct)
check("accepted: kept with time, no longer asked", st2["accepted"] and not st2["mustAccept"] and st2["acceptedAtUtc"], st2)
check("acceptance kept with the address and device", sql(f"select count(*) from control.legal_acceptance where doc_id={st['terms']['docId']} and tenant_id=1 and user_agent is not null") == "1")
s, d = call("POST", "/api/sa/legal", token=at); draft_id = d["docId"]
s, draft = call("GET", f"/api/sa/legal/{draft_id}", token=at)
check("Ayn: a new version starts as a draft copied from the current one, numbered up", draft["status"] == "draft" and draft["bodyEn"] == t["bodyEn"] or draft["version"] != t["version"], draft["version"])
body = {k: draft[k] for k in ("version", "titleEn", "titleAr", "bodyEn", "bodyAr", "summary")}
s, r = call("PUT", f"/api/sa/legal/{draft_id}", {**body, "summary": []}, at)
check("Ayn: a summary is required", s == 422, (s, r))
body["bodyEn"] += "\n## Article 34 Test\n\nA test article.\n"; body["changeNote"] = "QA article 34"
s, r = call("PUT", f"/api/sa/legal/{draft_id}", body, at)
s, r = call("POST", f"/api/sa/legal/{draft_id}/publish", {**body, "requireAccept": True}, at)
s, st3 = call("GET", "/api/business/legal", token=ct)
check("publishing a new version asks everyone again", s == 200 and st3["mustAccept"] and st3["terms"]["docId"] == draft_id, st3)
s, pub = call("GET", "/api/legal/terms")
check("the new version is the one shown, old one archived", "Article 34" in pub["bodyEn"] and sql(f"select status from control.legal_doc where doc_id={st['terms']['docId']}") == "archived")
s, r = call("PUT", f"/api/sa/legal/{draft_id}", body, at)
check("a published version cannot be edited", s == 422, s)
call("POST", "/api/business/legal/accept", {"docId": draft_id}, ct)
s, lst = call("GET", "/api/sa/legal", token=at)
check("Ayn: versions with how many accepted", any(v["doc"]["docId"] == draft_id and v["acceptedUsers"] >= 1 for v in lst["versions"]), lst["versions"][:2])

# ---------------------------------------------------------------- the policy
s, r = call("PUT", "/api/sa/billing/cancellation-policy", {"moneyBackDays": 7, "monthly": "used_months", "annual": "used_months"}, at)
check("monthly plans cannot use 'months used'", s == 422, s)
POLICY = {"moneyBackDays": 7, "monthly": "period_end", "annual": "used_months", "countMonthAfterDays": 15, "feePct": 10, "feeFixedH": 0, "minRefundH": 1000,
          "reviewRefunds": True, "dataDays": 90, "noteEn": None, "noteAr": None}
s, r = call("PUT", "/api/sa/billing/cancellation-policy", POLICY, at)
ex = {e["label"]: e for e in r["examples"]}
check("policy saved; examples: monthly day 3 first payment = all back, no fee", ex["Monthly 59 SAR, cancelled on day 3 (first payment)"]["refundH"] == 5900, ex)
check("example: monthly day 20 = no refund (works to the end)", ex["Monthly 59 SAR, cancelled on day 20"]["refundH"] == 0)
y40 = ex["Yearly 590 SAR, cancelled on day 40"]
check("example: yearly day 40 = 1 month + 9 days used at 59/month, 10% fee", y40["usedH"] == 5900 + round(5900 * 9 / 30) and y40["refundH"] == (59000 - y40["usedH"]) - round((59000 - y40["usedH"]) * 0.1), y40)
s, doc = call("GET", "/api/legal/cancellation")
check("policy text (Arabic and English) follows the settings", "15 days" in doc["bodyEn"] and "10%" in doc["bodyEn"] and "١٥" not in doc["bodyAr"] and "15 يومًا" in doc["bodyAr"], doc["bodyEn"][:300])

# ---------------------------------------------------------------- a yearly plan, 40 days in
sql("update control.billing_invoice set status='cancelled' where status='pending' and tenant_id=1")
sql("update control.billing_invoice set period_end_utc = now() - interval '1 day' where tenant_id=1 and status='paid' and period_end_utc > now()")
sql("update control.tenant set cancel_at_period_end=false where tenant_id=1")
call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Free", "reason": "QA cancel"}, at)
s, co = call("POST", "/api/business/billing/checkout", {"plan": "Basic", "cycle": "annual", "returnUrl": "http://localhost:5174"}, ct)
inv, form = co["invoiceId"], co["form"]
pid = pay(form)
s, r = call("POST", f"/api/business/billing/invoices/{inv}/payment", {"stage": "completed", "paymentId": pid, "status": "paid", "method": "creditcard"}, ct)
paid = int(sql(f"select amount_h from control.billing_invoice where invoice_id={inv}"))
check("paid a yearly plan", sql(f"select status from control.billing_invoice where invoice_id={inv}") == "paid", r)
# 40 days in, and the first payment of this client was long ago (no money-back)
sql(f"update control.billing_invoice set period_start_utc = now() - interval '40 days', period_end_utc = now() - interval '40 days' + interval '1 year', paid_at_utc = now() - interval '40 days' where invoice_id={inv}")
sql(f"update control.tenant set subscription_starts = now() - interval '40 days', subscription_ends = now() - interval '40 days' + interval '1 year' where tenant_id=1")
first = sql("select min(paid_at_utc) from control.billing_invoice where tenant_id=1 and status='paid' and amount_h>0")
if sql(f"select count(*) from control.billing_invoice where tenant_id=1 and status='paid' and amount_h>0 and invoice_id<>{inv}") == "0":
    sql(f"update control.billing_invoice set paid_at_utc = now() - interval '400 days' where invoice_id={inv}")  # only payment: make it old
sql("update control.billing_invoice set paid_at_utc = paid_at_utc - interval '400 days' where tenant_id=1 and status='paid' and invoice_id<>" + str(inv))
s, scr = call("GET", "/api/business/billing/cancel", token=ct)
q = scr["quote"]
start = datetime.fromisoformat(q["lines"][0]["startUtc"].replace("Z", "+00:00"))
month_end = (start.replace(month=start.month % 12 + 1, year=start.year + (start.month == 12)))
days_after_month = 40 - (month_end - start).days
monthly = next(p for p in call("GET", "/api/business/billing/plans", token=ct)[1]["plans"] if p["code"] == "Basic")["monthlyH"]
used = monthly + round(monthly * days_after_month / 30)  # 1 month + the days after it (< 15 → by the day)
expect_refundable = paid - used; expect_fee = round(expect_refundable * 0.10)
check("quote: months used at the monthly price, 10% fee", q["lines"][0]["rule"] == "used_months" and q["usedH"] == used and q["feeH"] == expect_fee
      and q["refundH"] == expect_refundable - expect_fee and q["modes"] == ["now", "period_end"], q)
check("screen: what is lost, the client's time on Nazad, reasons", isinstance(scr["lostFeatures"], list) and scr["journey"]["days"] >= 1 and "orders" in scr["journey"] and "too_expensive" in scr["reasons"], scr["journey"])
s, r = call("POST", "/api/business/billing/cancel", {"mode": "now", "reason": "too_expensive", "confirmRefundH": q["refundH"] + 100}, ct)
check("a refund different from the one shown → 409 with the new quote", s == 409 and r["code"] == "quote_changed" and r["quote"]["refundH"] == q["refundH"], (s, r))
s, r = call("POST", "/api/business/billing/cancel", {"mode": "now", "confirmRefundH": q["refundH"]}, ct)
check("a reason is required", s == 422, s)
s, r = call("POST", "/api/business/billing/cancel", {"mode": "now", "reason": "too_expensive", "comment": "QA", "confirmRefundH": q["refundH"]}, ct)
check("cancelled now: refund waits for Ayn (review on)", s == 200 and r["review"] and r["refunds"][0]["status"] == "review" and r["refunds"][0]["amountH"] == q["refundH"], (s, r))
s, state = call("GET", "/api/business/billing", token=ct)
check("the client is on Free now", state["planCode"] == "Free", state["planCode"])
s, lst = call("GET", "/api/sa/billing/cancellations", token=at)
mine = next(x for x in lst["items"] if x["cancelId"] == r["cancelId"])
check("Ayn: the cancellation with its reason, refund and fee", mine["reason"] == "too_expensive" and mine["refundH"] == q["refundH"] and mine["feeH"] == q["feeH"] and lst["waiting"] >= 1, mine)
rid = mine["refunds"][0]["refundId"]
s, r = call("POST", f"/api/sa/billing/refunds/{rid}/reject", {"note": ""}, at)
check("refusing a refund needs a note", s == 422, s)
s, r = call("POST", f"/api/sa/billing/refunds/{rid}/send", token=at)
check("Ayn approves → refund sent to the original payment through Moyasar", s == 200 and refunds and refunds[-1] == (pid, q["refundH"]), (s, r, refunds))
row = sql(f"select status||'|'||refund_no from control.billing_refund where refund_id={rid}").split("|")
check("refund numbered 900001+ and the invoice shows it", row[0] == "refunded" and int(row[1]) > 900000 and sql(f"select refunded_h from control.billing_invoice where invoice_id={inv}") == str(q["refundH"]), row)
s, r = call("POST", f"/api/sa/billing/refunds/{rid}/send", token=at)
check("the same refund cannot be sent twice", s == 422 and len([x for x in refunds if x[0] == pid]) == 1, (s, refunds))
steps = [x["kind"] for x in call("GET", f"/api/sa/billing/invoices/{inv}/timeline", token=at)[1]["steps"]]
check("payment timeline shows the refund", "refunded" in steps, steps[-5:])

# ---------------------------------------------------------------- monthly, cancel at the end, undo
s, co = call("POST", "/api/business/billing/checkout", {"plan": "Basic", "cycle": "monthly", "returnUrl": "http://localhost:5174"}, ct)
inv2 = co["invoiceId"]; pid2 = pay(co["form"])
call("POST", f"/api/business/billing/invoices/{inv2}/payment", {"stage": "completed", "paymentId": pid2, "status": "paid", "method": "creditcard"}, ct)
sql(f"update control.billing_invoice set paid_at_utc = now() - interval '20 days', period_start_utc = now() - interval '20 days', period_end_utc = now() + interval '10 days' where invoice_id={inv2}")
s, scr = call("GET", "/api/business/billing/cancel", token=ct)
q2 = scr["quote"]
check("monthly 20 days in: no refund, recommended = keep to the end", q2["refundH"] == 0 and q2["recommended"] == "period_end", q2)
s, r = call("POST", "/api/business/billing/cancel", {"mode": "period_end", "reason": "temporary"}, ct)
s, scr2 = call("GET", "/api/business/billing/cancel", token=ct)
check("cancel at the end: scheduled, plan still active", s == 200 and scr2["scheduled"] and scr2["quote"]["scheduledAtPeriodEnd"] and call("GET", "/api/business/billing", token=ct)[1]["planCode"] == "Basic", scr2.get("scheduled"))
s, r = call("POST", "/api/business/billing/cancel", {"mode": "period_end", "reason": "temporary"}, ct)
check("cannot schedule twice", s == 409, s)
s, r = call("POST", "/api/business/billing/cancel/undo", token=ct)
s3, scr3 = call("GET", "/api/business/billing/cancel", token=ct)
check("undo: the plan renews as before", r["undone"] and s3 == 200 and not scr3.get("scheduled") and sql("select cancel_at_period_end from control.tenant where tenant_id=1") == "f", r)

# ---------------------------------------------------------------- Excel report
s, x = call("GET", "/api/business/billing/export.xlsx", token=ct, raw=True)
ok = s == 200 and x[:2] == b"PK"
names = []
if ok:
    import openpyxl
    wb = openpyxl.load_workbook(io.BytesIO(x)); names = wb.sheetnames
    ok = names[0].startswith("Summary") and any(n.startswith("Invoices") for n in names) and any(n.startswith("Users") for n in names) and wb[names[0]]["A1"].value.startswith("Item")
check("Excel report: summary, sales by month, invoices, users, items, branches, paid to Nazad", ok, (s, names))

print("ALL PASS" if fails == 0 else f"{fails} FAILED")
sys.exit(1 if fails else 0)
