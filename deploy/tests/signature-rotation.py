#!/usr/bin/env python3
"""Verify installer key selection with disposable Ed25519 fixtures."""
import os
from pathlib import Path
import re
import shutil
import subprocess
import sys
import tempfile

deploy = Path(sys.argv[1]) if len(sys.argv) > 1 else Path(__file__).resolve().parents[1]
installer = (deploy / "get-walis.sh").read_text()
for variable, filename in [
    ("RELEASE_PUBLIC_KEY", "release-signing.pub"),
    ("RELEASE_LEGACY_PUBLIC_KEY", "release-signing-legacy.pub"),
]:
    embedded = re.search(r"^" + variable + r"='(.*?)'", installer, re.M | re.S)
    assert embedded and embedded.group(1).strip() == (deploy / filename).read_text().strip(), filename
start = installer.index("verify_signature() {")
end = installer.index("\n}\n", start) + 3
function = installer[start:end]
openssl = shutil.which("openssl")
if not openssl:
    raise SystemExit("OpenSSL with Ed25519 support is required")

def run(command, **kwargs):
    return subprocess.run(command, capture_output=True, text=True, timeout=10, **kwargs)

with tempfile.TemporaryDirectory(prefix="walis-signature-test-") as directory:
    work = Path(directory)
    data = work / "checksums"
    data.write_text("Walis signature regression fixture\n")
    keys = {}
    for name in ("current", "legacy"):
        private = work / (name + ".key")
        public = work / (name + ".pub")
        result = run([openssl, "genpkey", "-algorithm", "ED25519", "-out", str(private)])
        if result.returncode:
            raise SystemExit(result.stderr)
        private.chmod(0o600)
        subprocess.run([openssl, "pkey", "-in", str(private), "-pubout", "-out", str(public)], check=True, capture_output=True, timeout=10)
        signature = work / (name + ".sig")
        subprocess.run([openssl, "pkeyutl", "-sign", "-inkey", str(private), "-rawin", "-in", str(data), "-out", str(signature)], check=True, capture_output=True, timeout=10)
        keys[name] = (public, signature)
    broken = work / "broken.sig"
    broken.write_bytes(b"x" * 64)
    short = work / "short.sig"
    short.write_bytes(b"x")
    harness = work / "verify.sh"
    harness.write_text(
        'set -eu\n'
        'WORK="$1"\nVERSION="$2"\n'
        'RELEASE_PUBLIC_KEY="$(cat "$6")"\n'
        'RELEASE_LEGACY_PUBLIC_KEY="$(cat "$7")"\n'
        'die() { echo "$*" >&2; exit 1; }\n'
        + function + '\nverify_signature "$3" "$4" "$5"\n'
    )
    cases = [
        ("current release", "v1.1.2", "current", "SHA256SUMS.txt", True),
        ("future release", "v2.0.0", "current", "SHA256SUMS.txt", True),
        ("legacy key cannot sign new release", "v1.1.2", "legacy", "SHA256SUMS.txt", False),
        ("legacy key cannot sign unknown release", "v9.9.9", "legacy", "SHA256SUMS.txt", False),
        ("current latest metadata", "latest", "current", "latest.json", True),
        ("legacy latest metadata rejected", "latest", "legacy", "latest.json", False),
        ("legacy metadata rejected for named old version", "v1.1.1", "legacy", "latest.json", False),
        ("old release retains old key", "v1.1.1", "current", "SHA256SUMS.txt", False),
        ("modified signature rejected", "v1.1.2", "broken", "SHA256SUMS.txt", False),
        ("short signature rejected", "v1.1.2", "short", "SHA256SUMS.txt", False),
    ]
    cases += [("historical " + version, version, "legacy", "SHA256SUMS.txt", True)
              for version in ("v1.0.2", "v1.0.3", "v1.1.0", "v1.1.1")]
    for label, version, signing_key, artifact, expected in cases:
        signature = broken if signing_key == "broken" else short if signing_key == "short" else keys[signing_key][1]
        result = run(["/bin/sh", str(harness), str(work), version, str(data), str(signature),
                      artifact, str(keys["current"][0]), str(keys["legacy"][0])])
        if (result.returncode == 0) != expected:
            raise SystemExit(label + ": unexpected verification result\n" + result.stdout + result.stderr)
    print(f"Installer signing-key regression: {len(cases)}/{len(cases)} passed; embedded keys match committed public keys.")
