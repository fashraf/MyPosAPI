"""Ayn administrators: edit details and password (with checks), hand over the owner role, Google sign-in off.
Local API on :5301 (RateLimiting__AuthPermitLimit=500)."""
import json, os, sys, time, urllib.error, urllib.request
sys.path.insert(0, os.path.join(os.path.dirname(os.path.abspath(__file__)), ".."))
from ayn_login import ayn_token

API = "http://127.0.0.1:5301"; H = {"Content-Type": "application/json", "Host": "admin.localtest.me"}
fails = []
def ok(n, c, d=""):
    print(("PASS " if c else "FAIL ") + n + ("" if c else f" → {d}")); c or fails.append(n)
def call(m, p, b=None, t=None):
    h = dict(H); t and h.update(Authorization="Bearer " + t)
    r = urllib.request.Request(API + p, method=m, data=None if b is None else json.dumps(b).encode(), headers=h)
    try:
        with urllib.request.urlopen(r, timeout=30) as x: return x.status, json.loads(x.read() or b"null")
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b"{}")

tok = ayn_token(API)
st, o = call("GET", "/api/sa/auth/options"); ok("Google sign-in is off", o.get("googleClientId") is None)
st, g = call("POST", "/api/sa/auth/google", {"credential": "x"}); ok("Google sign-in endpoint gone", st in (404, 405))
stamp = int(time.time())
st, a = call("POST", "/api/sa/admins", {"username": f"ed{stamp}", "name": "Edit Me", "email": f"ed{stamp}@example.com", "mobile": "0500000001", "signIn": "google"}, tok)
ok("new administrators always get a password", st == 200 and a.get("temporaryPassword"), a)
lst = call("GET", "/api/sa/admins", None, tok)[1]
me = [x for x in lst if x["isOwner"]][0]; other = [x for x in lst if x["username"] == f"ed{stamp}"][0]
ok("mobile kept", other.get("mobile") == "0500000001")
st, r = call("PUT", f"/api/sa/admins/{other['id']}", {"name": "Edited Name", "username": f"edx{stamp}", "email": f"edx{stamp}@example.com", "mobile": "0500000002", "role": "Support"}, tok)
ok("edit name, username, email, mobile, role", st == 200 and set(r["changed"]) == {"name", "username", "email", "mobile", "role"}, r)
st, r = call("PUT", f"/api/sa/admins/{other['id']}", {"newPassword": "short1"}, tok); ok("weak password refused", st == 422)
st, r = call("PUT", f"/api/sa/admins/{other['id']}", {"newPassword": "NewPassw0rd2026"}, tok); ok("new password set", st == 200 and "password" in r["changed"])
st, s1 = call("POST", "/api/sa/auth/login", {"identifier": f"edx{stamp}", "password": "NewPassw0rd2026"}); ok("they sign in with it (then authenticator)", st == 200 and s1.get("twoFactor") == "enroll")
lst = call("GET", "/api/sa/admins", None, tok)[1]; o2 = [x for x in lst if x["id"] == other["id"]][0]
ok("a password set by someone else must be changed", o2["mustChangePassword"] is True)
st, r = call("PUT", f"/api/sa/admins/{other['id']}", {"email": "admin@possa.local"}, tok); ok("email used elsewhere refused", st == 409)
st, r = call("PUT", f"/api/sa/admins/{me['id']}", {"role": "Support"}, tok); ok("owner's role does not change", st == 422)
st, r = call("PUT", f"/api/sa/admins/{me['id']}", {"name": me["name"]}, tok); ok("nothing changed → nothing written", st == 200 and r["changed"] == [])
st, r = call("POST", f"/api/sa/admins/{other['id']}/make-owner", None, tok); ok("owner hands over the owner role", st == 200)
lst = call("GET", "/api/sa/admins", None, tok)[1]
ok("exactly one owner, the new one", [x["id"] for x in lst if x["isOwner"]] == [other["id"]])
st, r = call("PUT", f"/api/sa/admins/{other['id']}", {"name": "Hijack"}, tok); ok("a non-owner cannot edit the owner", st == 403)
st, r = call("POST", f"/api/sa/admins/{me['id']}/make-owner", None, tok); ok("a non-owner cannot take the owner role", st == 403)
# put things back: sign in as the new owner and hand the role back
t2 = ayn_token(API, f"edx{stamp}", "NewPassw0rd2026")
st, r = call("POST", f"/api/sa/admins/{me['id']}/make-owner", None, t2); ok("role handed back", st == 200)
st, r = call("POST", f"/api/sa/admins/{other['id']}/status", {"active": False}, tok); ok("clean up", st == 200)
print("\nALL PASS" if not fails else f"\n{len(fails)} FAILED"); sys.exit(1 if fails else 0)
