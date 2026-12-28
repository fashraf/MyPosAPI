"""
Checkout by business type (local API :5301): Ayn → Menu by business type → Checkout. Ayn saves a type's checkout
(order types, customer, served by); a till of that type receives it with its menu; bad values are refused; the change
is audited old → new. Puts the client's type and the barber checkout back as they were.
"""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import json, os, sys, urllib.request, urllib.error

API = os.environ.get("API", "http://127.0.0.1:5301")
USER, PASSWORD = os.environ.get("ZUSER", "owner@alnoor.sa"), os.environ.get("ZPASS", "Print@Drawer2026")
results = []

def call(method, path, body=None, token=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {token}"} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r: return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e:
        t = e.read()
        try: return e.code, json.loads(t or b"null")
        except json.JSONDecodeError: return e.code, {"raw": t.decode(errors="replace")[:300]}

def check(name, cond, detail=""):
    results.append((name, bool(cond)))
    print(("PASS " if cond else "FAIL ") + name + ("" if cond else f"  -> {str(detail)[:400]}"), flush=True)
    return bool(cond)

def main():
    at = ayn_token(API)
    s, tm = call("GET", "/api/sa/type-menu", token=at)
    old = next((x for x in tm if x["businessType"] == "barber"), None)
    menu = (old or {}).get("menu") or {"kitchen": False, "collection": False, "ingredients": False}

    s, r = call("POST", "/api/sa/type-menu", {"businessType": "barber", "menu": menu, "checkout": {"orderTypes": [], "customer": "sometimes", "servedBy": "required"}}, token=at)
    check("a wrong value is refused", s == 400, (s, r))
    s, r = call("POST", "/api/sa/type-menu", {"businessType": "barber", "menu": menu, "checkout": {"orderTypes": ["takeaway"], "defaultOrderType": "delivery"}}, token=at)
    check("a default outside the order types is refused", s == 400, (s, r))
    s, r = call("POST", "/api/sa/type-menu", {"businessType": "barber", "menu": menu,
                                              "checkout": {"orderTypes": [], "customer": "optional", "servedBy": "required", "extra": "x"}}, token=at)
    check("Ayn saves the barber checkout", s == 200, (s, r))
    s, tm = call("GET", "/api/sa/type-menu", token=at)
    b = next(x for x in tm if x["businessType"] == "barber")
    check("Ayn reads it back (unknown keys dropped)", b["checkout"] == {"orderTypes": [], "customer": "optional", "servedBy": "required"}, b)
    s, aud = call("GET", "/api/sa/audit", token=at)
    rows = aud if isinstance(aud, list) else aud.get("items", [])
    check("audited old → new", any(a.get("action") == "type.checkout" and "servedBy" in (a.get("after") or "") for a in rows))

    # A barber's till: make the local client a barber for a moment.
    s, biz = call("GET", "/api/sa/clients/1/business", token=at)
    prev_type = biz["values"].get("businessType")
    call("PUT", "/api/sa/clients/1/business", {"version": biz["version"], "values": {"businessType": "barber"}, "reason": "QA"}, token=at)
    s, r = call("POST", "/api/auth/login", {"identifier": USER, "password": PASSWORD})
    if r.get("challengeId"): s, r = call("POST", "/api/auth/verify", {"challengeId": r["challengeId"], "code": "1234"})
    tok = r.get("accessToken") or r.get("token")
    s, m = call("GET", "/api/business/menu", token=tok)
    check("the barber's till gets its checkout with its menu", s == 200 and m.get("businessType") == "barber" and m.get("checkout", {}).get("servedBy") == "required"
          and m["checkout"]["orderTypes"] == [], (s, m))

    s, biz = call("GET", "/api/sa/clients/1/business", token=at)
    call("PUT", "/api/sa/clients/1/business", {"version": biz["version"], "values": {"businessType": prev_type or ""}, "reason": "QA: put back"}, token=at)
    s, m = call("GET", "/api/business/menu", token=tok)
    check("client type put back", m.get("businessType") == ((prev_type or "").lower() or None), m)
    if old:
        call("POST", "/api/sa/type-menu", {"businessType": "barber", "menu": old["menu"], "checkout": old.get("checkout")}, token=at)

if __name__ == "__main__":
    main()
    failed = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} passed")
    sys.exit(1 if failed else 0)
