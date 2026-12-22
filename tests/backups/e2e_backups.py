#!/usr/bin/env python3
"""
Off-server backups (Ayn → Administrator → Backups), end to end:
  validation · secrets never returned · destinations (two folders + S3-compatible storage) and their tests · a run that
  copies every database to every destination, encrypted · the copy decrypts with tools/backup-decrypt.py and
  pg_restore reads it · restore check into a temporary database · one run at a time · old copies removed, other files
  kept · a broken destination → partial run + one alert email · the daily summary (rows inserted today, first/last
  insert, new clients, sizes) by preview and by email · the scheduler runs a due backup and sends a due summary.

Needs: the API on :5301 (multi-client, PostgreSQL), psql as postgres, pip packages moto[server], aiosmtpd, boto3,
cryptography. Starts its own S3 store (moto, :5555) and mail sink (:2525).
"""
import glob, json, os, shutil, subprocess, sys, tempfile, time, urllib.request
from datetime import datetime, timezone

API = os.environ.get("API", "http://127.0.0.1:5301")
PG = os.environ.get("PGDSN_USER", "postgres")
ROOT = os.path.dirname(os.path.dirname(os.path.dirname(os.path.abspath(__file__))))
fails = 0
def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  → {str(detail)[:500]}"))
    fails += 0 if ok else 1
def call(method, path, body=None, token=None, timeout=300):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": "Bearer " + token} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=timeout) as r: return r.status, json.loads(r.read() or b"null")
    except urllib.error.HTTPError as e:
        raw = e.read()
        try: return e.code, json.loads(raw or b"null")
        except Exception: return e.code, raw.decode(errors="ignore")
def psql(db, sql):
    return subprocess.run(["su", PG, "-c", f"psql -d {db} -tAc \"{sql}\""], capture_output=True, text=True).stdout.strip()

# ------------------------------------------------------------------ local S3 store and mail sink
moto = subprocess.Popen(["moto_server", "-p", "5555"], stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL)
MAILS = tempfile.mkdtemp(prefix="mails-")
sink = subprocess.Popen([sys.executable, "-c", f"""
import asyncio, os, time
from aiosmtpd.controller import Controller
class H:
    async def handle_DATA(self, server, session, envelope):
        open(os.path.join({MAILS!r}, str(time.time_ns()) + '.eml'), 'wb').write(envelope.content); return '250 OK'
c = Controller(H(), hostname='127.0.0.1', port=2525); c.start()
import threading; threading.Event().wait()
"""])
time.sleep(2)
import boto3
s3 = boto3.client("s3", endpoint_url="http://127.0.0.1:5555", aws_access_key_id="AKIATESTKEY0001", aws_secret_access_key="testsecret", region_name="us-east-1")
s3.create_bucket(Bucket="nazad-backups")
def mails(): return sorted(glob.glob(os.path.join(MAILS, "*.eml")))
def mail_with(text, since=()):
    for f in mails():
        if f in since: continue
        if text in open(f, errors="ignore").read(): return open(f, errors="ignore").read()
    return None

