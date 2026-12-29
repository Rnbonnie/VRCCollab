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
	id                string
	hostID            string
	requireApproval   bool
	defaultPermission string
	peers             map[string]*peer
	pending           map[string]*pendingJoin
	history           history
	blobs             *blob.Room
}

type peer struct {
	room    *room
	info    p.PeerInfo
	token   string
	session *Session
	expires time.Time
	timer   *time.Timer
}

type pendingJoin struct {
	id      string
	room    *room
	session *Session
	profile p.PeerProfile
}

func normalizeGuestPermission(perm string) string {
	if perm == p.PermViewer {
		return p.PermViewer
	}
	return p.PermEditor
}

func validGuestPermission(perm string) bool {
	return perm == p.PermEditor || perm == p.PermViewer
}

func (who *peer) isHost() bool  { return who.info.Role == host }
func (who *peer) canEdit() bool { return who.info.Permission != p.PermViewer }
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
	peers := make([]p.PeerInfo, 0, len(r.peers))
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

func (s *Session) attach(r *room, profile p.PeerProfile, role, perm string) p.RoomCreatedPayload {
	id := randomID("p_", 12)
	who := &peer{
		room: r, session: s, token: randomID("rt_", 32),
		info: p.PeerInfo{
			PeerID: id, PeerProfile: profile, Role: role, Permission: perm, Online: true,
		},
	}
	s.peer = who
	r.peers[id] = who
	return p.RoomCreatedPayload{
		RoomID: r.id, PeerID: id, ResumeToken: who.token,
		Role: role, Permission: perm,
		RequireApproval: r.requireApproval, DefaultPermission: r.defaultPermission,
		CurrentSeq: r.history.sequence(), Peers: r.others(who),
	}
}

func (s *Session) create(req p.CreateRoomPayload) {
	m := s.manager
	if len(m.rooms) >= m.cfg.MaxRooms {
		s.fail("", "room_full", "Room limit reached")
		return
	}
	code := roomCode()
	for m.rooms[code] != nil {
		code = roomCode()
	}
	r := &room{
		id:                code,
		requireApproval:   req.RequireApproval,
		defaultPermission: normalizeGuestPermission(req.DefaultPermission),
		peers:             make(map[string]*peer),
		pending:           make(map[string]*pendingJoin),
		history:           history{capacity: m.cfg.History},
	}
	if m.blobs != nil {
		r.blobs = m.blobs.NewRoom()
	}
	m.rooms[code] = r
	reply := s.attach(r, req.PeerProfile, host, p.PermHost)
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
	if r.requireApproval {
		reqID := randomID("jr_", 12)
		pj := &pendingJoin{id: reqID, room: r, session: s, profile: req.PeerProfile}
		r.pending[reqID] = pj
		s.pending = pj
		s.send(p.Control(p.JoinPending, r.id, p.JoinPendingPayload{
			RoomID: r.id, RequestID: reqID, Message: "Waiting for Host approval...",
		}))
		if hostPeer := r.peers[r.hostID]; hostPeer != nil && hostPeer.session != nil {
			hostPeer.session.send(p.Control(p.JoinRequest, r.id, p.JoinRequestPayload{
				RequestID: reqID, PeerProfile: req.PeerProfile,
			}))
		}
		return
	}
	s.completeJoin(r, req.PeerProfile, r.defaultPermission)
}

func (s *Session) completeJoin(r *room, profile p.PeerProfile, perm string) {
	reply := s.attach(r, profile, guest, normalizeGuestPermission(perm))
	s.send(p.Control(p.RoomJoined, r.id, p.RoomJoinedPayload{
		RoomCreatedPayload: reply, HostPeerID: r.hostID,
	}))
	r.broadcast(s.peer, p.Control(p.PeerJoined, r.id, p.PeerJoinedPayload{Peer: s.peer.info}))
}

