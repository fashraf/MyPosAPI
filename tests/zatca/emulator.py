#!/usr/bin/env python3
"""
A local stand-in for ZATCA's Fatoora API, for testing onboarding, reporting, clearance and retries without the
real servers. Point the API at it with  Zatca__EmulatorUrl=http://127.0.0.1:5390

  - /{env}/compliance               issues a compliance certificate from the CSR (its own test CA, secp256k1)
  - /{env}/compliance/invoices      checks a sample document
  - /{env}/production/csids         issues the production certificate (same key)
  - /{env}/invoices/reporting/single, /clearance/single
  - POST /_mode {"mode": "ok" | "down" | "busy" | "reject" | "closed"}  simulates ZATCA problems
    ("closed": the compliance check answers 401, as real ZATCA does once a device is live in production)
  - GET  /_stats                     what it received

When ZATCA_SDK_RUN points at a script that runs ZATCA's SDK validator (fatoora -validate), every document is judged
by ZATCA's own rules; otherwise only the basics are checked. It also checks each device's hash chain (PIH).
OTP 000000 is treated as wrong. Usage: python3 emulator.py [port]
"""
import base64, datetime, http.server, json, os, re, subprocess, sys, tempfile, threading, uuid
from cryptography import x509
from cryptography.hazmat.primitives import hashes, serialization
from cryptography.hazmat.primitives.asymmetric import ec
from cryptography.x509.oid import NameOID

PORT = int(sys.argv[1]) if len(sys.argv) > 1 else 5390
SDK = os.environ.get("ZATCA_SDK_RUN")
CA_KEY = ec.generate_private_key(ec.SECP256K1())
CA_NAME = x509.Name([x509.NameAttribute(NameOID.DOMAIN_COMPONENT, "local"), x509.NameAttribute(NameOID.DOMAIN_COMPONENT, "emulator"),
                     x509.NameAttribute(NameOID.COMMON_NAME, "EMULATOR-ZATCA-CA")])
STATE = {"mode": "ok", "requests": {}, "tokens": {}, "chains": {}, "received": [], "lock": threading.Lock()}


def issue(csr_pem: bytes, days: int) -> str:
    csr = x509.load_pem_x509_csr(csr_pem)
    now = datetime.datetime.now(datetime.timezone.utc)
    builder = (x509.CertificateBuilder().subject_name(csr.subject).issuer_name(CA_NAME).public_key(csr.public_key())
               .serial_number(x509.random_serial_number()).not_valid_before(now - datetime.timedelta(minutes=5))
               .not_valid_after(now + datetime.timedelta(days=days)))
    for ext in csr.extensions:
        if ext.oid == x509.oid.ExtensionOID.SUBJECT_ALTERNATIVE_NAME:
            builder = builder.add_extension(ext.value, critical=False)
    cert = builder.sign(CA_KEY, hashes.SHA256())
    der_b64 = base64.b64encode(cert.public_bytes(serialization.Encoding.DER)).decode()
    return base64.b64encode(der_b64.encode()).decode()


def validate(xml: str):
    """(status, errors, warnings) — by ZATCA's SDK when available."""
    errors, warnings = [], []
    if SDK:
        with tempfile.TemporaryDirectory() as d:
            os.chmod(d, 0o777)
            path = os.path.join(d, "invoice.xml")
            open(path, "w", encoding="utf-8").write(xml)
            pih = re.search(r"<cbc:ID>PIH</cbc:ID>\s*<cac:Attachment>\s*<cbc:EmbeddedDocumentBinaryObject[^>]*>([^<]+)<", xml)
            open(os.path.join(d, "invoice.pih"), "w").write(pih.group(1) if pih else "")
            os.chmod(path, 0o666)
            out = subprocess.run([SDK, path], capture_output=True, text=True, timeout=120).stdout
            for line in out.splitlines():
                m = re.search(r"CODE : ([^,]+), MESSAGE : (.*)$", line)
                if not m or "BR-KSA-98" in line:
                    continue
                item = {"type": "ERROR" if "[ERROR]" in line else "WARNING", "code": m.group(1).strip(), "category": "KSA", "message": m.group(2).strip(), "status": "ERROR"}
                (errors if "[ERROR]" in line else warnings).append(item)
    else:
        for tag in ("<cbc:UUID>", "<ds:SignatureValue>", "<cbc:ID>ICV</cbc:ID>"):
            if tag not in xml:
                errors.append({"type": "ERROR", "code": "missing", "category": "XSD", "message": f"{tag} missing", "status": "ERROR"})
    return ("ERROR" if errors else "WARNING" if warnings else "PASS"), errors, warnings


