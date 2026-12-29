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
		{IsControl, []string{"create_room", "join_room", "resume_session", "leave_room", "ping", "room_created", "room_joined", "session_resumed", "peer_joined", "peer_left", "host_status", "op_ack", "pong", "error"}},
		{IsPresence, []string{"presence_update", "soft_lock"}},
		{IsSnapshot, []string{"snapshot_request", "snapshot_chunk"}},
		{IsMutation, []string{"go_create", "go_destroy", "go_reparent", "go_meta", "transform_update", "component_add", "component_remove", "property_patch", "material_patch"}},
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
		RoomID: "VRC-7K9P-2X", PeerID: "p_abc123", Role: "host", HostPeerID: "p_abc123", Peers: []PeerInfo{},
	})
	env.Timestamp = 1735450000123
	wire, err := json.Marshal(env)
	if err != nil {
		t.Fatal(err)
	}
	const want = `{"v":1,"type":"session_resumed","roomId":"VRC-7K9P-2X","senderId":"","targetId":"","seq":0,"timestamp":1735450000123,"payload":"{\"roomId\":\"VRC-7K9P-2X\",\"peerId\":\"p_abc123\",\"role\":\"host\",\"hostPeerId\":\"p_abc123\",\"currentSeq\":0,\"needSnapshot\":false,\"replayedCount\":0,\"peers\":[]}"}`
	var actual, expected map[string]any
	if json.Unmarshal(wire, &actual) != nil || json.Unmarshal([]byte(want), &expected) != nil ||
		!reflect.DeepEqual(actual, expected) {
		t.Fatalf("unexpected wire format: %s", wire)
	}
}
