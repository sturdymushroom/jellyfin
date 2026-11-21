#!/usr/bin/env python3
"""Post-deploy verifier for the PXcache nightly build (13.0.0 @ 797999f + mods).

Checks, in order:
1. All deployed assemblies exist; zero *.pdb files shipped.
2. PXcache mod literals present in the deployed DLLs (utf-16-le byte search —
   `strings` is blind on .NET assemblies).
3. Jellyfin.MediaEncoding.Hls.dll carries the 12.0.0.0 client-compat stamp.
4. jellyfin-web/ and ServerSetupApp/ restored (tarball-only assets).

Exit 0 = good. Any failure prints a FAILED line and exits 1.
"""
import os
import sys

DEPLOY = os.environ.get("DEPLOY_DIR", "/Users/jake/src/jellyfin-nightly/jellyfin")

failures = []


def fail(msg):
    failures.append(msg)
    print(f"  FAILED: {msg}")


def ok(msg, required=True):
    if required:
        print(f"  ok: {msg}")


# 1. pdbs
pdbs = []
for root, _dirs, files in os.walk(DEPLOY):
    for f in files:
        if f.lower().endswith(".pdb"):
            pdbs.append(os.path.join(root, f))
ok(f"pdb count = {len(pdbs)} (expect 0)") if not pdbs else fail(f"{len(pdbs)} pdb files shipped")

# 2. PXcache literals
def contains_utf16(path, needle):
    with open(path, "rb") as fh:
        blob = fh.read()
    return needle.encode("utf-16-le") in blob or needle.encode("ascii") in blob

checks = [
    (os.path.join(DEPLOY, "MediaBrowser.MediaEncoding.dll"),
     "PXcache: marked completed HLS VOD", "TranscodeManager VOD-preserve mod"),
    (os.path.join(DEPLOY, "MediaBrowser.MediaEncoding.dll"),
     "PXcache: evicted oldest preserved VOD", "TranscodeManager LRU-cap mod"),
    (os.path.join(DEPLOY, "Jellyfin.Api.dll"),
     "pxshort-", "StreamingHelpers content-key mod"),
    (os.path.join(DEPLOY, "Jellyfin.Api.dll"),
     "PXcache", "DynamicHlsController rewrite-guard mod"),
]
for path, needle, what in checks:
    if not os.path.exists(path):
        fail(f"{what}: {os.path.basename(path)} missing")
    elif contains_utf16(path, needle):
        ok(f"{what}: literal present")
    else:
        fail(f"{what}: literal '{needle}' NOT found in {os.path.basename(path)}")

# 3. Hls 12.0.0.0 stamp
hls = os.path.join(DEPLOY, "Jellyfin.MediaEncoding.Hls.dll")
if os.path.exists(hls):
    with open(hls, "rb") as fh:
        blob = fh.read()
    if "12.0.0.0".encode("utf-16-le") in blob or b"12.0.0.0" in blob:
        ok("Hls assembly 12.0.0.0 stamp")
    else:
        fail("Hls assembly missing 12.0.0.0 stamp")
else:
    fail("Jellyfin.MediaEncoding.Hls.dll missing")

# 4. restored assets
for asset in ("jellyfin-web", "ServerSetupApp"):
    p = os.path.join(DEPLOY, asset)
    if os.path.isdir(p) and os.listdir(p):
        ok(f"{asset}/ restored")
    else:
        fail(f"{asset}/ not restored after rsync")

# web entry: stock 13.0 web is expected (no production PIX marker injected here)

if failures:
    print(f"\nVERIFY: {len(failures)} failure(s)")
    sys.exit(1)
print("\nVERIFY: all green")
