package room

import (
	"time"

	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
)

func (s *Session) relay(e p.Envelope, dto any) {
	who := s.peer
	r := who.room
	e.Seq = 0
	e.SenderID = who.info.PeerID
	e.RoomID = r.id
	e.Timestamp = time.Now().UnixMilli()

	// Identity fields inside payloads must agree with the authenticated
	// envelope. Keep the original payload intact when forwarding it.
	var claimedID string
	switch v := dto.(type) {
	case *p.PresenceUpdatePayload:
		claimedID = v.PeerID
	case *p.SoftLockPayload:
		claimedID = v.PeerID
	case *p.SnapshotRequestPayload:
		claimedID = v.RequesterPeerID
	}
	if claimedID != "" && claimedID != e.SenderID {
		s.fail(r.id, "unauthorized", "Peer ID does not match session")
		return
	}

	switch {
	case p.IsMutation(e.Type):
		e.TargetID = ""
		e = r.history.append(e)
		r.broadcast(who, e)
		s.send(p.Control(p.OpAck, r.id, p.OpAckPayload{Seq: e.Seq}))
	case p.IsPresence(e.Type):
		e.TargetID = ""
		r.broadcast(who, e)
	case p.IsSnapshot(e.Type):
		s.snapshot(e)
	}
}

func (s *Session) snapshot(e p.Envelope) {
	r := s.peer.room
	if e.Type == p.SnapshotRequest {
		if s.peer.isHost() || (e.TargetID != "" && e.TargetID != r.hostID) {
			s.fail(r.id, "unauthorized", "Only guests can request a snapshot from the host")
			return
		}
		e.TargetID = r.hostID
	} else {
		if !s.peer.isHost() || e.TargetID == r.hostID {
			s.fail(r.id, "unauthorized", "Only the host can send snapshot chunks to guests")
			return
		}
		if e.TargetID == "" {
			s.fail(r.id, "bad_message", "Snapshot chunk requires a targetId")
			return
		}
	}
	target := r.peers[e.TargetID]
	if target == nil || target.session == nil {
		s.fail(r.id, "bad_message", "Snapshot recipient is unavailable")
		return
	}
	target.session.send(e)
}
