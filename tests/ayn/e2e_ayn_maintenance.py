"""
Ayn → Maintenance (local API :5301): Type features, Plan features, Feature lookup and Devices on real data.

Features: catalogue (plan features + screens), each type's screens (saved menu or recommendation) plus plan features,
the type × plan matrix from control.plan, saving a type's screens (= Ayn → Type menu, POSMAIN reads it) and a plan's
features/limits, each audited. Devices: add with validation, unique serial, lifecycle (assign → active → suspended →
available → retired), history, warranty window, per client, audit. Leaves the data as it found it (test device retired).
"""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import json, os, sys, time, urllib.request, urllib.error

API = os.environ.get("API", "http://127.0.0.1:5301")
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
    # ---------------------------------------------------------------- features
    s, cat = call("GET", "/api/sa/features", token=at)
    check("feature catalogue loads (plan features and screens)", s == 200 and any(f["scope"] == "plan" for f in cat) and any(f["key"] == "kitchen" for f in cat)
          and all(f["label"] and f["blurb"] for f in cat), (s, cat))
    s, bt = call("GET", "/api/sa/features/by-type", token=at)
    check("every business type has its features", s == 200 and len(bt) >= 12 and "kitchen" in bt["Restaurant"] and "kitchen" not in bt["Retail"] and "pos" in bt["Retail"], (s, list(bt)[:5]))
    s, mx = call("GET", "/api/sa/features/matrix", token=at)
    ok = s == 200 and "Restaurant" in mx and len(mx["Restaurant"]) >= 3
    check("type × plan matrix from the real plans", ok, (s, str(mx)[:300]))
    if ok:
        plan = next(iter(mx["Restaurant"]))
        cfg = mx["Restaurant"][plan]
        check("a plan includes the type's screens and its own features, with limits and price", "kitchen" in cfg["features"] and "pos" in cfg["features"]
              and "durationUnit" in cfg and "status" in cfg, cfg)
    s, orph = call("GET", "/api/sa/features/orphans?type=Restaurant&plan=Basic", token=at)
    check("orphans answer", s == 200 and orph == [], (s, orph))

    before = bt["Barber"]
    screens = [k for k in before if k in {f["key"] for f in cat if f["scope"] == "type"}]
    want = [k for k in screens if k != "discounts"] + (["kitchen"] if "kitchen" not in screens else [])
    s, r = call("PUT", "/api/sa/features/types/Barber", {"features": want + ["pos"]}, token=at)
    check("saving a type's screens", s == 200 and r["saved"] and set(r["features"]) == set(want), (s, r))
    s, tm = call("GET", "/api/sa/type-menu", token=at)
    barber = next((x for x in tm if x["businessType"] == "barber"), None)
    check("same as Ayn → Type menu (POSMAIN reads it)", barber and barber["menu"]["kitchen"] is True and barber["menu"]["discounts"] is False, barber)
    s, _ = call("PUT", "/api/sa/features/types/Spaceship", {"features": []}, token=at)
    check("unknown business type refused", s == 400, s)
    call("PUT", "/api/sa/features/types/Barber", {"features": screens}, token=at)   # put back
    s, bt2 = call("GET", "/api/sa/features/by-type", token=at)
    check("type put back", sorted(bt2["Barber"]) == sorted(before), (bt2["Barber"], before))

    code = "Basic" if "Basic" in mx["Restaurant"] else next(iter(mx["Restaurant"]))
    old = mx["Restaurant"][code]
    s, r = call("PUT", f"/api/sa/features/plans/{code}", {"features": old["planFeatures"] + ["purchasing"], "users": 7, "devices": old["devices"],
                                                          "branches": old["branches"], "status": old["status"], "reason": "QA"}, token=at)
    check("saving a plan's features and limits, audited", s == 200 and r["saved"] and len(r["audit"]) >= 1, (s, r))
    s, mx2 = call("GET", "/api/sa/features/matrix", token=at)
    check("plan change shows for every type", all("purchasing" in mx2[t][code]["features"] and mx2[t][code]["users"] == 7 for t in mx2), mx2["Retail"][code])
    s, r = call("PUT", f"/api/sa/features/plans/{code}", {"features": old["planFeatures"], "users": 0}, token=at)
    check("bad limit refused", s == 400, (s, r))
    call("PUT", f"/api/sa/features/plans/{code}", {"features": old["planFeatures"], "users": old["users"], "devices": old["devices"],
                                                   "branches": old["branches"], "status": old["status"], "reason": "QA: put back"}, token=at)

    # ---------------------------------------------------------------- devices
    serial = f"QA{int(time.time())}"
    s, r = call("POST", "/api/sa/devices", {"serial": "", "name": "", "macAddress": "zz", "imei": "12", "purchasedOn": "2026-12-01", "warrantyEndsOn": "2026-01-01"}, token=at)
    errs = (r or {}).get("errors", {})
    check("device: bad input refused field by field", s == 400 and all(k in errs for k in ("serial", "name", "macAddress", "imei", "warrantyEndsOn")), (s, errs))
    s, d = call("POST", "/api/sa/devices", {"serial": serial, "name": "QA iMin Swan 1", "manufacturer": "iMin", "model": "Swan 1", "type": "Countertop",
                                            "macAddress": "a4:b2:19:c4:7e:01", "purchasedOn": "2026-12-01", "warrantyEndsOn": "2027-01-15", "status": "available"}, token=at)
    if not check("device added to stock", s == 200 and d["id"].startswith("DEV-") and d["status"] == "available" and d["macAddress"] == "A4:B2:19:C4:7E:01", (s, d)):
        return
    s, r = call("POST", "/api/sa/devices", {"serial": serial.lower(), "name": "dup"}, token=at)
    check("same serial refused", s == 400 and "serial" in r.get("errors", {}), (s, r))
    s, r = call("POST", f"/api/sa/devices/{d['id']}/status", {"to": "active"}, token=at)
    check("cannot activate a device that belongs to nobody", s == 400, (s, r))
    s, r = call("POST", f"/api/sa/devices/{d['id']}/status", {"to": "assigned"}, token=at)
    check("assign needs a client", s == 400, (s, r))
    s, d2 = call("POST", "/api/sa/devices", {**d, "clientId": "1", "branchName": "Main branch"}, token=at)
    check("picking a client in Edit assigns it", s == 200 and d2.get("clientId") == "1" and d2["status"] == "assigned", (s, d2))
    # Put it with the client: assign through the lifecycle (edit then move).
    s, d3 = call("POST", "/api/sa/devices", {"serial": serial + "B", "name": "QA printer", "type": "Printer", "status": "assigned", "clientId": "1",
                                             "branchName": "Main branch", "purchasedOn": "2026-12-01", "warrantyEndsOn": "2027-02-01"}, token=at)
    check("a device can be added straight to a client", s == 200 and d3["status"] == "assigned" and d3["clientId"] == "1" and d3.get("clientName"), (s, d3))
    s, r = call("POST", f"/api/sa/devices/{d3['id']}/status", {"to": "active"}, token=at)
    check("assigned → active (install date set)", s == 200 and r["status"] == "active" and r.get("installedOn"), (s, r))
    s, r = call("POST", f"/api/sa/devices/{d3['id']}/status", {"to": "suspended"}, token=at)
    check("suspending needs a reason", s == 400, (s, r))
    s, r = call("POST", f"/api/sa/devices/{d3['id']}/status", {"to": "suspended", "reason": "No heartbeat for 3 days"}, token=at)
    check("active → suspended", s == 200 and r["status"] == "suspended", (s, r))
    s, r = call("POST", f"/api/sa/devices/{d3['id']}/status", {"to": "available"}, token=at)
    check("back to stock clears the client", s == 200 and r["status"] == "available" and r.get("clientId") is None, (s, r))
    s, hist = call("GET", f"/api/sa/devices/{d3['id']}/history", token=at)
    check("history lists each step with who", s == 200 and len(hist) >= 4 and all(h["by"] for h in hist), hist)
    s, lst = call("GET", "/api/sa/devices", token=at)
    check("register lists the devices", s == 200 and any(x["serial"] == serial for x in lst), (s, len(lst) if isinstance(lst, list) else lst))
    s, w = call("GET", "/api/sa/devices/warranty?days=60", token=at)
    check("warranty ending within 60 days", s == 200 and any(x["serial"] == serial for x in w) and all(x["daysOfWarranty"] <= 60 for x in w), (s, w[:2] if isinstance(w, list) else w))
    s, ch = call("GET", "/api/sa/clients/1/hardware", token=at)
    check("client's hardware answers", s == 200 and isinstance(ch, list), (s, ch))
    s, aud = call("GET", "/api/sa/audit", token=at)
    rows = aud if isinstance(aud, list) else aud.get("items", [])
    check("device changes in the audit log", any(a.get("action") == "device.status" for a in rows) and any(a.get("action") == "device.add" for a in rows))
    s, _ = call("GET", "/api/sa/devices")
    check("needs Ayn sign-in", s == 401, s)
    for x in (d, d3):
        call("POST", f"/api/sa/devices/{x['id']}/status", {"to": "retired", "reason": "QA test device"}, token=at)
    s, r = call("POST", f"/api/sa/devices/{d['id']}/status", {"to": "available"}, token=at)
    check("retired is final", s == 400, (s, r))

if __name__ == "__main__":
    main()
    failed = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} passed")
    sys.exit(1 if failed else 0)
