#!/usr/bin/env python3
"""Builds src/Harness.Server/Accounts/password-blocklist.txt from pinned public lists.

Usage: build-password-blocklist.py DOWNLOAD_DIR OUTPUT
Only entries the password policy could otherwise admit (at least 15 scalars) are kept, lower-cased,
sorted and deduplicated, so the output is deterministic and small.
"""
import hashlib, sys

SOURCES = {
    "Pwdb_top-1000000.txt": "e9a88f67aafe65496682dc374559ee714e978bee50314767494c3e37a18c9fc8",
    "100k-most-used-passwords-NCSC.txt": "c2e5696882c603b76bb67a47ee970897e5a76fc4c3f5547abe3d0ca340c576e0",
}
COMMIT = "145f1f45ba7bc5fd6b3966d3a79bf95654deb20e"

def main(download_dir, output):
    entries = set()
    for name, digest in SOURCES.items():
        data = open(f"{download_dir}/{name}", "rb").read()
        if hashlib.sha256(data).hexdigest() != digest:
            sys.exit(f"{name}: digest mismatch")
        for line in data.decode("utf-8", "ignore").splitlines():
            line = line.rstrip("\r")
            if len(line) >= 15 and not line.startswith("$hex[") and not line.startswith("!s!"):
                entries.add(line.lower())
    with open(output, "w", encoding="utf-8", newline="\n") as out:
        out.write(f"# danielmiessler/SecLists {COMMIT} Passwords/Common-Credentials, at least 15 scalars. scripts/build-password-blocklist.py\n")
        out.writelines(entry + "\n" for entry in sorted(entries))

if __name__ == "__main__":
    main(sys.argv[1], sys.argv[2])
