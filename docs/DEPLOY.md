# Self-Hosting & Internet Access Guide

VRCCollab works out of the box with its **Built-in Local Relay** (zero server setup required).
When you want friends outside your LAN to join, you have three options — from easiest (1 click) to dedicated 24/7 VPS hosting.

---

## Option 1: Built-in Public Internet Tunnel (Easiest — No VPS, No Port Forwarding)

Best for casual sessions with friends over the internet.

1. In Unity, open **VRCCollab → Collab Window**.
2. Click **Start Local Server & Host Room**.
3. Open the **Built-in Local Relay Server** foldout and find **Public Internet Tunnel (cloudflared)**.
4. If `cloudflared` is not installed yet, click **Download cloudflared** (downloads the official Cloudflare binary into your user cache folder).
5. Click **Start Public Tunnel**.
6. Wait ~3 seconds until the green `https://<random>.trycloudflare.com` badge appears.
7. In the **Invite** dropdown at the top of the window, select **Public Tunnel (Internet)** and click **Copy Invite**.
8. Send the `vrccollabs://<random>.trycloudflare.com/VRC-XXXX-XX` link to your friends. They click **Paste & Join** — done!

> Everything travels over encrypted HTTPS/WSS through Cloudflare's edge. The temporary URL disappears automatically when you stop the tunnel or close Unity.

---

## Option 2: VPN Mesh (Tailscale / Radmin VPN / ZeroTier)

Best if you already play games or share files with friends over a private VPN.

1. Make sure both Host and Guests are in the same Tailscale / Radmin / ZeroTier network.
2. Host clicks **Start Local Server & Host Room** (keep **Allow LAN / VPN connections (0.0.0.0)** checked).
3. In the **Invite** dropdown, pick **Tailscale VPN** / **Radmin VPN** / **ZeroTier VPN** and click **Copy Invite**.
4. Guests click **Paste & Join**.

> **Firewall note:** Allow TCP port `8765` inbound on the Host machine if your OS firewall blocks LAN/VPN connections.

---

## Option 3: Dedicated 24/7 VPS with Automatic HTTPS/WSS (Docker + Caddy)

Best for avatar creation teams or communities who want a permanent `wss://collab.yourdomain.com/ws` server.

### Prerequisites
- Any small Linux VPS (1 vCPU / 512 MB RAM is plenty) with Docker & Docker Compose installed.
- A domain or subdomain (e.g., `collab.example.com`) with an `A` record pointing to your VPS IP.
- Ports `80` and `443` open on your VPS firewall.

### Deploy in 3 Commands

```bash
git clone https://github.com/Rnbonnie/VRCCollab.git
cd VRCCollab/deploy
VRCCOLLAB_DOMAIN=collab.example.com docker compose up -d --build
```

Verify the server is live and TLS is active:

```bash
curl https://collab.example.com/healthz
# {"status":"ok","version":"0.3.0","rooms":0,"peers":0}
```

### Connect from Unity
1. In **VRCCollab → Collab Window**, set **Relay URL** to:
   ```text
   wss://collab.example.com/ws
   ```
2. Click **Host Room on External Relay URL**.
3. Click **Copy Invite** — it generates `vrccollabs://collab.example.com/VRC-XXXX-XX`.

### Server Flags Reference

You can customize `deploy/docker-compose.yml` command flags:

| Flag | Default | Description |
| :--- | :--- | :--- |
| `-addr` | `:8765` | HTTP/WebSocket listen address |
| `-grace` | `60s` | Disconnect grace period (keeps session alive across Unity Domain Reloads) |
| `-history` | `2048` | Sequenced mutations buffered per room for reconnect replay |
| `-max-peers` | `16` | Max peers per room (including Host) |
| `-max-rooms` | `256` | Max concurrent rooms |
| `-blob-dir` | system temp | Directory for temporary room asset blobs (auto-cleaned when room closes) |
| `-max-blob-mb` | `128` | Max size of a single asset file upload (MiB) |
| `-max-room-mb` | `2048` | Max total blob storage per active room (MiB) |
