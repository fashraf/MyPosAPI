#!/usr/bin/env python3
"""
POSMAIN reporting module, end to end through the API (local API on :5301, dev OTP 1234, mail sink on 127.0.0.1:2525
writing to /tmp/mailsink as the default email account).

Covers: generic catalog and runs, PDF and Excel exports, the no-SQL custom builder (validation, preview, save, edit,
duplicate, disable/enable, delete), schedules (validation, pause/resume/disable, run now, the background scheduler on its
own), email with attachment, history and file download, the reports audit, permission checks on the server
(cashier, accountant), and order types hidden for business types that do not use them.
Prints PASS/FAIL per check, exits non-zero on any failure.
"""
import sys as _s, os as _o; _s.path.insert(0, _o.path.join(_o.path.dirname(_o.path.abspath(__file__)), '..'))
from ayn_login import ayn_token
import email, json, os, subprocess, sys, time, uuid, urllib.request, urllib.error

API = os.environ.get("API", "http://127.0.0.1:5301")
SINK = os.environ.get("MAIL_SINK", "/tmp/mailsink")
OWNER, OWNER_PASS = "owner@alnoor.sa", "Print@Drawer2026"
ACCOUNTANT, CASHIER, OTHER_PASS = "accountant@alnoor.sa", "reem@alnoor.sa", "Reports@Check2026"
PSQL = ["psql", "-h", "127.0.0.1", "-U", "postgres", "-Atc"]
fails = 0


def check(name, ok, detail=""):
    global fails
    print(("PASS " if ok else "FAIL ") + name + ("" if ok else f"  -> {str(detail)[:400]}"), flush=True)
    fails += 0 if ok else 1
    return ok


def raw(method, path, body=None, token=None):
    req = urllib.request.Request(API + path, method=method, data=None if body is None else json.dumps(body).encode(),
                                 headers={"Content-Type": "application/json", **({"Authorization": f"Bearer {token}"} if token else {})})
    try:
        with urllib.request.urlopen(req, timeout=120) as r:
            return r.status, r.read(), r.headers
    except urllib.error.HTTPError as e:
        return e.code, e.read(), e.headers


def call(method, path, body=None, token=None):
    s, b, _ = raw(method, path, body, token)
    try:
        return s, json.loads(b or b"null")
    except json.JSONDecodeError:
        return s, {"raw": b[:200]}


def sql(db, q):
    env = dict(os.environ, PGPASSWORD=os.environ.get("PGPASSWORD", "pgdev"))
    return subprocess.run(PSQL + [q, db], capture_output=True, text=True, env=env).stdout.strip()


def login(user, pw):
    s, r = call("POST", "/api/auth/login", {"identifier": user, "password": pw})
    if s == 200 and r.get("challengeId"):
        s, r = call("POST", "/api/auth/verify", {"challengeId": r["challengeId"], "code": "1234"})
    return (r or {}).get("accessToken") or (r or {}).get("token")


def give_sign_in(email_addr, pw):
    """Ayn → client → user → sign-in details, so the test can sign in as that person."""
    at = ayn_token(API)
    s, clients = call("GET", "/api/sa/clients", token=at)
    for c in (clients.get("items") if isinstance(clients, dict) else clients) or []:
        s, us = call("GET", f"/api/sa/clients/{c['id']}/users", token=at)
        for u in (us.get("items") if isinstance(us, dict) else us) or []:
            if (u.get("email") or "").lower() == email_addr:
                call("POST", f"/api/sa/clients/{c['id']}/users/{u.get('userId') or u.get('id')}/sign-in", {"email": email_addr, "password": pw}, token=at)
                return


def token_for(user, pw):
    t = login(user, pw)
    if not t:
        give_sign_in(user, pw)
        t = login(user, pw)
    return t


def mails():
    return set(os.listdir(SINK)) if os.path.isdir(SINK) else set()


def wait_mail(before, needle, seconds=30):
    end = time.time() + seconds
    while time.time() < end:
        for f in sorted(mails() - before):
            m = email.message_from_bytes(open(os.path.join(SINK, f), "rb").read())
            subject = str(email.header.make_header(email.header.decode_header(m.get("Subject", ""))))
            if needle in subject:
                return m
        time.sleep(1)
    return None


