package room

import (
	"strings"
	"time"
	"unicode/utf8"

	p "github.com/vrcnoobb/vrccollab/server/internal/protocol"
)

const (
	maxChatRunes      = 1000
	maxPingLabelRunes = 120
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
	case *p.ScenePingPayload:
		claimedID = v.PeerID
	case *p.ChatMessagePayload:
		claimedID = v.PeerID
	case *p.Av3SyncPayload:
		claimedID = v.PeerID
	case *p.VpmManifestPayload:
		claimedID = v.PeerID
	case *p.AssetNeedPayload:
		claimedID = v.RequesterPeerID
	case *p.SnapshotRequestPayload:
		claimedID = v.RequesterPeerID
	}
	if claimedID != "" && claimedID != e.SenderID {
		s.fail(r.id, "unauthorized", "Peer ID does not match session")
		return
	}

	switch {
	case p.IsMutation(e.Type):
		if !who.canEdit() {
			s.fail(r.id, "read_only", "Read-only viewer cannot send edits")
			return
		}
		e.TargetID = ""
		e = r.history.append(e)
		r.broadcast(who, e)
		s.send(p.Control(p.OpAck, r.id, p.OpAckPayload{Seq: e.Seq}))
	case p.IsPresence(e.Type):
		if sl, ok := dto.(*p.SoftLockPayload); ok && sl.Locked && !who.canEdit() {
			s.fail(r.id, "read_only", "Read-only viewer cannot acquire locks")
			return
		}
		if cm, ok := dto.(*p.ChatMessagePayload); ok {
			trimmed := strings.TrimSpace(cm.Text)
			if trimmed == "" || utf8.RuneCountInString(trimmed) > maxChatRunes {
				s.fail(r.id, "bad_message", "Chat message must be 1..1000 characters")
				return
			}
		}
		if sp, ok := dto.(*p.ScenePingPayload); ok {
			if utf8.RuneCountInString(sp.Label) > maxPingLabelRunes {
				s.fail(r.id, "bad_message", "Ping label is too long")
				return
			}
		}
		if av, ok := dto.(*p.Av3SyncPayload); ok {
			if (av.Action == "state" || av.Action == "reset") && !who.canEdit() {
				s.fail(r.id, "read_only", "Read-only viewer cannot drive AV3 Emulator parameters")
				return
			}
			if e.TargetID != "" {
				s.unicast(e)
				return
			}
		}
		e.TargetID = ""
		r.broadcast(who, e)
	case p.IsRoutedSync(e.Type):
		if e.Type == p.AssetNeed && e.TargetID == "" {
			e.TargetID = r.hostID
		}
		if e.TargetID == "" {
			r.broadcast(who, e)
		} else {
			s.unicast(e)
		}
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
	s.unicast(e)
}

func (s *Session) unicast(e p.Envelope) {
	r := s.peer.room
	target := r.peers[e.TargetID]
	if target == nil || target.session == nil {
		s.fail(r.id, "bad_message", "Recipient is unavailable")
		return
	}
	target.session.send(e)
}
