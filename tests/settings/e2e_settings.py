#!/usr/bin/env python3
"""Ayn → Settings → QR code: the platform's receipt QR size reaches every client; square only; range enforced."""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import json, sys, urllib.request
API = "http://127.0.0.1:5301"
fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {detail}")); fails += 0 if ok else 1
def call(method, path, body=None, token=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=30) as r: return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b"null")
at = ayn_token(API)
s, l = call("POST", "/api/auth/login", {"identifier": "khalid@najd.sa", "password": "Nazad@1234"})
s, v = call("POST", "/api/auth/verify", {"challengeId": l["challengeId"], "code": "1234"}); ct = v["accessToken"]
s, r = call("PUT", "/api/sa/settings/qr", {"widthPx": 300, "heightPx": 280}, at)
check("width and height must match (a QR is square)", s == 422 and r.get("field") == "heightPx", r)
s, r = call("PUT", "/api/sa/settings/qr", {"widthPx": 50, "heightPx": 50}, at)
check("too small refused", s == 422, r)
s, r = call("PUT", "/api/sa/settings/qr", {"widthPx": 312, "heightPx": 312}, at)
check("saved", s == 200 and r["widthPx"] == 312, r)
s, r = call("GET", "/api/business/print-defaults", token=ct)
check("a client gets the platform QR size", s == 200 and r["qrSizePx"] == 312, r)
s, r = call("GET", "/api/business/print-defaults")
check("needs sign-in", s == 401, s)
s, r = call("PUT", "/api/sa/settings/qr", {"widthPx": None, "heightPx": None}, at)
s, r = call("GET", "/api/business/print-defaults", token=ct)
check("cleared → each paper's default", r.get("qrSizePx") is None, r)
s, r = call("GET", "/api/sa/settings/outbound-ip", token=at)
check("outbound IP lookup answers (IP or a plain reason)", s == 200 and (r.get("ip") or r.get("error")), r)
print(f"\n{'ALL PASS' if not fails else f'{fails} FAILED'}"); sys.exit(1 if fails else 0)
