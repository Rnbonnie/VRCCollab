# VRCCollab Wire Protocol v1

Transport: WebSocket (`/ws`), UTF-8 JSON text frames.
Health check endpoint: `GET /healthz` -> `200 OK` JSON `{"status":"ok","version":"0.1.0","rooms":0,"peers":0}`.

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
  "projectName": "aria_zzz"
}
```

### `create_room` (C -> S)
```json
{
  "displayName": "Alice",
  "color": "#4EA1FF",
  "unityVersion": "2022.3.22f1",
  "projectName": "aria_zzz"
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
  "projectName": "aria_zzz"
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
