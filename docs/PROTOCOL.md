# VRCCollab Wire Protocol v1

Transport: WebSocket (`/ws`), UTF-8 JSON text frames.
Health check endpoint: `GET /healthz` -> `200 OK` JSON `{"status":"ok","version":"0.3.0","rooms":0,"peers":0}`.

Design constraint: Every message MUST deserialize natively with both Go `encoding/json` and Unity `UnityEngine.JsonUtility` (no arbitrary dictionaries or polymorphic JSON objects). Therefore, the outer `Envelope` carries `payload` as a JSON-encoded string, and all maps are represented as typed arrays of key/value entries.

---

## 1. Envelope

```json
{
  "v": 1,
  "type": "transform_update",
  "roomId": "VRC-7K9P-2X",
  "senderId": "p_abc123",
  "targetId": "",
  "seq": 42,
  "timestamp": 1735450000123,
  "payload": "{...}"
}
```

| Field | Type | Description |
|---|---|---|
| `v` | `int` | Protocol version (`1`). |
| `type` | `string` | Message type identifier (see sections 2–5). |
| `roomId` | `string` | Room code (e.g. `VRC-7K9P-2X`). Empty only for `create_room` / `ping` / `error`. |
| `senderId` | `string` | Server-assigned peer ID (`p_...`). Overwritten/validated by server on receive. |
| `targetId` | `string` | Optional recipient peer ID for unicast relay (e.g. `snapshot_request`, `snapshot_chunk`). |
| `seq` | `int64` | Monotonic per-room sequence number assigned by relay for mutation ops (`>= 1`). `0` for control/presence/snapshot messages. |
| `timestamp` | `int64` | Unix milliseconds (UTC). |
| `payload` | `string` | JSON-encoded string for the message-specific payload DTO. |

---

## 2. Routing & Sequencing Rules (Relay Server)

1. **Control Messages** (`seq = 0`, handled by relay, never buffered):
   - Client -> Server: `create_room`, `join_room`, `resume_session`, `leave_room`, `ping`
   - Server -> Client: `room_created`, `room_joined`, `session_resumed`, `peer_joined`, `peer_left`, `host_status`, `op_ack`, `pong`, `error`
2. **Ephemeral Presence Messages** (`seq = 0`, NOT buffered):
   - `presence_update`, `soft_lock`
   - Broadcast immediately to all OTHER connected peers in the room.
3. **Unicast Snapshot Messages** (`seq = 0`, NOT buffered):
   - `snapshot_request`: Guest -> Host (if `targetId` is empty, relay routes to current Host).
   - `snapshot_chunk`: Host -> Guest (`targetId` required; relay forwards only to `targetId`).