def sale_body(branch, item, order_type, unit):
    tax = round(unit * 15 / 115)
    return {"idempotencyKey": str(uuid.uuid4()), "sale": {
        "branchId": str(branch), "customerId": None, "cashierName": "e2e", "orderType": order_type,
        "lines": [{"id": "l0", "itemId": str(item["id"]), "kind": "simple", "nameAr": item.get("nameAr") or "صنف", "nameEn": item.get("nameEn") or "Item",
                   "quantity": 2, "unitPriceH": unit // 2, "unitCostH": 0, "discountH": 0}],
        "payments": [{"method": "cash" if order_type != "delivery" else "card", "amountH": unit}], "discountH": 0, "subtotalH": unit - tax, "taxH": tax,
        "totalH": unit, "tenderedH": unit, "changeH": 0, "zatca": {},
        "tax": {"enabled": True, "inclusive": True, "name": "VAT", "registrationLabel": "VAT number",
                "lines": [{"label": "VAT 15%", "name": "VAT", "percent": 15, "taxableH": unit - tax, "taxH": tax}]}}}


def main():
    # Each run starts with today's report emails at zero (local database only).
    sql("posmain_dev", "delete from core.notification_log where event like 'report.%'")
    owner = token_for(OWNER, OWNER_PASS)
    if not check("owner signs in", owner):
        return

    # Some sales to report on: three order types.
    s, me = call("GET", "/api/auth/me", token=owner)
    branches = me.get("branchIds") or me.get("user", {}).get("branchIds") or []
    s, br = call("GET", "/api/business/branches", token=owner)
    branch = branches[0] if branches else ((br.get("items") if isinstance(br, dict) else br) or [{}])[0].get("id")
    call("POST", "/api/restaurant-sessions/open", {"branchId": branch, "openingBalanceH": 0, "idempotencyKey": str(uuid.uuid4())}, token=owner)
    s, items = call("GET", "/api/catalog/items", token=owner)
    item = ((items.get("items") if isinstance(items, dict) else items) or [])[0]
    made = 0
    for ot, amount in [("dine_in", 4600), ("takeaway", 2300), ("delivery", 6900)]:
        s, r = call("POST", "/api/sales", sale_body(branch, item, ot, amount), token=owner)
        made += s in (200, 201)
    check("three sales recorded for the test", made == 3, made)

    # ---------------- catalog and generic runs
    s, cat = call("GET", "/api/reports/catalog?lang=en", token=owner)
    check("catalog lists generic reports in 9 categories", s == 200 and len(cat["categories"]) == 9 and len(cat["reports"]) >= 25, (s, cat))
    check("owner holds every report permission", set(cat["can"]) >= {"reports.view", "reports.export", "reports.custom_create", "reports.schedule", "reports.history", "reports.audit"}, cat.get("can"))
    check("each report says what it shows and its filters", all(r["about"] and r["shows"] for r in cat["reports"]))
    keys = [r["key"] for r in cat["reports"]]
    ok_all = True
    for k in keys:
        s, o = call("POST", "/api/reports/run", {"kind": "generic", "key": k, "params": {"period": "this_year"}}, token=owner)
        ok_all &= s == 200
        if s != 200:
            print("   ", k, s, o)
    check("every generic report runs", ok_all)
    s, o = call("POST", "/api/reports/run", {"kind": "generic", "key": "sales_by_order_type", "params": {"period": "today"}}, token=owner)
    types = {row["cells"][0] for row in o.get("rows", []) if row["kind"] == "data"} if s == 200 else set()
    check("sales by order type shows dine-in, takeaway and delivery", {"Dine-in", "Takeaway", "Delivery"} <= types, (s, types))
    check("grand total present", s == 200 and o.get("totals") is not None, o)
    s, o = call("POST", "/api/reports/run", {"kind": "generic", "key": "sales_detail", "params": {"period": "today"}, "quick": {"order_type": "Delivery"}}, token=owner)
    check("quick filter narrows the rows", s == 200 and o["rowCount"] >= 1 and all("Delivery" in json.dumps(r["cells"]) for r in o["rows"] if r["kind"] == "data"), o)
    s, o = call("POST", "/api/reports/run", {"kind": "generic", "key": "sales_daily", "params": {"from": "2026-12-10", "to": "2026-12-01"}}, token=owner)
    check("end before start is refused", s == 422, (s, o))

    # ---------------- exports
    s, pdf, h = raw("POST", "/api/reports/export", {"kind": "generic", "key": "sales_daily", "params": {"period": "this_month"}, "format": "pdf"}, token=owner)
    check("PDF export", s == 200 and pdf[:4] == b"%PDF" and "pdf" in h.get("Content-Type", ""), (s, pdf[:60]))
    s, xl, h = raw("POST", "/api/reports/export", {"kind": "generic", "key": "sales_detail", "params": {"period": "this_month"}, "format": "xlsx", "lang": "ar"}, token=owner)
    check("Excel export (Arabic)", s == 200 and xl[:2] == b"PK" and "spreadsheet" in h.get("Content-Type", ""), (s, xl[:60]))
    try:
        import io, openpyxl
        wb = openpyxl.load_workbook(io.BytesIO(xl))
        ws = wb.active
        # NREP-09: with subtotals the sortable filter lives on the raw data sheet, never over the totals.
        data_ws = wb.worksheets[-1]
        check("Excel has title rows, headings, filter and frozen header", ws["A2"].value and (ws.auto_filter.ref or data_ws.auto_filter.ref) and ws.freeze_panes == "A7" and ws.sheet_view.rightToLeft and len(wb.worksheets) == 2, (ws["A2"].value, ws.auto_filter.ref, data_ws.auto_filter.ref, ws.freeze_panes))
    except ImportError:
        print("SKIP openpyxl not installed")

    # ---------------- custom builder (no SQL)
    src_spec = {"source": "sales", "columns": [{"field": "order_type", "label": "Type"}, {"field": "invoice_no", "agg": "count", "label": "Orders"}, {"field": "total", "agg": "sum"}],
                "filter": {"logic": "and", "items": [{"field": "voided", "op": "is_false"},
                                                      {"logic": "or", "items": [{"field": "total", "op": "gte", "value": 40}, {"field": "order_type", "op": "eq", "value": "Takeaway"}]}]},
                "groupBy": ["order_type"], "sort": [{"field": "total", "dir": "desc"}]}
    s, o = call("POST", "/api/reports/run", {"kind": "adhoc", "key": "preview", "spec": src_spec, "params": {"period": "today"}}, token=owner)
    labels = [c["label"] for c in o.get("columns", [])] if s == 200 else []
    got = {r["cells"][0] for r in o.get("rows", [])} if s == 200 else set()
    check("builder preview: AND/OR filter, group, renamed headings", s == 200 and labels[:2] == ["Type", "Orders"] and {"Dine-in", "Takeaway", "Delivery"} <= got, (s, o))
    bad = [
        ({**src_spec, "columns": [{"field": "invoice_no; drop table sales.sale"}]}, "unknown field"),
        ({**src_spec, "filter": {"field": "total", "op": "sql", "value": "1=1"}}, "unknown operator"),
        ({**src_spec, "columns": [{"field": "cashier", "agg": "sum"}], "groupBy": None, "sort": None}, "SUM on text"),
        ({**src_spec, "source": "pg_catalog.pg_user"}, "unknown source"),
    ]
    for spec, why in bad:
        s, o = call("POST", "/api/reports/run", {"kind": "adhoc", "key": "preview", "spec": spec, "params": {"period": "today"}}, token=owner)
        check(f"builder refuses {why}", s == 422, (s, o))
    s, cr = call("POST", "/api/reports/custom", {"name": "E2E order mix", "description": "by type", "spec": src_spec}, token=owner)
    check("custom report saved", s == 200 and cr.get("id"), (s, cr))
    rid = str(cr.get("id"))
    s, u = call("PUT", f"/api/reports/custom/{rid}", {"name": "E2E order mix v2", "spec": {**src_spec, "sort": [{"field": "order_type", "dir": "asc"}]}}, token=owner)
    check("custom report edited", s == 200 and u["name"] == "E2E order mix v2", (s, u))
    s, d = call("POST", f"/api/reports/custom/{rid}/duplicate", token=owner)
    check("custom report duplicated", s == 200 and d["name"].endswith("(copy)") and d["id"] != cr["id"], (s, d))
    s, o = call("POST", "/api/reports/run", {"kind": "custom", "key": rid, "params": {"period": "today"}}, token=owner)
    check("saved report runs", s == 200 and o["rowCount"] >= 3, (s, o))
    call("POST", f"/api/reports/custom/{rid}/enabled", {"enabled": False}, token=owner)
    s, o = call("POST", "/api/reports/run", {"kind": "custom", "key": rid, "params": {"period": "today"}}, token=owner)
    check("disabled report does not run", s == 422 and o.get("code") == "disabled", (s, o))
    s, e = call("POST", f"/api/reports/custom/{rid}/enabled", {"enabled": True}, token=owner)
    check("report enabled again", s == 200 and e["enabled"] is True, (s, e))
    s, _ = call("DELETE", f"/api/reports/custom/{d['id']}", token=owner)
    s2, gone = call("GET", f"/api/reports/custom/{d['id']}", token=owner)
    check("duplicate deleted (soft)", s == 204 and s2 == 404, (s, s2))

    # ---------------- schedules
    base = {"reportKind": "custom", "reportKey": rid, "name": "E2E daily mix", "frequency": "daily", "runTime": "07:30", "timeZone": "Asia/Riyadh",
            "period": "today", "recipients": ["boss@alnoor.test", "acc@alnoor.test"], "format": "pdf", "lang": "en"}
    for body, why in [({**base, "recipients": []}, "no recipients"), ({**base, "recipients": ["not-an-email"]}, "bad email"),
                      ({**base, "frequency": "weekly", "daysOfWeek": []}, "weekly without days"), ({**base, "frequency": "hours", "everyHours": 0}, "0 hours"),
                      ({**base, "runTime": "25:00"}, "bad time"), ({**base, "timeZone": "Mars/Base"}, "unknown time zone")]:
        s, o = call("POST", "/api/reports/schedules", body, token=owner)
        check(f"schedule refuses {why}", s == 422, (s, o))
    s, sc = call("POST", "/api/reports/schedules", base, token=owner)
    check("daily schedule created with next run", s == 200 and sc.get("nextRunUtc") and sc["status"] == "active", (s, sc))
    sid = sc.get("id")
    s, w = call("POST", "/api/reports/schedules", {**base, "name": "E2E weekly", "reportKind": "generic", "reportKey": "payments_by_method",
                                                    "frequency": "weekly", "daysOfWeek": [0, 3], "format": "xlsx"}, token=owner)
    check("weekly generic schedule (Excel)", s == 200 and w["daysOfWeek"] == [0, 3] and "Weekly" in w["describe"], (s, w))
    s, p = call("POST", f"/api/reports/schedules/{sid}/status", {"status": "paused"}, token=owner)
    check("schedule paused (no next run)", s == 200 and p["status"] == "paused" and p.get("nextRunUtc") is None, (s, p))
    s, p = call("POST", f"/api/reports/schedules/{sid}/status", {"status": "active"}, token=owner)
    check("schedule resumed", s == 200 and p["status"] == "active" and p.get("nextRunUtc"), (s, p))
    s, p = call("PUT", f"/api/reports/schedules/{sid}", {**base, "frequency": "monthly", "dayOfMonth": 31, "name": "E2E monthly mix"}, token=owner)
    check("schedule edited to monthly (31st → month end)", s == 200 and p["frequency"] == "monthly" and p["dayOfMonth"] == 31, (s, p))

    before = mails()
    s, run = call("POST", f"/api/reports/schedules/{sid}/run", token=owner)
    check("run now succeeds and emails", s == 200 and run["status"] == "success" and run["emailStatus"] == "sent", (s, run))
    m = wait_mail(before, "E2E order mix v2")
    if check("report email arrives", m is not None):
        parts = [p for p in m.walk()]
        names = [p.get_filename() for p in parts if p.get_filename()]
        html = next((p.get_payload(decode=True).decode() for p in parts if p.get_content_type() == "text/html"), "")
        check("email has the PDF attached", any(n and n.endswith(".pdf") for n in names), names)
        check("email says Powered by Nazad and the period", "Powered by" in html and "Nazad" in html and "Records" in html, html[:300])
        check("report email comes from no-reply@auth.nazadapp.com", "no-reply@auth.nazadapp.com" in (m.get("From") or ""), m.get("From"))

    # The scheduler on its own: make the weekly one due now.
    sql("posmain_dev", f"update reports.report_schedule set next_run_utc = (now() at time zone 'utc') - interval '1 minute' where schedule_id = {w['id']}")
    before = mails()
    m = wait_mail(before, "Payments by method", seconds=150)
    check("background scheduler sent the due report by itself", m is not None)
    if m is not None:
        names = [p.get_filename() for p in m.walk() if p.get_filename()]
        check("scheduled email carries the Excel file", any(n and n.endswith(".xlsx") for n in names), names)
        s, ws_ = call("GET", "/api/reports/schedules", token=owner)
        again = next((x for x in ws_ if x["id"] == w["id"]), {})
        check("next run moved forward after the run", again.get("lastRunUtc") and again.get("nextRunUtc") and again["nextRunUtc"] > again["lastRunUtc"], again)

    # ---------------- send now by email, daily limit of 10 per client
    s, q = call("GET", "/api/reports/email-quota", token=owner)
    check("quota: 10 a day, 2 used by the schedule run", s == 200 and q["limit"] == 10 and q["sentToday"] >= 2 and q["from"] == "no-reply@auth.nazadapp.com", q)
    before = mails()
    body = {"kind": "generic", "key": "sales_daily", "params": {"period": "this_month"}, "format": "xlsx", "recipients": ["a1@alnoor.test", "a2@alnoor.test"], "lang": "en"}
    s, sn = call("POST", "/api/reports/email", body, token=owner)
    check("send now emails the report on screen", s == 200 and sn["status"] == "sent" and sn["sent"] == 2, (s, sn))
    m = wait_mail(before, "Daily sales")
    check("send-now email has the Excel file and the fixed sender", m is not None and any((x.get_filename() or "").endswith(".xlsx") for x in m.walk())
          and "no-reply@auth.nazadapp.com" in (m.get("From") or ""), m and m.get("From"))
    s, q = call("GET", "/api/reports/email-quota", token=owner)
    left = q["left"]
    s, o = call("POST", "/api/reports/email", {**body, "recipients": [f"x{i}@alnoor.test" for i in range(left + 1)]}, token=owner)
    check("more recipients than left today is refused", s == 422 and o.get("code") == "email_limit", (s, o))
    s, o = call("POST", "/api/reports/email", {**body, "recipients": [f"x{i}@alnoor.test" for i in range(left)]}, token=owner)
    check("the rest of today's emails go out", s == 200 and o["sent"] == left and o["left"] == 0, (s, o))
    s, o = call("POST", "/api/reports/email", {**body, "recipients": ["late@alnoor.test"]}, token=owner)
    check("the 11th email of the day is refused", s == 422 and o.get("code") == "email_limit", (s, o))
    s, o = call("POST", f"/api/reports/schedules/{sid}/status", {"status": "active"}, token=owner)
    s, run2 = call("POST", f"/api/reports/schedules/{sid}/run", token=owner)
    check("a schedule over the limit runs but sends nothing (email: limited)", s == 200 and run2.get("emailStatus") == "limited", (s, run2))
    s, cat_q = call("GET", "/api/reports/catalog", token=owner)
    check("catalog tells the screen what is left today", cat_q.get("email", {}).get("left") == 0, cat_q.get("email"))

    # ---------------- history
    s, hist = call("GET", "/api/reports/history", token=owner)
    items = hist.get("items", []) if s == 200 else []
    triggers = {i["trigger"] for i in items}
    check("history lists manual, export and scheduled runs", {"manual", "export", "scheduled"} <= triggers, triggers)
    sched = next((i for i in items if i["trigger"] == "scheduled" and i["scheduleId"] == w["id"]), None)
    check("scheduled run shows email status and record count", sched and sched["emailStatus"] == "sent" and sched["hasFile"], sched)
    exp = next((i for i in items if i["hasFile"]), None)
    if exp:
        s, f, _h = raw("GET", f"/api/reports/history/{exp['id']}/file", token=owner)
        check("earlier file downloads again", s == 200 and (f[:4] == b"%PDF" or f[:2] == b"PK"), s)
        s, one = call("GET", f"/api/reports/history/{exp['id']}", token=owner)
        check("run details", s == 200 and one["run"]["id"] == exp["id"], (s, one))
    s, _ = call("POST", f"/api/reports/schedules/{sid}/status", {"status": "disabled"}, token=owner)
    s, hist2 = call("GET", f"/api/reports/history?scheduleId={sid}", token=owner)
    check("disabling a schedule keeps its history", s == 200 and hist2["total"] >= 1, hist2)

    # ---------------- permissions on the server
    cashier = token_for(CASHIER, OTHER_PASS)
    if check("cashier signs in", cashier):
        s, o = call("GET", "/api/reports/catalog", token=cashier)
        check("cashier without reports.view is refused (403)", s == 403, (s, o))
        s, o = call("POST", "/api/reports/export", {"kind": "generic", "key": "sales_daily", "format": "pdf"}, token=cashier)
        check("cashier cannot export", s == 403, s)
    acc = token_for(ACCOUNTANT, OTHER_PASS)
    if check("accountant signs in", acc):
        s, cat2 = call("GET", "/api/reports/catalog", token=acc)
        check("accountant can view but not schedule", s == 200 and "reports.schedule" not in cat2["can"] and "reports.view" in cat2["can"], cat2.get("can"))
        s, o = call("POST", "/api/reports/schedules", {**base, "name": "not allowed"}, token=acc)
        check("accountant schedule attempt refused (403)", s == 403, (s, o))
        s, o = call("GET", "/api/reports/audit", token=acc)
        check("accountant cannot read the reports audit", s == 403, s)
        s, o = call("PUT", f"/api/reports/custom/{rid}", {"name": "hijack", "spec": src_spec}, token=acc)
        check("accountant cannot edit someone else's report", s == 403, (s, o))
        s, srcs = call("GET", "/api/reports/sources", token=acc)
        check("accountant's builder lists only data they may read", s == 200 and "employees" not in [x["key"] for x in srcs], [x["key"] for x in srcs] if s == 200 else s)
        s, o = call("POST", "/api/reports/run", {"kind": "generic", "key": "employees_sales", "params": {"period": "today"}}, token=acc)
        check("accountant cannot run a report on staff data (users.view)", s == 403, (s, o))
        s, emp, _h = raw("POST", "/api/reports/export", {"kind": "generic", "key": "employees_sales", "params": {"period": "today"}, "format": "pdf"}, token=owner)
        s, hh = call("GET", "/api/reports/history?key=employees_sales&trigger=export", token=owner)
        kept = (hh.get("items") or [{}])[0].get("id")
        s, f, _h = raw("GET", f"/api/reports/history/{kept}/file", token=acc)
        check("accountant cannot download a kept file of staff data", s == 403, s)

    # ---------------- audit
    time.sleep(3)  # audit rows are written in the background
    s, au = call("GET", "/api/reports/audit", token=owner)
    actions = {a["action"] for a in au.get("items", [])} if s == 200 else set()
    need = {"reports.run", "reports.export", "reports.custom_create", "reports.custom_edit", "reports.custom_duplicate", "reports.custom_delete",
            "reports.custom_disable", "reports.schedule_create", "reports.schedule_edit", "reports.schedule_pause", "reports.schedule_resume",
            "reports.schedule_disable", "reports.schedule_run_now", "reports.scheduled_run", "reports.email_sent", "reports.denied", "reports.download"}
    check("audit records every report action", need <= actions, sorted(need - actions))
    denied = [a for a in au.get("items", []) if a["action"] == "reports.denied"]
    check("denied attempts name the user and permission", any("reports.schedule" in (a.get("details") or "") and a.get("result") == "denied" for a in denied), denied[:2])

    # ---------------- order types follow the business type
    old = sql("mypos_control", "select coalesce(business_type,'') from control.tenant where slug = 'main'")
    try:
        sql("mypos_control", "update control.tenant set business_type = 'barber' where slug = 'main'")
        s, cat3 = call("GET", "/api/reports/catalog", token=owner)
        check("barber: no sales-by-order-type report", s == 200 and not cat3["orderTypes"] and "sales_by_order_type" not in [r["key"] for r in cat3["reports"]], cat3.get("orderTypes"))
        s, srcs = call("GET", "/api/reports/sources", token=owner)
        fields = [f["key"] for x in srcs if x["key"] == "sales" for f in x["fields"]]
        check("barber: builder has no order type field", "order_type" not in fields, fields)
        s, o = call("POST", "/api/reports/run", {"kind": "generic", "key": "sales_detail", "params": {"period": "today"}}, token=owner)
        check("barber: detail report without order type column", s == 200 and "order_type" not in [c["key"] for c in o["columns"]], [c["key"] for c in o.get("columns", [])])
        s, o = call("POST", "/api/reports/run", {"kind": "custom", "key": rid, "params": {"period": "today"}}, token=owner)
        check("barber: saved report with order type still runs without it", s == 200 and "order_type" not in [c["key"] for c in o["columns"]], (s, o))
    finally:
        sql("mypos_control", f"update control.tenant set business_type = {('NULL' if not old else repr(old))} where slug = 'main'")

    # tidy: the test's schedules stop
    call("DELETE", f"/api/reports/schedules/{sid}", token=owner)
    call("DELETE", f"/api/reports/schedules/{w['id']}", token=owner)
    call("DELETE", f"/api/reports/custom/{rid}", token=owner)


if __name__ == "__main__":
    main()
    print(f"\n{'ALL PASSED' if fails == 0 else f'{fails} FAILED'}")
    sys.exit(1 if fails else 0)