try:
    # -------------------------------------------------------------- sign in
    s, login = call("POST", "/api/sa/auth/login", {"email": "admin@possa.local", "password": "Script@2026", "otp": "1234"})
    if s != 200 and os.environ.get("ADMIN_FIRST_PASSWORD"):
        s, login = call("POST", "/api/sa/auth/login", {"email": "admin@possa.local", "password": os.environ["ADMIN_FIRST_PASSWORD"], "otp": "1234"})
        tok0 = login.get("accessToken") or login.get("token")
        call("POST", "/api/sa/me/password", {"current": os.environ["ADMIN_FIRST_PASSWORD"], "next": "Script@2026"}, tok0)
        s, login = call("POST", "/api/sa/auth/login", {"email": "admin@possa.local", "password": "Script@2026", "otp": "1234"})
    tok = login.get("accessToken") or login.get("token")
    check("Ayn sign-in", s == 200 and tok, login)
    s, _ = call("GET", "/api/sa/backups")
    check("backups need Ayn sign-in", s == 401, s)

    # default email account → local sink
    s, _ = call("PUT", "/api/sa/messaging/default", {"useDefault": False, "emailEnabled": True, "smtpHost": "127.0.0.1", "smtpPort": 2525,
                                                      "smtpSecurity": "none", "fromEmail": "backups@nazaad.test", "fromName": "Nazad"}, tok)
    check("mail sink set as the default email account", s in (200, 204), s)

    # the main client's database holds the full schema
    s, t = call("GET", "/api/sa/tenants", None, tok)
    for x in (t if isinstance(t, list) else t.get("items", [])):
        call("POST", f"/api/sa/tenants/{x.get('id') or x.get('tenantId')}/migrate", {}, tok, timeout=600)
    # second client created today (a new database)
    if psql("postgres", "SELECT 1 FROM pg_database WHERE datname='client2_dev'") != "1":
        psql("postgres", "CREATE DATABASE client2_dev")
    s, t = call("GET", "/api/sa/tenants", None, tok)
    if not any(x.get("slug") == "pos2" for x in (t if isinstance(t, list) else t.get("items", []))):
        s, c2 = call("POST", "/api/sa/tenants", {"slug": "pos2", "name": "Second Cafe", "db": {"host": "localhost", "port": 5432, "database": "client2_dev", "user": "postgres", "password": "pgdev"}}, tok)
        check("second client added (its database)", s in (200, 201), c2)
        call("POST", f"/api/sa/tenants/{c2.get('id') or c2.get('tenantId')}/migrate", {}, tok, timeout=600)

    # -------------------------------------------------------------- validation
    bad = [("PUT", "/api/sa/backups/plan", {"everyMinutes": 7}, "everyMinutes"),
           ("PUT", "/api/sa/backups/plan", {"everyMinutes": 60, "recipients": ["not-mail"]}, "recipients"),
           ("PUT", "/api/sa/backups/plan", {"everyMinutes": 60, "passphrase": "short"}, "passphrase"),
           ("PUT", "/api/sa/backups/plan", {"everyMinutes": 60, "summaryAtLocal": "25:99"}, "summaryAtLocal"),
           ("POST", "/api/sa/backups/targets", {"name": "x", "kind": "s3", "endpoint": "http://example.com", "bucket": "b-1", "accessKey": "AKIA12345678", "secret": "s"}, "endpoint"),
           ("POST", "/api/sa/backups/targets", {"name": "x", "kind": "s3", "endpoint": "https://storage.googleapis.com", "bucket": "B!", "accessKey": "AKIA12345678", "secret": "s"}, "bucket"),
           ("POST", "/api/sa/backups/targets", {"name": "x", "kind": "folder", "folderPath": "relative/path"}, "folderPath"),
           ("POST", "/api/sa/backups/targets", {"name": "x", "kind": "ftp"}, "kind")]
    for m, p, b, field in bad:
        s, r = call(m, p, b, tok)
        check(f"refused: {field}", s == 422 and r.get("field") == field, (s, r))

    # -------------------------------------------------------------- destinations
    A = tempfile.mkdtemp(prefix="bkA-"); B = tempfile.mkdtemp(prefix="bkB-")
    os.makedirs(os.path.join(A, "2025/01/01/0000"), exist_ok=True)
    open(os.path.join(A, "2025/01/01/0000/old.dump"), "w").write("old")       # older than 30 days: removed
    open(os.path.join(A, "keep-me.txt"), "w").write("mine")                   # not ours: kept
    s, rs = call("GET", "/api/sa/backups", None, tok)
    for t in rs.get("targets", []): call("DELETE", f"/api/sa/backups/targets/{t['id']}", None, tok)
    ids = {}
    for name, body in [("Folder A", {"kind": "folder", "folderPath": A, "keepDays": 30}),
                       ("Folder B", {"kind": "folder", "folderPath": B, "keepDays": 7}),
                       ("Cloud (S3)", {"kind": "s3", "endpoint": "http://127.0.0.1:5555", "region": "us-east-1", "bucket": "nazad-backups",
                                       "prefix": "production/db", "accessKey": "AKIATESTKEY0001", "secret": "testsecret", "keepDays": 30})]:
        s, r = call("POST", "/api/sa/backups/targets", {"name": name, **body}, tok)
        check(f"destination saved: {name}", s == 200 and r.get("id"), (s, r)); ids[name] = r.get("id")
    for name, i in ids.items():
        s, r = call("POST", f"/api/sa/backups/targets/{i}/test", {}, tok)
        check(f"destination test passes: {name}", s == 200 and r.get("ok"), r)
    s, ov = call("GET", "/api/sa/backups", None, tok)
    raw = json.dumps(ov)
    check("secret never returned (only the end of the key)", "testsecret" not in raw and any(t.get("accessKeyEnd") == "…0001" and t.get("secretSet") for t in ov["targets"]), raw[:400])
    check("pg_dump found", bool(ov["tools"]["pgDump"]), ov["tools"])
    dbnames = [d["name"] for d in ov["databases"]]
    check("databases listed: control + every client", "mypos_control" in dbnames and "posmain_dev" in dbnames and "client2_dev" in dbnames, dbnames)

    # -------------------------------------------------------------- summary before rows are added (takes the day's snapshot)
    s, sm0 = call("GET", "/api/sa/backups/summary", None, tok)
    check("summary preview", s == 200 and sm0["data"]["databases"], sm0 if s != 200 else "")
    # rows added today in the main client's database
    tbl = psql("posmain_dev", "SELECT table_schema||'.'||table_name FROM information_schema.columns WHERE column_name='created_at_utc' AND table_schema='audit' LIMIT 1") or \
          psql("posmain_dev", "SELECT table_schema||'.'||table_name FROM information_schema.columns WHERE column_name='created_at_utc' AND table_schema NOT IN ('pg_catalog','information_schema') LIMIT 1")
    psql("posmain_dev", "CREATE TABLE IF NOT EXISTS public.backup_probe (id serial primary key, created_at_utc timestamp not null)")
    psql("posmain_dev", "INSERT INTO public.backup_probe (created_at_utc) SELECT (now() at time zone 'utc') - interval '1 minute' * g FROM generate_series(1,25) g")
    time.sleep(1.5)   # statistics are flushed every second

    # -------------------------------------------------------------- plan with encryption, then a run
    PASS = "a long and private backup passphrase"
    s, _ = call("PUT", "/api/sa/backups/plan", {"enabled": False, "everyMinutes": 60, "recipients": ["owner@nazaad.test", "ops@nazaad.test"],
                                                "summaryAtLocal": "23:00", "alertOnFailure": True, "passphrase": PASS}, tok)
    check("plan saved with a passphrase", s == 204, s)
    s, ov = call("GET", "/api/sa/backups", None, tok)
    check("encryption on, fingerprint shown, passphrase never returned", ov["plan"]["encrypted"] and ov["plan"]["keyFingerprint"] and PASS not in json.dumps(ov), ov["plan"])

    s, r = call("POST", "/api/sa/backups/run", {}, tok)
    check("run started", s == 202 and r.get("runId"), (s, r)); run = r.get("runId")
    s2, r2 = call("POST", "/api/sa/backups/run", {}, tok)
    check("a second run while one is going is refused (409)", s2 == 409, (s2, r2))
    for _ in range(120):
        s, rd = call("GET", f"/api/sa/backups/runs/{run}", None, tok)
        if rd["run"]["status"] != "running": break
        time.sleep(1)
    check("run finished ok", rd["run"]["status"] == "ok", rd)
    files = rd["files"]
    check("one file per database, each on all 3 destinations", len(files) == len(dbnames) and all(sorted(f["uploaded"]) == sorted(map(str, ids.values())) for f in files), files)
    folder = rd["run"]["folder"]
    inA = sorted(os.path.relpath(p, A) for p in glob.glob(os.path.join(A, folder, "*")))
    check("folder A holds the encrypted copies + manifest", "%s/manifest.json" % folder in inA and all(x.endswith(".dump.nzbk") or x.endswith("manifest.json") for x in inA), inA)
    keys = [o["Key"] for o in s3.list_objects_v2(Bucket="nazad-backups", Prefix="production/db/" + folder).get("Contents", [])]
    check("cloud bucket holds the same files under the prefix", len(keys) == len(inA), keys)
    check("old copy (2025) removed; files that are not ours kept", not os.path.exists(os.path.join(A, "2025/01/01/0000/old.dump")) and os.path.exists(os.path.join(A, "keep-me.txt")))
    manifest = json.load(open(os.path.join(A, folder, "manifest.json")))
    check("manifest: encrypted, key fingerprint, sha256 per file", manifest["encrypted"] and manifest["keyFingerprint"] == ov["plan"]["keyFingerprint"] and all(f["sha256"] for f in manifest["files"]), manifest)
    raw_head = open(os.path.join(A, folder, "posmain_dev.dump.nzbk"), "rb").read(4)
    check("copy is encrypted at rest (NZBK)", raw_head == b"NZBK", raw_head)

    # decrypt from the cloud copy with the script, then pg_restore reads it
    work = tempfile.mkdtemp(prefix="restore-")
    s3.download_file("nazad-backups", f"production/db/{folder}/client2_dev.dump.nzbk", os.path.join(work, "c2.nzbk"))
    env = dict(os.environ, NAZAD_BACKUP_PASSPHRASE=PASS)
    d = subprocess.run([sys.executable, os.path.join(ROOT, "tools/backup-decrypt.py"), os.path.join(work, "c2.nzbk"), os.path.join(work, "c2.dump")], env=env, capture_output=True, text=True)
    lst = subprocess.run(["pg_restore", "--list", os.path.join(work, "c2.dump")], capture_output=True, text=True)
    check("cloud copy decrypts with the script and pg_restore reads it", d.returncode == 0 and lst.returncode == 0 and "TABLE" in lst.stdout, d.stderr + lst.stderr[:200])
    bad_pass = subprocess.run([sys.executable, os.path.join(ROOT, "tools/backup-decrypt.py"), os.path.join(work, "c2.nzbk"), os.path.join(work, "x.dump")],
                              env=dict(os.environ, NAZAD_BACKUP_PASSPHRASE="wrong one"), capture_output=True, text=True)
    check("wrong passphrase refused by the script", bad_pass.returncode != 0 and "Wrong passphrase" in (bad_pass.stderr + bad_pass.stdout))

    # restore check (temporary database, counted, dropped)
    s, rc = call("POST", "/api/sa/backups/restore-check", {"targetId": ids["Cloud (S3)"], "database": "posmain_dev"}, tok, timeout=600)
    check("restore check from the cloud: tables and rows counted", s == 200 and rc.get("ok") and rc.get("tables", 0) > 10, rc)
    probe_rows = int(psql("posmain_dev", "SELECT count(*) FROM public.backup_probe") or 0)
    check("restore check rows include today's rows", rc.get("rows", 0) >= probe_rows, (rc.get("rows"), probe_rows))
    left = psql("postgres", "SELECT count(*) FROM pg_database WHERE datname LIKE 'restore_check_%'")
    check("temporary database removed", left == "0", left)

    # -------------------------------------------------------------- summary (preview and email)
    s, sm = call("GET", "/api/sa/backups/summary", None, tok)
    main = next(x for x in sm["data"]["databases"] if x["dbName"] == "posmain_dev")
    check("summary: rows inserted today counted for the main client", main["rowsInsertedToday"] >= 25, main)
    check("summary: first and last insert today", main["firstInsertUtc"] and main["lastInsertUtc"] and main["firstInsertUtc"] <= main["lastInsertUtc"], main)
    check("summary: size per database and total", all(x["bytes"] for x in sm["data"]["databases"]) and sm["data"]["totalBytes"] == sum(x["bytes"] for x in sm["data"]["databases"]), sm["data"]["totalBytes"])
    check("summary: new client today listed", any("pos2" in c for c in sm["data"]["newClients"]), sm["data"]["newClients"])
    check("summary: last backup per database", all(x["lastBackupUtc"] for x in sm["data"]["databases"]))
    before = mails()
    s, sent = call("POST", "/api/sa/backups/summary/send", {}, tok)
    time.sleep(1.5)
    got = [f for f in mails() if f not in before]
    body = "".join(open(f, errors="ignore").read() for f in got)
    check("summary emailed to both recipients", s == 200 and sent["sent"] == 2 and len(got) == 2, (sent, len(got)))
    check("email names every database and the totals", all(n in body for n in ("posmain_dev", "client2_dev", "mypos_control")) and "Rows inserted today" in body and "Backups" in body)

    # -------------------------------------------------------------- a broken destination: partial run + one alert
    s, r = call("POST", "/api/sa/backups/targets", {"name": "Broken", "kind": "s3", "endpoint": "http://127.0.0.1:5999", "bucket": "nope-bucket",
                                                    "accessKey": "AKIABROKEN000", "secret": "x"}, tok)
    broken = r["id"]
    s, t = call("POST", f"/api/sa/backups/targets/{broken}/test", {}, tok)
    check("broken destination test fails with a reason", s == 200 and not t["ok"] and t["steps"], t)
    psql("mypos_control", "UPDATE control.backup_plan SET last_alert_at_utc = NULL")   # an earlier test run may have alerted this hour
    before = mails()
    s, r = call("POST", "/api/sa/backups/run", {}, tok)
    for _ in range(120):
        s, rd = call("GET", f"/api/sa/backups/runs/{r['runId']}", None, tok)
        if rd["run"]["status"] != "running": break
        time.sleep(1)
    check("run with a broken destination is partial (others still have the copies)", rd["run"]["status"] == "partial" and all(len(f["uploaded"]) == 3 for f in rd["files"]), rd["run"])
    time.sleep(1.5)
    alert = [f for f in mails() if f not in before]
    check("one alert email per recipient", len(alert) == 2 and "Backup partial" in open(alert[0], errors="ignore").read(), len(alert))
    s, r = call("POST", "/api/sa/backups/run", {}, tok)
    for _ in range(120):
        s, rd = call("GET", f"/api/sa/backups/runs/{r['runId']}", None, tok)
        if rd["run"]["status"] != "running": break
        time.sleep(1)
    time.sleep(1.5)
    check("no second alert within the hour", len([f for f in mails() if f not in before]) == 2)
    call("DELETE", f"/api/sa/backups/targets/{broken}", None, tok)

    # -------------------------------------------------------------- the scheduler
    s, _ = call("PUT", "/api/sa/backups/plan", {"enabled": True, "everyMinutes": 1, "recipients": ["owner@nazaad.test"], "summaryAtLocal": "23:00", "alertOnFailure": True}, tok)
    last_id = int(psql("mypos_control", "SELECT coalesce(max(run_id),0) FROM control.backup_run"))
    psql("mypos_control", "UPDATE control.backup_plan SET next_run_at_utc = now() at time zone 'utc' - interval '1 minute', next_summary_at_utc = now() at time zone 'utc' - interval '1 minute'")
    before = mails()
    got_run = None
    for _ in range(150):
        got_run = psql("mypos_control", f"SELECT status FROM control.backup_run WHERE run_id > {last_id} AND trigger = 'schedule' ORDER BY run_id LIMIT 1")
        if got_run and got_run != "running" and len([f for f in mails() if f not in before]) >= 1: break
        time.sleep(1)
    check("scheduler started the due backup", got_run == "ok", got_run)
    check("scheduler sent the due summary", any("Databases and backups" in open(f, errors="ignore").read() for f in mails() if f not in before))
    nxt = psql("mypos_control", "SELECT next_summary_at_utc > now() at time zone 'utc' FROM control.backup_plan")
    check("next summary moved to tomorrow 23:00", nxt == "t", nxt)
    call("PUT", "/api/sa/backups/plan", {"enabled": False, "everyMinutes": 60, "recipients": [], "summaryAtLocal": "23:00", "alertOnFailure": True, "clearPassphrase": True}, tok)
finally:
    moto.terminate(); sink.terminate()

print("\n" + ("ALL PASS" if fails == 0 else f"{fails} FAILED"))
sys.exit(1 if fails else 0)
