# VRCCollab

Real-time collaborative Unity Editor plugin for VRChat avatar creation (`Unity 2022.3.22f1`), backed by a lightweight Go WebSocket + HTTP Blob relay server.

## Implemented Features (Stages 1, 2 & 3)

- **Go Relay Server (`server/`)**:
  - Room creation with human-friendly codes (`VRC-XXXX-XX`), Guest joining, and Host/Editor/Viewer roles.
  - Monotonic operation sequencing (`seq`) + ring buffer (`4096` ops default) for instant catch-up.
  - **Domain Reload Grace Period** (default `60s`): survives Unity script recompiles and Play Mode without kicking guests or losing ops.
  - **Content-Addressed HTTP Blob Store** (`HEAD/PUT/GET /rooms/{roomId}/blobs/{sha256}`): room-authenticated, streamed to per-room temp dirs (never buffered in RAM), SHA-256 verified, per-blob/per-room quotas, auto-cleaned when rooms close.
  - **Server-Side Access Control & Moderation**: Host Join Approval queue (`requireApproval`), configurable default role (`editor` or `viewer`), live permission promotion/demotion, instant **Kick**, and hard server-side rejection of mutations (`read_only`) and blob uploads (`403 Forbidden`) from Read-Only Viewers.
  - Unicast chunked Scene Snapshot routing, VPM/Asset manifest routing, ephemeral Presence & Soft-Lock broadcast, and `/healthz`.
- **Unity Editor Plugin (`Packages/com.vrcnoobb.vrccollab`)**:
  - **Editor-only assembly (`VRCCollab.Editor.asmdef`)** — 0 bytes compiled into VRChat avatar builds; never adds hidden scripts/components to avatars.
  - **Zero external dependencies** — pure .NET Standard 2.1 `ClientWebSocket`, `HttpClient`, and `UnityEngine.JsonUtility`.
  - **Live Scene & Hierarchy Sync** (`ObjectChangeEvents`): GameObject create/destroy/reparent/meta, Prefab instantiation, Component add/remove.
  - **Smooth Transform Sync**: batched ~25 Hz broadcasting + smooth remote interpolation.
  - **Universal Inspector Property Sync**: `SerializedObject`/`SerializedProperty` diff & patch for VRChat PhysBones, Contacts, AvatarDescriptor, SkinnedMeshRenderer BlendShapes, Modular Avatar, VRCFury, etc.
  - **Dedicated Live Material Sync (lilToon & Poiyomi)**: live shader swaps (lilToon Opaque/Cutout/Transparent/Outline, Poiyomi lock/unlock), dynamic `stringTagMap` (ThryEditor `*Animated` & `OriginalShader` tags), `m_CustomRenderQueue`, keywords, floats/ints/colors/vectors/textures + tiling/offset, with debounced saving.
  - **Built-in Local Relay Server Launcher**: start/stop `vrccollab-relay` directly from the Unity UI (1-click **Start Local Server & Host Room**), auto-detect LAN / Tailscale / Radmin / ZeroTier IPs, survive Domain Reloads, and auto-download prebuilt binaries from GitHub Releases.
  - **1-Click Invite Links**: copy a single `vrccollab://<ip>:<port>/<room-code>` invite link on the Host and click **Paste & Join** on the Guest.
  - **Permissions, Read-Only Viewers & Host Moderation**:
    - Host can toggle **Require Host Approval** and **Default Read-Only** before or during a session.
    - Pending guests wait in a lobby until the Host clicks **Allow Editor**, **Allow Viewer**, or **Deny**.
    - Host can switch any collaborator between **Editor** and **Read-Only** live or **Kick** them immediately.
    - Read-Only Viewers receive live Scene/Material/Asset updates and Presence while local edits are suppressed and blocked server-side.
  - **Soft Locks (Scene Objects & Assets)**:
    - Automatic soft-lock hints on active selection + manual **Lock / Unlock Selected** for GameObjects and `Assets/` files (Materials, AnimatorControllers, AnimationClips, VRC ExpressionsMenu/Parameters, etc.).
    - Inspector warning banner (`<Peer> is editing/locked this`) with 1-click **View Peer**, `[LOCK]` badges in Hierarchy, and wireframe highlights in Scene View.
  - **VPM & Shader Auto-Install + Compatibility Check**: exchanges `Packages/vpm-manifest.json`, detected `lilToon`/`Poiyomi` shaders, and safe HTTPS VPM repo URLs on join; automatically downloads (SHA-256 verified), extracts into `Packages/`, updates `Packages/vpm-manifest.json`, triggers `Client.Resolve()`, and resyncs the scene after Domain Reload so missing scripts and pink shaders resolve automatically.
  - **Scoped Asset Sync (SHA-256 + exact `.meta` GUIDs)**: syncs only dependencies of the Active Scene or a selected Avatar Root (`.fbx`, `.mat`, `.png`, `.psd`, `.anim`, `.controller`, `.prefab`, `.asset`, audio, etc.) plus live file-watch for newly added/edited textures and assets. Strictly blocks `.cs`, `.dll`, `.exe`, `.asmdef`, and path traversal.
  - **Real-Time Presence**: Scene View camera frustums, floating name badges, selection wireframes, Hierarchy selection pills, and 1-click "View" camera teleport.
  - **NDMF / Play Mode safe**: automatically pauses outgoing sync during Play Mode and avatar builds.

