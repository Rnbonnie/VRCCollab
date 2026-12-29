package ws_test

import (
	"encoding/json"
	"fmt"
	"net/http"
	"testing"

	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
	"github.com/vrcnoobb/vrccollab/server/internal/room"
)

func TestReadOnlyViewerEnforcement(t *testing.T) {
	r := startBlobRelay(t, room.DefaultConfig(), t.TempDir())

	// Host creates room with defaultPermission = "viewer"
	h := r.dial()
	h.send(p.CreateRoom, "", `{"displayName":"Host","defaultPermission":"viewer"}`)
	env := h.want(p.RoomCreated)
	var created p.RoomCreatedPayload
	if err := json.Unmarshal([]byte(env.Payload), &created); err != nil {
		t.Fatal(err)
	}
	h.roomID, h.id, h.token = created.RoomID, created.PeerID, created.ResumeToken
	if created.Permission != p.PermHost || created.DefaultPermission != p.PermViewer {
		t.Fatalf("unexpected created payload: %+v", created)
	}

	// Host uploads a blob that viewer should still be able to download
	hash := digest("hello")
	h.blobRequest(http.MethodPut, hash, "hello", http.StatusOK)

	// Guest joins and receives viewer permission
	g := r.dial()
	g.roomID = h.roomID
	g.send(p.JoinRoom, "", fmt.Sprintf(`{"roomId":%q,"displayName":"ViewerBob"}`, h.roomID))
	jEnv := g.want(p.RoomJoined)
	var joined p.RoomJoinedPayload
	if err := json.Unmarshal([]byte(jEnv.Payload), &joined); err != nil {
		t.Fatal(err)
	}
	g.id, g.token = joined.PeerID, joined.ResumeToken
	if joined.Permission != p.PermViewer {
		t.Fatalf("expected viewer permission, got %q", joined.Permission)
	}
	h.want(p.PeerJoined)

	// Viewer cannot send mutation ops
	g.send(p.GoDestroy, "", `{"netId":"go_1"}`)
	g.wantError("read_only")

	// Viewer cannot acquire soft locks
	g.send(p.SoftLock, "", fmt.Sprintf(`{"peerId":%q,"targetKey":"go:1","locked":true}`, g.id))
	g.wantError("read_only")

	// Viewer cannot PUT blobs (403), but CAN HEAD and GET blobs (200)
	g.blobRequest(http.MethodPut, digest("bad"), "bad", http.StatusForbidden)
	g.blobRequest(http.MethodHead, hash, "", http.StatusOK)
	_, body := g.blobRequest(http.MethodGet, hash, "", http.StatusOK)
	if body != "hello" {
		t.Fatalf("expected blob body 'hello', got %q", body)
	}

	// Viewer CAN send presence updates and snapshot requests
	g.send(p.PresenceUpdate, "", fmt.Sprintf(`{"peerId":%q,"displayName":"ViewerBob"}`, g.id))
	h.want(p.PresenceUpdate)

	// Non-host cannot promote themselves
	g.send(p.SetPeerPermission, "", fmt.Sprintf(`{"targetPeerId":%q,"permission":"editor"}`, g.id))
	g.wantError("unauthorized")

	// Host promotes viewer -> editor
	h.send(p.SetPeerPermission, "", fmt.Sprintf(`{"targetPeerId":%q,"permission":"editor"}`, g.id))
	for _, c := range []*client{h, g} {
		pe := c.want(p.PeerPermissionChanged)
		var changed p.PeerPermissionChangedPayload
		if err := json.Unmarshal([]byte(pe.Payload), &changed); err != nil {
			t.Fatal(err)
		}
		if changed.PeerID != g.id || changed.Permission != p.PermEditor {
			t.Fatalf("unexpected permission change: %+v", changed)
		}
	}

	// Now promoted guest can mutate, acquire soft lock, and PUT blobs
	g.send(p.GoDestroy, "", `{"netId":"go_1"}`)
	g.want(p.OpAck)
	h.want(p.GoDestroy)

	g.send(p.SoftLock, "", fmt.Sprintf(`{"peerId":%q,"targetKey":"go:1","targetLabel":"Avatar","locked":true,"explicitLock":true}`, g.id))
	slEnv := h.want(p.SoftLock)
	var sl p.SoftLockPayload
	if err := json.Unmarshal([]byte(slEnv.Payload), &sl); err != nil {
		t.Fatal(err)
	}
	if !sl.Locked || !sl.ExplicitLock || sl.TargetLabel != "Avatar" {
		t.Fatalf("unexpected soft lock payload: %+v", sl)
	}

	g.blobRequest(http.MethodPut, digest("ok"), "ok", http.StatusOK)
}

