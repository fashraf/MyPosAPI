"""
Print and cash drawer log, end to end through the API (local API on :5301, dev OTP 1234).

A till reports how each print and drawer opening went (done/failed, total ms, each step, reason); Ayn's
Order & print speed shows it: receipt red with its reason when it failed, the drawer for the order, "why slow",
"no sale" drawer openings, and the API calls (with their SQL) behind one order. Older tills that send only
kind + printer still work. Prints PASS/FAIL per check, exits non-zero on any failure.
"""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import json, os, sys, uuid, urllib.request, urllib.error

API = os.environ.get("API", "http://127.0.0.1:5301")
USER, PASSWORD = os.environ.get("ZUSER", "owner@alnoor.sa"), os.environ.get("ZPASS", "Print@Drawer2026")
results = []


def call(method, path, body=None, token=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {token}"} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e:
        text = e.read()
        try:
            return e.code, json.loads(text or b"null")
        except json.JSONDecodeError:
            return e.code, {"raw": text.decode(errors="replace")}


def check(name, cond, detail=""):
    results.append((name, bool(cond)))
    print(("PASS " if cond else "FAIL ") + name + ("" if cond else f"  -> {detail}"), flush=True)
    return cond


def login():
    s, r = call("POST", "/api/auth/login", {"identifier": USER, "password": PASSWORD})
    if s == 200 and r.get("challengeId"):
        s, r = call("POST", "/api/auth/verify", {"challengeId": r["challengeId"], "code": "1234"})
    return r.get("accessToken") or r.get("token"), r


def sale_body(branch, item, unit=1500):
    tax = round(unit * 15 / 115)
    return {"idempotencyKey": str(uuid.uuid4()), "sale": {
        "branchId": str(branch), "customerId": None, "cashierName": "e2e", "orderType": "takeaway",
        "lines": [{"id": "l0", "itemId": str(item["id"]), "kind": "simple", "nameAr": item.get("nameAr") or "صنف", "nameEn": item.get("nameEn") or "Item",
                   "quantity": 1, "unitPriceH": unit, "unitCostH": 0, "discountH": 0}],
        "payments": [{"method": "cash", "amountH": unit}], "discountH": 0, "subtotalH": unit - tax, "taxH": tax, "totalH": unit,
        "tenderedH": unit, "changeH": 0, "zatca": {},
        "tax": {"enabled": True, "inclusive": True, "name": "VAT", "registrationLabel": "VAT number",
                "lines": [{"label": "VAT 15%", "name": "VAT", "percent": 15, "taxableH": unit - tax, "taxH": tax}]}}}


def ensure_user():
    """Ayn gives the seeded cashier a password the first time (Ayn → client → user → sign-in details)."""
    at = ayn_token(API)
    s, clients = call("GET", "/api/sa/clients", token=at)
    for c in (clients.get("items") if isinstance(clients, dict) else clients) or []:
        s, us = call("GET", f"/api/sa/clients/{c['id']}/users", token=at)
        for u in (us.get("items") if isinstance(us, dict) else us) or []:
            if (u.get("email") or "").lower() == USER:
                call("POST", f"/api/sa/clients/{c['id']}/users/{u.get('userId') or u.get('id')}/sign-in", {"email": USER, "password": PASSWORD}, token=at)
                return


def main():
    token, me = login()
    if not token:
        ensure_user()
        token, me = login()
    if not check("till user signs in", token, me):
        return
    s, me = call("GET", "/api/auth/me", token=token)
    branches = me.get("branchIds") or me.get("user", {}).get("branchIds") or []
    s, br = call("GET", "/api/business/branches", token=token)
    branch = branches[0] if branches else ((br.get("items") if isinstance(br, dict) else br) or [{}])[0].get("id")
    call("POST", "/api/restaurant-sessions/open", {"branchId": branch, "openingBalanceH": 0, "idempotencyKey": str(uuid.uuid4())}, token=token)
    s, items = call("GET", "/api/catalog/items?pageSize=5", token=token)
    item = (items.get("items") if isinstance(items, dict) else items)[0]

    s, a = call("POST", "/api/sales", sale_body(branch, item), token=token)
    s2, b = call("POST", "/api/sales", sale_body(branch, item, 2500), token=token)
    if not check("two cash sales saved", s == 200 and s2 == 200, (s, s2, a if s != 200 else b)):
        return
    inv_a, inv_b = a["invoiceNumber"], b["invoiceNumber"]

    # Sale A: drawer opened, first print failed (paper out), retry printed fast.
    s1, _ = call("POST", f"/api/orders/{inv_a}/events", {"kind": "drawer_open", "detail": "SUNMI V2s", "ok": True, "ms": 180, "via": "app-sunmi", "deviceId": "dev-e2e", "source": "app"}, token=token)
    s2, _ = call("POST", f"/api/orders/{inv_a}/events", {"kind": "print_receipt", "detail": "SUNMI", "ok": False, "ms": 640, "steps": {"save": 300, "lookup": 2, "render": 30, "app": 600},
                                                          "error": "Out of paper", "errorCode": "FAILED", "via": "app", "source": "app"}, token=token)
    s3, _ = call("POST", f"/api/orders/{inv_a}/events", {"kind": "print_receipt", "detail": "SUNMI", "ok": True, "ms": 420, "steps": {"lookup": 1, "render": 25, "app": 390, "app.send": 300},
                                                          "via": "app", "source": "app"}, token=token)
    check("till reports drawer, failed print and retry", (s1, s2, s3) == (204, 204, 204), (s1, s2, s3))

    # Sale B: slow print (Bluetooth send 2.4 s), drawer failed. And an old till: kind + printer only.
    call("POST", f"/api/orders/{inv_b}/events", {"kind": "print_receipt", "detail": "XP-58", "ok": True, "ms": 2600,
                                                 "steps": {"save": 120, "lookup": 3, "render": 40, "send": 2437}, "via": "bluetooth", "source": "web"}, token=token)
    call("POST", f"/api/orders/{inv_b}/events", {"kind": "drawer_open", "ok": False, "ms": 5000, "error": "XP-58 did not answer within 5 s.", "errorCode": "TIMEOUT", "via": "bluetooth"}, token=token)
    s, _ = call("POST", f"/api/orders/{inv_b}/events", {"kind": "print_kitchen", "detail": "Kitchen"}, token=token)
    check("an older till (kind and printer only) still works", s == 204, s)

    # Step names are checked: nothing odd gets stored.
    s, _ = call("POST", f"/api/orders/{inv_b}/events", {"kind": "print_other", "ok": True, "ms": 10, "steps": {"x' OR 1=1 --": 5, "ok": 1}}, token=token)
    check("odd step names are dropped, the event is kept", s == 204, s)
    s, _ = call("POST", f"/api/orders/{inv_b}/events", {"kind": "drop_table"}, token=token)
    check("unknown kinds are refused", s == 422, s)

    # A drawer opened without a sale.
    s, _ = call("POST", "/api/orders/device-events", {"kind": "drawer_open", "ok": True, "ms": 95, "via": "usb", "reason": "no_sale", "source": "web"}, token=token)
    check("'no sale' drawer opening is recorded", s == 204, s)
    s, _ = call("POST", "/api/orders/device-events", {"kind": "print_receipt"}, token=token)
    check("only the drawer goes without an order", s == 422, s)
    s, _ = call("POST", "/api/orders/device-events", {"kind": "drawer_open"})
    check("needs sign-in", s == 401, s)

    s, tl = call("GET", f"/api/orders/{inv_a}/timeline", token=token)
    kinds = [(x["kind"], x.get("detail")) for x in tl.get("steps", [])]
    check("order timeline shows the failure with its reason", any(k == "print_receipt" and (d or "").startswith("FAILED: Out of paper") for k, d in kinds), kinds)
    check("order timeline shows the drawer and print times", any(k == "drawer_open" and "180 ms" in (d or "") for k, d in kinds), kinds)

    # Ayn.
    at = ayn_token(API)
    s, clients = call("GET", "/api/sa/clients", token=at)
    lst = clients.get("items") if isinstance(clients, dict) else clients
    s, sp = call("GET", "/api/sa/orders/speed?days=1", token=at)
    if not check("Ayn order speed answers", s == 200, (s, str(sp)[:300])):
        return
    rows = {o["invoiceNo"]: o for o in sp["list"]}
    oa, ob = rows.get(int(inv_a)) or rows.get(inv_a), rows.get(int(inv_b)) or rows.get(inv_b)
    check("both orders listed", oa and ob, list(rows)[:5])
    if not (oa and ob):
        return
    check("A: receipt done on the retry, 1 failed try", oa["receipt"]["ok"] and oa["receipt"]["tries"] == 2 and oa["receipt"]["failedTries"] == 1, oa["receipt"])
    check("A: drawer opened in 180 ms through the SUNMI app", oa["drawer"]["ok"] and oa["drawer"]["ms"] == 180 and oa["drawer"]["via"] == "app-sunmi", oa["drawer"])
    check("A: print log keeps the failure reason", any((not p["ok"]) and p["error"] == "Out of paper" for p in oa["printLog"]), oa["printLog"])
    check("B: slow print explained (Bluetooth send)", "sending to the printer took 2437 ms" in (ob["receipt"]["why"] or "") and "Bluetooth" in ob["receipt"]["why"], ob["receipt"])
    check("B: drawer red with its reason", ob["drawer"]["ok"] is False and "did not answer" in ob["drawer"]["error"], ob["drawer"])
    check("B: step names cleaned", all("OR" not in k for p in ob["printLog"] for k in (p.get("steps") or {})), ob["printLog"])
    pr, dr = sp["print"], sp["drawer"]
    check("summary: median and under-1-second share", pr["medianMs"] is not None and pr["underOneSecondPct"] is not None, pr)
    check("summary: drawer opened / failed counted", dr["opened"] >= 1 and dr["failed"] >= 1, dr)
    check("summary: 'no sale' openings listed with reason", any(n["reason"] == "no_sale" and n["via"] == "usb" for n in dr["noSale"]), dr["noSale"][:3])

    cid = oa["clientId"]
    s, calls = call("GET", f"/api/sa/clients/{cid}/orders/{inv_a}/calls", token=at)
    check("Ayn: API calls behind the order", s == 200 and any(c["path"].startswith("/api/sales") and c["method"] == "POST" for c in calls.get("calls", [])), (s, str(calls)[:400]))
    sale_call = next((c for c in calls.get("calls", []) if c["path"].startswith("/api/sales") and c["method"] == "POST"), None)
    check("each call has its time and SQL (no values)", sale_call and sale_call["ms"] >= 0 and len(sale_call["queries"]) > 0
          and all("Nazad@1234" not in (q["sql"] or "") for q in sale_call["queries"]), sale_call and sale_call.get("queries", [])[:2])
    check("the order's events are in the drill-down", len(calls.get("events", [])) >= 3, calls.get("events"))
    s, _ = call("GET", f"/api/sa/clients/{cid}/orders/{inv_a}/calls", token=token)
    check("a client's cashier cannot read Ayn", s in (401, 403), s)


if __name__ == "__main__":
    main()
    failed = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} passed")
    sys.exit(1 if failed else 0)
