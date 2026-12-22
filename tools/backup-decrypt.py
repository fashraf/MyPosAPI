#!/usr/bin/env python3
"""
Decrypt a Nazad backup copy (.dump.nzbk) with its passphrase, on any computer, without the server.

    pip install cryptography
    python3 backup-decrypt.py <file>.dump.nzbk <file>.dump          (asks for the passphrase)
    pg_restore --no-owner --clean --if-exists -d <database> <file>.dump

Format NZBK v1 (src/PosApi/Features/Backups/BackupCrypto.cs): header [magic "NZBK"][version 1][salt 16]
[nonce prefix 8][chunk size 4, big-endian], then per chunk [plain length 4][cipher][GCM tag 16].
Key = PBKDF2-SHA256(passphrase, salt, 200000, 32). Nonce = prefix + chunk number (4 bytes, big-endian).
AAD = header + chunk number + 1 if it is the last chunk else 0. A wrong passphrase or a changed or cut file stops it.
"""
import getpass, hashlib, os, struct, sys
from cryptography.hazmat.primitives.ciphers.aead import AESGCM

def main():
    if len(sys.argv) != 3:
        sys.exit(__doc__)
    src, dst = sys.argv[1], sys.argv[2]
    passphrase = os.environ.get("NAZAD_BACKUP_PASSPHRASE") or getpass.getpass("Backup passphrase: ")
    size = os.path.getsize(src)
    with open(src, "rb") as f, open(dst + ".part", "wb") as out:
        header = f.read(33)
        if len(header) != 33 or header[:4] != b"NZBK" or header[4] != 1:
            sys.exit("This is not a Nazad encrypted backup (NZBK v1).")
        salt, prefix = header[5:21], header[21:29]
        chunk = struct.unpack(">i", header[29:33])[0]
        gcm = AESGCM(hashlib.pbkdf2_hmac("sha256", passphrase.encode("utf-8"), salt, 200_000, 32))
        n = 0
        while True:
            raw = f.read(4)
            if len(raw) != 4:
                sys.exit("The backup file is cut short.")
            count = struct.unpack(">i", raw)[0]
            if count < 0 or count > chunk:
                sys.exit("The backup file is damaged.")
            body = f.read(count + 16)
            if len(body) != count + 16:
                sys.exit("The backup file is cut short.")
            last = f.tell() == size
            aad = header + struct.pack(">I", n) + (b"\x01" if last else b"\x00")
            try:
                out.write(gcm.decrypt(prefix + struct.pack(">I", n), body, aad))
            except Exception:
                os.remove(dst + ".part")
                sys.exit("Wrong passphrase, or the backup file was changed.")
            if last:
                break
            n += 1
    os.replace(dst + ".part", dst)
    print(f"Decrypted to {dst}. Restore with: pg_restore --no-owner --clean --if-exists -d <database> {dst}")

if __name__ == "__main__":
    main()
