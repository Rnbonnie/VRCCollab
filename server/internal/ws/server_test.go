package ws_test

import (
	"context"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"regexp"
	"strings"
	"testing"
	"time"

	"github.com/gorilla/websocket"
	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
	"github.com/vrcnoobb/vrccollab/server/internal/room"
	"github.com/vrcnoobb/vrccollab/server/internal/ws"
)

type relay struct {
	t       *testing.T
	server  *httptest.Server
	handler *ws.Handler
}

func start(t *testing.T, cfg room.Config) *relay {
	t.Helper()
	return startHandler(t, ws.New(cfg))
}

func startHandler(t *testing.T, h *ws.Handler) *relay {
	t.Helper()
	srv := httptest.NewServer(h)
	t.Cleanup(func() {
		srv.Close()
		ctx, cancel := context.WithTimeout(context.Background(), 3*time.Second)
		defer cancel()
		if err := h.Shutdown(ctx); err != nil {
			t.Error(err)
		}
	})
	return &relay{t, srv, h}
}

type client struct {
	*relay
	conn                    *websocket.Conn
	roomID, id, token, role string
}

func (r *relay) dial() *client {
	r.t.Helper()
	c, _, err := websocket.DefaultDialer.Dial("ws"+strings.TrimPrefix(r.server.URL, "http")+"/ws", nil)
	if err != nil {
		r.t.Fatal(err)
	}
	r.t.Cleanup(func() { c.Close() })
	return &client{relay: r, conn: c}
}

func (c *client) send(kind, target, payload string) {
	c.t.Helper()
	// Never trust a client's sequence, sender or timestamp.
	e := p.Envelope{V: 1, Type: kind, RoomID: c.roomID, TargetID: target,
		SenderID: "p_forged", Seq: 987, Timestamp: 1, Payload: payload}
	if err := c.conn.WriteJSON(e); err != nil {
		c.t.Fatal(err)
	}
}

func (c *client) read() p.Envelope {
	c.t.Helper()
	c.conn.SetReadDeadline(time.Now().Add(10 * time.Second))
	kind, data, err := c.conn.ReadMessage()
	if err != nil {
		c.t.Fatal(err)
	}
	var e p.Envelope
	if kind != websocket.TextMessage || json.Unmarshal(data, &e) != nil ||
		e.V != 1 || e.Timestamp <= 1 || !json.Valid([]byte(e.Payload)) ||
		(!p.IsMutation(e.Type) && e.Seq != 0) {
		c.t.Fatalf("invalid message: %.400s", data)
	}
	if c.roomID != "" && e.Type != "error" && e.RoomID != c.roomID {
		c.t.Fatalf("roomId = %q, want %q", e.RoomID, c.roomID)
	}
	return e
}

func (c *client) want(kind string) p.Envelope {
	c.t.Helper()
	e := c.read()
	if e.Type != kind {
		c.t.Fatalf("got %s %.300s, want %s", e.Type, e.Payload, kind)
	}
	return e
}

func payload[T any](t *testing.T, e p.Envelope) T {
	t.Helper()
	var result T
	if err := json.Unmarshal([]byte(e.Payload), &result); err != nil {
		t.Fatal(err)
	}
	return result
}

func (c *client) wantError(code string) {
	c.t.Helper()
	v := payload[p.ErrorPayload](c.t, c.want("error"))
	if v.Code != code || v.Message == "" {
		c.t.Fatalf("got %+v, want %s", v, code)
	}
}

func (c *client) wantClose() {
	c.t.Helper()
	c.conn.SetReadDeadline(time.Now().Add(3 * time.Second))
	_, _, err := c.conn.ReadMessage()
	if !websocket.IsCloseError(err, websocket.CloseNormalClosure) {
		c.t.Fatalf("want normal closure, got %v", err)
	}
}

// A round trip checks for unexpected echoes without timing out the socket.
func (c *client) ping() {
	c.t.Helper()
	c.send("ping", "", `{"clientTime":1735450000123}`)
	if got := c.want("pong").Payload; got != `{"clientTime":1735450000123}` {
		c.t.Fatal(got)
	}
}

