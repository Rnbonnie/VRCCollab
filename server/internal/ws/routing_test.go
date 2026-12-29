package ws_test

import (
	"context"
	"fmt"
	"strings"
	"testing"
	"time"

	"github.com/gorilla/websocket"
	"github.com/vrcnoobb/vrccollab/server/internal/room"
)

func TestSnapshotUnicast(t *testing.T) {
	r := start(t, room.DefaultConfig())
	h := r.host()
	g := h.join()
	observer := h.join(g)
	request := fmt.Sprintf(`{"requesterPeerId":%q,"sceneName":"MainScene"}`, g.id)
	for _, target := range []string{"", h.id} {
		g.send("snapshot_request", target, request)
		e := h.want("snapshot_request")
		if e.TargetID != h.id || e.SenderID != g.id || e.Payload != request {
			t.Fatal(e)
		}
	}
	// A chunk may contain incomplete JSON. Only the outer DTO is decoded.
	data := `{"snapshotId":"snap_1","baseSeq":0,"chunkIndex":0,"totalChunks":2,"data":"{` +
		strings.Repeat("x", 8<<20) + `"}`
	h.send("snapshot_chunk", g.id, data)
	e := g.want("snapshot_chunk")
	if e.TargetID != g.id || e.SenderID != h.id || e.Payload != data {
		t.Fatal("chunk changed in transit")
	}
	observer.ping()
	h.ping()
	g.ping()

	g.send("snapshot_request", observer.id, request)
	g.wantError("unauthorized")
	g.send("snapshot_chunk", observer.id, `{"snapshotId":"bad"}`)
	g.wantError("unauthorized")
	h.send("snapshot_request", "", "{}")
	h.wantError("unauthorized")
	h.send("snapshot_chunk", "", "{}")
	h.wantError("bad_message")
	h.send("snapshot_chunk", h.id, "{}")
	h.wantError("unauthorized")
	observer.ping()
	g.conn.Close()
	r.health(1, 2)
	g = g.resume(h.id, 0, 0, false)
	g.ping()
}

func TestErrors(t *testing.T) {
	cfg := room.DefaultConfig()
	cfg.MaxPeers, cfg.MaxRooms = 2, 1
	r := start(t, cfg)
	h := r.host()
	g := h.join()
	c := r.dial()
	for _, bad := range []string{
		`{`,
		`{"v":2,"type":"ping","payload":"{}"}`,
		`{"v":1,"type":"ping","payload":{}}`,
		`{"v":1,"type":"ping","payload":"null"}`,
		`{"v":1,"type":"ping","payload":"{"}`,
		`{"v":1,"type":"ping","payload":"{\"clientTime\":true}"}`,
	} {
		if err := c.conn.WriteMessage(websocket.TextMessage, []byte(bad)); err != nil {
			t.Fatal(err)
		}
		c.wantError("bad_message")
	}
	if err := c.conn.WriteMessage(websocket.BinaryMessage, []byte(`{"v":1,"type":"ping","payload":"{}"}`)); err != nil {
		t.Fatal(err)
	}
	c.wantError("bad_message")
	c.send("create_room", "", "{}")
	c.wantError("room_full")
	c.roomID = "VRC-AAAA-AA"
	if c.roomID == h.roomID {
		c.roomID = "VRC-BBBB-BB"
	}
	c.send("join_room", "", fmt.Sprintf(`{"roomId":%q}`, c.roomID))
	c.wantError("room_not_found")
	c.roomID = h.roomID
	c.send("unknown", "", "{}")
	c.wantError("bad_message")
	c.send("host_status", "", "{}")
	c.wantError("bad_message")
	c.send("go_destroy", "", `{"netId":"obj"}`)
	c.wantError("unauthorized")
	c.send("join_room", "", fmt.Sprintf(`{"roomId":%q}`, c.roomID))
	c.wantError("room_full")
	c.tryResume(g, g.token, 0) // Online tokens cannot take over a connection.
	c.wantError("invalid_resume")
	g.send("presence_update", "", fmt.Sprintf(`{"peerId":%q}`, h.id))
	g.wantError("unauthorized")
	g.send("transform_update", "", `{"items":"wrong"}`)
	g.wantError("bad_message")
	g.send("create_room", "", "{}")
	g.wantError("unauthorized")
	g.roomID = "wrong"
	g.send("go_destroy", "", "{}")
	g.wantError("unauthorized")
	g.roomID = h.roomID
	h.mutate(1)
	g.replay(h, 1, 1)
	c.ping()
}