---

## Quick Start

### 1. Install the Plugin into Unity `2022.3.22f1`

#### Option A — Directly from Git (recommended)
1. Open **Window → Package Manager → `+` → Add package from git URL...**
2. Paste:
   ```
   https://github.com/Rnbonnie/VRCCollab.git?path=/Packages/com.vrcnoobb.vrccollab
   ```

Or add directly to `Packages/manifest.json` under `"dependencies"`:
```json
"com.vrcnoobb.vrccollab": "https://github.com/Rnbonnie/VRCCollab.git?path=/Packages/com.vrcnoobb.vrccollab"
```
To update later: click **Update** on `VRCCollab` in Package Manager (or remove its lock entry in `Packages/packages-lock.json`).

#### Option B — VCC / ALCOM (VPM Repository, once a GitHub Release tag `v*` is published)
Add the VPM listing URL in **VRChat Creator Companion (VCC)** or **ALCOM**:
```
https://github.com/Rnbonnie/VRCCollab/releases/latest/download/index.json
```

#### Option C — Local disk (for local development)
1. **Window → Package Manager → `+` → Add package from disk...**
2. Select `./Packages/com.vrcnoobb.vrccollab/package.json` inside your cloned `VRCCollab` directory.

### 2. Host a Session Directly from Unity (Built-in Local Relay)

1. Open **VRCCollab → Collab Window** on the Host Unity Editor.
2. If you cloned the repo locally, build the relay binary once (or use **Built-in Local Relay Server → Download** once GitHub Releases are published, or click **Browse...** to select an existing binary):
   ```bash
   git clone https://github.com/Rnbonnie/VRCCollab.git
   cd VRCCollab
   nix-shell --run "cd server && go build -o bin/vrccollab-relay ./cmd/vrccollab-relay"
   ```
3. Optionally enable **Require Host Approval** or **Default Read-Only** in the Host section.
4. Click **Start Local Server & Host Room** (leave **Accept LAN / VPN connections (0.0.0.0)** checked if friends are joining over LAN, Tailscale, Radmin VPN, or ZeroTier, and allow TCP port `8765` in your firewall).
5. Pick your LAN or VPN endpoint under **Invite Link** and click **Copy Invite** (copies `vrccollab://<ip>:8765/VRC-XXXX-XX`).
6. On the Guest's Unity Editor: open **VRCCollab → Collab Window**, click **Paste & Join** (or paste the invite link into **Invite / Room Code** and click **Join Room**).

> **Dedicated / headless server:** You can also run the Go relay standalone on any Linux/macOS/Windows machine or VPS:
> ```bash
> ./server/bin/vrccollab-relay -addr 0.0.0.0:8765
> curl http://127.0.0.1:8765/healthz
> ```
> Then enter `ws://<server-ip>:8765/ws` (or `wss://...` behind a TLS reverse proxy) in **Relay URL**.

---

## Development, Releases & Verification

- **Go Relay tests (`-race`)**:
  ```bash
  nix-shell --run "cd server && go vet ./... && go test -race -v ./..."
  ```
- **Cross-compile relay binaries for Linux, Windows & macOS** (outputs to `server/bin/`):
  ```bash
  bash scripts/build-relay-binaries.sh
  ```
- **Build VPM package `.zip` + `index.json`** (outputs to `dist/vpm/`):
  ```bash
  bash scripts/build-vpm-repo.sh
  ```
- **Publish automated GitHub Release** (builds all 5 relay binaries + VPM `.zip` + `index.json` via `.github/workflows/release.yml`):
  ```bash
  git tag v0.2.0
  git push origin v0.2.0
  ```
- **Fast Unity C# compile verification (uses Unity 2022.3.22f1 Roslyn + Managed DLLs)**:
  ```bash
  bash scripts/verify-unity-compile.sh
  ```
- **Wire protocol spec**: [docs/PROTOCOL.md](docs/PROTOCOL.md)
