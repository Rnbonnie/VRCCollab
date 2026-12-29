package protocol

import (
	"encoding/json"
	"reflect"
	"testing"
)

func TestClassification(t *testing.T) {
	groups := []struct {
		matches func(string) bool
		types   []string
	}{
		{IsControl, []string{"create_room", "join_room", "join_pending", "join_request", "join_decision", "set_peer_permission", "peer_permission_changed", "kick_peer", "room_settings_update", "room_settings", "resume_session", "leave_room", "ping", "room_created", "room_joined", "session_resumed", "peer_joined", "peer_left", "host_status", "op_ack", "pong", "error"}},
		{IsPresence, []string{"presence_update", "soft_lock"}},
		{IsSnapshot, []string{"snapshot_request", "snapshot_chunk"}},
		{IsRoutedSync, []string{"vpm_manifest", "asset_manifest", "asset_need", "asset_available"}},
		{IsMutation, []string{"go_create", "go_destroy", "go_reparent", "go_meta", "transform_update", "component_add", "component_remove", "property_patch", "material_patch", "asset_updated", "asset_deleted"}},
	}
	for i, group := range groups {
		if group.matches("unknown") {
			t.Error("unknown type classified")
		}
		for _, kind := range group.types {
			for j, other := range groups {
				if other.matches(kind) != (i == j) {
					t.Errorf("%s classified incorrectly in group %d", kind, j)
				}
			}
		}
	}
}

// Compare JSON field names independently of Go's case-insensitive decoder.
// In particular Unity needs explicit false, zero, empty strings and arrays.
func TestControlWireFormat(t *testing.T) {
	env := Control(SessionResumed, "VRC-7K9P-2X", SessionResumedPayload{
		RoomID: "VRC-7K9P-2X", PeerID: "p_abc123", Role: "host", Permission: "host",
		RequireApproval: false, DefaultPermission: "editor", HostPeerID: "p_abc123", Peers: []PeerInfo{},
	})
	env.Timestamp = 1735450000123
	wire, err := json.Marshal(env)
	if err != nil {
		t.Fatal(err)
	}
	const want = `{"v":1,"type":"session_resumed","roomId":"VRC-7K9P-2X","senderId":"","targetId":"","seq":0,"timestamp":1735450000123,"payload":"{\"roomId\":\"VRC-7K9P-2X\",\"peerId\":\"p_abc123\",\"role\":\"host\",\"permission\":\"host\",\"requireApproval\":false,\"defaultPermission\":\"editor\",\"hostPeerId\":\"p_abc123\",\"currentSeq\":0,\"needSnapshot\":false,\"replayedCount\":0,\"peers\":[]}"}`
	var actual, expected map[string]any
	if json.Unmarshal(wire, &actual) != nil || json.Unmarshal([]byte(want), &expected) != nil ||
		!reflect.DeepEqual(actual, expected) {
		t.Fatalf("unexpected wire format: %s", wire)
	}
}

func TestStage2WireFormat(t *testing.T) {
	const entry = `{"path":"Assets/A","guid":"g","sha256":"abc","size":4294967296,"metaSha256":"def","metaSize":32}`
	for _, tc := range []struct{ kind, data string }{
		{"vpm_manifest", `{"peerId":"p_1","unityVersion":"2022","packages":[{"name":"pkg","version":"1"}],"detectedShaders":["shader"]}`},
		{"asset_manifest", `{"manifestId":"mf","scopeLabel":"scene","chunkIndex":0,"totalChunks":1,"entries":[` + entry + `]}`},
		{"asset_need", `{"manifestId":"mf","requesterPeerId":"p_2","hashes":["abc"]}`},
		{"asset_available", `{"manifestId":"mf","uploadedHashes":["abc"],"failedHashes":[],"done":false}`},
		{"asset_updated", `{"entry":` + entry + `}`},
		{"asset_deleted", `{"path":"Assets/A","guid":"g"}`},
	} {
		wire, err := json.Marshal(Envelope{V: Version, Type: tc.kind, RoomID: "room", Payload: tc.data})
		if err != nil {
			t.Fatal(err)
		}
		_, dto, ok := DecodeClient(wire)
		got, err := json.Marshal(dto)
		if !ok || err != nil || string(got) != tc.data {
			t.Errorf("%s DTO round trip: got %s, err %v, want %s", tc.kind, got, err, tc.data)
		}
	}
}

func TestStage3WireFormat(t *testing.T) {
	for _, tc := range []struct{ kind, data string }{
		{"join_decision", `{"requestId":"jr_1","approved":true,"permission":"viewer","reason":""}`},
		{"set_peer_permission", `{"targetPeerId":"p_2","permission":"viewer"}`},
		{"kick_peer", `{"targetPeerId":"p_2","reason":"bye"}`},
		{"room_settings_update", `{"requireApproval":true,"defaultPermission":"viewer"}`},
		{"soft_lock", `{"peerId":"p_1","displayName":"Alice","color":"#4EA1FF","targetKey":"asset:abc","targetLabel":"FX.controller","locked":true,"explicitLock":true}`},
	} {
		wire, err := json.Marshal(Envelope{V: Version, Type: tc.kind, RoomID: "room", Payload: tc.data})
		if err != nil {
			t.Fatal(err)
		}
		_, dto, ok := DecodeClient(wire)
		got, err := json.Marshal(dto)
		if !ok || err != nil || string(got) != tc.data {
			t.Errorf("%s DTO round trip: got %s, err %v, want %s", tc.kind, got, err, tc.data)
		}
	}
}