func (r *relay) host() *client {
	r.t.Helper()
	c := r.dial()
	c.send("create_room", "", `{"displayName":"Alice","color":"#4EA1FF","unityVersion":"2022.3.22f1","projectName":"AvatarProject"}`)
	e := c.want("room_created")
	v := payload[p.RoomCreatedPayload](r.t, e)
	if !regexp.MustCompile(`^VRC-[A-HJ-NP-Z2-9]{4}-[A-HJ-NP-Z2-9]{2}$`).MatchString(v.RoomID) ||
		e.RoomID != v.RoomID || v.Role != "host" || v.CurrentSeq != 0 ||
		!strings.HasPrefix(v.PeerID, "p_") || !strings.HasPrefix(v.ResumeToken, "rt_") ||
		v.Peers == nil || len(v.Peers) != 0 {
		r.t.Fatalf("wrong room_created: %+v", v)
	}
	c.roomID, c.id, c.token, c.role = v.RoomID, v.PeerID, v.ResumeToken, v.Role
	return c
}

func (h *client) join(existing ...*client) *client {
	h.t.Helper()
	g := h.dial()
	g.roomID = h.roomID
	g.send("join_room", "", fmt.Sprintf(`{"roomId":%q,"displayName":"Bob","color":"#FF6B6B","unityVersion":"2022.3.22f1","projectName":"AvatarProject"}`, g.roomID))
	e := g.want("room_joined")
	v := payload[p.RoomJoinedPayload](g.t, e)
	if v.RoomID != h.roomID || v.HostPeerID != h.id || v.Role != "guest" || v.PeerID == h.id ||
		v.PeerID == "" || v.ResumeToken == "" || len(v.Peers) != len(existing)+1 ||
		strings.Contains(e.Payload, h.token) {
		g.t.Fatalf("wrong room_joined: %+v", v)
	}
	g.id, g.token, g.role = v.PeerID, v.ResumeToken, v.Role
	for _, other := range append(existing, h) {
		info := payload[p.PeerJoinedPayload](g.t, other.want("peer_joined")).Peer
		if info.PeerID != g.id || info.Role != "guest" || !info.Online ||
			info.DisplayName != "Bob" || info.Color != "#FF6B6B" ||
			info.ProjectName != "AvatarProject" || info.UnityVersion != "2022.3.22f1" {
			g.t.Fatal(info)
		}
	}
	return g
}

func (r *relay) health(rooms, peers int) {
	r.t.Helper()
	deadline := time.Now().Add(3 * time.Second)
	for {
		res, err := http.Get(r.server.URL + "/healthz")
		if err != nil {
			r.t.Fatal(err)
		}
		var body struct {
			Status, Version string
			Rooms, Peers    int
		}
		err = json.NewDecoder(res.Body).Decode(&body)
		res.Body.Close()
		if err != nil || res.StatusCode != 200 || res.Header.Get("Content-Type") != "application/json" ||
			body.Status != "ok" || body.Version != "0.3.4" {
			r.t.Fatalf("invalid health: %+v, %v", body, err)
		}
		if body.Rooms == rooms && body.Peers == peers {
			return
		}
		if time.Now().After(deadline) {
			r.t.Fatalf("got health %+v, want %d rooms and %d peers", body, rooms, peers)
		}
		time.Sleep(5 * time.Millisecond)
	}
}

func TestHealthAndMembership(t *testing.T) {
	r := start(t, room.DefaultConfig())
	r.health(0, 0)
	r.dial().ping()
	h := r.host()
	g := h.join()
	r.health(1, 2)
	g.send("leave_room", "", "{}")
	left := payload[p.PeerLeftPayload](t, h.want("peer_left"))
	if left.PeerID != g.id || left.Reason != "left" {
		t.Fatal(left)
	}
	r.health(1, 1)
	g.send("go_destroy", "", `{"netId":"n1"}`)
	g.wantError("unauthorized")
	g = h.join()
	h.send("leave_room", "", "{}")
	left = payload[p.PeerLeftPayload](t, g.want("peer_left"))
	if left.PeerID != h.id || left.Reason != "left" {
		t.Fatal(left)
	}
	g.wantClose()
	r.health(0, 0)
}

