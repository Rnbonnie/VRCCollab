#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
PKG_DIR="$ROOT_DIR/Packages/com.vrcnoobb.vrccollab"
OUT_DIR="${1:-$ROOT_DIR/dist/vpm}"
GITHUB_REPO="${VPM_GITHUB_REPO:-Rnbonnie/VRCCollab}"
LISTING_URL="${VPM_LISTING_URL:-https://github.com/${GITHUB_REPO}/releases/latest/download/index.json}"

mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

python3 - "$PKG_DIR" "$OUT_DIR" "$GITHUB_REPO" "$LISTING_URL" <<'PY'
import hashlib
import json
import os
import sys
import zipfile

pkg_dir, out_dir, github_repo, listing_url = sys.argv[1:5]
pkg_json_path = os.path.join(pkg_dir, "package.json")

with open(pkg_json_path, "r", encoding="utf-8") as f:
    pkg = json.load(f)

name = pkg["name"]
version = pkg["version"]
display_name = pkg.get("displayName", name)
author = pkg.get("author", {})
author_name = author.get("name", "VRCCollab Contributors") if isinstance(author, dict) else str(author)

zip_name = f"{name}-{version}.zip"
zip_path = os.path.join(out_dir, zip_name)

# Collect package files deterministically (excluding OS junk)
entries = []
for root, dirs, files in os.walk(pkg_dir):
    dirs[:] = sorted(d for d in dirs if d not in (".git", "__pycache__"))
    for fname in sorted(files):
        if fname in (".DS_Store", "Thumbs.db"):
            continue
        full_path = os.path.join(root, fname)
        rel_path = os.path.relpath(full_path, pkg_dir).replace(os.sep, "/")
        entries.append((full_path, rel_path))

with zipfile.ZipFile(zip_path, "w", compression=zipfile.ZIP_DEFLATED, compresslevel=9) as zf:
    for full_path, rel_path in entries:
        info = zipfile.ZipInfo(rel_path)
        info.date_time = (2025, 1, 1, 0, 0, 0)
        info.compress_type = zipfile.ZIP_DEFLATED
        with open(full_path, "rb") as src:
            zf.writestr(info, src.read())

sha256 = hashlib.sha256()
with open(zip_path, "rb") as f:
    for chunk in iter(lambda: f.read(65536), b""):
        sha256.update(chunk)
zip_sha256 = sha256.hexdigest()

download_url = f"https://github.com/{github_repo}/releases/download/v{version}/{zip_name}"

version_entry = dict(pkg)
version_entry["url"] = download_url
version_entry["zipSHA256"] = zip_sha256

index_data = {
    "name": display_name,
    "id": f"{name}.vpm",
    "url": listing_url,
    "author": author_name,
    "packages": {
        name: {
            "versions": {
                version: version_entry
            }
        }
    }
}

index_path = os.path.join(out_dir, "index.json")
with open(index_path, "w", encoding="utf-8") as f:
    json.dump(index_data, f, indent=2)
    f.write("\n")

print(f"Built VPM package: {zip_path} ({os.path.getsize(zip_path)} bytes, sha256={zip_sha256})")
print(f"Generated VPM index: {index_path}")
PY
