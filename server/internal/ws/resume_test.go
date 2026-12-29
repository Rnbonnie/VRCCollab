package ws_test

import (
	"fmt"
	"strings"
	"testing"
	"time"

	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
	"github.com/vrcnoobb/vrccollab/server/internal/room"
)

func (c *client) tryResume(old *client, token string, last int64) {
	c.t.Helper()
	c.roomID = old.roomID
	c.send("resume_session", "", fmt.Sprintf(`{"roomId":%q,"peerId":%q,"resumeToken":%q,"lastSeq":%d}`,
		old.roomID, old.id, token, last))
}

func (old *client) resume(hostID string, last, current int64, needSnapshot bool) *client {
	old.t.Helper()
	c := old.dial()
	c.tryResume(old, old.token, last)
	e := c.want("session_resumed")
	v := payload[p.SessionResumedPayload](c.t, e)
	count := int(current - last)
	if needSnapshot {
		count = 0
	}
	if v.PeerID != old.id || v.RoomID != old.roomID || v.HostPeerID != hostID ||
		v.Role != old.role || v.CurrentSeq != current || v.ReplayedCount != count ||
		v.NeedSnapshot != needSnapshot || v.Peers == nil || strings.Contains(e.Payload, "resumeToken") {
		c.t.Fatalf("wrong session_resumed: %+v", v)
	}
	c.id, c.token, c.role = old.id, old.token, old.role
	return c
}

func (c *client) hostStatus(online bool, grace int) {
	c.t.Helper()
	v := payload[p.HostStatusPayload](c.t, c.want("host_status"))
	if v.Online != online || v.GraceSeconds != grace {
		c.t.Fatalf("unexpected host_status: %+v", v)
	}
}

func (c *client) mutate(seq int64) {
	c.t.Helper()
	c.send("go_destroy", "", fmt.Sprintf(`{"netId":"obj_%d"}`, seq))
	c.ack(seq)
}

func (c *client) replay(sender *client, first, last int64) {
	c.t.Helper()
	for seq := first; seq <= last; seq++ {
		e := c.want("go_destroy")
		if e.Seq != seq || e.SenderID != sender.id || e.Payload != fmt.Sprintf(`{"netId":"obj_%d"}`, seq) {
			c.t.Fatalf("replayed %+v, want sequence %d from %s", e, seq, sender.id)
		}
	}
}

func TestHostDomainReload(t *testing.T) {
	r := start(t, room.DefaultConfig())
	h := r.host()
	g := h.join()
	h.mutate(1)
	g.replay(h, 1, 1)
	h.conn.Close()
	g.hostStatus(false, 60)
	r.health(1, 1)
	// A replay larger than the normal outbound queue must still fit.
	for seq := int64(2); seq <= 150; seq++ {
		g.mutate(seq)
	}
	h = h.resume(h.id, 1, 150, false)
	g.hostStatus(true, 60)
	g.mutate(151)
	h.replay(g, 2, 151)
	h.ping()
	h.mutate(152)
	g.replay(h, 152, 152)
	r.health(1, 2)
}

