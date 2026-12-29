// Package protocol defines the Unity-compatible VRCCollab v1 wire format.
package protocol

import (
	"encoding/json"
	"time"
)

const Version = 1

const (
	CreateRoom            = "create_room"
	RoomCreated           = "room_created"
	JoinRoom              = "join_room"
	RoomJoined            = "room_joined"
	JoinPending           = "join_pending"
	JoinRequest           = "join_request"
	JoinDecision          = "join_decision"
	SetPeerPermission     = "set_peer_permission"
	PeerPermissionChanged = "peer_permission_changed"
	KickPeer              = "kick_peer"
	RoomSettingsUpdate    = "room_settings_update"
	RoomSettings          = "room_settings"
	ResumeSession         = "resume_session"
	SessionResumed        = "session_resumed"
	LeaveRoom             = "leave_room"
	PeerJoined            = "peer_joined"
	PeerLeft              = "peer_left"
	HostStatus            = "host_status"
	OpAck                 = "op_ack"
	Ping                  = "ping"
	Pong                  = "pong"
	Error                 = "error"
	PresenceUpdate        = "presence_update"
	SoftLock              = "soft_lock"
	ScenePing             = "scene_ping"
	ChatMessage           = "chat_message"
	Av3Sync               = "av3_sync"
	SnapshotRequest       = "snapshot_request"
	SnapshotChunk         = "snapshot_chunk"
	VpmManifest           = "vpm_manifest"
	AssetManifest         = "asset_manifest"
	AssetNeed             = "asset_need"
	AssetAvailable        = "asset_available"
	AssetUpdated          = "asset_updated"
	AssetDeleted          = "asset_deleted"
	GoCreate              = "go_create"
	GoDestroy             = "go_destroy"
	GoReparent            = "go_reparent"
	GoMeta                = "go_meta"
	TransformUpdate       = "transform_update"
	ComponentAdd          = "component_add"
	ComponentRemove       = "component_remove"
	PropertyPatch         = "property_patch"
	MaterialPatch         = "material_patch"
)

const (
	PermHost   = "host"
	PermEditor = "editor"
	PermViewer = "viewer"
)

func IsControl(t string) bool {
	switch t {
	case CreateRoom, RoomCreated, JoinRoom, RoomJoined, JoinPending, JoinRequest, JoinDecision,
		SetPeerPermission, PeerPermissionChanged, KickPeer, RoomSettingsUpdate, RoomSettings,
		ResumeSession, SessionResumed, LeaveRoom, PeerJoined, PeerLeft, HostStatus, OpAck, Ping, Pong, Error:
		return true
	}
	return false
}

func IsPresence(t string) bool {
	return t == PresenceUpdate || t == SoftLock || t == ScenePing || t == ChatMessage || t == Av3Sync
}
func IsSnapshot(t string) bool { return t == SnapshotRequest || t == SnapshotChunk }
func IsRoutedSync(t string) bool {
	switch t {
	case VpmManifest, AssetManifest, AssetNeed, AssetAvailable:
		return true
	}
	return false
}

func IsMutation(t string) bool {
	switch t {
	case GoCreate, GoDestroy, GoReparent, GoMeta, TransformUpdate,
		ComponentAdd, ComponentRemove, PropertyPatch, MaterialPatch, AssetUpdated, AssetDeleted:
		return true
	}
	return false
}

type Envelope struct {
	V         int    `json:"v"`
	Type      string `json:"type"`
	RoomID    string `json:"roomId"`
	SenderID  string `json:"senderId"`
	TargetID  string `json:"targetId"`
	Seq       int64  `json:"seq"`
	Timestamp int64  `json:"timestamp"`
	Payload   string `json:"payload"`
}

// Control constructs relay-generated messages. Only the fixed control DTOs
// below are used here, so marshaling cannot encounter unsupported values.
func Control(t, roomID string, payload any) Envelope {
	data, err := json.Marshal(payload)
	if err != nil {
		panic(err)
	}
	return Envelope{V: Version, Type: t, RoomID: roomID, Timestamp: time.Now().UnixMilli(), Payload: string(data)}
}

type PeerProfile struct {
	DisplayName  string `json:"displayName"`
	Color        string `json:"color"`
	UnityVersion string `json:"unityVersion"`
	ProjectName  string `json:"projectName"`
}

type CreateRoomPayload struct {
	PeerProfile
	RequireApproval   bool   `json:"requireApproval,omitempty"`
	DefaultPermission string `json:"defaultPermission,omitempty"`
}

