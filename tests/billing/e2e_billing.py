#!/usr/bin/env python3
"""Subscriptions e2e. API on :5301 started with MOYASAR_BASE_URL=http://127.0.0.1:5393 (a fake Moyasar runs here),
the SMTP sink on :1025. Covers: Ayn keys (never echoed), plans and price versions, POSMAIN state, quote with locked
price / client discount / coupon / credit, checkout → Moyasar invoice → verify (never trusted before Moyasar says
paid, exact amount), webhook secret, idempotency, Free cap and feature locks (402), expired: no new shift, grace
for the open shift, continue on Free, extra days, reminders once per period, isolation."""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import base64, json, subprocess, sys, threading, time, urllib.request, uuid
from http.server import BaseHTTPRequestHandler, HTTPServer

API = "http://127.0.0.1:5301"
SK = "sk_test_" + uuid.uuid4().hex
WH = "wh_" + uuid.uuid4().hex
invoices = {}
payments = {}
class Fake(BaseHTTPRequestHandler):
    def _auth(self):
        return self.headers.get("Authorization") == "Basic " + base64.b64encode((SK + ":").encode()).decode()
    def _send(self, code, obj):
        out = json.dumps(obj).encode(); self.send_response(code); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(out)
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        if not self._auth(): return self._send(401, {"message": "Invalid authorization credentials"})
        iid = str(uuid.uuid4())
        invoices[iid] = {"id": iid, "status": "initiated", "amount": body["amount"], "currency": body["currency"], "url": f"https://checkout.moyasar.com/invoices/{iid}",
                         "callback_url": body.get("callback_url"), "success_url": body.get("success_url"), "metadata": body.get("metadata"), "payments": []}
        self._send(201, invoices[iid])
    def do_GET(self):
        if not self._auth(): return self._send(401, {"message": "Invalid authorization credentials"})
        path = self.path.split("?")[0]
        if path == "/v1/payments": return self._send(200, {"payments": list(payments.values())[:1], "meta": {}})
        iid = path.rsplit("/", 1)[-1]
        if path.startswith("/v1/payments/"): return self._send(200, payments[iid]) if iid in payments else self._send(404, {"type": "record_not_found", "message": "Object not found"})
        self._send(200, invoices[iid]) if iid in invoices else self._send(404, {"message": "not found"})
    def log_message(self, *a): pass
threading.Thread(target=HTTPServer(("127.0.0.1", 5393), Fake).serve_forever, daemon=True).start()
def pay(iid, amount=None):
    inv = invoices[iid]; inv["status"] = "paid"; inv["payments"] = [{"id": "pay_" + iid[:8], "status": "paid", "amount": amount or inv["amount"]}]
    if amount: inv["amount"] = amount

fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {str(detail)[:400]}")); fails += 0 if ok else 1
def call(method, path, body=None, token=None, headers=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {}), **(headers or {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r: return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e:
        d = e.read()
        try: return e.code, json.loads(d or b"null")
        except ValueError: return e.code, d
def sql(db, q): return subprocess.run(["sudo", "-u", "postgres", "psql", "-d", db, "-Atc", q], capture_output=True, text=True).stdout.strip()

s, a = (200, {"accessToken": ayn_token(API, "admin@possa.local", "Script@2026")}); at = a["accessToken"]
l = call("POST", "/api/auth/login", {"identifier": "khalid@najd.sa", "password": "Nazad@1234"})[1]
ct = call("POST", "/api/auth/verify", {"challengeId": l["challengeId"], "code": "1234"})[1]["accessToken"]
sql("MYPOS_CONTROL", "delete from control.coupon_use where tenant_id = 1; delete from control.coupon where code like 'QA%'; update control.billing_invoice set status = 'cancelled' where tenant_id = 1 and status = 'pending'; delete from control.reminder_log;")

# ------------------------------------------------------------------ Ayn settings and plans
s, r = call("PUT", "/api/sa/billing/settings", {"config": {"trialDays": 15, "graceHours": 24, "keepPriceDays": 7, "mode": "test", "publishableKey": "pk_test_" + "a" * 24, "returnBaseUrl": "https://pos.example.sa", "checkoutMode": "invoice", "methods": ["creditcard"], "networks": ["mada", "visa"]}, "secretKey": SK, "webhookSecret": WH}, at)
check("Ayn saves Moyasar keys; they are never sent back", s == 200 and r["secretSet"] and r["webhookSet"] and r["secretEnds"] == SK[-4:] and SK not in json.dumps(r) and WH not in json.dumps(r)
      and r["webhookUrl"].endswith("/api/sa/billing/moyasar/webhook"), r)
s, r = call("PUT", "/api/sa/billing/settings", {"secretKey": "nope"}, at)
check("a key that is not sk_… is refused", s == 422, r)
s, p = call("GET", "/api/sa/billing/plans", token=at)
codes = [x["code"] for x in p["plans"] if x["isPublic"]]
check("plans: Free, Basic, Management on sale; old plans hidden", codes == ["Free", "Basic", "Management"], codes)
mg = next(x for x in p["plans"] if x["code"] == "Management")
check("Management has every feature; Free has the four basics and 1,500 sales", len(mg["features"]) == 11 and next(x for x in p["plans"] if x["code"] == "Free")["limits"]["salesPerYear"] == 1500)

# ------------------------------------------------------------------ start from Free
s, r = call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Free", "reason": "QA"}, at)
s, st = call("GET", "/api/business/billing", token=ct)
check("POSMAIN: on Free, sales counted this year", st["status"] == "free" and st["planCode"] == "Free" and st["salesThisYear"] is not None and "inventory_expenses" not in st["features"], st)
s, r = call("POST", "/api/expenses", {"amountH": 100}, ct)
check("Free: expenses refused by the server (402)", s == 402 and r["code"] == "plan_required" and r["feature"] == "inventory_expenses", r)
s, r = call("POST", "/api/branches", {"nameEn": "x"}, ct)
check("Free: a new branch past the limit is refused", s == 402 and r["code"] == "plan_limit", r)
used = st["salesThisYear"]
free = next(x for x in p["plans"] if x["code"] == "Free")
call("PUT", "/api/sa/billing/plans/Free", {**free, "limits": {"branches": 1, "registers": 1, "salesPerYear": max(1, used)}}, at)
s, r = call("POST", "/api/sales", {"sale": {}}, ct)
check("Free cap reached: the next sale is refused (402)", s == 402 and r["code"] == "sales_cap_reached", r)
call("PUT", "/api/sa/billing/plans/Free", {**free, "limits": {"branches": 1, "registers": 1, "salesPerYear": 1500}}, at)
s, r = call("POST", "/api/sales", {"sale": {}}, ct)
check("under the cap: the sale goes on to normal checks", s != 402, (s, r))

# ------------------------------------------------------------------ coupon, quote, checkout, pay
s, r = call("POST", "/api/sa/billing/coupons", {"code": "qa10", "kind": "percent", "value": 10, "plans": ["Basic"], "oncePerClient": True}, at)
check("coupon created (code upper-cased)", s == 204, r)
s, q = call("POST", "/api/business/billing/quote", {"plan": "Basic", "cycle": "monthly", "coupon": "QA10"}, ct)
check("quote: 59.00 − 10% = 53.10", q["listPriceH"] == 5900 and q["couponDiscountH"] == 590 and q["amountH"] == 5310, q)
s, q2 = call("POST", "/api/business/billing/quote", {"plan": "Management", "cycle": "monthly", "coupon": "QA10"}, ct)
check("coupon for Basic only is refused on Management", q2["couponError"] == "This code is not for this plan." and q2["amountH"] == 9900, q2)
s, co = call("POST", "/api/business/billing/checkout", {"plan": "Basic", "cycle": "monthly", "coupon": "QA10", "returnUrl": "https://evil.example.com/x"}, ct)
mid = co["url"].rsplit("/", 1)[-1] if s == 200 else None
check("checkout: Moyasar invoice for 53.10 SAR, link to the payment page", s == 200 and invoices[mid]["amount"] == 5310 and co["url"].startswith("https://checkout.moyasar.com/"), co)
check("return address is ours, not one the browser made up", invoices[mid]["success_url"].startswith("https://pos.example.sa/subscription?paid="), invoices[mid]["success_url"])
check("Moyasar notifies us with the invoice's own token", "/api/sa/billing/moyasar/invoice/" in invoices[mid]["callback_url"] and "?t=" in invoices[mid]["callback_url"])
inv = co["invoiceId"]
s, v = call("POST", f"/api/business/billing/invoices/{inv}/verify", {}, ct)
check("not paid yet: still pending, nothing changes", v["status"] == "pending" and v["state"]["status"] == "free", v)
pay(mid, amount=100)
s, v = call("POST", f"/api/business/billing/invoices/{inv}/verify", {}, ct)
check("paid the wrong amount: refused", v["status"] == "pending" and "does not match" in (v.get("error") or ""), v)
pay(mid, amount=5310)
s, v = call("POST", f"/api/business/billing/invoices/{inv}/verify", {}, ct)
check("paid: Basic monthly, about a month", v["status"] == "paid" and v["state"]["status"] == "active" and v["state"]["planCode"] == "Basic" and 28 <= v["state"]["daysLeft"] <= 32, v)
check("price locked at 59.00 (before discounts)", v["state"]["lockedPriceH"] == 5900, v["state"])
s, v2 = call("POST", f"/api/business/billing/invoices/{inv}/verify", {}, ct)
pays = sql("MYPOS_CONTROL", f"select count(*) from control.payment where note like 'Nazad invoice {inv},%'")
check("verify again: one payment only, coupon counted once", v2["status"] == "paid" and pays == "1" and sql("MYPOS_CONTROL", "select used from control.coupon where code = 'QA10'") == "1", (pays,))
s, q = call("POST", "/api/business/billing/quote", {"plan": "Basic", "cycle": "monthly", "coupon": "QA10"}, ct)
check("coupon once per client", q["couponError"] == "You have already used this code.", q)
s, r = call("POST", "/api/expenses", {"amountH": 100}, ct)
check("Basic: expenses now pass the plan check", s != 402, (s, r))

# ------------------------------------------------------------------ price change: kept while renewing, new after a lapse
basic = next(x for x in call("GET", "/api/sa/billing/plans", token=at)[1]["plans"] if x["code"] == "Basic")
call("PUT", "/api/sa/billing/plans/Basic", {**basic, "monthlyH": 6900}, at)
s, q = call("POST", "/api/business/billing/quote", {"plan": "Basic", "cycle": "monthly"}, ct)
check("price raised to 69: this customer renews at 59, from the end of the current month", q["listPriceH"] == 6900 and q["amountH"] == 5900 and q["keepsOldPrice"] and q["periodStartUtc"][:10] == v["state"]["endsUtc"][:10], q)
history = next(x for x in call("GET", "/api/sa/billing/plans", token=at)[1]["plans"] if x["code"] == "Basic")["prices"]
check("price versions kept", len(history) >= 2 and history[0]["monthlyH"] == 6900, history[:2])
call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Basic", "cycle": "monthly", "endsUtc": "2026-11-01T00:00:00Z", "reason": "QA lapse"}, at)
sql("MYPOS_CONTROL", "update control.tenant set locked_price_h = 5900, locked_cycle = 'monthly' where tenant_id = 1")
call("PUT", "/api/sa/billing/clients/1/discount", {"note": "refresh"}, at)
s, q = call("POST", "/api/business/billing/quote", {"plan": "Basic", "cycle": "monthly"}, ct)
check("let it lapse past the keep-price days: the new price applies", q["amountH"] == 6900 and not q["keepsOldPrice"], q)
call("PUT", "/api/sa/billing/plans/Basic", {**basic, "monthlyH": 5900}, at)

# ------------------------------------------------------------------ expired: no new shift; open shift grace; continue on Free
past = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() - 3600))
call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Basic", "cycle": "monthly", "endsUtc": past, "reason": "QA expired"}, at)
s, st = call("GET", "/api/business/billing", token=ct)
check("expired: warning shown, cannot open a shift", st["status"] == "expired" and st["warning"] == "expired" and not st["canOpenShift"], st)
s, r = call("POST", "/api/restaurant-sessions/open", {"branchId": "1"}, ct)
check("expired: opening a shift is refused", s == 402 and r["code"] == "subscription_expired", r)
open_before = sql("CLIENT_POS1", f"select count(*) from sales.restaurant_session where status = 'open' and opened_at_utc < now() - interval '1 hour'")
s, r = call("POST", "/api/sales", {"sale": {}}, ct)
check("within 24 h: the shift open before the end can still sell" if open_before != "0" else "no shift was open at the end: selling refused",
      (s != 402) if open_before != "0" else (s == 402), (s, open_before))
