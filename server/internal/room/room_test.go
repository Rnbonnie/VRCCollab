package room

import (
	"encoding/json"
	"sync"
	"testing"

	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
)

func TestHistoryConcurrentAppendAndReplay(t *testing.T) {
	const workers, writes = 8, 100
	h := history{capacity: workers * writes}
	var wg sync.WaitGroup
	for range workers {
		wg.Go(func() {
			for range writes {
				e := h.append(p.Envelope{Type: p.GoDestroy})
				ops, gap := h.since(e.Seq - 1)
				if gap || len(ops) == 0 || ops[0] != e {
					t.Errorf("missing operation %d", e.Seq)
					return
				}
			}
		})
	}
	wg.Wait()
	ops, gap := h.since(0)
	if gap || len(ops) != workers*writes {
		t.Fatalf("got %d operations, gap = %t", len(ops), gap)
	}
	for i, e := range ops {
		if e.Seq != int64(i+1) {
			t.Fatalf("operation %d has seq %d", i, e.Seq)
		}
	}
}

func TestSlowReaderAborted(t *testing.T) {
	m := New(DefaultConfig())
	defer m.Close()
	slow := m.Open()
	defer slow.Disconnect()
	ping := []byte(`{"v":1,"type":"ping","payload":"{\"clientTime\":42}"}`)
	for i := 0; i <= cap(slow.Outgoing()); i++ {
		slow.Handle(ping)
	}
	select {
	case <-slow.Abort():
	default:
		t.Fatal("overflow did not abort stalled session")
	}
	other := m.Open()
	defer other.Disconnect()
	other.Handle(ping)
	select {
	case batch := <-other.Outgoing():
		if len(batch) != 1 || batch[0].Type != p.Pong {
			t.Fatal(batch)
		}
	default:
		t.Fatal("other session was blocked")
	}
}

func TestAuthenticatePeer(t *testing.T) {
	m := New(DefaultConfig())
	defer m.Close()
	s := m.Open()
	s.Handle([]byte(`{"v":1,"type":"create_room","payload":"{}"}`))
	var host p.RoomCreatedPayload
	if err := json.Unmarshal([]byte((<-s.Outgoing())[0].Payload), &host); err != nil {
		t.Fatal(err)
	}
	check := func(token string, wantRoom, wantOK bool) {
		t.Helper()
		exists, ok := m.AuthenticatePeer(host.RoomID, host.PeerID, token)
		if exists != wantRoom || ok != wantOK {
			t.Fatalf("got exists=%t ok=%t, want %t %t", exists, ok, wantRoom, wantOK)
		}
	}
	check(host.ResumeToken, true, true)
	check("", true, false)
	s.Disconnect()
	check(host.ResumeToken, true, true)
	m.Close()
	check(host.ResumeToken, false, false)
}

func TestScenePingAndChatBroadcast(t *testing.T) {
	m := New(DefaultConfig())
	defer m.Close()

	host := m.Open()
	defer host.Disconnect()
	host.Handle([]byte(`{"v":1,"type":"create_room","payload":"{\"displayName\":\"Host\",\"defaultPermission\":\"viewer\"}"}`))
	var created p.RoomCreatedPayload
	if err := json.Unmarshal([]byte((<-host.Outgoing())[0].Payload), &created); err != nil {
		t.Fatal(err)
	}

	viewer := m.Open()
	defer viewer.Disconnect()
	joinEnv := p.Envelope{
		V:       1,
		Type:    p.JoinRoom,
		RoomID:  created.RoomID,
		Payload: `{"roomId":"` + created.RoomID + `","displayName":"Viewer"}`,
	}
	rawJoin, _ := json.Marshal(joinEnv)
	viewer.Handle(rawJoin)
	var joined p.RoomJoinedPayload
	if err := json.Unmarshal([]byte((<-viewer.Outgoing())[0].Payload), &joined); err != nil {
		t.Fatal(err)
	}
	if joined.Permission != p.PermViewer {
		t.Fatalf("expected viewer permission, got %q", joined.Permission)
	}
	// Drain peer_joined on host
	<-host.Outgoing()

	// Viewer should be allowed to send scene_ping and chat_message
	pingBytes, _ := json.Marshal(p.Envelope{
		V:       1,
		Type:    p.ScenePing,
		RoomID:  created.RoomID,
		Payload: `{"peerId":"` + joined.PeerID + `","displayName":"Viewer","color":"#4EA1FF","position":[1.5,2.0,-3.0],"label":"Look here"}`,
	})
	viewer.Handle(pingBytes)
	gotPing := (<-host.Outgoing())[0]
	if gotPing.Type != p.ScenePing || gotPing.SenderID != joined.PeerID {
		t.Fatalf("unexpected ping relay: %+v", gotPing)
	}

	chatBytes, _ := json.Marshal(p.Envelope{
		V:       1,
		Type:    p.ChatMessage,
		RoomID:  created.RoomID,
		Payload: `{"peerId":"` + joined.PeerID + `","displayName":"Viewer","text":"Check left ear bone","hasFocusPos":true,"focusPos":[0,1.6,0]}`,
	})
	viewer.Handle(chatBytes)
	gotChat := (<-host.Outgoing())[0]
	if gotChat.Type != p.ChatMessage || gotChat.SenderID != joined.PeerID {
		t.Fatalf("unexpected chat relay: %+v", gotChat)
	}

	// Empty chat should be rejected
	emptyChat, _ := json.Marshal(p.Envelope{
		V:       1,
		Type:    p.ChatMessage,
		RoomID:  created.RoomID,
		Payload: `{"peerId":"` + joined.PeerID + `","text":"   "}`,
	})
	viewer.Handle(emptyChat)
	gotErr := (<-viewer.Outgoing())[0]
	if gotErr.Type != p.Error {
		t.Fatalf("expected error for empty chat, got %+v", gotErr)
	}

	// Spoofed peerId on ping should be rejected
	spoofPing, _ := json.Marshal(p.Envelope{
		V:       1,
		Type:    p.ScenePing,
		RoomID:  created.RoomID,
		Payload: `{"peerId":"` + created.PeerID + `","position":[0,0,0]}`,
	})
	viewer.Handle(spoofPing)
	gotSpoofErr := (<-viewer.Outgoing())[0]
	if gotSpoofErr.Type != p.Error {
		t.Fatalf("expected error for spoofed peerId, got %+v", gotSpoofErr)
	}
}

