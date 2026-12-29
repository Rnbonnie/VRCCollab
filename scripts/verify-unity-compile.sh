#!/usr/bin/env bash
set -euo pipefail

UNITY_EDITOR_DIR="${UNITY_EDITOR_DIR:-$HOME/Unity/Hub/Editor/2022.3.22f1/Editor}"
UNITY_DATA="$UNITY_EDITOR_DIR/Data"

if [ ! -d "$UNITY_DATA" ]; then
  echo "ERROR: Unity 2022.3.22f1 Data directory not found at: $UNITY_DATA" >&2
  echo "Set UNITY_EDITOR_DIR to your Unity Editor folder." >&2
  exit 1
fi

NS_REF="$UNITY_DATA/NetStandard/ref/2.1.0/netstandard.dll"
REFS=("-r:$NS_REF")
for dll in "$UNITY_DATA/Managed/UnityEngine/"*.dll; do
  REFS+=("-r:$dll")
done
for dll in "$UNITY_DATA/NetStandard/compat/2.1.0/shims/netstandard/"*.dll "$UNITY_DATA/NetStandard/compat/2.1.0/shims/netfx/"*.dll; do
  [ -f "$dll" ] && REFS+=("-r:$dll")
done

OUT_DIR="/tmp/vrccollab-cs-check"
mkdir -p "$OUT_DIR"

SCRIPT_DIR="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
ROOT_DIR="$(cd "$SCRIPT_DIR/.." && pwd)"

mapfile -t CS_FILES < <(find "$ROOT_DIR/Packages/com.vrcnoobb.vrccollab/Editor" -name "*.cs" | sort)

DOTNET_SYSTEM_GLOBALIZATION_INVARIANT=1 "$UNITY_DATA/NetCoreRuntime/dotnet" \
  "$UNITY_DATA/DotNetSdkRoslyn/csc.dll" \
  -target:library \
  -langversion:9.0 \
  -nostdlib+ \
  -noconfig \
  -warnaserror+ \
  -define:UNITY_EDITOR,UNITY_2022_3,UNITY_2022_3_OR_NEWER \
  -out:"$OUT_DIR/VRCCollab.Editor.dll" \
  "${REFS[@]}" \
  "${CS_FILES[@]}"

echo "OK: Compiled ${#CS_FILES[@]} C# files -> $OUT_DIR/VRCCollab.Editor.dll"