func TestHostJoinApprovalAndDeny(t *testing.T) {
	r := start(t, room.DefaultConfig())

	h := r.dial()
	h.send(p.CreateRoom, "", `{"displayName":"Host","requireApproval":true,"defaultPermission":"editor"}`)
	env := h.want(p.RoomCreated)
	var created p.RoomCreatedPayload
	if err := json.Unmarshal([]byte(env.Payload), &created); err != nil {
		t.Fatal(err)
	}
	h.roomID, h.id, h.token = created.RoomID, created.PeerID, created.ResumeToken
	if !created.RequireApproval {
		t.Fatalf("expected requireApproval=true")
	}

	// Guest 1 requests join -> gets join_pending, Host gets join_request
	g1 := r.dial()
	g1.roomID = h.roomID
	g1.send(p.JoinRoom, "", fmt.Sprintf(`{"roomId":%q,"displayName":"Alice"}`, h.roomID))
	pendEnv := g1.want(p.JoinPending)
	var pending p.JoinPendingPayload
	if err := json.Unmarshal([]byte(pendEnv.Payload), &pending); err != nil {
		t.Fatal(err)
	}
	reqEnv := h.want(p.JoinRequest)
	var joinReq p.JoinRequestPayload
	if err := json.Unmarshal([]byte(reqEnv.Payload), &joinReq); err != nil {
		t.Fatal(err)
	}
	if joinReq.RequestID != pending.RequestID || joinReq.DisplayName != "Alice" {
		t.Fatalf("mismatch join request: %+v vs %+v", joinReq, pending)
	}

	// Host approves Guest 1 specifically as viewer
	h.send(p.JoinDecision, "", fmt.Sprintf(`{"requestId":%q,"approved":true,"permission":"viewer"}`, joinReq.RequestID))
	jEnv := g1.want(p.RoomJoined)
	var joined p.RoomJoinedPayload
	if err := json.Unmarshal([]byte(jEnv.Payload), &joined); err != nil {
		t.Fatal(err)
	}
	if joined.Permission != p.PermViewer {
		t.Fatalf("expected approved viewer permission, got %q", joined.Permission)
	}
	h.want(p.PeerJoined)

	// Guest 2 requests join -> Host denies
	g2 := r.dial()
	g2.roomID = h.roomID
	g2.send(p.JoinRoom, "", fmt.Sprintf(`{"roomId":%q,"displayName":"Intruder"}`, h.roomID))
	g2.want(p.JoinPending)
	req2Env := h.want(p.JoinRequest)
	var joinReq2 p.JoinRequestPayload
	if err := json.Unmarshal([]byte(req2Env.Payload), &joinReq2); err != nil {
		t.Fatal(err)
	}
	h.send(p.JoinDecision, "", fmt.Sprintf(`{"requestId":%q,"approved":false,"reason":"Private session"}`, joinReq2.RequestID))
	g2.wantError("join_denied")

	// Guest 3 requests join and disconnects before Host decides
	g3 := r.dial()
	g3.roomID = h.roomID
	g3.send(p.JoinRoom, "", fmt.Sprintf(`{"roomId":%q,"displayName":"Leaver"}`, h.roomID))
	g3.want(p.JoinPending)
	req3Env := h.want(p.JoinRequest)
	var joinReq3 p.JoinRequestPayload
	if err := json.Unmarshal([]byte(req3Env.Payload), &joinReq3); err != nil {
		t.Fatal(err)
	}
	g3.conn.Close()
	h.ping()
	// Host deciding on vanished pending guest returns bad_message cleanly (no panic)
	h.send(p.JoinDecision, "", fmt.Sprintf(`{"requestId":%q,"approved":true,"permission":"editor"}`, joinReq3.RequestID))
	h.wantError("bad_message")
}

func TestKickPeerAndRoomSettings(t *testing.T) {
	r := startBlobRelay(t, room.DefaultConfig(), t.TempDir())
	h := r.host()
	g := h.join()

	// Live room settings update
	h.send(p.RoomSettingsUpdate, "", `{"requireApproval":true,"defaultPermission":"viewer"}`)
	for _, c := range []*client{h, g} {
		se := c.want(p.RoomSettings)
		var rs p.RoomSettingsPayload
		if err := json.Unmarshal([]byte(se.Payload), &rs); err != nil {
			t.Fatal(err)
		}
		if !rs.RequireApproval || rs.DefaultPermission != p.PermViewer {
			t.Fatalf("unexpected room settings: %+v", rs)
		}
	}

	// Non-host cannot kick or update room settings
	g.send(p.KickPeer, "", fmt.Sprintf(`{"targetPeerId":%q}`, h.id))
	g.wantError("unauthorized")
	g.send(p.RoomSettingsUpdate, "", `{"requireApproval":false}`)
	g.wantError("unauthorized")

	// Host kicks guest -> guest receives error("kicked"), Host gets peer_left("kicked")
	h.send(p.KickPeer, "", fmt.Sprintf(`{"targetPeerId":%q,"reason":"Bye"}`, g.id))
	g.wantError("kicked")
	plEnv := h.want(p.PeerLeft)
	var pl p.PeerLeftPayload
	if err := json.Unmarshal([]byte(plEnv.Payload), &pl); err != nil {
		t.Fatal(err)
	}
	if pl.PeerID != g.id || pl.Reason != "kicked" {
		t.Fatalf("unexpected peer_left: %+v", pl)
	}

	// Kicked guest cannot resume or access blobs
	c := r.dial()
	c.tryResume(g, g.token, 0)
	c.wantError("invalid_resume")
	g.blobRequest(http.MethodHead, digest("x"), "", http.StatusUnauthorized)
}
