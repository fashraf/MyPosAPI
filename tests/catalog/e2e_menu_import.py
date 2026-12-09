#!/usr/bin/env python3
"""Menu photo import e2e with a fake Anthropic API on :5392 (API started with ANTHROPIC_BASE_URL=http://127.0.0.1:5392).
Checks: off until Ayn saves a key; key kept secret; photos sent as images with the forced menu_items tool; answer
mapped to rows (both languages, sizes, translated/unclear flags); errors in plain words; limits enforced."""
import base64, json, sys, threading, urllib.request
from http.server import BaseHTTPRequestHandler, HTTPServer

API = "http://127.0.0.1:5301"
mode = {"status": 200}
seen = []
ANSWER = {"stop_reason": "tool_use", "usage": {"input_tokens": 1500, "output_tokens": 400}, "content": [{"type": "tool_use", "name": "menu_items", "input": {
    "currency": "SAR", "notes": "", "items": [
        {"category_en": "Hot drinks", "category_ar": "مشروبات ساخنة", "name_en": "Latte (Large)", "name_ar": "لاتيه (كبير)", "price": 18, "photo": 1},
        {"category_en": "Hot drinks", "category_ar": "مشروبات ساخنة", "name_en": "Latte (Small)", "name_ar": "لاتيه (صغير)", "price": 14, "photo": 1},
        {"category_en": "Sweets", "category_ar": "حلويات", "name_en": "Kunafa", "name_ar": "كنافة", "price": 22.5, "photo": 1, "translated": ["name_en", "category_en"]},
        {"category_en": "Sweets", "category_ar": "حلويات", "name_en": "", "name_ar": "", "price": 5},
        {"category_en": "Sweets", "category_ar": "حلويات", "name_en": "Basbousa", "name_ar": "بسبوسة", "unclear": True}]}}]}

class Fake(BaseHTTPRequestHandler):
    def do_POST(self):
        body = json.loads(self.rfile.read(int(self.headers["Content-Length"])))
        seen.append({"key": self.headers.get("x-api-key"), "version": self.headers.get("anthropic-version"), "body": body})
        out = json.dumps(ANSWER if mode["status"] == 200 else {"type": "error", "error": {"type": "authentication_error"}}).encode()
        self.send_response(mode["status"]); self.send_header("Content-Type", "application/json"); self.end_headers(); self.wfile.write(out)
    def log_message(self, *a): pass
threading.Thread(target=HTTPServer(("127.0.0.1", 5392), Fake).serve_forever, daemon=True).start()

fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {str(detail)[:300]}")); fails += 0 if ok else 1
def call(method, path, body=None, token=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=60) as r: return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e: return e.code, json.loads(e.read() or b"null")

s, a = call("POST", "/api/sa/auth/login", {"email": "admin@possa.local", "password": "Script@2026", "otp": "1234"}); at = a["accessToken"]
s, l = call("POST", "/api/auth/login", {"identifier": "khalid@najd.sa", "password": "Nazad@1234"})
s, v = call("POST", "/api/auth/verify", {"challengeId": l["challengeId"], "code": "1234"}); ct = v["accessToken"]
PNG = base64.b64encode(bytes.fromhex("89504e470d0a1a0a0000000d49484452000000010000000108060000001f15c4890000000d49444154789c6360000002000154a24f5d0000000049454e44ae426082")).decode()
photo = {"mediaType": "image/png", "dataBase64": PNG, "name": "menu-1.png"}

call("PUT", "/api/sa/settings/ai", {"clear": True}, at)
s, r = call("GET", "/api/catalog/import/capabilities", token=ct)
check("photos off until Ayn saves a key", s == 200 and r["photos"] is False, r)
s, r = call("POST", "/api/catalog/import/read-photos", {"images": [photo]}, ct)
check("reading without a key: plain message", s == 409 and r["code"] == "photos_not_enabled", r)
s, r = call("PUT", "/api/sa/settings/ai", {"apiKey": "not-a-key"}, at)
check("a wrong-looking key is refused", s == 422 and r.get("field") == "apiKey", r)
KEY = "sk-ant-test-" + "x" * 30 + "WXYZ"
s, r = call("PUT", "/api/sa/settings/ai", {"apiKey": KEY, "model": "claude-sonnet-5-5"}, at)
check("key saved; only its last 4 shown", s == 200 and r["keySet"] and r.get("keyEnd") == "WXYZ" and KEY not in json.dumps(r), r)
s, r = call("GET", "/api/catalog/import/capabilities", token=ct)
check("photos on for the client", r["photos"] is True, r)

s, r = call("POST", "/api/catalog/import/read-photos", {"images": [photo], "hint": "coffee shop"}, ct)
check("photo read", s == 200, r)
req = seen[-1]
check("sent with the key, API version and the forced menu_items tool", req["key"] == KEY and req["version"] == "2023-06-01" and req["body"]["tool_choice"]["name"] == "menu_items", req["body"].get("tool_choice"))
check("the photo went as an image", req["body"]["messages"][0]["content"][0]["type"] == "image" and req["body"]["model"] == "claude-sonnet-5-5")
items = r.get("items", [])
check("rows mapped; the blank one dropped", len(items) == 4 and items[0]["nameAr"] == "لاتيه (كبير)" and items[0]["categoryEn"] == "Hot drinks" and items[0]["price"] == 18, items)
check("translated and unclear flags kept", items[2]["translated"] == ["name_en", "category_en"] and items[3]["unclear"] is True and items[3].get("price") is None, items[2:])

mode["status"] = 401
s, r = call("POST", "/api/catalog/import/read-photos", {"images": [photo]}, ct)
check("refused key: plain message, nothing leaked", s == 502 and r["code"] == "ai_key_refused" and KEY not in json.dumps(r), r)
mode["status"] = 200
s, r = call("POST", "/api/catalog/import/read-photos", {"images": [photo] * 5}, ct)
check("more than 4 photos at once refused", s == 422 and r["code"] == "too_many_images", r)
s, r = call("POST", "/api/catalog/import/read-photos", {"images": [{"mediaType": "application/pdf", "dataBase64": PNG, "name": "menu.pdf"}]}, ct)
check("not a photo refused", s == 422 and r["code"] == "bad_image", r)
s, r = call("POST", "/api/catalog/import/read-photos", {"images": [photo]})
check("needs sign-in", s == 401, s)
call("PUT", "/api/sa/settings/ai", {"clear": True}, at)
print(f"\n{'ALL PASS' if not fails else f'{fails} FAILED'}"); sys.exit(1 if fails else 0)