func TestAv3SyncRelay(t *testing.T) {
	m := New(DefaultConfig())
	defer m.Close()

	host := m.Open()
	defer host.Disconnect()
	host.Handle([]byte(`{"v":1,"type":"create_room","payload":"{\"displayName\":\"Host\",\"defaultPermission\":\"viewer\"}"}`))
	var created p.RoomCreatedPayload
	if err := json.Unmarshal([]byte((<-host.Outgoing())[0].Payload), &created); err != nil {
		t.Fatal(err)
	}

	viewer := m.Open()
	defer viewer.Disconnect()
	joinBytes, _ := json.Marshal(p.Envelope{
		V:       1,
		Type:    p.JoinRoom,
		RoomID:  created.RoomID,
		Payload: `{"roomId":"` + created.RoomID + `","displayName":"Viewer"}`,
	})
	viewer.Handle(joinBytes)
	var joined p.RoomJoinedPayload
	if err := json.Unmarshal([]byte((<-viewer.Outgoing())[0].Payload), &joined); err != nil {
		t.Fatal(err)
	}
	<-host.Outgoing() // peer_joined

	// Viewer CAN send play_status & request_state
	reqBytes, _ := json.Marshal(p.Envelope{
		V:       1,
		Type:    p.Av3Sync,
		RoomID:  created.RoomID,
		Payload: `{"peerId":"` + joined.PeerID + `","action":"request_state","inPlayMode":true}`,
	})
	viewer.Handle(reqBytes)
	gotReq := (<-host.Outgoing())[0]
	if gotReq.Type != p.Av3Sync || gotReq.SenderID != joined.PeerID {
		t.Fatalf("unexpected av3 request relay: %+v", gotReq)
	}

	// Host CAN reply with state unicast to viewer
	stateBytes, _ := json.Marshal(p.Envelope{
		V:        1,
		Type:     p.Av3Sync,
		RoomID:   created.RoomID,
		TargetID: joined.PeerID,
		Payload:  `{"peerId":"` + created.PeerID + `","action":"state","avatarKey":"Avatar","fullSync":true,"bools":[{"name":"Hat","value":true}]}`,
	})
	host.Handle(stateBytes)
	gotState := (<-viewer.Outgoing())[0]
	if gotState.Type != p.Av3Sync || gotState.SenderID != created.PeerID {
		t.Fatalf("unexpected av3 state relay: %+v", gotState)
	}

	// Viewer CANNOT drive state or reset
	badState, _ := json.Marshal(p.Envelope{
		V:       1,
		Type:    p.Av3Sync,
		RoomID:  created.RoomID,
		Payload: `{"peerId":"` + joined.PeerID + `","action":"state","bools":[{"name":"Hat","value":false}]}`,
	})
	viewer.Handle(badState)
	gotErr := (<-viewer.Outgoing())[0]
	if gotErr.Type != p.Error {
		t.Fatalf("expected read_only error for viewer av3 state, got %+v", gotErr)
	}
}


