#!/usr/bin/env python3
"""
ZATCA phase 2 end to end, through the API, against tests/zatca/emulator.py (which judges documents with ZATCA's SDK).

  API:      Zatca__EmulatorUrl=http://127.0.0.1:5390 Tenancy__FallbackSlug=pos1 on :5301 (fixed dev OTP 1234)
  Emulator: ZATCA_SDK_RUN=<sdk runner> python3 tests/zatca/emulator.py 5390

Covers: profile, a second branch, wrong OTP, one-OTP connect (certificate, every compliance check, production),
test invoice, signed phase 2 QR on a sale, reporting, B2B clearance, return and cancellation credit notes, ZATCA down
(retry, then manual send), ZATCA rejecting (manual resend), an unconnected branch (phase 1 QR), the log (no secrets),
and Ayn acting for the client. Prints PASS/FAIL per check and exits non-zero on any failure.
"""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import base64, json, os, sys, time, uuid, urllib.request, urllib.error

API = os.environ.get("API", "http://127.0.0.1:5301")
EMU = os.environ.get("EMU", "http://127.0.0.1:5390")
USER, PASSWORD = os.environ.get("ZUSER", "khalid@najd.sa"), os.environ.get("ZPASS", "Nazad@1234")
results = []


def call(method, path, body=None, token=None, base=API, ok=(200,)):
    req = urllib.request.Request(base + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {token}"} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=120) as r:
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


def login(identifier, password, prefix="/api/auth"):
    s, r = call("POST", f"{prefix}/login", {"identifier": identifier, "password": password})
    if s == 200 and r.get("challengeId"):
        s, r = call("POST", f"{prefix}/verify", {"challengeId": r["challengeId"], "code": "1234"})
    return r.get("accessToken") or r.get("token"), r


def qr_tags(b64):
    raw, tags, i = base64.b64decode(b64), {}, 0
    while i + 1 < len(raw):
        t, n = raw[i], raw[i + 1]
        tags[t] = raw[i + 2:i + 2 + n]
        i += 2 + n
    return tags


def sale_body(branch, item, lines=((1, 1500),), buyer=None, method="cash"):
    arr, gross = [], 0
    for n, (qty, unit) in enumerate(lines):
        arr.append({"id": f"l{n}", "itemId": str(item["id"]), "kind": "simple", "nameAr": item.get("nameAr") or "صنف", "nameEn": item.get("nameEn") or "Item",
                    "quantity": qty, "unitPriceH": unit, "unitCostH": 0, "discountH": 0})
        gross += round(qty * unit)
    tax = round(gross * 15 / 115)
    sale = {"branchId": str(branch), "lines": arr, "payments": [{"method": method, "amountH": gross}], "customerId": None, "cashierName": "e2e",
            "discountH": 0, "subtotalH": gross - tax, "taxH": tax, "totalH": gross, "tenderedH": gross, "changeH": 0, "orderType": "takeaway",
            "tax": {"enabled": True, "inclusive": True, "name": "VAT", "registrationLabel": "VAT number",
                    "lines": [{"label": "VAT 15%", "name": "VAT", "percent": 15, "taxableH": gross - tax, "taxH": tax}]},
            "zatca": {}}
    if buyer:
        sale["buyer"] = buyer
    return {"sale": sale, "idempotencyKey": str(uuid.uuid4())}


def wait_doc(token, pred, doc_no, doc_type="invoice", tries=25):
    for _ in range(tries):
        s, r = call("GET", f"/api/zatca/documents?search={doc_no}", token=token)
        docs = [d for d in (r or {}).get("items", []) if d["docNo"] == str(doc_no) and d["docType"] == doc_type]
        if docs and pred(docs[0]):
            return docs[0]
        time.sleep(1)
    return docs[0] if docs else None


def main():
    call("POST", "/_reset", {}, base=EMU)
    token, me = login(USER, PASSWORD)
    if not check("owner signs in", token, me):
        return
    s, me = call("GET", "/api/auth/me", token=token)
    perms = set((me or {}).get("permissions") or (me or {}).get("user", {}).get("permissions") or [])
    check("owner has zatca.view and zatca.manage", {"zatca.view", "zatca.manage"} <= perms, sorted(p for p in perms if "zatca" in p))

    s, st = call("GET", "/api/zatca/status", token=token)
    check("status answers", s == 200 and "state" in st, (s, st))

    # Profile: wrong VAT rejected with a field message, then saved.
    s, r = call("PUT", "/api/zatca/profile", {"profile": {"sellerNameAr": "النور للقهوة", "sellerNameEn": "Al Noor Coffee", "vatNumber": "12345", "crNumber": "1010010000", "industry": "Restaurant"}}, token=token)
    check("bad VAT number refused with a field message", s == 422 and "vatNumber" in (r.get("fieldErrors") or {}), (s, r))
    # BR-KSA-F-13: a placeholder CR (12345678 inside it) is accepted by ZATCA only with a warning on every invoice.
    s, r = call("PUT", "/api/zatca/profile", {"profile": {"sellerNameAr": "النور للقهوة", "sellerNameEn": "Al Noor Coffee", "vatNumber": "399999999900003", "crNumber": "1012345678", "industry": "Restaurant"}}, token=token)
    check("placeholder CR (BR-KSA-F-13) refused before it reaches ZATCA", s == 422 and "crNumber" in (r.get("fieldErrors") or {}), (s, r))
    s, ov = call("PUT", "/api/zatca/profile", {"profile": {"sellerNameAr": "النور للقهوة المختصة", "sellerNameEn": "Al Noor Specialty Coffee", "vatNumber": "399999999900003",
                                                          "crNumber": "1010010000", "industry": "Restaurant"}, "optedOut": False}, token=token)
    check("profile saved", s == 200 and ov.get("profileSaved"), (s, ov))

    # A second branch (multi-branch): created if missing.
    branches = ov["branches"]
    if len(branches) < 2:
        call("POST", "/api/business/branches", {"code": "ZB2", "nameAr": "فرع العليا", "nameEn": "Olaya branch", "isActive": True}, token=token)
        s, ov = call("GET", "/api/zatca/overview", token=token)
        branches = ov["branches"]
    check("two branches listed", len(branches) >= 2, len(branches))
    b1, b2 = branches[0]["branchId"], branches[1]["branchId"]

    unit = {"environment": "sandbox", "invoiceTypes": "1100", "details": {"branchName": "Main", "street": "Prince Sultan", "buildingNumber": "2322",
            "additionalNumber": "", "district": "Al-Murabba", "city": "Riyadh", "postalCode": "23333", "deviceName": "Main counter"}}
    s, r = call("PUT", f"/api/zatca/units/{b1}", {**unit, "details": {**unit["details"], "postalCode": "123"}}, token=token)
    check("bad postal code refused", s == 422 and "postalCode" in (r.get("fieldErrors") or {}), (s, r))
    call("POST", f"/api/zatca/units/{b1}/reset", {}, token=token)
    s, r = call("PUT", f"/api/zatca/units/{b1}", unit, token=token)
    check("branch 1 details saved", s == 200, (s, r))

    s, r = call("POST", f"/api/zatca/units/{b1}/connect", {"otp": "000000"}, token=token)
    check("wrong OTP: stops at the certificate step with a clear message", s == 200 and not r["ok"] and "OTP" in r["steps"][-1]["messageEn"], (s, r))

    t0 = time.time()
    s, r = call("POST", f"/api/zatca/units/{b1}/connect", {"otp": "123456"}, token=token)
    steps = (r or {}).get("steps", [])
    check("connect: certificate, 6 compliance checks and production all pass", s == 200 and r.get("ok") and len(steps) == 8,
          [(x["step"], x["ok"], x["messageEn"][:120]) for x in steps])
    check("branch 1 is live", (r.get("unit") or {}).get("step") == "live", r.get("unit"))
    print(f"     connect took {time.time() - t0:.1f}s")

    s, r = call("POST", f"/api/zatca/units/{b1}/test", {}, token=token)
    check("test invoice: local checks and ZATCA check pass", s == 200 and r.get("ok"), r)
    # Live in production, ZATCA closes its compliance check (401). That is normal, not "certificate not accepted".
    call("POST", "/_mode", {"mode": "closed"}, base=EMU)
    s, r = call("POST", f"/api/zatca/units/{b1}/test", {}, token=token)
    call("POST", "/_mode", {"mode": "ok"}, base=EMU)
    said = json.dumps(r, ensure_ascii=False)
    check("test on a live branch after ZATCA closes its test service: explained, not a failure",
          s == 200 and r.get("ok") and "not accept" not in said.lower(), (s, said[:300]))

    # Sales need an open business day and a real item.
    for b in (b1, b2):
        call("POST", "/api/restaurant-sessions/open", {"branchId": b, "openingBalanceH": 0, "idempotencyKey": str(uuid.uuid4())}, token=token)
    s, items = call("GET", "/api/catalog/items?pageSize=5", token=token)
    item = (items.get("items") if isinstance(items, dict) else items)[0]

    s, sale = call("POST", "/api/sales", sale_body(b1, item, ((2, 1500), (1.5, 3333))), token=token)
    z = (sale or {}).get("zatca") or {}
    check("sale signed: phase 2 stamp on the receipt", s == 200 and z.get("phase") == 2 and z.get("icv", 0) >= 1, (s, sale if s != 200 else z))
    tags = qr_tags(z.get("qrBase64", "")) if z.get("qrBase64") else {}
    check("QR has tags 1-9 (seller, VAT, time, total, VAT, hash, signature, public key, cert signature)", set(range(1, 10)) <= set(tags), sorted(tags))
    check("QR total = receipt total", tags.get(4, b"").decode() == f"{sale['totalH'] / 100:.2f}", (tags.get(4), sale.get("totalH")))
    d = wait_doc(token, lambda x: x["status"] in ("reported", "warning", "rejected"), sale["invoiceNumber"])
    check("invoice reported to ZATCA (SDK-validated by the emulator)", d and d["status"] == "reported", d)

    s, sale2 = call("POST", "/api/sales", sale_body(b1, item, ((1, 2500),)), token=token)
    d2 = wait_doc(token, lambda x: x["status"] == "reported", sale2["invoiceNumber"])
    check("second invoice reported, chained (ICV +1)", d2 and d2["icv"] == d["icv"] + 1, (d, d2))

    buyer = {"name": "شركة نماذج فاتورة | Fatoora Samples LTD", "vatNumber": "399999999800003", "crNumber": "1010010001", "street": "Salah Al-Din",
             "buildingNumber": "1111", "district": "Al-Murooj", "city": "Riyadh", "postalCode": "12222"}
    s, b2b = call("POST", "/api/sales", sale_body(b1, item, ((10, 2500),), buyer=buyer, method="card"), token=token)
    check("B2B sale is a standard invoice", (b2b.get("zatca") or {}).get("invoiceType") == "standard", b2b.get("zatca"))
    db2b = wait_doc(token, lambda x: x["status"] in ("cleared", "warning", "rejected"), b2b["invoiceNumber"])
    check("standard invoice cleared by ZATCA", db2b and db2b["status"] == "cleared", db2b)

    # Return → credit note signed and reported.
    line = sale["lines"][0]
    gross = line["unitPriceH"]
    tax = round(gross * 15 / 115)
    s, note = call("POST", f"/api/sales/{sale['id']}/returns", {"note": {"lines": [{"saleLineId": line["id"], "itemId": line["itemId"], "nameAr": line["nameAr"], "nameEn": line["nameEn"],
                   "quantity": 1, "unitPriceH": gross}], "reason": "customer_changed_mind", "note": "", "subtotalH": gross - tax, "taxH": tax, "totalH": gross,
                   "refundMethod": "cash"}, "idempotencyKey": str(uuid.uuid4())}, token=token)
    check("return gets a signed credit note", s == 200 and (note.get("zatca") or {}).get("phase") == 2, (s, note))
    dn = wait_doc(token, lambda x: x["status"] in ("reported", "rejected"), note.get("noteNumber"), "credit_note")
    check("credit note reported", dn and dn["status"] == "reported", dn)

    # Cancel → credit note for the full amount.
    s, voided = call("POST", f"/api/sales/{sale2['id']}/void", {"reason": "Customer left", "code": "customer_changed_mind"}, token=token)
    cn = (voided.get("zatca") or {}).get("cancelNoteNo")
    check("cancelled invoice gets a ZATCA credit note", s == 200 and cn, (s, voided.get("zatca")))
    dv = wait_doc(token, lambda x: x["status"] in ("reported", "rejected"), cn, "credit_note") if cn else None
    check("cancellation credit note reported", dv and dv["status"] == "reported", dv)

    # ZATCA down: the sale still goes through; the document waits and retries; manual send works once it is back.
    call("POST", "/_mode", {"mode": "down"}, base=EMU)
    s, sale3 = call("POST", "/api/sales", sale_body(b1, item, ((1, 999),)), token=token)
    check("sale still completes while ZATCA is down", s == 200 and (sale3.get("zatca") or {}).get("phase") == 2, s)
    d3 = wait_doc(token, lambda x: x["status"] == "retrying", sale3["invoiceNumber"])
    check("ZATCA down: waits to retry, blamed on ZATCA's side", d3 and d3["status"] == "retrying" and d3["side"] == "zatca" and d3["nextAttemptAtUtc"], d3)
    s, st = call("GET", "/api/zatca/status", token=token)
    check("status counts it as pending", st.get("pending", 0) >= 1, st)
    call("POST", "/_mode", {"mode": "ok"}, base=EMU)
    s, r = call("POST", f"/api/zatca/documents/{d3['docId']}/send", {}, token=token)
    check("manual send after ZATCA is back: reported", s == 200 and r["status"] == "reported", r)

    # ZATCA rejects: shown as our side, not retried automatically; a manual resend works once fixed.
    call("POST", "/_mode", {"mode": "reject"}, base=EMU)
    s, sale4 = call("POST", "/api/sales", sale_body(b1, item, ((1, 777),)), token=token)
    d4 = wait_doc(token, lambda x: x["status"] == "rejected", sale4["invoiceNumber"])
    check("rejected: our side, with ZATCA's rule and message", d4 and d4["side"] == "ours" and "BR-KSA-EMU" in (d4["messageEn"] or ""), d4)
    call("POST", "/_mode", {"mode": "ok"}, base=EMU)
    s, r = call("POST", "/api/zatca/documents/send-all", {"branchId": None}, token=token)
    s, r = call("POST", f"/api/zatca/documents/{d4['docId']}/send", {}, token=token)
    check("manual resend of the rejected one: reported", s == 200 and r["status"] == "reported", r)

    s, det = call("GET", f"/api/zatca/documents/{d['docId']}", token=token)
    check("document detail: XML, QR fields (phase 2), timeline", s == 200 and det["xml"].startswith("<?xml") and det["qrFields"]["phase"] == 2 and len(det["logs"]) >= 1, s)

    # Branch 2 not connected: phase 1 QR (5 tags), nothing queued.
    s, sale5 = call("POST", "/api/sales", sale_body(b2, item, ((1, 1150),)), token=token)
    z5 = sale5.get("zatca") or {}
    check("unconnected branch: phase 1 QR (tags 1-5 only)", z5.get("phase") == 1 and sorted(qr_tags(z5["qrBase64"])) == [1, 2, 3, 4, 5], z5)

    # The log: every call, no secrets.
    s, logs = call("GET", "/api/zatca/logs?page=1", token=token)
    check("log lists the calls", s == 200 and logs["total"] >= 10, (s, logs.get("total")))
    first = logs["items"][0]
    s, entry = call("GET", f"/api/zatca/logs/{first['logId']}", token=token)
    text = json.dumps(entry)
    check("log entry has request and response, never the secret or OTP", "emulator-secret" not in text and "123456" not in text and entry.get("request"), first)
    s, csid = call("GET", "/api/zatca/logs?action=csid", token=token)
    check("wrong-OTP call is in the log as an error on our side", any(x["outcome"] == "error" and x["side"] == "ours" for x in csid["items"]), csid["items"][:2])

    # Emulator: everything it accepted passed ZATCA's SDK, and every device chain was continuous.
    s, stats = call("GET", "/_stats", base=EMU)
    rec = [x for x in stats["received"] if "/invoices/" in x["path"] and x["status"] != "ERROR"]
    check("emulator: no chain (PIH) break", not any(x["chain"] for x in rec), [x for x in rec if x["chain"]])
    sdk_errors = [x for x in stats["received"] if x["errors"] and "BR-KSA-EMU" not in x["errors"]]
    check("emulator: ZATCA SDK found no errors in any document we sent", not sdk_errors, sdk_errors[:3])

    # Ayn acting for the client.
    s, ar = 200, {"accessToken": ayn_token(API, os.environ.get("AYN_USER", "admin@possa.local"), os.environ.get("AYN_PASS", "Script@2026"))}
    atoken = (ar or {}).get("accessToken") or (ar or {}).get("token")
    if check("Ayn admin signs in", atoken, ar):
        s, fleet = call("GET", "/api/sa/zatca/clients", token=atoken)
        check("Ayn fleet lists clients with their ZATCA state", s == 200 and len(fleet["items"]) >= 1, (s, str(fleet)[:300]))
        mine = next((c for c in fleet["items"] if c["summary"]["branchesLive"] >= 1), None)
        check("Ayn sees this client live", mine, [c["client"] for c in fleet["items"]][:5])
        if mine:
            s, ovr = call("GET", f"/api/sa/clients/{mine['clientId']}/zatca", token=atoken)
            check("Ayn opens the client's ZATCA overview", s == 200 and ovr["branches"], s)
            s, docs = call("GET", f"/api/sa/clients/{mine['clientId']}/zatca/documents", token=atoken)
            check("Ayn lists the client's documents", s == 200 and docs["total"] >= 1, s)
            s, lg = call("GET", f"/api/sa/clients/{mine['clientId']}/zatca/logs", token=atoken)
            check("Ayn reads the client's ZATCA log", s == 200 and lg["total"] >= 1, s)

    failed = [n for n, ok in results if not ok]
    print(f"\n{len(results) - len(failed)}/{len(results)} passed")
    sys.exit(1 if failed else 0)


if __name__ == "__main__":
    main()
