# VRCCollab

Work on the same **VRChat Avatar** in **Unity 2022.3.22f1** together in real time — like Figma or Google Docs, directly inside the Unity Editor.

- **100% Editor-only** — adds zero scripts or components to your avatar and 0 bytes to VRChat builds.
- **No paid server required** — host straight from Unity with 1 click, share over **Internet Tunnel** (no port forwarding), **LAN**, or **VPN** (Tailscale / Radmin / ZeroTier).
- **VRChat-native** — live sync for Hierarchy, Transforms, PhysBones, BlendShapes, **lilToon & Poiyomi** materials, Animators, Expressions Menus/Parameters, Modular Avatar / VRCFury, plus automatic VPM package/shader installation.

---

## 1. Installation (Windows, Linux, macOS)

Requires **Unity `2022.3.22f1`** (the official VRChat SDK Unity version).

> **Important:** Make sure everyone in the room has the **same VRCCollab version** installed (VRCCollab will automatically warn you if versions differ).

### Option A — VCC / ALCOM (Recommended, easiest updates)

Works with **VRChat Creator Companion (VCC)** on Windows and **ALCOM** on Windows / Linux / macOS:

1. Open **VCC** (or **ALCOM**) → **Settings → Packages → Add Repository**.
2. Paste this VPM repository URL and click **Add**:
   ```text
   https://github.com/Rnbonnie/VRCCollab/releases/latest/download/index.json
   ```
3. Open your avatar project in VCC / ALCOM → click **Manage Project** → click **`+`** next to **VRCCollab**.
4. Launch the project in Unity.

### Option B — Unity Package Manager (Git URL)

