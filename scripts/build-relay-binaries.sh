#!/usr/bin/env bash
set -euo pipefail

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"
OUT_DIR="${1:-$ROOT_DIR/server/bin}"

mkdir -p "$OUT_DIR"
OUT_DIR="$(cd "$OUT_DIR" && pwd)"

build_target() {
  local goos="$1"
  local goarch="$2"
  local ext="$3"
  local out="$OUT_DIR/vrccollab-relay-${goos}-${goarch}${ext}"
  echo "Building $out ..."
  CGO_ENABLED=0 GOOS="$goos" GOARCH="$goarch" go build -trimpath -ldflags="-s -w" -o "$out" ./cmd/vrccollab-relay
}

run_builds() {
  cd "$ROOT_DIR/server"
  build_target linux amd64 ""
  build_target linux arm64 ""
  build_target windows amd64 ".exe"
  build_target darwin arm64 ""
  build_target darwin amd64 ""
  cp "$OUT_DIR/vrccollab-relay-linux-amd64" "$OUT_DIR/vrccollab-relay"
}

if command -v go >/dev/null 2>&1; then
  run_builds
elif command -v nix-shell >/dev/null 2>&1 && [ -f "$ROOT_DIR/shell.nix" ]; then
  nix-shell "$ROOT_DIR/shell.nix" --run "bash '$0' '$OUT_DIR'"
  exit 0
else
  echo "ERROR: Neither 'go' nor 'nix-shell' found in PATH." >&2
  exit 1
fi

ls -lh "$OUT_DIR"/vrccollab-relay*
