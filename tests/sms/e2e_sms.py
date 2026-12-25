#!/usr/bin/env python3
"""SMS delivery e2e: a fake Msegat gateway proves that
  1. HTTP 200 with an error code in the body is reported as FAILED with the reason (the "says success, never arrives" bug),
  2. code "1" is reported as sent,
  3. per-action switches in Ayn decide which actions spend an SMS (sign-up code on, welcome off by default).

Run: API on :5301 started with SMS_MSEGAT_URL=http://127.0.0.1:5391/gw/sendsms.php, then python3 tests/sms/e2e_sms.py
"""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import json, threading, time, random, urllib.request, sys
from http.server import BaseHTTPRequestHandler, HTTPServer

API = "http://127.0.0.1:5301"
answer = {"code": "1", "message": "Success"}
received = []

class Gw(BaseHTTPRequestHandler):
    def do_POST(self):
        n = self.headers["Content-Length"]
        if n is None:  # the real gateway may read an empty body from a chunked request: fail like it would
            received.append({}); return self._send({"code": "M0001", "message": "Missing fields"})
        body = json.loads(self.rfile.read(int(n)))
        received.append(body)
        self._send(answer)
    def _send(self, a):
        out = json.dumps(a).encode()
        self.send_response(200); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(out)
    def log_message(self, *a): pass

threading.Thread(target=HTTPServer(("127.0.0.1", 5391), Gw).serve_forever, daemon=True).start()

def call(method, path, body=None, token=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r: return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b"null")

fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {detail}"))
    fails += 0 if ok else 1

s, login = (200, {"accessToken": ayn_token(API, "admin@possa.local", "Script@2026")})
tok = login.get("accessToken") or login.get("token")
check("ayn sign-in", s == 200 and tok, login)

s, cur = call("GET", "/api/sa/messaging/default", token=tok)
profile = {**(cur or {}), "smsEnabled": True, "smsProvider": "msegat", "smsUser": "TestUser", "smsSender": "TestSender", "smsKey": "test-key-not-real"}
s, _ = call("PUT", "/api/sa/messaging/default", profile, tok)
check("save default SMS account", s in (200, 204), _)
s, cur = call("PUT", "/api/sa/settings/notifications", {"smsEvents": ["signup_code", "login_otp", "forgot_password"]}, tok)
s, cur = call("GET", "/api/sa/settings/notifications", token=tok)
check("platform-wide SMS actions saved (Ayn → Settings)", sorted(cur.get("smsEvents") or []) == ["forgot_password", "login_otp", "signup_code"], cur)
s, _ = call("PUT", "/api/sa/messaging/default", {**profile, "smsKey": None, "smsEvents": ["welcome"]}, tok)
s, cur = call("GET", "/api/sa/settings/notifications", token=tok)
check("saving an account does not change the platform choice", sorted(cur.get("smsEvents") or []) == ["forgot_password", "login_otp", "signup_code"], cur)

answer.update(code="M0029", message="Invalid Sender")
s, res = call("POST", "/api/sa/messaging/default/test", {"mobile": "0551234567"}, tok)
r = (res or [{}])[0]
check("HTTP 200 + error code → reported as failed", s == 200 and r.get("ok") is False and "sender" in (r.get("error") or "").lower(), res)
check("number sent as 9665…", received and received[-1]["numbers"] == "966551234567", received[-1:])

answer.update(code="1", message="Success")
s, res = call("POST", "/api/sa/messaging/default/test", {"mobile": "0551234567"}, tok)
check("code 1 → sent", (res or [{}])[0].get("ok") is True, res)

# Sign-up: the activation code also goes by SMS (signup_code is on by default).
n = random.randint(10000000, 99999999)
before = len(received)
reg = {"owner": {"firstName": "Sms", "lastName": "Test", "email": f"sms{n}@example.test", "mobile": f"05{n}", "password": "Nazad@1234"},
       "business": {"nameEn": "Sms Test Shop", "nameAr": "متجر", "businessType": "retail", "businessCategory": None, "country": "SA", "city": "Riyadh", "district": None, "address": None},
       "tax": {"crNumber": None, "vatNumber": None, "taxStartDate": None, "isVatRegistered": False}}
s, out = call("POST", "/api/auth/register", reg)
check("sign-up started", s == 200, out)
time.sleep(1)
check("sign-up activation code sent by SMS", len(received) == before + 1 and "activation" in received[-1]["msg"], received[before:])

# Switch sign-up code off → no SMS spent.
call("PUT", "/api/sa/settings/notifications", {"smsEvents": ["login_otp"]}, tok)
before = len(received)
reg["owner"]["email"] = f"sms{n}b@example.test"; reg["owner"]["mobile"] = f"05{(n + 1) % 100000000:08d}"
s, out = call("POST", "/api/auth/register", reg)
time.sleep(1)
check("sign-up SMS switched off → nothing sent", s == 200 and len(received) == before, received[before:])

call("PUT", "/api/sa/settings/notifications", {"smsEvents": ["signup_code", "login_otp", "forgot_password"]}, tok)
answer.update(code="M0037", message="Unable to send SMS. Your Static IP address is not registered")
s, res = call("POST", "/api/sa/messaging/default/test", {"mobile": "0551234567"}, tok)
check("M0037 explained: register the server's IP with Msegat", "ip address is not registered" in ((res or [{}])[0].get("error") or "").lower(), res)
call("PUT", "/api/sa/messaging/default", {**profile, "smsKey": None, "smsEnabled": False}, tok)
print(f"\n{'ALL PASS' if fails == 0 else f'{fails} FAILED'}")
sys.exit(1 if fails else 0)