func TestGuestDomainReloadAndEphemeralMessages(t *testing.T) {
	cfg := room.DefaultConfig()
	cfg.MaxPeers = 3
	r := start(t, cfg)
	h := r.host()
	g := h.join()
	other := h.join(g)
	presence := fmt.Sprintf(`{"peerId":%q,"displayName":"Alice","color":"#4EA1FF","hasCamera":true,"camPos":[0,1.5,-2],"camRot":[0,0,0,1],"pivot":[0,1.2,0],"selectedNetIds":["n_1"],"selectedAssetGuids":["a1"],"activeTool":"Move"}`, h.id)
	lock := fmt.Sprintf(`{"peerId":%q,"displayName":"Alice","color":"#4EA1FF","targetKey":"mat:abc","locked":true}`, h.id)
	broadcast := func(receivers ...*client) {
		t.Helper()
		for kind, data := range map[string]string{"presence_update": presence, "soft_lock": lock} {
			h.send(kind, g.id, data)
			for _, receiver := range receivers {
				e := receiver.want(kind)
				if e.SenderID != h.id || e.TargetID != "" || e.Payload != data {
					t.Fatal(e)
				}
			}
		}
		h.ping()
	}
	broadcast(g, other)
	g.conn.Close()
	r.health(1, 2)
	extra := r.dial()
	extra.roomID = h.roomID
	extra.send("join_room", "", fmt.Sprintf(`{"roomId":%q}`, h.roomID))
	extra.wantError("room_full")
	extra.tryResume(g, "rt_wrong", 0)
	extra.wantError("invalid_resume")
	h.mutate(1)
	other.replay(h, 1, 1)
	broadcast(other)
	h.mutate(2)
	g = g.resume(h.id, 0, 2, false)
	g.replay(h, 1, 2)
	g.ping()
	r.health(1, 3)
	g.conn.Close()
	r.health(1, 2)
	g = g.resume(h.id, 2, 2, false)
	g.ping()
}

func TestHistoryWraparound(t *testing.T) {
	cfg := room.DefaultConfig()
	cfg.History = 2
	r := start(t, cfg)
	h := r.host()
	g := h.join()
	g.conn.Close()
	r.health(1, 1)
	for seq := int64(1); seq <= 5; seq++ {
		h.mutate(seq)
	}
	g = g.resume(h.id, 2, 5, true)
	g.ping() // No partial replay after a gap.
	g.conn.Close()
	r.health(1, 1)
	g = g.resume(h.id, 3, 5, false)
	g.replay(h, 4, 5)
	g.mutate(6)
	h.replay(g, 6, 6)
}

func TestHostTimeout(t *testing.T) {
	cfg := room.DefaultConfig()
	cfg.Grace = 100 * time.Millisecond
	r := start(t, cfg)
	h := r.host()
	g := h.join()
	other := h.join(g)
	h.conn.Close()
	for _, c := range []*client{g, other} {
		c.hostStatus(false, 1)
		c.wantError("host_timeout")
		c.wantClose()
	}
	r.health(0, 0)
	c := r.dial()
	c.roomID = h.roomID
	c.send("join_room", "", fmt.Sprintf(`{"roomId":%q}`, h.roomID))
	c.wantError("room_not_found")
}

func TestGuestTimeout(t *testing.T) {
	cfg := room.DefaultConfig()
	cfg.Grace = 100 * time.Millisecond
	cfg.MaxPeers = 2
	r := start(t, cfg)
	h := r.host()
	g := h.join()
	g.conn.Close()
	v := payload[p.PeerLeftPayload](t, h.want("peer_left"))
	if v.PeerID != g.id || v.Reason != "timeout" {
		t.Fatal(v)
	}
	c := r.dial()
	c.tryResume(g, g.token, 0)
	c.wantError("invalid_resume")
	h.join()
	r.health(1, 2)
}

func TestJoinDuringHostGrace(t *testing.T) {
	r := start(t, room.DefaultConfig())
	h := r.host()
	h.mutate(1)
	h.conn.Close()
	r.health(1, 0)
	g := r.dial()
	g.roomID = h.roomID
	g.send("join_room", "", fmt.Sprintf(`{"roomId":%q,"displayName":"Bob"}`, h.roomID))
	v := payload[p.RoomJoinedPayload](t, g.want("room_joined"))
	if v.CurrentSeq != 1 || v.HostPeerID != h.id || len(v.Peers) != 1 ||
		v.Peers[0].PeerID != h.id || v.Peers[0].Online || v.Peers[0].Role != "host" {
		t.Fatalf("unexpected offline roster: %+v", v)
	}
	h = h.resume(h.id, 1, 1, false)
	g.hostStatus(true, 60)
	h.mutate(2)
	g.replay(h, 2, 2)
}