type PeerInfo struct {
	PeerID string `json:"peerId"`
	PeerProfile
	Role       string `json:"role"`
	Permission string `json:"permission"`
	Online     bool   `json:"online"`
}

type RoomCreatedPayload struct {
	RoomID            string     `json:"roomId"`
	PeerID            string     `json:"peerId"`
	ResumeToken       string     `json:"resumeToken"`
	Role              string     `json:"role"`
	Permission        string     `json:"permission"`
	RequireApproval   bool       `json:"requireApproval"`
	DefaultPermission string     `json:"defaultPermission"`
	CurrentSeq        int64      `json:"currentSeq"`
	Peers             []PeerInfo `json:"peers"`
}

type JoinRoomPayload struct {
	RoomID string `json:"roomId"`
	PeerProfile
}

type RoomJoinedPayload struct {
	RoomCreatedPayload
	HostPeerID string `json:"hostPeerId"`
}

type JoinPendingPayload struct {
	RoomID    string `json:"roomId"`
	RequestID string `json:"requestId"`
	Message   string `json:"message"`
}

type JoinRequestPayload struct {
	RequestID string `json:"requestId"`
	PeerProfile
}

type JoinDecisionPayload struct {
	RequestID  string `json:"requestId"`
	Approved   bool   `json:"approved"`
	Permission string `json:"permission"`
	Reason     string `json:"reason"`
}

type SetPeerPermissionPayload struct {
	TargetPeerID string `json:"targetPeerId"`
	Permission   string `json:"permission"`
}

type PeerPermissionChangedPayload struct {
	PeerID     string `json:"peerId"`
	Permission string `json:"permission"`
}

type KickPeerPayload struct {
	TargetPeerID string `json:"targetPeerId"`
	Reason       string `json:"reason"`
}

type RoomSettingsPayload struct {
	RequireApproval   bool   `json:"requireApproval"`
	DefaultPermission string `json:"defaultPermission"`
}

type ResumeSessionPayload struct {
	RoomID      string `json:"roomId"`
	PeerID      string `json:"peerId"`
	ResumeToken string `json:"resumeToken"`
	LastSeq     int64  `json:"lastSeq"`
}

type SessionResumedPayload struct {
	RoomID            string     `json:"roomId"`
	PeerID            string     `json:"peerId"`
	Role              string     `json:"role"`
	Permission        string     `json:"permission"`
	RequireApproval   bool       `json:"requireApproval"`
	DefaultPermission string     `json:"defaultPermission"`
	HostPeerID        string     `json:"hostPeerId"`
	CurrentSeq        int64      `json:"currentSeq"`
	NeedSnapshot      bool       `json:"needSnapshot"`
	ReplayedCount     int        `json:"replayedCount"`
	Peers             []PeerInfo `json:"peers"`
}

type LeaveRoomPayload struct{}
type PeerJoinedPayload struct {
	Peer PeerInfo `json:"peer"`
}
type PeerLeftPayload struct {
	PeerID string `json:"peerId"`
	Reason string `json:"reason"`
}
type HostStatusPayload struct {
	Online       bool `json:"online"`
	GraceSeconds int  `json:"graceSeconds"`
}
type OpAckPayload struct {
	Seq int64 `json:"seq"`
}
type PingPayload struct {
	ClientTime int64 `json:"clientTime"`
}
type PongPayload = PingPayload
type ErrorPayload struct {
	Code    string `json:"code"`
	Message string `json:"message"`
}

type PresenceUpdatePayload struct {
	PeerID             string     `json:"peerId"`
	DisplayName        string     `json:"displayName"`
	Color              string     `json:"color"`
	HasCamera          bool       `json:"hasCamera"`
	CamPos             [3]float64 `json:"camPos"`
	CamRot             [4]float64 `json:"camRot"`
	Pivot              [3]float64 `json:"pivot"`
	SelectedNetIDs     []string   `json:"selectedNetIds"`
	SelectedAssetGUIDs []string   `json:"selectedAssetGuids"`
	ActiveTool         string     `json:"activeTool"`
}

type SoftLockPayload struct {
	PeerID       string `json:"peerId"`
	DisplayName  string `json:"displayName"`
	Color        string `json:"color"`
	TargetKey    string `json:"targetKey"`
	TargetLabel  string `json:"targetLabel,omitempty"`
	Locked       bool   `json:"locked"`
	ExplicitLock bool   `json:"explicitLock,omitempty"`
}

type ScenePingPayload struct {
	PeerID      string     `json:"peerId"`
	DisplayName string     `json:"displayName"`
	Color       string     `json:"color"`
	Position    [3]float64 `json:"position"`
	Label       string     `json:"label,omitempty"`
	TargetNetID string     `json:"targetNetId,omitempty"`
}