class Handler(http.server.BaseHTTPRequestHandler):
    def log_message(self, *a):
        pass

    def reply(self, code, body):
        data = json.dumps(body).encode()
        self.send_response(code)
        self.send_header("Content-Type", "application/json")
        self.send_header("Content-Length", str(len(data)))
        self.end_headers()
        self.wfile.write(data)

    def token(self):
        auth = self.headers.get("Authorization", "")
        if not auth.startswith("Basic "):
            return None
        user = base64.b64decode(auth[6:]).decode().split(":", 1)[0]
        return STATE["tokens"].get(user)

    def do_GET(self):
        if self.path == "/_stats":
            return self.reply(200, {"mode": STATE["mode"], "received": STATE["received"][-200:], "chains": STATE["chains"]})
        self.reply(404, {"message": "not found"})

    def do_POST(self):
        length = int(self.headers.get("Content-Length", 0))
        body = json.loads(self.rfile.read(length) or b"{}")
        path = self.path
        if path == "/_reset":
            STATE["mode"] = "ok"; STATE["received"].clear(); STATE["chains"].clear()
            return self.reply(200, {"reset": True})
        if path == "/_mode":
            STATE["mode"] = body.get("mode", "ok")
            return self.reply(200, {"mode": STATE["mode"]})
        mode = STATE["mode"]
        if mode == "down" and "/invoices/" in path:
            return self.reply(503, {"message": "Service Unavailable"})
        if mode == "busy" and "/invoices/" in path:
            return self.reply(429, {"message": "Too Many Requests"})

        if path.endswith("/compliance"):
            if self.headers.get("OTP") == "000000":
                return self.reply(400, {"errors": [{"code": "Invalid-OTP", "message": "The provided OTP is invalid"}]})
            csr = base64.b64decode(body["csr"])
            req = str(uuid.uuid4().int)[:13]
            tok = issue(csr, 30)
            STATE["requests"][req] = csr
            STATE["tokens"][tok] = {"kind": "compliance", "req": req}
            return self.reply(200, {"requestID": req, "dispositionMessage": "ISSUED", "binarySecurityToken": tok, "secret": "emulator-secret", "errors": None})

        if path.endswith("/production/csids"):
            t = self.token()
            if not t or t["kind"] != "compliance":
                return self.reply(401, {"message": "Unauthorized"})
            req = body.get("compliance_request_id")
            if req not in STATE["requests"]:
                return self.reply(400, {"errors": [{"code": "Invalid-Request-ID", "message": "Unknown compliance request id"}]})
            tok = issue(STATE["requests"][req], 365)
            STATE["tokens"][tok] = {"kind": "production", "req": req}
            return self.reply(200, {"requestID": req, "dispositionMessage": "ISSUED", "binarySecurityToken": tok, "secret": "emulator-secret-prod"})

        t = self.token()
        if not t:
            return self.reply(401, {"message": "Unauthorized"})
        xml = base64.b64decode(body.get("invoice", "")).decode("utf-8")
        status, errors, warnings = validate(xml)
        if mode == "closed" and path.endswith("/compliance/invoices"):
            return self.reply(401, {})
        if mode == "reject" and "/invoices/" in path:
            status, errors = "ERROR", [{"type": "ERROR", "code": "BR-KSA-EMU", "category": "KSA", "message": "Rejected on purpose by the emulator", "status": "ERROR"}]
        # Hash chain per device (production only): PIH must be the hash of the previous document reported.
        pih = re.search(r"<cbc:ID>PIH</cbc:ID>\s*<cac:Attachment>\s*<cbc:EmbeddedDocumentBinaryObject[^>]*>([^<]+)<", xml)
        icv = re.search(r"<cbc:ID>ICV</cbc:ID>\s*<cbc:UUID>(\d+)<", xml)
        number = re.search(r"<cbc:ID>([^<]+)</cbc:ID>", xml[xml.find("<cbc:ProfileID>"):])
        chain_note = None
        if "/invoices/" in path and status != "ERROR":
            with STATE["lock"]:
                last = STATE["chains"].get(t["req"])
                if last and pih and pih.group(1) != last:
                    chain_note = "PIH does not match the previous document of this device"
                    warnings.append({"type": "WARNING", "code": "EMU-PIH", "category": "KSA", "message": chain_note, "status": "WARNING"})
                    status = "WARNING"
                STATE["chains"][t["req"]] = body.get("invoiceHash")
        STATE["received"].append({"path": path, "number": number.group(1) if number else None, "icv": icv.group(1) if icv else None,
                                  "status": status, "errors": [e["code"] for e in errors], "warnings": [w["code"] for w in warnings], "chain": chain_note})
        results = {"infoMessages": [{"type": "INFO", "code": "XSD_ZATCA_VALID", "category": "XSD validation", "message": "Complied with UBL 2.1 standards", "status": "PASS"}],
                   "warningMessages": warnings, "errorMessages": errors, "status": status}

        if path.endswith("/compliance/invoices"):
            standard = 'name="0100000"' in xml
            return self.reply(200, {"validationResults": results, "reportingStatus": None if standard else ("NOT_REPORTED" if errors else "REPORTED"),
                                    "clearanceStatus": ("NOT_CLEARED" if errors else "CLEARED") if standard else None, "qrSellertStatus": None, "qrBuyertStatus": None})
        if t["kind"] != "production":
            return self.reply(401, {"message": "Unauthorized: use the production certificate"})
        if path.endswith("/reporting/single"):
            code = 400 if errors else 202 if warnings else 200
            return self.reply(code, {"validationResults": results, "reportingStatus": "NOT_REPORTED" if errors else "REPORTED"})
        if path.endswith("/clearance/single"):
            code = 400 if errors else 202 if warnings else 200
            return self.reply(code, {"validationResults": results, "clearanceStatus": "NOT_CLEARED" if errors else "CLEARED",
                                     "clearedInvoice": None if errors else base64.b64encode(xml.encode()).decode()})
        self.reply(404, {"message": "not found"})


if __name__ == "__main__":
    print(f"ZATCA emulator on :{PORT} (SDK validation: {'on' if SDK else 'off'})", flush=True)
    http.server.ThreadingHTTPServer(("127.0.0.1", PORT), Handler).serve_forever()
