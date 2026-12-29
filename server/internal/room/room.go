package room

import (
	"math"
	"time"

	"github.com/vrcnoobb/vrccollab/server/internal/blob"
	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
)

const (
	host  = "host"
	guest = "guest"
)

type room struct {
	id      string
	hostID  string
	peers   map[string]*peer
	history history
	blobs   *blob.Room
}

type peer struct {
	room    *room
	info    p.PeerInfo
	token   string
	session *Session
	expires time.Time
	timer   *time.Timer
}

func (who *peer) isHost() bool { return who.info.Role == host }
func (who *peer) stopTimer() {
	if who.timer != nil {
		who.timer.Stop()
		who.timer = nil
	}
}

func (r *room) stopTimers() {
	for _, who := range r.peers {
		who.stopTimer()
	}
}

func (r *room) others(except *peer) []p.PeerInfo {
	peers := make([]p.PeerInfo, 0, len(r.peers)-1)
	for _, who := range r.peers {
		if who != except {
			peers = append(peers, who.info)
		}
	}
	return peers
}

func (r *room) broadcast(except *peer, e p.Envelope) {
	for _, who := range r.peers {
		if who != except && who.session != nil {
			who.session.send(e)
		}
	}
}

func (r *room) hostStatus(online bool, grace time.Duration) {
	r.broadcast(r.peers[r.hostID], p.Control(p.HostStatus, r.id, p.HostStatusPayload{
		Online: online, GraceSeconds: int(math.Ceil(grace.Seconds())),
	}))
}

func (s *Session) attach(r *room, profile p.CreateRoomPayload, role string) p.RoomCreatedPayload {
	id := randomID("p_", 12)
	who := &peer{
		room: r, session: s, token: randomID("rt_", 32),
		info: p.PeerInfo{PeerID: id, CreateRoomPayload: profile, Role: role, Online: true},
	}
	s.peer = who
	r.peers[id] = who
	return p.RoomCreatedPayload{
		RoomID: r.id, PeerID: id, ResumeToken: who.token, Role: role,
		CurrentSeq: r.history.sequence(), Peers: r.others(who),
	}
}

func (s *Session) create(profile p.CreateRoomPayload) {
	m := s.manager
	if len(m.rooms) >= m.cfg.MaxRooms {
		s.fail("", "room_full", "Room limit reached")
		return
	}
	code := roomCode()
	for m.rooms[code] != nil {
		code = roomCode()
	}
	r := &room{id: code, peers: make(map[string]*peer), history: history{capacity: m.cfg.History}}
	if m.blobs != nil {
		r.blobs = m.blobs.NewRoom()
	}
	m.rooms[code] = r
	reply := s.attach(r, profile, host)
	r.hostID = reply.PeerID
	s.send(p.Control(p.RoomCreated, code, reply))
}

func (s *Session) join(req p.JoinRoomPayload) {
	m := s.manager
	r := m.rooms[req.RoomID]
	if r == nil {
		s.fail(req.RoomID, "room_not_found", "Room does not exist")
		return
	}
	if len(r.peers) >= m.cfg.MaxPeers {
		s.fail(r.id, "room_full", "No peer slots available")
		return
	}
	reply := s.attach(r, req.CreateRoomPayload, guest)
	s.send(p.Control(p.RoomJoined, r.id, p.RoomJoinedPayload{
		RoomCreatedPayload: reply, HostPeerID: r.hostID,
	}))
	r.broadcast(s.peer, p.Control(p.PeerJoined, r.id, p.PeerJoinedPayload{Peer: s.peer.info}))
}

func (s *Session) resume(req p.ResumeSessionPayload) {
	m := s.manager
	r := m.rooms[req.RoomID]
	var who *peer
	if r != nil {
		who = r.peers[req.PeerID]
	}
	if who == nil || who.session != nil || who.token != req.ResumeToken ||
		!time.Now().Before(who.expires) || req.LastSeq < 0 || req.LastSeq > r.history.sequence() {
		s.fail(req.RoomID, "invalid_resume", "Session cannot be resumed")
		return
	}

	who.stopTimer()
	who.session = s
	who.info.Online = true
	s.peer = who
	replay, needSnapshot := r.history.since(req.LastSeq)
	reply := p.SessionResumedPayload{
		RoomID: r.id, PeerID: req.PeerID, Role: who.info.Role, HostPeerID: r.hostID,
		CurrentSeq: r.history.sequence(), NeedSnapshot: needSnapshot,
		ReplayedCount: len(replay), Peers: r.others(who),
	}
	s.send(p.Control(p.SessionResumed, r.id, reply))
	if len(replay) > 0 {
		s.send(replay...)
	}
	if who.isHost() {
		r.hostStatus(true, m.cfg.Grace)
	}
}

func (s *Session) leave() *room {
	who := s.peer
	s.peer = nil
	who.session = nil
	r := who.room
	r.remove(who, "left")
	if who.isHost() {
		return s.manager.closeRoom(r)
	}
	return nil
}

func (r *room) remove(who *peer, reason string) {
	delete(r.peers, who.info.PeerID)
	r.broadcast(nil, p.Control(p.PeerLeft, r.id, p.PeerLeftPayload{PeerID: who.info.PeerID, Reason: reason}))
}

func (m *Manager) expire(who *peer) *room {
	who.timer = nil
	r := who.room
	if !who.isHost() {
		r.remove(who, "timeout")
		return nil
	}
	r.broadcast(nil, p.Control(p.Error, r.id, p.ErrorPayload{
		Code: "host_timeout", Message: "Host did not reconnect in time",
	}))
	return m.closeRoom(r)
}

// Close outbound queues after the final notification so writers drain it
// before sending the WebSocket close frame.
// The caller passes the detached room to finishClose after unlocking.
func (m *Manager) closeRoom(r *room) *room {
	m.cleanups.Add(1)
	delete(m.rooms, r.id)
	r.stopTimers()
	for _, who := range r.peers {
		if s := who.session; s != nil {
			s.peer = nil
			s.finish()
		}
	}
	return r
}