type ChatMessagePayload struct {
	PeerID      string     `json:"peerId"`
	DisplayName string     `json:"displayName"`
	Color       string     `json:"color"`
	Text        string     `json:"text"`
	HasFocusPos bool       `json:"hasFocusPos,omitempty"`
	FocusPos    [3]float64 `json:"focusPos,omitempty"`
	FocusNetID  string     `json:"focusNetId,omitempty"`
	FocusLabel  string     `json:"focusLabel,omitempty"`
}

type Av3FloatParamDto struct {
	Name  string  `json:"name"`
	Value float64 `json:"value"`
}

type Av3IntParamDto struct {
	Name  string `json:"name"`
	Value int    `json:"value"`
}

type Av3BoolParamDto struct {
	Name  string `json:"name"`
	Value bool   `json:"value"`
}

type Av3BuiltinStateDto struct {
	HasBuiltins        bool      `json:"hasBuiltins,omitempty"`
	VisemeIdx          int       `json:"visemeIdx,omitempty"`
	Voice              float64   `json:"voice,omitempty"`
	GestureLeftIdx     int       `json:"gestureLeftIdx,omitempty"`
	GestureLeftWeight  float64   `json:"gestureLeftWeight,omitempty"`
	GestureRightIdx    int       `json:"gestureRightIdx,omitempty"`
	GestureRightWeight float64   `json:"gestureRightWeight,omitempty"`
	Velocity           []float64 `json:"velocity,omitempty"`
	AngularY           float64   `json:"angularY,omitempty"`
	Upright            float64   `json:"upright,omitempty"`
	Grounded           bool      `json:"grounded,omitempty"`
	Seated             bool      `json:"seated,omitempty"`
	Afk                bool      `json:"afk,omitempty"`
	TrackingTypeIdx    int       `json:"trackingTypeIdx,omitempty"`
	VrMode             bool      `json:"vrMode,omitempty"`
	MuteSelf           bool      `json:"muteSelf,omitempty"`
	Earmuffs           bool      `json:"earmuffs,omitempty"`
	InStation          bool      `json:"inStation,omitempty"`
	AvatarHeight       float64   `json:"avatarHeight,omitempty"`
}

type Av3SyncPayload struct {
	PeerID       string             `json:"peerId"`
	DisplayName  string             `json:"displayName,omitempty"`
	Action       string             `json:"action"`
	EmulatorType string             `json:"emulatorType,omitempty"`
	AvatarKey    string             `json:"avatarKey,omitempty"`
	InPlayMode   bool               `json:"inPlayMode,omitempty"`
	FullSync     bool               `json:"fullSync,omitempty"`
	Floats       []Av3FloatParamDto `json:"floats,omitempty"`
	Ints         []Av3IntParamDto   `json:"ints,omitempty"`
	Bools        []Av3BoolParamDto  `json:"bools,omitempty"`
	Builtins     Av3BuiltinStateDto `json:"builtins,omitempty"`
}

type SnapshotRequestPayload struct {
	RequesterPeerID string `json:"requesterPeerId"`
	SceneName       string `json:"sceneName"`
}
type SnapshotChunkPayload struct {
	SnapshotID  string `json:"snapshotId"`
	BaseSeq     int64  `json:"baseSeq"`
	ChunkIndex  int    `json:"chunkIndex"`
	TotalChunks int    `json:"totalChunks"`
	Data        string `json:"data"`
}

