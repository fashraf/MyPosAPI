#!/usr/bin/env python3
"""AI menu import e2e (API started with ANTHROPIC_BASE_URL=http://127.0.0.1:5392; a fake Anthropic API runs here).

Covers: switches and allowance on the server, file checks (type sniffed from bytes, size, PDF pages), background
reading with real stages and retry on a busy answer, variants kept on one item, review → confirm in one transaction,
duplicates never added silently, update keeps the owner's other option groups, corrections recorded against the
untouched AI output, idempotent confirm, Excel/manual through the same path (not counted), kill switch, budget hard
limit, parallel uploads cannot pass the allowance, client isolation, Ayn dashboard/detail/on-behalf, and menu deletion
(open kitchen order blocks it, emailed OTP hashed and single-use, archived not erased, audited without the code).
Needs: Postgres, the API on :5301, the SMTP sink on :1025 writing /tmp/mailsink."""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import base64, glob, json, os, re, subprocess, sys, threading, time, urllib.request, uuid, concurrent.futures
from http.server import BaseHTTPRequestHandler, HTTPServer

API = "http://127.0.0.1:5301"
queue = []           # statuses to answer with, in order; empty → 200
seen = []
def answer():
    return {"id": "msg_test", "stop_reason": "tool_use",
            "usage": {"input_tokens": 3000, "output_tokens": 900, "cache_read_input_tokens": 1200, "cache_creation_input_tokens": 0},
            "content": [{"type": "tool_use", "name": "menu_extraction", "input": {
                "currency": "SAR", "notes": "Extras list skipped.", "items": [
                    {"kind": "product", "category_en": "Hot drinks", "category_ar": "مشروبات ساخنة", "name_en": f"Latte {RUN}", "name_ar": f"لاتيه {RUN}",
                     "variant_group_en": "Size", "variant_group_ar": "الحجم",
                     "variants": [{"label_en": "Small", "label_ar": "صغير", "price": 14}, {"label_en": "Large", "label_ar": "كبير", "price": 18}],
                     "original_text": "Latte S 14 L 18", "page": 1, "confidence": {"name": 0.97, "price": 0.95, "category": 0.9, "overall": 0.95}},
                    {"kind": "product", "category_en": "Sweets", "category_ar": "حلويات", "name_en": f"Kunafa {RUN}", "name_ar": f"كنافة {RUN}", "price": 22.5,
                     "translated": ["name_en"], "page": 1, "confidence": {"name": 0.8, "price": 0.9, "overall": 0.85}},
                    {"kind": "product", "category_en": "Sweets", "category_ar": "حلويات", "name_en": f"Basbousa {RUN}", "name_ar": f"بسبوسة {RUN}",
                     "uncertain_fields": ["price"], "page": 1, "confidence": {"name": 0.9, "price": 0.2, "overall": 0.5}},
                    {"kind": "product", "name_en": f"Burger meal {RUN}", "name_ar": f"وجبة برجر {RUN}", "price": 35, "possible_combo": True,
                     "confidence": {"overall": 0.9}},
                    {"kind": "product", "name_en": "", "name_ar": "", "price": 5, "confidence": {"overall": 0.1}}]}}]}