func TestShutdownClosesUpgradedSockets(t *testing.T) {
	r := start(t, room.DefaultConfig())
	h := r.host()
	g := h.join()
	idle := r.dial()
	idle.ping()
	ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
	defer cancel()
	if err := r.handler.Shutdown(ctx); err != nil {
		t.Fatal(err)
	}
	h.wantClose()
	g.wantClose()
	idle.wantClose()
	r.health(0, 0)
}

func TestAssetSyncRouting(t *testing.T) {
	r := start(t, room.DefaultConfig())
	h := r.host()
	g := h.join()
	observer := h.join(g)
	otherRoom := r.host()
	for _, tc := range []struct{ kind, data string }{
		{"vpm_manifest", fmt.Sprintf(`{"peerId":%q,"unityVersion":"2022.3.22f1","packages":[{"name":"com.vrchat.avatars","version":"3.10.6"}],"detectedShaders":["lilToon"]}`, h.id)},
		{"asset_manifest", `{"manifestId":"mf_1","scopeLabel":"Scene","chunkIndex":0,"totalChunks":1,"entries":[]}`},
		{"asset_available", `{"manifestId":"mf_1","uploadedHashes":["abc"],"failedHashes":[],"done":true}`},
	} {
		h.send(tc.kind, g.id, tc.data)
		e := g.want(tc.kind)
		if e.TargetID != g.id || e.SenderID != h.id || e.Payload != tc.data {
			t.Fatal(e)
		}
		observer.ping()
		h.send(tc.kind, "", tc.data)
		e = g.want(tc.kind)
		if e.TargetID != "" || e.SenderID != h.id || e.Payload != tc.data || observer.want(tc.kind) != e {
			t.Fatal(e)
		}
		h.ping()
	}
	request := fmt.Sprintf(`{"manifestId":"mf_1","requesterPeerId":%q,"hashes":["abc"]}`, g.id)
	for _, target := range []string{"", h.id, observer.id} {
		receiver, bystander := h, observer
		if target == observer.id {
			receiver, bystander = observer, h
		}
		g.send("asset_need", target, request)
		e := receiver.want("asset_need")
		if e.SenderID != g.id || e.TargetID != receiver.id || e.Payload != request {
			t.Fatal(e)
		}
		bystander.ping()
		g.ping()
	}
	g.send("asset_need", otherRoom.id, request)
	g.wantError("bad_message")
	otherRoom.ping()
	g.send("vpm_manifest", "", fmt.Sprintf(`{"peerId":%q}`, h.id))
	g.wantError("unauthorized")
	g.send("asset_need", "", `{"requesterPeerId":"p_forged"}`)
	g.wantError("unauthorized")
	g.send("asset_manifest", "", `{"entries":[{"metaSize":"bad"}]}`)
	g.wantError("bad_message")
	g.conn.Close()
	r.health(2, 3)
	g = g.resume(h.id, 0, 0, false)
	g.ping()
}

func TestAssetMutationReplay(t *testing.T) {
	r := start(t, room.DefaultConfig())
	h := r.host()
	g := h.join()
	observer := h.join(g)
	h.mutate(1)
	g.replay(h, 1, 1)
	observer.replay(h, 1, 1)
	observer.conn.Close()
	r.health(1, 2)

	updated := `{"entry":{"path":"Assets/A.png","guid":"a","sha256":"abc","size":1048576,"metaSha256":"def","metaSize":1240}}`
	h.send("asset_updated", g.id, updated)
	h.ack(2)
	u := g.want("asset_updated")
	if u.Seq != 2 || u.TargetID != "" || u.SenderID != h.id || u.Payload != updated {
		t.Fatal(u)
	}
	h.send("asset_available", "", `{"manifestId":"mf_1","done":true}`)
	g.want("asset_available")
	deleted := `{"path":"Assets/A.png","guid":"a"}`
	g.send("asset_deleted", h.id, deleted)
	g.ack(3)
	d := h.want("asset_deleted")
	if d.Seq != 3 || d.TargetID != "" || d.SenderID != g.id || d.Payload != deleted {
		t.Fatal(d)
	}
	observer = observer.resume(h.id, 1, 3, false)
	if observer.want("asset_updated") != u || observer.want("asset_deleted") != d {
		t.Fatal("asset replay differs from live delivery")
	}
	observer.ping()
}
