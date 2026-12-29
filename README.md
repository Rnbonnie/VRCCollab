# VRCCollab

Real-time collaborative Unity Editor plugin for VRChat avatar creation (`Unity 2022.3.22f1`), backed by a lightweight Go WebSocket + HTTP Blob relay server.

## Implemented Features (Stages 1 & 2)

- **Go Relay Server (`server/`)**:
  - Room creation with human-friendly codes (`VRC-XXXX-XX`), Guest joining, Host/Guest roles.
  - Monotonic operation sequencing (`seq`) + ring buffer (`4096` ops default) for instant catch-up.
  - **Domain Reload Grace Period** (default `60s`): survives Unity script recompiles and Play Mode without kicking guests or losing ops.
  - **Content-Addressed HTTP Blob Store** (`HEAD/PUT/GET /rooms/{roomId}/blobs/{sha256}`): room-authenticated, streamed to per-room temp dirs (never buffered in RAM), SHA-256 verified, per-blob/per-room quotas, auto-cleaned when rooms close.
  - Unicast chunked Scene Snapshot routing, VPM/Asset manifest routing, ephemeral Presence broadcast, and `/healthz`.
- **Unity Editor Plugin (`Packages/com.vrcnoobb.vrccollab`)**:
  - **Editor-only assembly (`VRCCollab.Editor.asmdef`)** — 0 bytes compiled into VRChat avatar builds; never adds hidden scripts/components to avatars.
  - **Zero external dependencies** — pure .NET Standard 2.1 `ClientWebSocket`, `HttpClient`, and `UnityEngine.JsonUtility`.
  - **Live Scene & Hierarchy Sync** (`ObjectChangeEvents`): GameObject create/destroy/reparent/meta, Prefab instantiation, Component add/remove.
  - **Smooth Transform Sync**: batched ~25 Hz broadcasting + smooth remote interpolation.
  - **Universal Inspector Property Sync**: `SerializedObject`/`SerializedProperty` diff & patch for VRChat PhysBones, Contacts, AvatarDescriptor, SkinnedMeshRenderer BlendShapes, Modular Avatar, VRCFury, etc.
  - **Dedicated Live Material Sync (lilToon & Poiyomi)**: live shader swaps (lilToon Opaque/Cutout/Transparent/Outline, Poiyomi lock/unlock), dynamic `stringTagMap` (ThryEditor `*Animated` & `OriginalShader` tags), `m_CustomRenderQueue`, keywords, floats/ints/colors/vectors/textures + tiling/offset, with debounced saving.
  - **VPM & Shader Compatibility Check**: exchanges `Packages/vpm-manifest.json` + probed `lilToon`/`Poiyomi` shaders on join and highlights missing packages or version mismatches immediately.
  - **Scoped Asset Sync (SHA-256 + exact `.meta` GUIDs)**: syncs only dependencies of the Active Scene or a selected Avatar Root (`.fbx`, `.mat`, `.png`, `.psd`, `.anim`, `.controller`, `.prefab`, `.asset`, audio, etc.) plus live file-watch for newly added/edited textures and assets. Strictly blocks `.cs`, `.dll`, `.exe`, `.asmdef`, and path traversal.
  - **Real-Time Presence**: Scene View camera frustums, floating name badges, selection wireframes, Hierarchy selection pills, and 1-click "View" camera teleport.
  - **NDMF / Play Mode safe**: automatically pauses outgoing sync during Play Mode and avatar builds.

---

## Quick Start

### 1. Run the Go Relay Server (via Nix)

For local + LAN (e.g. connecting from a laptop on the same network):
```bash
cd /home/rnoobb/VRCnoobb/VRCCollab
nix-shell --run "cd server && go build -o bin/vrccollab-relay ./cmd/vrccollab-relay"
./server/bin/vrccollab-relay -addr 0.0.0.0:8765
```
Check health: `curl http://127.0.0.1:8765/healthz`

### 2. Install the Plugin into Unity `2022.3.22f1`

#### Option A — Directly from Git (recommended for another PC / laptop!)
1. Open **Window → Package Manager → `+` → Add package from git URL...**
2. Paste:
   ```
   https://github.com/Rnbonnie/VRCCollab.git?path=/Packages/com.vrcnoobb.vrccollab
   ```

Or add directly to `Packages/manifest.json` under `"dependencies"`:
```json
"com.vrcnoobb.vrccollab": "https://github.com/Rnbonnie/VRCCollab.git?path=/Packages/com.vrcnoobb.vrccollab"
```
To update later on the laptop: click **Update** on `VRCCollab` in Package Manager (or remove its lock entry in `Packages/packages-lock.json`).

#### Option B — Local disk (for development on the same machine)
1. **Window → Package Manager → `+` → Add package from disk...**
2. Select `/home/rnoobb/VRCnoobb/VRCCollab/Packages/com.vrcnoobb.vrccollab/package.json`

### 3. Collaborate Across Devices

1. On the host machine, run `./server/bin/vrccollab-relay -addr 0.0.0.0:8765` (make sure TCP port `8765` is open in the firewall).
2. In Host Unity: **VRCCollab → Collab Window** → Relay URL `ws://127.0.0.1:8765/ws` → **Host New Room**.
3. On the laptop Unity: **VRCCollab → Collab Window** → Relay URL `ws://<HOST_LAN_IP>:8765/ws` → paste Room Code → **Join Room**.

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
