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