call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Basic", "cycle": "monthly", "endsUtc": time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() - 3 * 86400)), "reason": "QA grace over"}, at)
s, r = call("POST", "/api/sales", {"sale": {}}, ct)
check("after the grace: selling refused", s == 402 and r["code"] == "subscription_expired", r)
s, r = call("GET", "/api/sales?page=1&pageSize=5", token=ct)
check("past records still readable", s == 200, s)
s, r = call("POST", "/api/business/billing/free", {}, ct)
check("continue on Free", s == 200 and r["status"] == "free", r)

# ------------------------------------------------------------------ upgrade with credit, webhook
call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Basic", "cycle": "monthly", "reason": "QA paid Basic"}, at)
sql("MYPOS_CONTROL", "update control.tenant set locked_price_h = 5900, locked_cycle = 'monthly', subscription_starts = now() - interval '15 days', subscription_ends = now() + interval '15 days' where tenant_id = 1")
call("PUT", "/api/sa/billing/clients/1/discount", {"note": "refresh"}, at)
s, q = call("POST", "/api/business/billing/quote", {"plan": "Management", "cycle": "annual"}, ct)
check("upgrade mid-month: unused Basic days credited (about 29.50)", 2800 <= q["creditH"] <= 3000 and q["amountH"] == 99000 - q["creditH"] and q["planChange"], q)
s, co = call("POST", "/api/business/billing/checkout", {"plan": "Management", "cycle": "annual"}, ct)
mid = co["url"].rsplit("/", 1)[-1]; pay(mid)
s, r = call("POST", "/api/sa/billing/moyasar/webhook", {"type": "payment_paid", "secret_token": "wrong", "data": {"invoice_id": mid}})
check("webhook with the wrong secret: refused", s == 401, s)
s, r = call("POST", "/api/sa/billing/moyasar/webhook", {"type": "payment_paid", "secret_token": WH, "data": {"invoice_id": mid}})
s2, st = call("GET", "/api/business/billing", token=ct)
check("webhook: Management yearly active (checked with Moyasar first)", r["status"] == "paid" and st["planCode"] == "Management" and st["cycle"] == "annual" and st["daysLeft"] >= 360, (r, st))
s, r = call("POST", f"/api/sa/billing/moyasar/invoice/{co['invoiceId']}?t=bad")
check("invoice callback with a bad token: refused", s == 401, s)

