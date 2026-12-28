"""
Ayn → Client → Business information (local API :5301).

Reads the business's details, refuses bad input field by field (email, VAT, CR, Saudi phone, postal code, website),
saves to the tills' copy, core.company and the control record, writes one audit row per changed field (old → new),
refuses a stale copy, does nothing when nothing changed, and is Ayn-only. Restores the original values at the end.
"""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import json, os, subprocess, sys, urllib.request, urllib.error

API = os.environ.get("API", "http://127.0.0.1:5301")
results = []


def call(method, path, body=None, token=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {token}"} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e:
        t = e.read()
        try: return e.code, json.loads(t or b"null")
        except json.JSONDecodeError: return e.code, {"raw": t.decode(errors="replace")}


def check(name, cond, detail=""):
    results.append((name, bool(cond)))
    print(("PASS " if cond else "FAIL ") + name + ("" if cond else f"  -> {str(detail)[:400]}"), flush=True)
    return bool(cond)


def store_profile():
    """The tills' copy, straight from the client database (local check only)."""
    out = subprocess.run(["psql", "-h", "127.0.0.1", "-U", "postgres", "-d", os.environ.get("CLIENT_DB", "posmain_dev"), "-Atc",
                          "select data_json from core.tenant_store where slice_name='company'"], capture_output=True, text=True,
                         env={**os.environ, "PGPASSWORD": os.environ.get("PGPASSWORD", "pgdev")})
    return (json.loads(out.stdout) if out.stdout.strip() else {}).get("profile")


def main():
    at = ayn_token(API)
    cid = os.environ.get("CLIENT_ID", "1")
    s, cur = call("GET", f"/api/sa/clients/{cid}/business", token=at)
    if not check("Ayn reads the business information", s == 200 and "values" in cur and cur.get("version"), (s, cur)):
        return
    orig, version = cur["values"], cur["version"]
    check("all fields listed with labels", len(cur["fields"]) >= 15 and all(f.get("label") for f in cur["fields"]), cur["fields"][:3])

    bad = {"email": "not-an-email", "vatNumber": "123", "crNumber": "12AB", "contactPhone": "12345", "postalCode": "1234", "website": "not a site", "nameEn": "", "nameAr": ""}
    s, r = call("PUT", f"/api/sa/clients/{cid}/business", {"version": version, "values": bad}, token=at)
    errs = (r or {}).get("errors", {})
    check("bad input refused, each field with its reason", s == 400 and all(k in errs for k in ("email", "vatNumber", "crNumber", "contactPhone", "postalCode", "website", "nameEn")), (s, errs))

    new = {"nameEn": (orig.get("nameEn") or "Test") + " QA", "email": "Billing@Example.SA", "vatNumber": "310123456700003", "crNumber": "1010123456",
           "contactPhone": "+966 50 123 4567", "postalCode": "12345", "city": "Riyadh", "website": "example.sa", "country": "sa"}
    s, r = call("PUT", f"/api/sa/clients/{cid}/business", {"version": version, "values": new, "reason": "QA test"}, token=at)
    if not check("valid changes saved", s == 200 and r.get("saved"), (s, r)):
        return
    ch = {c["field"]: c for c in r["changes"]}
    check("each change has its old and new value", ch.get("nameEn", {}).get("from") == orig.get("nameEn") and ch["nameEn"]["to"] == new["nameEn"], ch.get("nameEn"))
    check("email lower-cased, mobile tidied to 05…, country upper-cased", ch["email"]["to"] == "billing@example.sa" and ch["contactPhone"]["to"] == "0501234567"
          and (ch.get("country", {}).get("to") or "SA") == "SA", (ch.get("email"), ch.get("contactPhone"), ch.get("country")))
    check("one audit row per changed field", len(r["audit"]) == len(r["changes"]) and all(a["before"] is not None and a["after"] for a in r["audit"]), r["audit"][:2])

    s, cur2 = call("GET", f"/api/sa/clients/{cid}/business", token=at)
    check("read back shows the new values", cur2["values"]["nameEn"] == new["nameEn"] and cur2["values"]["vatNumber"] == new["vatNumber"], cur2["values"])
    p = store_profile()
    if p is not None:
        check("the tills' copy changed (they reload it)", p.get("nameEn") == new["nameEn"] and p.get("vatNumber") == new["vatNumber"]
              and p.get("address", {}).get("postalCode") == "12345", p)
    s, aud = call("GET", f"/api/sa/audit?clientId={cid}", token=at)
    rows = aud if isinstance(aud, list) else aud.get("items", aud.get("rows", []))
    vat = next((a for a in rows if a.get("action") == "client.business" and "VAT" in (a.get("label") or "")), None)
    check("audit log shows VAT old → new, by whom and why", vat and vat["after"] == new["vatNumber"] and vat.get("reason") == "QA test" and vat.get("admin"), vat)

    s, r = call("PUT", f"/api/sa/clients/{cid}/business", {"version": version, "values": {"city": "Jeddah"}}, token=at)
    check("a stale copy is refused (409)", s == 409, (s, r))
    s, r = call("PUT", f"/api/sa/clients/{cid}/business", {"version": cur2["version"], "values": cur2["values"]}, token=at)
    check("nothing changed: nothing saved, no audit", s == 200 and r.get("saved") is False, r)

    s, _ = call("GET", f"/api/sa/clients/{cid}/business")
    check("needs Ayn sign-in", s == 401, s)

    s, r = call("PUT", f"/api/sa/clients/{cid}/business", {"version": cur2["version"], "values": orig, "reason": "QA test: put back"}, token=at)
    check("original values put back", s == 200, (s, r))
    s, back = call("GET", f"/api/sa/clients/{cid}/business", token=at)
    check("restored", back["values"]["nameEn"] == orig["nameEn"] and back["values"]["vatNumber"] == orig["vatNumber"], back["values"])


if __name__ == "__main__":
    main()
    failed = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} passed")
    sys.exit(1 if failed else 0)
