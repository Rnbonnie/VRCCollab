package protocol

import (
	"encoding/json"
	"strings"
	"unicode/utf8"
)

// DecodeClient checks the envelope and the payload's wire types. Relayed
// messages retain the original payload string, including numeric precision.
func DecodeClient(data []byte) (Envelope, any, bool) {
	var e Envelope
	if !utf8.Valid(data) || json.Unmarshal(data, &e) != nil || e.V != Version ||
		(e.RoomID == "" && e.Type != CreateRoom && e.Type != Ping) ||
		!strings.HasPrefix(strings.TrimSpace(e.Payload), "{") {
		return e, nil, false
	}

	var dto any
	switch e.Type {
	case CreateRoom:
		dto = new(CreateRoomPayload)
	case JoinRoom:
		dto = new(JoinRoomPayload)
	case ResumeSession:
		dto = new(ResumeSessionPayload)
	case LeaveRoom:
		dto = new(LeaveRoomPayload)
	case JoinDecision:
		dto = new(JoinDecisionPayload)
	case SetPeerPermission:
		dto = new(SetPeerPermissionPayload)
	case KickPeer:
		dto = new(KickPeerPayload)
	case RoomSettingsUpdate:
		dto = new(RoomSettingsPayload)
	case Ping:
		dto = new(PingPayload)
	case PresenceUpdate:
		dto = new(PresenceUpdatePayload)
	case SoftLock:
		dto = new(SoftLockPayload)
	case ScenePing:
		dto = new(ScenePingPayload)
	case ChatMessage:
		dto = new(ChatMessagePayload)
	case Av3Sync:
		dto = new(Av3SyncPayload)
	case SnapshotRequest:
		dto = new(SnapshotRequestPayload)
	case SnapshotChunk:
		dto = new(SnapshotChunkPayload)
	case VpmManifest:
		dto = new(VpmManifestPayload)
	case AssetManifest:
		dto = new(AssetManifestPayload)
	case AssetNeed:
		dto = new(AssetNeedPayload)
	case AssetAvailable:
		dto = new(AssetAvailablePayload)
	case AssetUpdated:
		dto = new(AssetUpdatedPayload)
	case AssetDeleted:
		dto = new(AssetDeletedPayload)
	case GoCreate:
		dto = new(GoCreatePayload)
	case GoDestroy:
		dto = new(GoDestroyPayload)
	case GoReparent:
		dto = new(GoReparentPayload)
	case GoMeta:
		dto = new(GoMetaPayload)
	case TransformUpdate:
		dto = new(TransformUpdatePayload)
	case ComponentAdd:
		dto = new(ComponentAddPayload)
	case ComponentRemove:
		dto = new(ComponentRemovePayload)
	case PropertyPatch:
		dto = new(PropertyPatchPayload)
	case MaterialPatch:
		dto = new(MaterialPatchPayload)
	default:
		return e, nil, false
	}
	return e, dto, json.Unmarshal([]byte(e.Payload), dto) == nil
}