Works on **Windows, Linux, and macOS** without VCC/ALCOM (requires [Git](https://git-scm.com/downloads) installed on your PC):

1. Open your VRChat Avatar project in Unity `2022.3.22f1`.
2. Go to **Window → Package Manager**.
3. Click **`+`** (top-left) → **Add package from git URL...**
4. Paste:
   ```text
   https://github.com/Rnbonnie/VRCCollab.git?path=/Packages/com.vrcnoobb.vrccollab
   ```
5. Click **Add** and wait for Unity to compile.

*To update later:* open Package Manager, select **VRCCollab**, and click **Update**.

---

## 2. Quick Start (First Session in 2 Minutes)

Open the plugin window in Unity: **VRCCollab → Collab Window** (or **Window → VRCCollab**).

### If You Are the Host (you have the avatar project)

1. Set your **Display Name** and **User Color**.
2. *(First time only)* Under **Built-in Local Relay Server**, click **Download**.
   - VRCCollab automatically downloads the right relay binary for your OS (Windows / Linux / macOS).
3. Click the green **Start Local Server & Host Room** button.
4. Choose how your friend connects:
   - **Over the Internet (Easiest — works through any router/firewall!):**
     1. Under **Public Internet Tunnel (No Port Forwarding)**, click **Download** *(first time only)*.
     2. Click **Start Public Tunnel** and wait ~2–4 seconds until it shows `● LIVE: ...trycloudflare.com`.
     3. Pick **Internet Tunnel** in the **Invite** dropdown (top of the window) and click **Copy Invite**.
   - **Same Wi-Fi / LAN or VPN (Tailscale, Radmin VPN, ZeroTier):**
     1. Pick your LAN or VPN address in the **Invite** dropdown and click **Copy Invite**.
5. Send the copied invite link (`vrccollabs://...` or `vrccollab://...`) to your friend!

### If You Are the Guest (joining a friend)

> **Tip:** Guests do **not** need the avatar files beforehand! You can join from a fresh VRChat Avatar project — VRCCollab will sync the avatar files, materials, and missing VPM packages automatically.

1. Open Unity `2022.3.22f1` (an empty VRChat Avatar project or the same project).
2. Open **VRCCollab → Collab Window**, set your **Display Name** and **User Color**.
3. Copy the invite link your friend sent you, then click **Paste & Join**.
4. If the Host uses shaders or tools you don't have yet (like `lilToon`, `Poiyomi`, `Modular Avatar`, `VRCFury`, `AAO`), click **Install Missing Packages & Shaders** (or leave auto-install enabled). Unity will install them and reload automatically while keeping you in the room.
5. Wait for the asset sync bar to finish — your Scene View now matches the Host's avatar live!

---

## 3. OS-Specific Notes (Windows / Linux / macOS)

> **Tip:** If you use the built-in **Public Internet Tunnel** (`Start Public Tunnel`), you do **not** need to open firewall ports or configure your router on **any** OS!

### Windows
- **VCC / ALCOM:** Both work out of the box.
- **First-time Firewall prompt (LAN / VPN only):** When you click **Start Local Server**, Windows Defender Firewall may pop up — tick **Private networks** and click **Allow access**.
- **If friends still cannot reach your LAN/VPN IP:** open PowerShell as Administrator and allow port `8765`:
  ```powershell
  New-NetFirewallRule -DisplayName "VRCCollab Relay" -Direction Inbound -Protocol TCP -LocalPort 8765 -Action Allow
  ```
- **SmartScreen / Antivirus:** Downloaded `vrccollab-relay` and `cloudflared` binaries are stored in `%LOCALAPPDATA%\VRCCollab\bin`.

### Linux (Ubuntu, Arch, Fedora, NixOS, etc.)
- **Package Manager:** Use [ALCOM](https://vrc-get.anatawa12.com/alcom/) (recommended) or Unity Package Manager Git URL.
- **Execute permissions:** VRCCollab automatically runs `chmod +x` on downloaded `vrccollab-relay` and `cloudflared` binaries in `~/.local/share/VRCCollab/bin`.
- **Firewall (LAN / VPN only — not needed for Internet Tunnel):**
  - Ubuntu / Debian (`ufw`): `sudo ufw allow 8765/tcp`
  - Fedora / RHEL (`firewalld`): `sudo firewall-cmd --add-port=8765/tcp`
  - NixOS (temporary until reboot): `sudo nixos-firewall-tool open tcp 8765`

### macOS (Apple Silicon M1–M4 & Intel)
- **Package Manager:** Use [ALCOM](https://vrc-get.anatawa12.com/alcom/) or Unity Package Manager Git URL.
- **Architecture:** VRCCollab automatically downloads the matching Apple Silicon (`arm64`) or Intel (`amd64`) binary for both `vrccollab-relay` and `cloudflared`.
- **macOS Gatekeeper (if blocked on first run):** If macOS says the binary `"cannot be opened because the developer cannot be verified"`, clear the quarantine flag once in Terminal:
  ```bash
  xattr -d com.apple.quarantine ~/.local/share/VRCCollab/bin/*
  ```
- **macOS Firewall (LAN / VPN only):** When prompted, click **Allow** for `vrccollab-relay` in **System Settings → Network → Firewall**.

---

## 4. What You Can Do Together

| Feature | How to use it |
|---|---|
| **Live Scene & Avatar Editing** | Move, rotate, scale, add/delete objects, toggle components, edit BlendShapes, PhysBones, Contacts, Modular Avatar, VRCFury — everything syncs live. |
| **Live lilToon & Poiyomi Materials** | Tweak colors, textures, outlines, render queue, lock/unlock shaders, and animated properties live. |
| **VRChat Animators & Menus** | Edits to `.controller`, `.anim`, `.mask`, `VRCExpressionsMenu`, and `VRCExpressionParameters` auto-save (debounced) and sync to teammates. |
| **3D Scene Pings ("Look Here!")** | Press **`Alt + Middle-Click`** anywhere in the Scene View (or click **Ping 3D**) to drop a pulsing 3D beacon visible to everyone. |
| **Mini-Chat with `[Go]` Pins** | Chat inside the VRCCollab window. Toggle **Pin** to attach your selected object/view so teammates can click **`Go`** to teleport their camera there. |
| **1-Click Safe Checkpoints** | Open **Scene Checkpoints** to save/restore compressed snapshots in `Library/VRCCollabCheckpoints/` (never touches `Assets/` or Git). Also auto-saves before your first remote sync! |
| **Soft Locks** | Click **Lock Selected** on any GameObject, Material, or AnimatorController to warn teammates with an Inspector banner and Hierarchy `[LOCK]` pill. |
| **Asset Conflict Protection** | If two people edit the same file at once, VRCCollab saves a backup in `Library/VRCCollabCheckpoints/conflicts/` and lets you pick **Keep Remote** or **Keep Local & Push**. |
| **Permissions & Moderation** | Host can enable **Require Approval**, set **Default Read-Only** (Viewers can watch, ping, and chat without editing), switch roles live, or **Kick** peers. |
| **VPM Package Manager (Install & Update)** | Sync differing package versions with teammates in 1 click (**Sync Versions** / per-package **Update**), or open **VPM Packages: Install & Update** to browse, search, install new VPM packages, add custom VPM repos, and update installed packages inside Unity. |
| **NDMF & Play Mode Safe** | Outgoing sync pauses automatically during Play Mode and VRChat avatar builds, and resumes seamlessly after Unity Domain Reloads. |

---

## 5. Quick Troubleshooting

- **Avatar looks pink or invisible on Guest:**
  1. Check the **VRCCollab** window for a yellow/red **VPM / Shader** or **Version Mismatch** notice.
  2. Click **Install Missing Packages & Shaders** (paid/custom shaders not in public VPM repos must be installed manually on both PCs).
  3. If a teammate is on an older version of VRCCollab, update both sides to the latest release.
- **Guest cannot connect to Host's LAN / VPN link:**
  - Make sure **Allow LAN / VPN connections (0.0.0.0)** is checked in **Built-in Local Relay Server**, and port `8765` is allowed in the Host's firewall — **or** simply click **Start Public Tunnel** to bypass firewalls/routers completely.
- **Security:** VRCCollab **never** transfers executable or script files (`.cs`, `.dll`, `.exe`, `.asmdef`, `.bat`, `.sh`, `.so`, `.dylib` are strictly blocked). Only safe avatar/scene assets (`.fbx`, `.png`, `.mat`, `.anim`, `.controller`, `.prefab`, `.asset`, audio, etc.) are synced.

---

## 6. Self-Hosting & Developers

Want to run your own always-on TLS (`wss://`) relay server on a VPS with Docker + Caddy, or build from source?

- **Self-Hosting & Deployment Guide:** [docs/DEPLOY.md](docs/DEPLOY.md) (Docker + Caddy auto-HTTPS, Cloudflare Tunnel, VPN Mesh, CLI flags)
- **Wire Protocol Specification:** [docs/PROTOCOL.md](docs/PROTOCOL.md)

### Build & Test Locally

```bash
# Run Go relay server tests with race detector
cd server && go vet ./... && go test -race -v ./...

# Cross-compile relay binaries (Windows / Linux / macOS) -> server/bin/
bash scripts/build-relay-binaries.sh

# Build VPM repository (.zip + index.json) -> dist/vpm/
bash scripts/build-vpm-repo.sh

# Verify Unity C# compilation with -warnaserror+
bash scripts/verify-unity-compile.sh
```