func (s *Session) handleJoinDecision(req p.JoinDecisionPayload) {
	who := s.peer
	r := who.room
	if !who.isHost() {
		s.fail(r.id, "unauthorized", "Only the host can approve or deny join requests")
		return
	}
	pj := r.pending[req.RequestID]
	if pj == nil {
		s.fail(r.id, "bad_message", "Join request not found or already resolved")
		return
	}
	delete(r.pending, req.RequestID)
	guestSession := pj.session
	if guestSession == nil || guestSession.closed {
		return
	}
	guestSession.pending = nil

	if !req.Approved {
		reason := req.Reason
		if reason == "" {
			reason = "Host declined your join request"
		}
		guestSession.fail(r.id, "join_denied", reason)
		guestSession.finish()
		return
	}
	if len(r.peers) >= s.manager.cfg.MaxPeers {
		guestSession.fail(r.id, "room_full", "No peer slots available")
		guestSession.finish()
		return
	}
	perm := r.defaultPermission
	if validGuestPermission(req.Permission) {
		perm = req.Permission
	}
	guestSession.completeJoin(r, pj.profile, perm)
}

func (s *Session) handleSetPeerPermission(req p.SetPeerPermissionPayload) {
	who := s.peer
	r := who.room
	if !who.isHost() {
		s.fail(r.id, "unauthorized", "Only the host can change peer permissions")
		return
	}
	if !validGuestPermission(req.Permission) {
		s.fail(r.id, "bad_message", "Permission must be editor or viewer")
		return
	}
	target := r.peers[req.TargetPeerID]
	if target == nil || target.isHost() {
		s.fail(r.id, "bad_message", "Invalid target peer")
		return
	}
	target.info.Permission = req.Permission
	r.broadcast(nil, p.Control(p.PeerPermissionChanged, r.id, p.PeerPermissionChangedPayload{
		PeerID: target.info.PeerID, Permission: req.Permission,
	}))
}

func (s *Session) handleKickPeer(req p.KickPeerPayload) {
	who := s.peer
	r := who.room
	if !who.isHost() {
		s.fail(r.id, "unauthorized", "Only the host can kick peers")
		return
	}
	target := r.peers[req.TargetPeerID]
	if target == nil || target.isHost() {
		s.fail(r.id, "bad_message", "Invalid target peer")
		return
	}
	target.stopTimer()
	reason := req.Reason
	if reason == "" {
		reason = "Removed by Host"
	}
	if ts := target.session; ts != nil {
		ts.fail(r.id, "kicked", reason)
		ts.peer = nil
		target.session = nil
		ts.finish()
	}
	r.remove(target, "kicked")
}

func (s *Session) handleRoomSettingsUpdate(req p.RoomSettingsPayload) {
	who := s.peer
	r := who.room
	if !who.isHost() {
		s.fail(r.id, "unauthorized", "Only the host can change room settings")
		return
	}
	r.requireApproval = req.RequireApproval
	if req.DefaultPermission != "" {
		r.defaultPermission = normalizeGuestPermission(req.DefaultPermission)
	}
	r.broadcast(nil, p.Control(p.RoomSettings, r.id, p.RoomSettingsPayload{
		RequireApproval:   r.requireApproval,
		DefaultPermission: r.defaultPermission,
	}))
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
		RoomID: r.id, PeerID: req.PeerID, Role: who.info.Role, Permission: who.info.Permission,
		RequireApproval: r.requireApproval, DefaultPermission: r.defaultPermission,
		HostPeerID: r.hostID, CurrentSeq: r.history.sequence(), NeedSnapshot: needSnapshot,
		ReplayedCount: len(replay), Peers: r.others(who),
	}
	s.send(p.Control(p.SessionResumed, r.id, reply))
	if len(replay) > 0 {
		s.send(replay...)
	}
	if who.isHost() {
		r.hostStatus(true, m.cfg.Grace)
		for _, pj := range r.pending {
			s.send(p.Control(p.JoinRequest, r.id, p.JoinRequestPayload{
				RequestID: pj.id, PeerProfile: pj.profile,
			}))
		}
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
	for _, pj := range r.pending {
		if ps := pj.session; ps != nil {
			ps.fail(r.id, "room_not_found", "Room closed")
			ps.pending = nil
			ps.finish()
		}
	}
	r.pending = nil
	for _, who := range r.peers {
		if s := who.session; s != nil {
			s.peer = nil
			s.finish()
		}
	}
	return r
}