func (c *client) ack(seq int64) {
	c.t.Helper()
	if got := payload[p.OpAckPayload](c.t, c.want("op_ack")).Seq; got != seq {
		c.t.Fatalf("ack = %d, want %d", got, seq)
	}
}

func TestMutations(t *testing.T) {
	r := start(t, room.DefaultConfig())
	h := r.host()
	g := h.join()
	observer := h.join(g)
	other := r.host()
	cases := []struct{ kind, data string }{
		{"go_create", `{"netId":"go_1","parentNetId":"","name":"Hair_Root","activeSelf":true,"tag":"Untagged","layer":0,"siblingIndex":0,"localPos":[0,0,0],"localRot":[0,0,0,1],"localScale":[1,1,1],"prefabAssetGuid":"","components":[]}`},
		{"go_reparent", `{"netId":"go_1","newParentNetId":"go_2","siblingIndex":2,"localPos":[1,2,3],"localRot":[0,0,0,1],"localScale":[1,1,1]}`},
		{"go_meta", `{"netId":"go_1","name":"Hair","activeSelf":true,"tag":"Untagged","layer":0,"siblingIndex":2}`},
		{"transform_update", `{"items":[{"netId":"go_1","localPos":[0,1,0],"localRot":[0,0,0,1],"localScale":[1,1,1]}]}`},
		{"component_add", `{"goNetId":"go_1","compNetId":"cmp_1","typeName":"Example","properties":[]}`},
		{"property_patch", `{"target":{"kind":"scene_comp","netId":"cmp_1","assetGuid":"","localFileId":0},"componentType":"Example","changes":[{"path":"m_Pull","valueType":"Float","floatVal":0.20000000000000001}]}`},
		{"material_patch", `{"assetGuid":"abc","assetPath":"Assets/Body.mat","shaderName":"lilToon","renderQueue":2000,"enableInstancing":false,"doubleSidedGI":false,"fullSync":false,"enabledKeywords":[],"disabledKeywords":[],"overrideTags":[{"key":"RenderType","value":"Opaque"}],"floats":[{"name":"_Cutoff","value":0.5}],"ints":[{"name":"_Cull","value":2}],"colors":[{"name":"_Color","value":[1,1,1,1]}],"vectors":[{"name":"_ST","value":[1,1,0,0]}],"textures":[{"name":"_MainTex","assetGuid":"tex","localFileId":2800000,"scale":[1,1],"offset":[0,0]}]}`},
		{"component_remove", `{"goNetId":"go_1","compNetId":"cmp_1"}`},
		{"go_destroy", `{"netId":"go_1"}`},
	}
	for i, tc := range cases {
		sender, receiver := h, g
		if i%2 == 1 {
			sender, receiver = g, h
		}
		sender.send(tc.kind, receiver.id, tc.data)
		seq := int64(i + 1)
		sender.ack(seq)
		e := receiver.want(tc.kind)
		if e.SenderID != sender.id || e.TargetID != "" || e.Seq != seq ||
			e.Payload != tc.data || observer.want(tc.kind) != e {
			t.Fatalf("wrong mutation: %+v", e)
		}
	}
	other.send("go_destroy", "", `{"netId":"other"}`)
	other.ack(1)
	h.ping()
	g.ping()
}

func TestConcurrentOrdering(t *testing.T) {
	h := start(t, room.DefaultConfig()).host()
	g := h.join()
	observer := h.join(g)
	for i := 0; i < 32; i++ {
		h.send("go_destroy", "", `{"netId":"a"}`)
		g.send("go_destroy", "", `{"netId":"b"}`)
	}
	for seq := int64(1); seq <= 64; seq++ {
		e := observer.want("go_destroy")
		if e.Seq != seq {
			t.Fatalf("got %d, want %d", e.Seq, seq)
		}
		for _, c := range []*client{h, g} {
			if e.SenderID == c.id {
				c.ack(seq)
			} else if c.want("go_destroy") != e {
				t.Fatal("inconsistent order")
			}
		}
	}
}