# ------------------------------------------------------------------ per-client discount, extra days, isolation
s, r = call("PUT", "/api/sa/billing/clients/1/discount", {"priceH": 7900, "note": "Launch partner"}, at)
s, q = call("POST", "/api/business/billing/quote", {"plan": "Management", "cycle": "monthly"}, ct)
check("special price 79 a month for this client", q["clientDiscountH"] == 2000 and q["amountH"] == 7900, q)
call("PUT", "/api/sa/billing/clients/1/discount", {"note": "removed"}, at)
before = st["endsUtc"]
s, r = call("POST", "/api/sa/billing/clients/1/extra-days", {"days": 10, "reason": "Outage credit"}, at)
check("10 free days added", s == 200 and r["endsUtc"][:10] > before[:10], (before, r))
s, r = call("POST", "/api/sa/billing/clients/1/extra-days", {"days": 10}, at)
check("extra days need a reason", s == 422, r)
s, r = call("POST", f"/api/business/billing/invoices/{co['invoiceId']}/verify", {}, token=ct, headers={"X-Client": "pos2"})
check("another business cannot touch this invoice", s in (401, 403, 404), s)
s, q = call("POST", "/api/business/billing/quote", {"plan": "Basic", "cycle": "monthly"}, ct)
check("moving from a year of Management to Basic monthly: nothing to pay, the unused value becomes extra days", q["amountH"] == 0 and q["bonusDays"] > 300, q)
s, r = call("PUT", "/api/sa/billing/settings", {"secretKey": "sk_test_wrong"}, at)
check("a cut-short secret key is refused before saving", s == 422 and "looks wrong" in r["message"], r)
s, r = call("PUT", "/api/sa/billing/settings", {"secretKey": " sk_test_" + "w" * 30 + "\u200b\n"}, at)
check("saving a key Moyasar refuses: Ayn says so straight away", s == 200 and r["keyCheck"]["ok"] is False and r["keyCheck"]["httpStatus"] == 401, r.get("keyCheck"))
s, r = call("POST", "/api/business/billing/checkout", {"plan": "Management", "cycle": "annual"}, ct)
check("Moyasar refuses the key: clear error, no charge", s == 502 and "secret key" in r["message"], r)
call("PUT", "/api/sa/billing/settings", {"secretKey": SK}, at)