type ObjectRefDto struct {
	Kind        string `json:"kind"`
	NetID       string `json:"netId"`
	AssetGUID   string `json:"assetGuid"`
	LocalFileID int64  `json:"localFileId"`
}
type PropertyValueDto struct {
	Path      string       `json:"path"`
	ValueType string       `json:"valueType"`
	FloatVal  float64      `json:"floatVal"`
	IntVal    int64        `json:"intVal"`
	BoolVal   bool         `json:"boolVal"`
	StrVal    string       `json:"strVal"`
	VecVal    [4]float64   `json:"vecVal"`
	VecVal2   [4]float64   `json:"vecVal2"`
	RefVal    ObjectRefDto `json:"refVal"`
}
type TransformItem struct {
	NetID      string     `json:"netId"`
	LocalPos   [3]float64 `json:"localPos"`
	LocalRot   [4]float64 `json:"localRot"`
	LocalScale [3]float64 `json:"localScale"`
}
type GoCreatePayload struct {
	TransformItem
	ParentNetID     string                `json:"parentNetId"`
	Name            string                `json:"name"`
	ActiveSelf      bool                  `json:"activeSelf"`
	Tag             string                `json:"tag"`
	Layer           int                   `json:"layer"`
	SiblingIndex    int                   `json:"siblingIndex"`
	PrefabAssetGUID string                `json:"prefabAssetGuid"`
	Components      []ComponentAddPayload `json:"components"`
}
type GoDestroyPayload struct {
	NetID string `json:"netId"`
}
type GoReparentPayload struct {
	TransformItem
	NewParentNetID string `json:"newParentNetId"`
	SiblingIndex   int    `json:"siblingIndex"`
}
type GoMetaPayload struct {
	NetID        string `json:"netId"`
	Name         string `json:"name"`
	ActiveSelf   bool   `json:"activeSelf"`
	Tag          string `json:"tag"`
	Layer        int    `json:"layer"`
	SiblingIndex int    `json:"siblingIndex"`
}
type TransformUpdatePayload struct {
	Items []TransformItem `json:"items"`
}
type ComponentAddPayload struct {
	GoNetID    string             `json:"goNetId"`
	CompNetID  string             `json:"compNetId"`
	TypeName   string             `json:"typeName"`
	Properties []PropertyValueDto `json:"properties"`
}
type ComponentRemovePayload struct {
	GoNetID   string `json:"goNetId"`
	CompNetID string `json:"compNetId"`
}
type PropertyPatchPayload struct {
	Target        ObjectRefDto       `json:"target"`
	ComponentType string             `json:"componentType"`
	Changes       []PropertyValueDto `json:"changes"`
}
type MaterialPatchPayload struct {
	AssetGUID        string                      `json:"assetGuid"`
	AssetPath        string                      `json:"assetPath"`
	ShaderName       string                      `json:"shaderName"`
	RenderQueue      int                         `json:"renderQueue"`
	EnableInstancing bool                        `json:"enableInstancing"`
	DoubleSidedGI    bool                        `json:"doubleSidedGI"`
	FullSync         bool                        `json:"fullSync"`
	EnabledKeywords  []string                    `json:"enabledKeywords"`
	DisabledKeywords []string                    `json:"disabledKeywords"`
	OverrideTags     []OverrideTag               `json:"overrideTags"`
	Floats           []MaterialValue[float64]    `json:"floats"`
	Ints             []MaterialValue[int64]      `json:"ints"`
	Colors           []MaterialValue[[4]float64] `json:"colors"`
	Vectors          []MaterialValue[[4]float64] `json:"vectors"`
	Textures         []Texture                   `json:"textures"`
}
type OverrideTag struct {
	Key   string `json:"key"`
	Value string `json:"value"`
}
type MaterialValue[T any] struct {
	Name  string `json:"name"`
	Value T      `json:"value"`
}
type Texture struct {
	Name        string     `json:"name"`
	AssetGUID   string     `json:"assetGuid"`
	LocalFileID int64      `json:"localFileId"`
	Scale       [2]float64 `json:"scale"`
	Offset      [2]float64 `json:"offset"`
}

type VpmPackageDto struct {
	Name    string `json:"name"`
	Version string `json:"version"`
}

type VpmManifestPayload struct {
	PeerID          string          `json:"peerId"`
	UnityVersion    string          `json:"unityVersion"`
	Packages        []VpmPackageDto `json:"packages"`
	DetectedShaders []string        `json:"detectedShaders"`
}

type AssetEntryDto struct {
	Path       string `json:"path"`
	GUID       string `json:"guid"`
	SHA256     string `json:"sha256"`
	Size       int64  `json:"size"`
	MetaSHA256 string `json:"metaSha256"`
	MetaSize   int64  `json:"metaSize"`
}

type AssetManifestPayload struct {
	ManifestID  string          `json:"manifestId"`
	ScopeLabel  string          `json:"scopeLabel"`
	ChunkIndex  int             `json:"chunkIndex"`
	TotalChunks int             `json:"totalChunks"`
	Entries     []AssetEntryDto `json:"entries"`
}

type AssetNeedPayload struct {
	ManifestID      string   `json:"manifestId"`
	RequesterPeerID string   `json:"requesterPeerId"`
	Hashes          []string `json:"hashes"`
}

type AssetAvailablePayload struct {
	ManifestID     string   `json:"manifestId"`
	UploadedHashes []string `json:"uploadedHashes"`
	FailedHashes   []string `json:"failedHashes"`
	Done           bool     `json:"done"`
}

type AssetUpdatedPayload struct {
	Entry AssetEntryDto `json:"entry"`
}

type AssetDeletedPayload struct {
	Path string `json:"path"`
	GUID string `json:"guid"`
}