class Fake(BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        seen.append({"key": self.headers.get("x-api-key"), "body": body})
        status = queue.pop(0) if queue else 200
        out = json.dumps(answer() if status == 200 else {"type": "error", "error": {"type": "overloaded_error"}}).encode()
        self.send_response(status); self.send_header("Content-Type", "application/json"); self.send_header("request-id", "req_test_1"); self.end_headers(); self.wfile.write(out)
    def log_message(self, *a): pass
threading.Thread(target=HTTPServer(("127.0.0.1", 5392), Fake).serve_forever, daemon=True).start()

RUN = uuid.uuid4().hex[:5]
fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {str(detail)[:400]}")); fails += 0 if ok else 1
def call(method, path, body=None, token=None, raw=False):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r:
            data = r.read()
            return r.status, (data if raw else json.loads(data or b"null"))
    except urllib.error.HTTPError as e:
        data = e.read()
        try: return e.code, json.loads(data or b"null")
        except ValueError: return e.code, data
def sql(db, q):
    return subprocess.run(["sudo", "-u", "postgres", "psql", "-d", db, "-Atc", q], capture_output=True, text=True).stdout.strip()
def login(email, password="Nazad@1234"):
    s, l = call("POST", "/api/auth/login", {"identifier": email, "password": password})
    s, v = call("POST", "/api/auth/verify", {"challengeId": l["challengeId"], "code": "1234"})
    return v["accessToken"]
def wait_batch(batch_id, token, prefix="/api/catalog/import"):
    stages = set()
    for _ in range(120):
        s, b = call("GET", f"{prefix}/batches/{batch_id}", token=token)
        for u in b.get("uploads", []): stages.add(u["stage"])
        if b.get("status") not in ("processing", None): return b, stages
        time.sleep(0.5)
    return b, stages

JPEG = base64.b64encode(bytes.fromhex("ffd8ffe000104a46494600010100000100010000ffdb004300") + os.urandom(64) + bytes.fromhex("ffd9")).decode()
def jpeg(): return base64.b64encode(bytes.fromhex("ffd8ffe000104a464946000101") + os.urandom(200) + bytes.fromhex("ffd9")).decode()
PDF = base64.b64encode(b"%PDF-1.4\n1 0 obj<</Type /Catalog /Pages 2 0 R>>endobj\n2 0 obj<</Type /Pages /Kids [3 0 R 4 0 R] /Count 2>>endobj\n"
                       b"3 0 obj<</Type /Page /Parent 2 0 R>>endobj\n4 0 obj<</Type /Page /Parent 2 0 R>>endobj\ntrailer<</Root 1 0 R>>\n%%EOF").decode()

s, a = (200, {"accessToken": ayn_token(API, "admin@possa.local", "Script@2026")}); at = a["accessToken"]
ct = login("khalid@najd.sa")
POS1 = "CLIENT_POS1"
KEY = "sk-ant-test-" + "x" * 30 + "WXYZ"
call("PUT", "/api/sa/settings/ai", {"apiKey": KEY, "model": "claude-sonnet-5-5"}, at)
# Start clean for this client: earlier runs' uploads would count against the allowance.
sql(POS1, "delete from core.menu_correction; delete from core.menu_upload_file; delete from core.menu_upload; delete from core.menu_import;")
sql("MYPOS_CONTROL", "delete from control.menu_job where tenant_id = 1; delete from control.ai_usage where tenant_id = 1; delete from control.ai_menu_client where tenant_id in (1, 2); delete from control.admin_otp;")

# ---------------------------------------------------------------- Ayn settings
s, r = call("PUT", "/api/sa/ai-menu/config", {"enabled": True, "killSwitch": False, "maxUploads": 4, "maxFileMb": 1, "maxPdfPages": 3, "monthlyBudgetUsd": 50, "clientMonthlyBudgetUsd": 5, "warnPct": 80, "budgetOverride": False}, at)
check("Ayn saves the AI menu settings", s == 200 and r["config"]["maxUploads"] == 4 and r["keySet"] is True and KEY not in json.dumps(r), r)
s, r = call("PUT", "/api/sa/ai-menu/config", {"maxFileMb": 99}, at)
check("Ayn refuses an out-of-range setting", s == 422, r)
s, r = call("PUT", "/api/sa/ai-menu/pricing", {"claude-sonnet-5-5": {"in": 2, "out": 10, "cacheRead": 0.1, "cacheWrite": 2.5}}, at)
check("pricing table saved", s == 200 and r["pricing"]["claude-sonnet-5-5"]["out"] == 10, r)
s, r = call("GET", "/api/catalog/import/config", token=ct)
check("POSMAIN sees AI on, 0 / 4 used", s == 200 and r["aiEnabled"] and r["used"] == 0 and r["remaining"] == 4, r)

# ---------------------------------------------------------------- file checks
up = lambda files, **kw: call("POST", "/api/catalog/import/uploads", {"branchId": "1", "importType": "product", "method": kw.get("method", "image"), "files": files}, kw.get("token", ct))
s, r = up([{"name": "menu.jpg", "mediaType": "image/jpeg", "dataBase64": base64.b64encode(b"hello, not a photo").decode()}])
check("a text file named .jpg is refused (type read from the bytes)", s == 422 and r["code"] == "bad_type", r)
s, r = up([{"name": "menu.png", "mediaType": "image/png", "dataBase64": jpeg()}])
check("a JPEG named .png is refused", s == 422 and r["code"] == "type_mismatch", r)
s, r = up([{"name": "big.jpg", "dataBase64": base64.b64encode(bytes.fromhex("ffd8ff") + b"0" * (1024 * 1024 + 10)).decode()}])
check("a file over the size limit is refused", s == 422 and r["code"] == "file_too_large", r)
many = b"%PDF-1.4\n" + b"".join(b"%d 0 obj<</Type /Page>>endobj\n" % i for i in range(5)) + b"%%EOF"
s, r = up([{"name": "long.pdf", "dataBase64": base64.b64encode(many).decode()}], method="pdf")
check("a PDF over the page limit is refused", s == 422 and r["code"] == "too_many_pages", r)
s, r = call("POST", "/api/catalog/import/uploads", {"branchId": "99", "importType": "product", "method": "image", "files": [{"name": "a.jpg", "dataBase64": jpeg()}]}, ct)
check("an unknown branch is refused", s == 422 and r["code"] == "bad_branch", r)
s, r = call("POST", "/api/catalog/import/uploads", {"importType": "product", "method": "image", "files": [{"name": "a.jpg", "dataBase64": jpeg()}]}, ct)
check("two branches and none chosen: asked to choose", s == 422 and r["code"] == "branch_required", r)
s, r = call("GET", "/api/catalog/import/config", token=ct)
check("refused files do not count", r["used"] == 0, r)

# ---------------------------------------------------------------- upload, background reading, retry
queue[:] = [429]   # first call busy → retried by the worker
s, b = up([{"name": "menu-1.jpg", "dataBase64": jpeg()}, {"name": "menu-2.pdf", "dataBase64": PDF}])
check("two files accepted and queued", s == 200 and len(b["uploads"]) == 2 and b["status"] == "processing", b)
batch = b["batchId"]
b, stages = wait_batch(batch, ct)
ups = b["uploads"]
check("both files read after one busy answer (retried)", b["status"] == "review" and all(u["status"] == "ready" for u in ups) and max(u["attempts"] for u in ups) >= 2, [(u["status"], u["attempts"], u.get("error")) for u in ups])
check("stages reported are real steps", stages <= {"queued", "reading", "languages", "categories", "items", "prices", "validating", "preparing", "ready"}, stages)
pdf_req = next(x for x in seen if x["body"]["messages"][0]["content"][0]["type"] == "document")
check("the PDF went as a document block; the photo as an image", pdf_req and any(x["body"]["messages"][0]["content"][0]["type"] == "image" for x in seen))
first = seen[-1]["body"]
check("forced menu_extraction tool, cached system prompt, the key sent only to Anthropic",
      first["tool_choice"]["name"] == "menu_extraction" and first["system"][0]["cache_control"]["type"] == "ephemeral" and seen[-1]["key"] == KEY, first.get("tool_choice"))
doc = b["document"]
names = [i.get("nameEn","") for i in doc["items"]]
latte = next(i for i in doc["items"] if i.get("nameEn","").startswith("Latte"))
check("sizes stay on one item as variants", len(latte["variants"]) == 2 and latte["variants"][1]["price"] == 18 and latte.get("price") is None, latte)
check("categories merged across the two files (same name = one)", len(doc["categories"]) == 2, doc["categories"])
bas = next(i for i in doc["items"] if i.get("nameEn","").startswith("Basbousa"))
kun = next(i for i in doc["items"] if i.get("nameEn","").startswith("Kunafa"))
blank = [i for i in doc["items"] if not i.get("nameEn","") and not i.get("nameAr","")]
check("missing price flagged for review, nothing invented", bas["status"] == "review" and "price" in bas["missing"] and bas.get("price") is None, bas)
check("translated name flagged for review", kun["status"] == "review" and "nameEn" in kun["translated"], kun)
check("an entry with no name is marked failed", blank and all(i["status"] == "failed" for i in blank), blank)
check("possible combo flagged, still a normal item", any(i.get("possibleCombo") for i in doc["items"]))
s, r = call("GET", "/api/catalog/import/config", token=ct)
check("allowance now 2 / 4", r["used"] == 2 and r["remaining"] == 2, r)
usage = sql("MYPOS_CONTROL", "select count(*), sum(input_tokens), sum(cache_read_tokens), round(sum(estimated_usd), 6) from control.ai_usage where tenant_id = 1 and status = 'settled'")
check("each call's tokens and cost recorded (incl. cache reads)", usage.startswith("2|6000|2400|"), usage)
check("the AI output is stored for the upload", sql(POS1, f"select count(*) from core.menu_upload where batch_id = {batch} and extraction_json is not null and raw_response_json is not null") == "2")

# ---------------------------------------------------------------- confirm
items = json.loads(json.dumps(doc["items"]))
first_file = [i for i in items if i.get("file") == 1]
for i in items:
    if i.get("file") == 2: i["action"] = "skip"          # second file is the same menu: skip its rows
for i in first_file:
    if not i.get("nameEn","") and not i.get("nameAr",""): i["action"] = "skip"
    if i.get("nameEn","").startswith("Basbousa"): i["price"] = 12   # the person fills the missing price
    if i.get("nameEn","").startswith("Kunafa"): i["nameEn"] = f"Kunafa cheese {RUN}"
document = {"currency": "SAR", "categories": doc["categories"], "items": items}
rid = str(uuid.uuid4())
s, r = call("POST", f"/api/catalog/import/batches/{batch}/confirm", {"requestId": rid, "document": document, "requiresPreparation": True}, ct)
check("confirmed: 4 created, categories made", s == 200 and r["created"] == 4 and r["categoriesCreated"] + r["categoriesReused"] == 2 and r["variants"] == 2, r)
latte_id = next(x["itemId"] for x in r["items"] if x["key"] == latte["key"])
s, item = call("GET", f"/api/catalog/items/{latte_id}", token=ct)
grp = (item.get("modifierGroups") or [{}])[0]
check("variants saved as one required size group, base = lowest price", item["priceH"] == 1400 and grp.get("kind") == "size" and grp["required"] and not grp["multiple"]
      and [o["priceDeltaH"] for o in grp["options"]] == [0, 400] and grp["nameAr"] == "الحجم", item)
check("item carries its source, batch and branch", item.get("import", {}).get("source") == "ai" and item["import"]["branchId"] == "1" and item["requiresPreparation"] is True, item.get("import"))
corr = sql(POS1, f"select field || ':' || correction_type from core.menu_correction where batch_id = {batch} order by field")
check("corrections recorded: price filled, name changed, rows removed", "price:changed" in corr and "nameEn:changed" in corr and "item:removed" in corr, corr)
orig = json.loads(sql(POS1, f"select extraction_json from core.menu_upload where batch_id = {batch} and file_no = 1"))
check("the AI output itself was not changed", any(i.get("nameEn","") == f"Kunafa {RUN}" for i in orig["items"]))
s, r2 = call("POST", f"/api/catalog/import/batches/{batch}/confirm", {"requestId": rid, "document": document}, ct)
check("same confirm again: same answer, nothing saved twice", s == 200 and r2["items"] == r["items"], r2)
s, r3 = call("POST", f"/api/catalog/import/batches/{batch}/confirm", {"requestId": str(uuid.uuid4()), "document": document}, ct)
check("a second, different confirm is refused", s == 409 and r3["code"] == "already_imported", r3)

# ---------------------------------------------------------------- Excel / manual, duplicates, update
rows = {"categories": [], "items": [{"kind": "product", "nameEn": f"Latte {RUN}", "nameAr": f"لاتيه {RUN}", "price": 15, "variants": []}]}
s, b2 = call("POST", "/api/catalog/import/batches", {"branchId": "1", "importType": "product", "method": "excel", "document": rows, "fileName": "menu.xlsx"}, ct)
check("Excel rows open a review without using the allowance", s == 200 and b2["status"] == "review" and b2["uploads"][0]["countsToAllowance"] is False, b2)
bi = b2["document"]["items"]
s, r = call("POST", f"/api/catalog/import/batches/{b2['batchId']}/confirm", {"requestId": str(uuid.uuid4()), "document": {"items": bi, "categories": []}}, ct)
check("a duplicate name is refused with the match shown", s == 409 and r["code"] == "duplicates" and r["duplicates"][0]["itemId"] == latte_id, r)
# Give the existing Latte an extra option group, then update it from the Excel row: the extra group must stay.
item["modifierGroups"].append({"id": "milk", "nameEn": "Milk", "nameAr": "الحليب", "required": False, "multiple": False, "kind": "choice", "options": [{"id": "oat", "nameEn": "Oat", "nameAr": "شوفان", "priceDeltaH": 200}]})
call("PUT", f"/api/catalog/items/{latte_id}", item, ct)
bi[0]["action"] = "update"; bi[0]["matchItemId"] = latte_id
s, r = call("POST", f"/api/catalog/import/batches/{b2['batchId']}/confirm", {"requestId": str(uuid.uuid4()), "document": {"items": bi, "categories": []}}, ct)
s2, item2 = call("GET", f"/api/catalog/items/{latte_id}", token=ct)
check("update overwrites only when chosen; other option groups kept", s == 200 and r["updated"] == 1 and item2["priceH"] == 1500
      and [g["kind"] for g in item2["modifierGroups"]] == ["choice"], item2.get("modifierGroups"))
s, b3 = call("POST", "/api/catalog/import/batches", {"branchId": "1", "importType": "service", "method": "manual",
             "document": {"items": [{"kind": "service", "nameEn": f"Suit {RUN}", "nameAr": f"بدلة {RUN}", "variants": [{"labelEn": "Wash", "labelAr": "غسيل", "price": 25}, {"labelEn": "Iron", "labelAr": "كي", "price": 10}], "variantGroupEn": "Service", "variantGroupAr": "الخدمة"}]}}, ct)
s, r = call("POST", f"/api/catalog/import/batches/{b3['batchId']}/confirm", {"requestId": str(uuid.uuid4()), "document": b3["document"]}, ct)
s2, suit = call("GET", f"/api/catalog/items/{r['items'][0]['itemId']}", token=ct)
check("manual service with its own options (not S/M/L)", s == 200 and suit["kind"] == "service" and suit["priceH"] == 1000
      and [o["nameEn"] for o in suit["modifierGroups"][0]["options"]] == ["Wash", "Iron"] and suit["modifierGroups"][0]["options"][0]["priceDeltaH"] == 1500, suit)
s, b4 = call("POST", "/api/catalog/import/batches", {"branchId": "1", "importType": "product", "method": "manual", "document": {"items": [{"kind": "product", "nameEn": "No price", "nameAr": "بلا سعر", "variants": []}]}}, ct)
s, r = call("POST", f"/api/catalog/import/batches/{b4['batchId']}/confirm", {"requestId": str(uuid.uuid4()), "document": b4["document"]}, ct)
check("a row with no price cannot be saved", s == 422 and r["code"] == "rows_invalid" and r["problems"][0]["field"] == "price", r)

# ---------------------------------------------------------------- allowance race, kill switch, budget
s, r = up([{"name": "c.jpg", "dataBase64": jpeg()}])      # 3 / 4
with concurrent.futures.ThreadPoolExecutor(2) as pool:
    res = list(pool.map(lambda _: up([{"name": "race.jpg", "dataBase64": jpeg()}]), range(2)))
codes = sorted(x[0] for x in res)
check("two uploads at once for the last file: exactly one wins", codes == [200, 409], [(x[0], x[1].get("code") if isinstance(x[1], dict) else None) for x in res])
s, r = up([{"name": "d.jpg", "dataBase64": jpeg()}])
check("allowance used up: refused with a plain message", s == 409 and r["code"] == "allowance_used", r)
call("PUT", "/api/sa/ai-menu/config", {"killSwitch": True}, at)
s, r = call("GET", "/api/catalog/import/config", token=ct)
check("kill switch: POSMAIN sees AI off with the reason", r["aiEnabled"] is False and r["reason"] == "kill_switch", r)
s, b5 = call("POST", "/api/catalog/import/batches", {"branchId": "1", "importType": "product", "method": "manual", "document": {"items": []}}, ct)
check("kill switch: manual entry still works", s == 200, b5)
call("PUT", "/api/sa/ai-menu/config", {"killSwitch": False, "maxUploads": 12}, at)
call("PUT", "/api/sa/ai-menu/clients/1", {"enabled": True, "monthlyBudgetUsd": 0.0001}, at)
s, b6 = up([{"name": "e.jpg", "dataBase64": jpeg()}])
b6, _ = wait_batch(b6["batchId"], ct)
check("budget used up: file kept, not read, plain reason", b6["status"] == "blocked" and b6["uploads"][0]["status"] == "blocked" and "budget" in (b6["uploads"][0].get("error") or ""), b6["uploads"])
calls_before = len(seen)
call("PUT", "/api/sa/ai-menu/clients/1", {"enabled": True, "monthlyBudgetUsd": 5}, at)
s, r = call("POST", f"/api/catalog/import/batches/{b6['batchId']}/retry", {}, ct)
b6, _ = wait_batch(b6["batchId"], ct)
check("budget raised: retry reads the kept file", b6["status"] == "review" and len(seen) == calls_before + 1, b6["status"])
call("PUT", "/api/sa/ai-menu/clients/1", {"enabled": False}, at)
s, r = up([{"name": "f.jpg", "dataBase64": jpeg()}])
check("client switched off in Ayn: upload refused", s == 409 and r["code"] == "ai_off", r)
call("PUT", "/api/sa/ai-menu/clients/1", {"enabled": True}, at)

# ---------------------------------------------------------------- isolation
def call_as(path, token, client):
    req = urllib.request.Request(API + path, headers={"Authorization": "Bearer " + token, "X-Client": client})
    try:
        with urllib.request.urlopen(req, timeout=30) as r: return r.status
    except urllib.error.HTTPError as e: return e.code
s1 = call_as(f"/api/catalog/import/batches/{batch}", ct, "pos2")
s2 = call_as(f"/api/catalog/import/uploads/{ups[0]['uploadId']}/file", ct, "pos2")
check("this business's sign-in cannot reach another business's imports", s1 in (401, 403) and s2 in (401, 403), (s1, s2))
s, r = call("GET", f"/api/sa/ai-menu/clients/2/uploads/{ups[1]['uploadId']}/file", token=at, raw=True)
check("an upload id from one client does not open in another client's database", s == 404, s)
s, r = call("GET", f"/api/catalog/import/batches/{batch}")
check("needs sign-in", s == 401, s)

# ---------------------------------------------------------------- Ayn dashboard, table, detail, on behalf
s, st = call("GET", "/api/sa/ai-menu/stats", token=at)
check("dashboard cards", s == 200 and st["files"] >= 4 and st["successfulImports"] >= 3 and st["costUsd"] > 0 and st["accuracy"] is not None, st)
s, t = call("GET", "/api/sa/ai-menu/uploads?clientId=1&status=ready", token=at)
check("upload table with filters", s == 200 and t["rows"] and all(x["upload"]["status"] == "ready" for x in t["rows"]) and t["rows"][0]["client"], t.get("rows", [])[:1])
s, d = call("GET", f"/api/sa/ai-menu/clients/1/uploads/{ups[0]['uploadId']}", token=at)
check("detail: AI output, final, corrections, calls with tokens and cost", s == 200 and d["extraction"] and d["final"] and d["corrections"] and d["calls"] and d["calls"][-1]["requestId"] == "req_test_1", list(d.keys()) if isinstance(d, dict) else d)
s, f = call("GET", f"/api/sa/ai-menu/clients/1/uploads/{ups[1]['uploadId']}/file", token=at, raw=True)
check("Ayn can open the original file", s == 200 and f[:5] == b"%PDF-", s)
s, c = call("GET", "/api/sa/ai-menu/clients/1", token=at)
check("client tab: own settings, allowance, branches, history", s == 200 and c["effective"]["maxUploads"] == 12 and len(c["branches"]) == 2 and c["history"], c.get("effective"))
s, ob = call("POST", "/api/sa/ai-menu/clients/2/batches", {"importType": "product", "method": "manual", "document": {"items": [{"kind": "product", "nameEn": f"Tea {RUN}", "nameAr": f"شاي {RUN}", "price": 5, "variants": []}]}}, at)
s, r = call("POST", f"/api/sa/ai-menu/clients/2/batches/{ob['batchId']}/confirm", {"requestId": str(uuid.uuid4()), "document": ob["document"]}, at)
check("Ayn adds items on a client's behalf (one-branch client picked automatically)", s == 200 and r["created"] == 1 and ob["createdByAdmin"] is True, r)
s, r = call("GET", "/api/sa/ai-menu/stats")
check("Ayn endpoints need the admin", s == 401, s)
s, r = call("GET", "/api/sa/ai-menu/stats", token=ct)
check("a business user cannot open Ayn endpoints", s in (401, 403), s)

# ---------------------------------------------------------------- menu deletion
inv = 990000 + int(time.time()) % 9999
sql(POS1, f"insert into sales.sale (sale_id, invoice_no, order_no, session_id, branch_id, status, cashier_name, item_count, subtotal_h, discount_h, tax_h, total_h, "
          f"zatca_uuid, zatca_icv, zatca_pih, zatca_hash, zatca_qr, sold_at_utc, document_json, updated_at_utc) values ({inv}, {inv}, 1, (select max(session_id) from sales.restaurant_session where branch_id = 1), 1, 'completed', 'test', 1, 0, 0, 0, 0, '', 0, '', '', '', now(), '{{}}', now())")
s, r = call("PUT", f"/api/kitchen/tickets/{inv}", {"status": "open", "lines": []}, ct)
check("a new kitchen order still goes in (takes the menu lock)", s in (200, 204), r)
s, r = call("GET", "/api/sa/ai-menu/clients/1/menu/summary?branchId=1", token=at)
check("summary shows what would be archived and the open order", s == 200 and r["openOrders"] >= 1 and r["items"] >= 4, r)
s, r = call("POST", "/api/sa/ai-menu/clients/1/menu/delete/otp", {"branchId": "1"}, at)
check("code refused while a kitchen order is open", s == 409 and r["code"] == "open_orders", r)
call("PUT", f"/api/kitchen/tickets/{inv}", {"status": "completed", "lines": []}, ct)
before_mail = set(glob.glob("/tmp/mailsink/*.eml"))
s, r = call("POST", "/api/sa/ai-menu/clients/1/menu/delete/otp", {"branchId": "1"}, at)
check("code emailed (address masked in the answer)", s == 200 and r["emailSent"] and "•" in r["sentTo"] and "code" not in r, r)
time.sleep(1)
mails = sorted(set(glob.glob("/tmp/mailsink/*.eml")) - before_mail)
code = re.search(rb"letter-spacing:6px\"><b>(\d{6})</b>", open(mails[-1], "rb").read()).group(1).decode() if mails else ""
check("code arrives by email", len(code) == 6, mails)
stored = sql("MYPOS_CONTROL", "select code_hash from control.admin_otp order by otp_id desc limit 1")
check("only a hash of the code is stored", code and code not in stored and len(stored) == 64, stored)
rid = str(uuid.uuid4())
s, r = call("POST", "/api/sa/ai-menu/clients/1/menu/delete", {"branchId": "1", "otp": "000000" if code != "000000" else "111111", "reason": "Client asked to start over", "requestId": rid}, at)
check("a wrong code is refused", s == 401 and r["code"] == "otp_wrong", r)
s, r = call("POST", "/api/sa/ai-menu/clients/1/menu/delete", {"branchId": "1", "otp": code, "reason": "no", "requestId": rid}, at)
check("a reason is required", s == 422 and r["code"] == "reason_required", r)
s, r = call("POST", "/api/sa/ai-menu/clients/1/menu/delete", {"branchId": "1", "otp": code, "reason": "Client asked to start over", "requestId": rid}, at)
check("deleted with the right code: counts returned", s == 200 and r["items"] >= 4 and r["variants"] >= 2 and r["otp"] == "valid", r)
s2, gone = call("GET", f"/api/catalog/items/{latte_id}", token=ct)
check("items archived, not erased", s2 == 200 and gone["status"] == "archived", gone.get("status"))
s, again = call("POST", "/api/sa/ai-menu/clients/1/menu/delete", {"branchId": "1", "otp": code, "reason": "Client asked to start over", "requestId": rid}, at)
check("same request again: same answer, nothing done twice", s == 200 and again == r, again)
s, r = call("POST", "/api/sa/ai-menu/clients/1/menu/delete", {"branchId": "1", "otp": code, "reason": "Client asked to start over", "requestId": str(uuid.uuid4())}, at)
check("a used code cannot be used again", s == 401 and r["code"] in ("otp_missing", "otp_wrong"), r)
audit = sql("MYPOS_CONTROL", f"select result || '|' || coalesce(reason, '') || '|' || actor || '|' || after_value from control.tenant_event where kind = 'menu_delete' and tenant_id = 1 order by event_id desc limit 3")
check("audit log: success and the refused try, with admin, reason, counts; never the code", "success|Client asked to start over|admin@possa.local" in audit and "refused" in audit and code not in audit, audit)
check("nothing logs the key or the code", KEY not in open("/tmp/api.log").read() and code not in open("/tmp/api.log").read())

# leave the client usable for other tests
call("PUT", "/api/sa/ai-menu/config", {"maxUploads": 12, "maxFileMb": 10, "maxPdfPages": 20, "clientMonthlyBudgetUsd": 10}, at)
print(f"\n{'ALL PASS' if not fails else f'{fails} FAILED'}"); sys.exit(1 if fails else 0)
