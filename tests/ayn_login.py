"""Ayn sign-in for tests: password, then the authenticator code (set up on first use; the secret is kept in
/tmp/ayn-totp-<email> for the next run, or given as AYN_TOTP_SECRET)."""
import base64, hashlib, hmac, json, os, struct, time, urllib.error, urllib.request


def _totp(secret, step):
    key = base64.b32decode(secret + "=" * ((8 - len(secret) % 8) % 8))
    h = hmac.new(key, struct.pack(">Q", step), hashlib.sha1).digest(); o = h[-1] & 15
    return "%06d" % ((struct.unpack(">I", h[o:o + 4])[0] & 0x7fffffff) % 1000000)


def _post(base, host, path, body):
    r = urllib.request.Request(base.rstrip("/") + path, method="POST", data=json.dumps(body).encode(),
                               headers={"Content-Type": "application/json", **({"Host": host} if host else {})})
    try:
        with urllib.request.urlopen(r, timeout=30) as x: return json.loads(x.read() or b"null")
    except urllib.error.HTTPError as e:
        raise RuntimeError(f"{path}: {e.code} {e.read()[:200]!r}")


def ayn_token(base="http://127.0.0.1:5301", email="admin@possa.local", password="Script@2026", host="admin.localtest.me"):
    r = _post(base, host, "/api/sa/auth/login", {"email": email, "password": password})
    if r.get("accessToken"): return r["accessToken"]
    store = f"/tmp/ayn-totp-{email}"
    if r.get("twoFactor") == "enroll":
        secret = r["enroll"]["secret"]; open(store, "w").write(secret)
        return _post(base, host, "/api/sa/auth/totp/enroll", {"stepToken": r["stepToken"], "code": _totp(secret, int(time.time() // 30))})["accessToken"]
    secret = os.environ.get("AYN_TOTP_SECRET") or open(store).read().strip()
    last = f"{store}.step"
    step = int(time.time() // 30)
    if os.path.exists(last) and int(open(last).read() or 0) >= step:   # each code works once: wait for the next one
        time.sleep(31 - time.time() % 30); step = int(time.time() // 30)
    open(last, "w").write(str(step))
    return _post(base, host, "/api/sa/auth/totp", {"stepToken": r["stepToken"], "code": _totp(secret, step)})["accessToken"]
