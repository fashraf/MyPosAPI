#!/usr/bin/env python3
"""Scheduled platform report e2e: schedule CRUD + validation, preview, send now, and the scheduler sending a due report
by itself and moving next run forward by the repeat. Needs the API on :5301 and the mail sink (/tmp/mailsink) as the
default email account."""
import json, os, sys, time, urllib.request
from datetime import datetime, timedelta, timezone

API = "http://127.0.0.1:5301"
SINK = os.environ.get("MAIL_SINK", "/tmp/mailsink")
fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {str(detail)[:400]}"))
    fails += 0 if ok else 1
def call(method, path, body=None, token=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=90) as r: return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b"null")
def mails(): return set(os.listdir(SINK)) if os.path.isdir(SINK) else set()
def found(before, needle):
    for f in mails() - before:
        if needle in open(os.path.join(SINK, f), errors="ignore").read(): return True
    return False

s, login = call("POST", "/api/sa/auth/login", {"email": "admin@possa.local", "password": "Script@2026", "otp": "1234"})
tok = login.get("accessToken") or login.get("token")
check("ayn sign-in", s == 200 and tok, login)

s, _ = call("GET", "/api/sa/reports")
check("reports need Ayn sign-in", s == 401, s)

iso = lambda d: d.astimezone(timezone.utc).strftime("%Y-%m-%dT%H:%M:%SZ")
now = datetime.now(timezone.utc)
s, bad = call("POST", "/api/sa/reports", {"name": "Bad", "recipients": ["not-an-email"], "firstRunAtUtc": iso(now), "repeatHours": 24}, tok)
check("wrong email refused", s == 422 and bad.get("field") == "recipients", bad)
s, bad = call("POST", "/api/sa/reports", {"name": "Bad", "recipients": ["a@b.sa"], "firstRunAtUtc": iso(now), "repeatHours": 5}, tok)
check("unknown repeat refused", s == 422 and bad.get("field") == "repeatHours", bad)

s, pv = call("GET", "/api/sa/reports/preview?hours=24", token=tok)
check("preview builds", s == 200 and "Sales" in pv["html"] and "API speed" in pv["html"] and "sign-ins" in pv["subject"], pv if s != 200 else pv["subject"])
check("preview has every client", s == 200 and len(pv["data"]["rows"]) == pv["data"]["clients"], pv.get("data", {}).get("clients"))

s, secs = call("GET", "/api/sa/reports/sections", token=tok)
check("report sections listed (sign-ins, failed sign-ins, business days, API/DB errors …)", s == 200 and {"logins", "login_failed", "sessions", "api_errors", "db_errors", "orders"} <= {x["id"] for x in secs}, secs)
s, bad = call("POST", "/api/sa/reports", {"name": "Bad", "recipients": ["a@b.sa"], "firstRunAtUtc": iso(now), "repeatHours": 24, "sections": []}, tok)
check("a report with nothing ticked is refused", s == 422 and bad.get("field") == "sections", bad)
s, pv = call("GET", "/api/sa/reports/preview?hours=24&sections=logins,login_failed", token=tok)
check("only the ticked sections are in the email", s == 200 and "Failed sign-ins" in pv["html"] and ">Sales<" not in pv["html"] and "By client" not in pv["html"], pv.get("subject"))

# Due one minute ago → the scheduler sends it within its next pass (every minute).
before = mails()
name = f"E2E report {int(time.time())}"
s, sch = call("POST", "/api/sa/reports", {"name": name, "recipients": ["Fahad@Example.test", "ops@example.test; fahad@example.test"], "firstRunAtUtc": iso(now - timedelta(minutes=1)), "repeatHours": 24, "sections": ["orders", "sessions", "db_errors"]}, tok)
check("schedule saved, emails cleaned and de-duplicated", s == 200 and sch["recipients"] == ["fahad@example.test", "ops@example.test"], sch)
check("its ticked sections are kept", sch.get("sections") == ["orders", "sessions", "db_errors"], sch.get("sections"))
nxt = datetime.fromisoformat(sch["nextRunAtUtc"].replace("Z", "+00:00"))
check("next run is on the grid (first + 24 h)", abs((nxt - (now - timedelta(minutes=1) + timedelta(hours=24))).total_seconds()) < 5, sch["nextRunAtUtc"])

# Make it due now (first run in the past on the grid: first = now - 24h + 30s → next = now + 30s).
s, sch = call("PUT", f"/api/sa/reports/{sch['id']}", {"name": name, "recipients": sch["recipients"], "firstRunAtUtc": iso(now - timedelta(hours=24) + timedelta(seconds=20)), "repeatHours": 24, "sections": sch["sections"]}, tok)
deadline = time.time() + 150
while time.time() < deadline and not found(before, name): time.sleep(5)
check("scheduler sent it by itself to every recipient", sum(1 for f in mails() - before if name in open(os.path.join(SINK, f), errors="ignore").read()) >= 2, sorted(mails() - before))
s, lst = call("GET", "/api/sa/reports", token=tok)
mine = next((x for x in lst if x["id"] == sch["id"]), {})
check("last run recorded as sent, next run moved a day on", mine.get("lastStatus") == "sent" and datetime.fromisoformat(mine["nextRunAtUtc"].replace("Z", "+00:00")) > datetime.now(timezone.utc) + timedelta(hours=23), mine)

before = mails()
s, r = call("POST", f"/api/sa/reports/{sch['id']}/send", {}, tok)
check("send now", s == 200 and r["sent"] == 2 and not r["failed"], r)

s, _ = call("DELETE", f"/api/sa/reports/{sch['id']}", token=tok)
check("delete", s == 204, s)
print(f"\n{'ALL PASS' if fails == 0 else f'{fails} FAILED'}")
sys.exit(1 if fails else 0)
