# VRCCollab

Real-time collaborative Unity Editor plugin for VRChat avatar creation (`Unity 2022.3.22f1`), backed by a lightweight Go WebSocket relay server.

## Stage 1 Features (Implemented)

- **Go Relay Server (`server/`)**:
  - Room creation with human-friendly codes (`VRC-XXXX-XX`), Guest joining, Host/Guest roles.
  - Monotonic operation sequencing (`seq`) + ring buffer (`4096` ops default) for instant catch-up.
  - **Domain Reload Grace Period** (default `60s`): survives Unity script recompiles and Play Mode without kicking guests or losing ops.
  - Unicast chunked Scene Snapshot routing + ephemeral Presence broadcast + `/healthz` endpoint.
- **Unity Editor Plugin (`Packages/com.vrcnoobb.vrccollab`)**:
  - **Editor-only assembly (`VRCCollab.Editor.asmdef`)** — 0 bytes compiled into VRChat avatar builds; never adds hidden scripts/components to avatars.
  - **Zero external dependencies** — pure .NET Standard 2.1 `ClientWebSocket` + `UnityEngine.JsonUtility`.
  - **Live Scene & Hierarchy Sync** (`ObjectChangeEvents`): GameObject create/destroy/reparent/meta, Prefab instantiation, Component add/remove.
  - **Smooth Transform Sync**: batched ~25 Hz broadcasting + smooth remote interpolation.
  - **Universal Inspector Property Sync**: `SerializedObject`/`SerializedProperty` diff & patch for VRChat PhysBones, Contacts, AvatarDescriptor, SkinnedMeshRenderer BlendShapes, Modular Avatar, VRCFury, etc.
  - **Dedicated Live Material Sync (lilToon & Poiyomi)**: live shader swaps (e.g. lilToon Opaque/Cutout/Transparent/Outline, Poiyomi lock/unlock), `stringTagMap` (ThryEditor `*Animated` & `OriginalShader` tags), `m_CustomRenderQueue`, keywords, floats/ints/colors/vectors/textures + tiling/offset, with debounced asset saving.
  - **Real-Time Presence**: Scene View camera frustums, floating name badges, selection wireframes, Hierarchy selection pills, and 1-click "View" camera teleport.
  - **NDMF / Play Mode safe**: automatically pauses outgoing sync during Play Mode and avatar builds.

---

## Quick Start

### 1. Run the Go Relay Server (via Nix)

```bash
cd /home/rnoobb/VRCnoobb/VRCCollab
nix-shell --run "cd server && go run ./cmd/vrccollab-relay -addr :8765"
```

Or run the compiled binary:

```bash
nix-shell --run "cd server && go build -o bin/vrccollab-relay ./cmd/vrccollab-relay"
./server/bin/vrccollab-relay -addr :8765
```

Check health: `curl http://127.0.0.1:8765/healthz`

### 2. Install the Plugin into a VRChat Unity Project (`2022.3.22f1`)

Option A — **Package Manager (Add package from disk)**:
1. Open your VRChat avatar project (e.g., `Alumy`, `Carol`, `aria_zzz`) in Unity `2022.3.22f1`.
2. Open **Window → Package Manager → `+` → Add package from disk...**
3. Select: `/home/rnoobb/VRCnoobb/VRCCollab/Packages/com.vrcnoobb.vrccollab/package.json`

Option B — **`Packages/manifest.json`**:
Add to `"dependencies"`:
```json
"com.vrcnoobb.vrccollab": "file:/home/rnoobb/VRCnoobb/VRCCollab/Packages/com.vrcnoobb.vrccollab"
```

### 3. Collaborate

1. Open **VRCCollab → Collab Window** (or **Window → VRCCollab**).
2. Host clicks **Host New Room** and copies the generated `VRC-XXXX-XX` code.
3. Guest enters the code and clicks **Join Room**.

---

## Development & Verification

- **Go Relay tests (`-race`)**:
  ```bash
  nix-shell --run "cd server && go test -race -v ./..."
  ```
- **Fast Unity C# compile verification (uses Unity 2022.3.22f1 Roslyn + Managed DLLs)**:
  ```bash
  bash scripts/verify-unity-compile.sh
  ```
- **Wire protocol spec**: [docs/PROTOCOL.md](docs/PROTOCOL.md)