# ------------------------------------------------------------------ reminders and Ayn views
soon = time.strftime("%Y-%m-%dT%H:%M:%SZ", time.gmtime(time.time() + 2 * 86400))
call("POST", "/api/sa/billing/clients/2/plan", {"plan": "Management", "trial": True, "endsUtc": soon, "reason": "QA trial ending"}, at)
s, r = call("POST", "/api/sa/billing/reminders/run", {}, at)
s, log = call("GET", "/api/sa/billing/reminders/log?clientId=2", token=at)
check("trial ending in 2 days: the 3-day reminder went out (email + Ayn)", any(x["kind"] == "trial_ending" and x["offset"] == 3 and "ayn:sent" in (x["channels"] or "") for x in log), log[:3])
s, r = call("POST", "/api/sa/billing/reminders/run", {}, at)
s, log2 = call("GET", "/api/sa/billing/reminders/log?clientId=2", token=at)
check("run again: not sent twice", len([x for x in log2 if x["kind"] == "trial_ending"]) == len([x for x in log if x["kind"] == "trial_ending"]), (len(log), len(log2)))
s, rules = call("GET", "/api/sa/billing/reminders", token=at)
check("default reminders: trial, expiring, expired, sales cap, no sign-in", {x["kind"] for x in rules["rules"]} == {"trial_ending", "expiring", "expired", "sales_cap", "no_login"}, rules)
s, r = call("PUT", f"/api/sa/billing/reminders/{rules['rules'][0]['ruleId']}", {**rules["rules"][0], "channels": []}, at)
check("a reminder needs at least one channel", s == 422, r)
s, ov = call("GET", "/api/sa/billing/overview", token=at)
c2 = next(x for x in ov if x["clientId"] == "2")
check("Ayn overview: client 2 trial ending, warned", c2["status"] == "trial" and c2["warning"] == "trial_ending", c2)
s, cl = call("GET", "/api/sa/billing/clients/1", token=at)
check("Ayn client page: state, invoices, history", cl["state"]["planCode"] == "Management" and len(cl["invoices"]) >= 2 and any(e["kind"] == "subscription.paid" for e in cl["events"]), list(cl.keys()))
s, r = call("GET", "/api/sa/billing/overview")
check("Ayn billing needs the admin", s == 401, s)
check("no secret key in the logs", SK not in open("/tmp/api.log").read() and WH not in open("/tmp/api.log").read())

# put client 1 back on a long Basic so other tests keep working
call("POST", "/api/sa/billing/clients/1/plan", {"plan": "Management", "cycle": "annual", "endsUtc": "2027-12-31T00:00:00Z", "reason": "QA reset"}, at)
print(f"\n{'ALL PASS' if not fails else f'{fails} FAILED'}"); sys.exit(1 if fails else 0)