4. **Mutation Operations** (assigned monotonic `seq = room.NextSeq()`, stored in room's ring buffer, default capacity `4096`):
   - `go_create`
   - `go_destroy`
   - `go_reparent`
   - `go_meta`
   - `transform_update`
   - `component_add`
   - `component_remove`
   - `property_patch`
   - `material_patch`
   - On receiving any mutation op from an authenticated room peer:
     1. Relay assigns `env.seq = room.NextSeq()`, `env.senderId = peer.ID`, `env.roomId = room.ID`, `env.timestamp = nowMs()`.
     2. Relay appends `env` to the room's ring buffer.
     3. Relay broadcasts `env` to all OTHER connected peers in the room.
     4. Relay sends `op_ack` (`payload`: `{"seq": <env.seq>}`) back to the sender so the sender tracks `lastSeq` across Unity Domain Reloads.
5. **Domain Reload Grace Period**:
   - When any peer disconnects unexpectedly (without `leave_room`), the relay marks the peer `disconnected` and preserves their slot + `resumeToken` + `role` (including `host`!) for **60 seconds** (configurable).
   - If the Host disconnects temporarily, the relay broadcasts `host_status` (`{"online": false, "graceSeconds": 60}`) to guests rather than immediately closing the room.
   - If the peer reconnects with `resume_session` within the grace window using matching `(roomId, peerId, resumeToken)`, they reclaim their exact `peerId` and `role`, receive `session_resumed`, and immediately receive all buffered mutation ops with `seq > lastSeq` (or `needSnapshot: true` if `lastSeq` fell out of the ring buffer).
   - If the Host fails to reconnect before the grace timeout expires, the room is closed and remaining guests receive `error` (`code: "host_timeout"`) before disconnect.

---

## 3. Control Payloads

### `PeerInfo`
```json
{
  "peerId": "p_abc123",
  "displayName": "Alice",
  "color": "#4EA1FF",
  "role": "host",
  "online": true,
  "unityVersion": "2022.3.22f1",
  "projectName": "MyAvatar"
}
```

### `create_room` (C -> S)
```json
{
  "displayName": "Alice",
  "color": "#4EA1FF",
  "unityVersion": "2022.3.22f1",
  "projectName": "MyAvatar"
}
```

### `room_created` (S -> C)
```json
{
  "roomId": "VRC-7K9P-2X",
  "peerId": "p_abc123",
  "resumeToken": "rt_secret",
  "role": "host",
  "currentSeq": 0,
  "peers": []
}
```

### `join_room` (C -> S)
```json
{
  "roomId": "VRC-7K9P-2X",
  "displayName": "Bob",
  "color": "#FF6B6B",
  "unityVersion": "2022.3.22f1",
  "projectName": "MyAvatar"
}
```

### `room_joined` (S -> C)
```json
{
  "roomId": "VRC-7K9P-2X",
  "peerId": "p_def456",
  "resumeToken": "rt_secret2",
  "role": "guest",
  "hostPeerId": "p_abc123",
  "currentSeq": 42,
  "peers": [ ]
}
```

### `resume_session` (C -> S)
```json
{
  "roomId": "VRC-7K9P-2X",
  "peerId": "p_abc123",
  "resumeToken": "rt_secret",
  "lastSeq": 40
}
```

### `session_resumed` (S -> C)
```json
{
  "roomId": "VRC-7K9P-2X",
  "peerId": "p_abc123",
  "role": "host",
  "hostPeerId": "p_abc123",
  "currentSeq": 45,
  "needSnapshot": false,
  "replayedCount": 5,
  "peers": [ ]
}
```

### `leave_room` (C -> S)
```json
{}
```

### `peer_joined` (S -> C)
```json
{ "peer": { } }
```

### `peer_left` (S -> C)
```json
{ "peerId": "p_def456", "reason": "left|timeout|disconnected" }
```

### `host_status` (S -> C)
```json
{ "online": false, "graceSeconds": 60 }
```

### `op_ack` (S -> C)
```json
{ "seq": 42 }
```

### `ping` / `pong`
```json
{ "clientTime": 1735450000123 }
```

### `error` (S -> C)
```json
{ "code": "room_not_found|invalid_resume|bad_message|room_full|host_timeout|unauthorized", "message": "..." }
```

---

## 4. Presence & Snapshot Payloads

### `presence_update` (C -> S -> others)
```json
{
  "peerId": "p_abc123",
  "displayName": "Alice",
  "color": "#4EA1FF",
  "hasCamera": true,
  "camPos": [0, 1.5, -2.0],
  "camRot": [0, 0, 0, 1],
  "pivot": [0, 1.2, 0],
  "selectedNetIds": ["n_1", "n_2"],
  "selectedAssetGuids": ["a1b2c3..."],
  "activeTool": "Move"
}
```

### `soft_lock` (C -> S -> others)
```json
{
  "peerId": "p_abc123",
  "displayName": "Alice",
  "color": "#4EA1FF",
  "targetKey": "mat:guid_or_netId",
  "locked": true
}
```

### `snapshot_request` (Guest -> Host)
```json
{
  "requesterPeerId": "p_def456",
  "sceneName": "MainScene"
}
```

### `snapshot_chunk` (Host -> Guest via `targetId`)
```json
{
  "snapshotId": "snap_1",
  "baseSeq": 42,
  "chunkIndex": 0,
  "totalChunks": 3,
  "data": "<substring_of_SceneSnapshotPayload_json>"
}
```
Note: Relay does not interpret `data`; maximum WebSocket frame size should be at least 4 MB (chunks are ~128–256 KB).

---

## 5. Mutation Payloads (Unity Scene, Components, Materials)

### Common `ObjectRefDto`
```json
{
  "kind": "none|scene_go|scene_comp|asset",
  "netId": "",
  "assetGuid": "",
  "localFileId": 0
}
```

### Common `PropertyValueDto`
```json
{
  "path": "m_Pull",
  "valueType": "Float|Int|Bool|String|Color|Vector2|Vector3|Vector4|Quaternion|Rect|Bounds|Enum|ObjectRef|ArraySize",
  "floatVal": 0.2,
  "intVal": 0,
  "boolVal": false,
  "strVal": "",
  "vecVal": [0, 0, 0, 0],
  "vecVal2": [0, 0, 0, 0],
  "refVal": { "kind": "none", "netId": "", "assetGuid": "", "localFileId": 0 }
}
```

### `go_create`
```json
{
  "netId": "go_...",
  "parentNetId": "",
  "name": "Hair_Root",
  "activeSelf": true,
  "tag": "Untagged",
  "layer": 0,
  "siblingIndex": 0,
  "localPos": [0, 0, 0],
  "localRot": [0, 0, 0, 1],
  "localScale": [1, 1, 1],
  "prefabAssetGuid": "",
  "components": []
}
```

### `go_destroy`
```json
{ "netId": "go_..." }
```

### `go_reparent`
```json
{
  "netId": "go_...",
  "newParentNetId": "go_parent",
  "siblingIndex": 2,
  "localPos": [0, 0, 0],
  "localRot": [0, 0, 0, 1],
  "localScale": [1, 1, 1]
}
```

### `go_meta`
```json
{
  "netId": "go_...",
  "name": "Hair_Root",
  "activeSelf": true,
  "tag": "Untagged",
  "layer": 0,
  "siblingIndex": 2
}
```

### `transform_update`
```json
{
  "items": [
    {
      "netId": "go_...",
      "localPos": [0, 1, 0],
      "localRot": [0, 0, 0, 1],
      "localScale": [1, 1, 1]
    }
  ]
}
```

### `component_add`
```json
{
  "goNetId": "go_...",
  "compNetId": "cmp_...",
  "typeName": "VRC.SDK3.Dynamics.PhysBone.Components.VRCPhysBone, VRC.SDK3.Dynamics.PhysBone",
  "properties": []
}
```

### `component_remove`
```json
{
  "goNetId": "go_...",
  "compNetId": "cmp_..."
}
```

### `property_patch`
```json
{
  "target": { "kind": "scene_comp", "netId": "cmp_...", "assetGuid": "", "localFileId": 0 },
  "componentType": "...",
  "changes": []
}
```

### `material_patch` (lilToon / Poiyomi / Standard)
```json
{
  "assetGuid": "a1b2c3...",
  "assetPath": "Assets/Materials/Body.mat",
  "shaderName": "lilToon",
  "renderQueue": 2000,
  "enableInstancing": false,
  "doubleSidedGI": false,
  "fullSync": false,
  "enabledKeywords": [],
  "disabledKeywords": [],
  "overrideTags": [ { "key": "RenderType", "value": "Opaque" } ],
  "floats": [ { "name": "_Cutoff", "value": 0.5 } ],
  "ints": [ { "name": "_Cull", "value": 2 } ],
  "colors": [ { "name": "_Color", "value": [1, 1, 1, 1] } ],
  "vectors": [ { "name": "_MainTex_ST", "value": [1, 1, 0, 0] } ],
  "textures": [
    {
      "name": "_MainTex",
      "assetGuid": "tex_guid",
      "localFileId": 2800000,
      "scale": [1, 1],
      "offset": [0, 0]
    }
  ]
}
```

---

## 6. Stage 2: VPM Compatibility, HTTP Blob Store & Asset Sync

### 6.1 Additional WebSocket Message Types

1. **Routed Sync / Control Messages (`seq = 0`, NOT buffered)**:
   - `vpm_manifest`: Broadcast to all other peers in room (or unicast if `targetId` is set).
   - `asset_manifest`: Unicast to `targetId` if set, else broadcast to all other peers in room.
   - `asset_need`: Guest -> Host (if `targetId` is empty, relay routes to current Host).
   - `asset_available`: Host -> Guest (unicast to `targetId` if set, else broadcast to all other peers).
2. **Sequenced Asset Mutation Operations (assigned monotonic `seq`, stored in ring buffer, `op_ack` to sender)**:
   - `asset_updated`
   - `asset_deleted`

### 6.2 WebSocket Payloads

#### `vpm_manifest`
```json
{
  "peerId": "p_abc123",
  "unityVersion": "2022.3.22f1",
  "packages": [
    { "name": "com.vrchat.avatars", "version": "3.10.6" },
    { "name": "jp.lilxyzw.liltoon", "version": "2.4.1" },
    { "name": "com.poiyomi.toon", "version": "10.0.30" }
  ],
  "detectedShaders": ["lilToon", ".poiyomi/Poiyomi Toon"]
}
```

#### `AssetEntryDto`
```json
{
  "path": "Assets/Avatar/Textures/Body.png",
  "guid": "a1b2c3d4e5f6...",
  "sha256": "64-char-lowercase-hex",
  "size": 1048576,
  "metaSha256": "64-char-lowercase-hex",
  "metaSize": 1240
}
```

#### `asset_manifest`
```json
{
  "manifestId": "mf_abc123",
  "scopeLabel": "Active Scene (MyAvatar)",
  "chunkIndex": 0,
  "totalChunks": 1,
  "entries": [ ]
}
```

#### `asset_need` (Guest -> Host)
```json
{
  "manifestId": "mf_abc123",
  "requesterPeerId": "p_def456",
  "hashes": ["sha256_1", "sha256_2"]
}
```

#### `asset_available` (Host -> Guest)
```json
{
  "manifestId": "mf_abc123",
  "uploadedHashes": ["sha256_1", "sha256_2"],
  "failedHashes": [],
  "done": true
}
```

#### `asset_updated` (Sequenced Mutation Op)
```json
{
  "entry": {
    "path": "Assets/Avatar/Textures/Body.png",
    "guid": "a1b2c3d4e5f6...",
    "sha256": "64-char-lowercase-hex",
    "size": 1048576,
    "metaSha256": "64-char-lowercase-hex",
    "metaSize": 1240
  }
}
```

#### `asset_deleted` (Sequenced Mutation Op)
```json
{
  "path": "Assets/Avatar/Textures/Old.png",
  "guid": "a1b2c3d4e5f6..."
}
```

### 6.3 Content-Addressed HTTP Blob Store (Relay Server)

All blob endpoints require room membership headers:
- `X-Peer-Id: <peerId>`
- `X-Resume-Token: <resumeToken>`

Validation rules:
- `roomId` must refer to an active room, and `(X-Peer-Id, X-Resume-Token)` must match an existing peer in that room (otherwise `401 Unauthorized` or `404 Not Found`).
- `sha256` must be exactly 64 lowercase hexadecimal characters (`^[0-9a-f]{64}$`, otherwise `400 Bad Request`).
- Blobs are stored on disk under a per-room temporary directory (streamed, never buffered wholly in RAM) and deleted automatically when the room closes or the server shuts down.

Endpoints:
1. **`HEAD /rooms/{roomId}/blobs/{sha256}`**
   - `200 OK` with `Content-Length: <bytes>` if blob exists in room store.
   - `404 Not Found` if absent.
2. **`PUT /rooms/{roomId}/blobs/{sha256}`**
   - Streams request body to a temp file while computing SHA-256.
   - Enforces per-blob max size (default `256 MB`, `-max-blob-mb`) and per-room total quota (default `2048 MB`, `-max-room-mb`). Returns `413 Payload Too Large` if exceeded.
   - Verifies computed SHA-256 equals URL `{sha256}` (otherwise removes temp file and returns `400 Bad Request`).
   - Atomically moves into room blob store (deduplicated if already present).
   - Returns `200 OK` JSON: `{"sha256":"...","size":12345}`.
3. **`GET /rooms/{roomId}/blobs/{sha256}`**
   - Streams file bytes with `Content-Type: application/octet-stream` and `Content-Length`.
   - Returns `404 Not Found` if absent.

---

## 7. Stage 3: Permissions (Read-Only Viewers), Host Join Approval, Moderation & Soft Locks

All Stage 3 additions are backward compatible with Stage 1 & Stage 2 clients (omitted fields fall back to `requireApproval: false`, `defaultPermission: "editor"`).

### 7.1 Permission Model

Every peer has a `permission` string inside `PeerInfo`:
- `"host"` — Room creator (full editing + room moderation).
- `"editor"` — Guest with full collaborative editing privileges.
- `"viewer"` — Read-only Guest. Receives snapshots, live edits, presence, and can download blobs (`GET`/`HEAD`), but CANNOT mutate scene/assets:
  - Any mutation op (`go_*`, `transform_update`, `component_*`, `property_patch`, `material_patch`, `asset_updated`, `asset_deleted`) from a `"viewer"` is rejected by the relay with `error` (`code: "read_only"`).
  - `soft_lock` with `locked: true` from a `"viewer"` is rejected with `error` (`code: "read_only"`).
  - `PUT /rooms/{roomId}/blobs/{sha256}` from a `"viewer"` is rejected with `403 Forbidden`.

### 7.2 Extended Room Fields

- `CreateRoomPayload` accepts optional:
  - `requireApproval` (`bool`, default `false`)
  - `defaultPermission` (`string`: `"editor"` or `"viewer"`, default `"editor"`)
- `RoomCreatedPayload`, `RoomJoinedPayload`, `SessionResumedPayload` include:
  - `permission` (`string`: `"host"|"editor"|"viewer"`)
  - `requireApproval` (`bool`)
  - `defaultPermission` (`string`)

### 7.3 New Control Messages (`seq = 0`, never buffered)

#### `join_pending` (S -> Pending Guest)
Sent instead of `room_joined` when the target room has `requireApproval: true`.
```json
{
  "roomId": "VRC-7K9P-2X",
  "requestId": "jr_abc123",
  "message": "Waiting for Host approval..."
}
```

#### `join_request` (S -> Host)
```json
{
  "requestId": "jr_abc123",
  "displayName": "Bob",
  "color": "#FF6B6B",
  "unityVersion": "2022.3.22f1",
  "projectName": "AvatarProject"
}
```

#### `join_decision` (Host -> S)
```json
{
  "requestId": "jr_abc123",
  "approved": true,
  "permission": "editor",
  "reason": ""
}
```
- If `approved: true`, the relay attaches the waiting Guest with `permission` (`"editor"` or `"viewer"`, defaulting to room's `defaultPermission`), sends `room_joined` to the Guest, and broadcasts `peer_joined` to the room.
- If `approved: false`, the relay sends `error` (`code: "join_denied"`) to the waiting Guest and closes their connection.

#### `set_peer_permission` (Host -> S)
```json
{
  "targetPeerId": "p_def456",
  "permission": "viewer"
}
```

#### `peer_permission_changed` (S -> all room peers)
```json
{
  "peerId": "p_def456",
  "permission": "viewer"
}
```

#### `kick_peer` (Host -> S)
```json
{
  "targetPeerId": "p_def456",
  "reason": "Removed by Host"
}
```
- Immediately deletes the peer from the room (no resume grace period), sends `error` (`code: "kicked"`) to the kicked peer, closes their WebSocket, and broadcasts `peer_left` (`reason: "kicked"`).

#### `room_settings_update` (Host -> S) & `room_settings` (S -> all room peers)
```json
{
  "requireApproval": true,
  "defaultPermission": "viewer"
}
```

### 7.4 Enhanced `soft_lock` Payload

Backward-compatible optional fields added to `soft_lock` (`seq = 0`, ephemeral broadcast):
```json
{
  "peerId": "p_abc123",
  "displayName": "Alice",
  "color": "#4EA1FF",
  "targetKey": "asset:a1b2c3...",
  "targetLabel": "FX_Avatar.controller",
  "locked": true,
  "explicitLock": true
}
```
- `targetKey` convention:
  - `go:<netId>` for scene GameObjects
  - `asset:<assetGuid>` for Materials, AnimatorControllers, Clips, ExpressionsMenu/Parameters, Prefabs
- Clients automatically release all locks owned by a peer upon `peer_left` or permission downgrade to `"viewer"`.

---

## 8. Stage 4 Extensions: 3D Scene Pings, Mini-Chat & TLS Invites

Both `scene_ping` and `chat_message` are ephemeral presence-class broadcasts (`seq = 0`, not buffered in the mutation ring buffer) and are permitted for **Host**, **Editor**, and **Read-Only Viewer** peers. The relay enforces sender identity (`payload.peerId` must match authenticated peer if non-empty) and payload bounds.

### 8.1 `scene_ping` (C -> S -> others)
Drops an animated 3D beacon ("Look Here!") in all collaborators' Scene Views and adds a clickable `[Go]` camera-focus entry.

```json
{
  "peerId": "p_abc123",
  "displayName": "Alice",
  "color": "#4EA1FF",
  "position": [0.12, 1.48, -0.05],
  "label": "Hair_Front_L",
  "targetNetId": "go_7a8b9c"
}
```
- `label`: optional, max `120` Unicode runes.
- `targetNetId`: optional scene `netId` so recipients can ping/focus the object directly.

### 8.2 `chat_message` (C -> S -> others)
Lightweight room chat with an optional pinned 3D scene location/object jump link.

```json
{
  "peerId": "p_abc123",
  "displayName": "Alice",
  "color": "#4EA1FF",
  "text": "Check the PhysBone collider on the left ear!",
  "hasFocusPos": true,
  "focusPos": [0.15, 1.62, 0.02],
  "focusNetId": "go_3f4e5d",
  "focusLabel": "Ear_L"
}
```
- `text`: required, `1..1000` Unicode runes after trimming.
- `hasFocusPos`: when `true`, UI renders a `[Go]` button that frames `focusPos` (or `focusNetId`) in Scene View.

### 8.3 Invite Link Schemes

| Scheme | Transport | Example |
|---|---|---|
| `vrccollab://` | Plain WebSocket (`ws://`) | `vrccollab://192.168.1.50:8765/VRC-7K9P-2X` |
| `vrccollabs://` | TLS WebSocket (`wss://`) | `vrccollabs://example.trycloudflare.com/VRC-7K9P-2X` |
| `vrccollab+wss://` | TLS WebSocket (`wss://`, alias) | `vrccollab+wss://collab.example.com/VRC-7K9P-2X` |



