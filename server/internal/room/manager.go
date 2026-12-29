// Package room owns relay membership, delivery order and session resumption.
package room

import (
	"sync"
	"time"

	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
)

type Config struct {
	Grace    time.Duration
	History  int
	MaxPeers int
	MaxRooms int
}

func DefaultConfig() Config {
	return Config{Grace: 60 * time.Second, History: 4096, MaxPeers: 16, MaxRooms: 256}
}

func (c Config) Valid() bool {
	return c.Grace >= 0 && c.History > 0 && c.MaxPeers > 0 && c.MaxRooms > 0
}

// Manager serializes membership changes and enqueueing, including the entire
// resume transaction. No socket I/O or client payload parsing runs under mu.
type Manager struct {
	mu       sync.Mutex
	cfg      Config
	rooms    map[string]*room
	sessions map[*Session]struct{}
	closed   bool
}

func New(cfg Config) *Manager {
	if !cfg.Valid() {
		panic("invalid relay configuration")
	}
	return &Manager{cfg: cfg, rooms: make(map[string]*room), sessions: make(map[*Session]struct{})}
}

func (m *Manager) Counts() (rooms, peers int) {
	m.mu.Lock()
	defer m.mu.Unlock()
	for s := range m.sessions {
		if s.peer != nil {
			peers++
		}
	}
	return len(m.rooms), peers
}

func (m *Manager) Close() {
	m.mu.Lock()
	defer m.mu.Unlock()
	m.closed = true
	for _, r := range m.rooms {
		r.stopTimers()
	}
	clear(m.rooms)
	for s := range m.sessions {
		s.peer = nil
		s.finish()
	}
}

// A Session lives for one WebSocket connection. A peer can outlive it.
// Each queue entry is one message or a single bounded history replay.
type Session struct {
	manager *Manager
	peer    *peer
	out     chan []p.Envelope
	abort   chan struct{}
	closed  bool
}

func (m *Manager) Open() *Session {
	m.mu.Lock()
	defer m.mu.Unlock()
	if m.closed {
		return nil
	}
	s := &Session{manager: m, out: make(chan []p.Envelope, 128), abort: make(chan struct{})}
	m.sessions[s] = struct{}{}
	return s
}

func (s *Session) Outgoing() <-chan []p.Envelope { return s.out }
func (s *Session) Abort() <-chan struct{}        { return s.abort }

// All sends and closes run under manager.mu. Slow readers must reconnect and
// replay, as silently dropping a mutation would leave their scene inconsistent.
func (s *Session) send(batch ...p.Envelope) {
	if s.closed {
		return
	}
	select {
	case s.out <- batch:
	default:
		close(s.abort)
		s.finish()
	}
}

func (s *Session) finish() {
	if !s.closed {
		s.closed = true
		close(s.out)
	}
}

func (s *Session) fail(roomID, code, message string) {
	s.send(p.Control(p.Error, roomID, p.ErrorPayload{Code: code, Message: message}))
}

func (s *Session) Handle(data []byte) {
	e, dto, ok := p.DecodeClient(data)
	m := s.manager
	m.mu.Lock()
	defer m.mu.Unlock()
	if s.closed {
		return
	}
	if !ok {
		s.fail("", "bad_message", "Expected a v1 client envelope with a JSON object payload")
		return
	}
	if e.Type == p.Ping {
		s.send(p.Control(p.Pong, e.RoomID, dto))
		return
	}
	switch e.Type {
	case p.CreateRoom, p.JoinRoom, p.ResumeSession:
		if s.peer != nil {
			s.fail(e.RoomID, "unauthorized", "Already in a room")
			return
		}
		switch v := dto.(type) {
		case *p.CreateRoomPayload:
			s.create(*v)
		case *p.JoinRoomPayload:
			if v.RoomID != e.RoomID {
				s.fail(e.RoomID, "bad_message", "Room IDs must match")
				return
			}
			s.join(*v)
		case *p.ResumeSessionPayload:
			if v.RoomID != e.RoomID {
				s.fail(e.RoomID, "bad_message", "Room IDs must match")
				return
			}
			s.resume(*v)
		}
	default:
		if s.peer == nil || s.peer.room.id != e.RoomID {
			s.fail(e.RoomID, "unauthorized", "Join this room first")
			return
		}
		if e.Type == p.LeaveRoom {
			s.leave()
			return
		}
		s.relay(e, dto)
	}
}

// Disconnect is called once when the transport ends, even for an idle socket.
func (s *Session) Disconnect() {
	m := s.manager
	m.mu.Lock()
	defer m.mu.Unlock()
	delete(m.sessions, s)
	s.finish()
	if s.peer == nil {
		return
	}

	who := s.peer
	s.peer = nil
	who.session = nil
	who.info.Online = false
	who.expires = time.Now().Add(m.cfg.Grace)
	var timer *time.Timer
	timer = time.AfterFunc(m.cfg.Grace, func() {
		m.mu.Lock()
		defer m.mu.Unlock()
		// Stop may race with a callback already waiting for mu. Never expire
		// a peer that has since resumed, even if it disconnected again.
		if who.timer != timer {
			return
		}
		m.expire(who)
	})
	who.timer = timer
	if who.isHost() {
		who.room.hostStatus(false, m.cfg.Grace)
	}
}
