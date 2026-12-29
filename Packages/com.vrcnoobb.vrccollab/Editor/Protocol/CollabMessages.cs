using System;
using System.Collections.Generic;
using UnityEngine;

namespace VRCCollab.Editor.Protocol
{
    public static class MessageTypes
    {
        // Control (Client -> Server)
        public const string CreateRoom = "create_room";
        public const string JoinRoom = "join_room";
        public const string ResumeSession = "resume_session";
        public const string LeaveRoom = "leave_room";
        public const string JoinDecision = "join_decision";
        public const string SetPeerPermission = "set_peer_permission";
        public const string KickPeer = "kick_peer";
        public const string RoomSettingsUpdate = "room_settings_update";
        public const string Ping = "ping";

        // Control (Server -> Client)
        public const string RoomCreated = "room_created";
        public const string RoomJoined = "room_joined";
        public const string JoinPending = "join_pending";
        public const string JoinRequest = "join_request";
        public const string PeerPermissionChanged = "peer_permission_changed";
        public const string RoomSettings = "room_settings";
        public const string SessionResumed = "session_resumed";
        public const string PeerJoined = "peer_joined";
        public const string PeerLeft = "peer_left";
        public const string HostStatus = "host_status";
        public const string OpAck = "op_ack";
        public const string Pong = "pong";
        public const string Error = "error";

        // Presence & Communication (Ephemeral)
        public const string PresenceUpdate = "presence_update";
        public const string SoftLock = "soft_lock";
        public const string ScenePing = "scene_ping";
        public const string ChatMessage = "chat_message";
        public const string Av3Sync = "av3_sync";

        // Snapshot (Unicast)
        public const string SnapshotRequest = "snapshot_request";
        public const string SnapshotChunk = "snapshot_chunk";

        // Stage 2: VPM & Asset Sync (Routed, seq = 0)
        public const string VpmManifest = "vpm_manifest";
        public const string AssetManifest = "asset_manifest";
        public const string AssetNeed = "asset_need";
        public const string AssetAvailable = "asset_available";

        // Mutation Operations (Sequenced & Buffered)
        public const string GoCreate = "go_create";
        public const string GoDestroy = "go_destroy";
        public const string GoReparent = "go_reparent";
        public const string GoMeta = "go_meta";
        public const string TransformUpdate = "transform_update";
        public const string ComponentAdd = "component_add";
        public const string ComponentRemove = "component_remove";
        public const string PropertyPatch = "property_patch";
        public const string MaterialPatch = "material_patch";
        public const string AssetUpdated = "asset_updated";
        public const string AssetDeleted = "asset_deleted";
    }

    public static class PeerPermissions
    {
        public const string Host = "host";
        public const string Editor = "editor";
        public const string Viewer = "viewer";
    }

    [Serializable]
    public class Envelope
    {
        public int v = 1;
        public string type = "";
        public string roomId = "";
        public string senderId = "";
        public string targetId = "";
        public long seq;
        public long timestamp;
        public string payload = "{}";

        public static Envelope Create<T>(string type, string roomId, string senderId, T payloadObj, string targetId = "")
        {
            return new Envelope
            {
                v = 1,
                type = type,
                roomId = roomId ?? "",
                senderId = senderId ?? "",
                targetId = targetId ?? "",
                seq = 0,
                timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
                payload = payloadObj != null ? JsonUtility.ToJson(payloadObj) : "{}"
            };
        }
    }

    // ---- Control DTOs ----

    [Serializable]
    public class PeerInfo
    {
        public string peerId = "";
        public string displayName = "";
        public string color = "#4EA1FF";
        public string role = "guest";
        public string permission = "editor";
        public bool online = true;
        public string unityVersion = "";
        public string projectName = "";
    }

    [Serializable]
    public class CreateRoomPayload
    {
        public string displayName = "";
        public string color = "#4EA1FF";
        public string unityVersion = "";
        public string projectName = "";
        public bool requireApproval;
        public string defaultPermission = "editor";
    }

    [Serializable]
    public class RoomCreatedPayload
    {
        public string roomId = "";
        public string peerId = "";
        public string resumeToken = "";
        public string role = "host";
        public string permission = "host";
        public bool requireApproval;
        public string defaultPermission = "editor";
        public long currentSeq;
        public List<PeerInfo> peers = new List<PeerInfo>();
    }

    [Serializable]
    public class JoinRoomPayload
    {
        public string roomId = "";
        public string displayName = "";
        public string color = "#FF6B6B";
        public string unityVersion = "";
        public string projectName = "";
    }

    [Serializable]
    public class RoomJoinedPayload
    {
        public string roomId = "";
        public string peerId = "";
        public string resumeToken = "";
        public string role = "guest";
        public string permission = "editor";
        public bool requireApproval;
        public string defaultPermission = "editor";
        public string hostPeerId = "";
        public long currentSeq;
        public List<PeerInfo> peers = new List<PeerInfo>();
    }

    [Serializable]
    public class JoinPendingPayload
    {
        public string roomId = "";
        public string requestId = "";
        public string message = "";
    }

    [Serializable]
    public class JoinRequestPayload
    {
        public string requestId = "";
        public string displayName = "";
        public string color = "#FF6B6B";
        public string unityVersion = "";
        public string projectName = "";
    }

    [Serializable]
    public class JoinDecisionPayload
    {
        public string requestId = "";
        public bool approved;
        public string permission = "editor";
        public string reason = "";
    }

    [Serializable]
    public class SetPeerPermissionPayload
    {
        public string targetPeerId = "";
        public string permission = "editor";
    }

    [Serializable]
    public class PeerPermissionChangedPayload
    {
        public string peerId = "";
        public string permission = "editor";
    }

    [Serializable]
    public class KickPeerPayload
    {
        public string targetPeerId = "";
        public string reason = "";
    }

    [Serializable]
    public class RoomSettingsPayload
    {
        public bool requireApproval;
        public string defaultPermission = "editor";
    }

    [Serializable]
    public class ResumeSessionPayload
    {
        public string roomId = "";
        public string peerId = "";
        public string resumeToken = "";
        public long lastSeq;
    }

    [Serializable]
    public class SessionResumedPayload
    {
        public string roomId = "";
        public string peerId = "";
        public string role = "";
        public string permission = "editor";
        public bool requireApproval;
        public string defaultPermission = "editor";
        public string hostPeerId = "";
        public long currentSeq;
        public bool needSnapshot;
        public int replayedCount;
        public List<PeerInfo> peers = new List<PeerInfo>();
    }

    [Serializable]
    public class LeaveRoomPayload { }

    [Serializable]
    public class PeerJoinedPayload
    {
        public PeerInfo peer = new PeerInfo();
    }

    [Serializable]
    public class PeerLeftPayload
    {
        public string peerId = "";
        public string reason = "";
    }

    [Serializable]
    public class HostStatusPayload
    {
        public bool online;
        public int graceSeconds;
    }

    [Serializable]
    public class OpAckPayload
    {
        public long seq;
    }

    [Serializable]
    public class PingPongPayload
    {
        public long clientTime;
    }

    [Serializable]
    public class ErrorPayload
    {
        public string code = "";
        public string message = "";
    }

    // ---- Presence & Snapshot DTOs ----

    [Serializable]
    public class PresenceUpdatePayload
    {
        public string peerId = "";
        public string displayName = "";
        public string color = "#4EA1FF";
        public bool hasCamera;
        public float[] camPos = new float[3];
        public float[] camRot = new float[4] { 0, 0, 0, 1 };
        public float[] pivot = new float[3];
        public List<string> selectedNetIds = new List<string>();
        public List<string> selectedAssetGuids = new List<string>();
        public string activeTool = "";
    }

    [Serializable]
    public class SoftLockPayload
    {
        public string peerId = "";
        public string displayName = "";
        public string color = "#4EA1FF";
        public string targetKey = "";
        public string targetLabel = "";
        public bool locked;
        public bool explicitLock;
    }

    [Serializable]
    public class ScenePingPayload
    {
        public string peerId = "";
        public string displayName = "";
        public string color = "#4EA1FF";
        public float[] position = new float[3];
        public string label = "";
        public string targetNetId = "";
    }

    [Serializable]
    public class ChatMessagePayload
    {
        public string peerId = "";
        public string displayName = "";
        public string color = "#4EA1FF";
        public string text = "";
        public bool hasFocusPos;
        public float[] focusPos = new float[3];
        public string focusNetId = "";
        public string focusLabel = "";
    }

    [Serializable]
    public class Av3FloatParamDto
    {
        public string name = "";
        public float value;
    }

    [Serializable]
    public class Av3IntParamDto
    {
        public string name = "";
        public int value;
    }

    [Serializable]
    public class Av3BoolParamDto
    {
        public string name = "";
        public bool value;
    }

    [Serializable]
    public class Av3BuiltinStateDto
    {
        public bool hasBuiltins;
        public int visemeIdx;
        public float voice;
        public int gestureLeftIdx;
        public float gestureLeftWeight;
        public int gestureRightIdx;
        public float gestureRightWeight;
        public float[] velocity = new float[3];
        public float angularY;
        public float upright = 1f;
        public bool grounded = true;
        public bool seated;
        public bool afk;
        public int trackingTypeIdx;
        public bool vrMode;
        public bool muteSelf;
        public bool earmuffs;
        public bool inStation;
        public float avatarHeight;
    }

    [Serializable]
    public class Av3SyncPayload
    {
        public string peerId = "";
        public string displayName = "";
        public string action = "state"; // play_status | request_state | state | reset
        public string emulatorType = ""; // lyuma | gesture_manager | none
        public string avatarKey = "";
        public bool inPlayMode;
        public bool fullSync;
        public List<Av3FloatParamDto> floats = new List<Av3FloatParamDto>();
        public List<Av3IntParamDto> ints = new List<Av3IntParamDto>();
        public List<Av3BoolParamDto> bools = new List<Av3BoolParamDto>();
        public Av3BuiltinStateDto builtins = new Av3BuiltinStateDto();
    }

    [Serializable]
    public class SnapshotRequestPayload
    {
        public string requesterPeerId = "";
        public string sceneName = "";
    }

    [Serializable]
    public class SnapshotChunkPayload
    {
        public string snapshotId = "";
        public long baseSeq;
        public int chunkIndex;
        public int totalChunks;
        public string data = "";
    }

    // ---- Common Object & Property DTOs ----

    [Serializable]
    public class ObjectRefDto
    {
        public string kind = "none"; // none | scene_go | scene_transform | scene_comp | asset
        public string netId = "";
        public string assetGuid = "";
        public long localFileId;
        public string subAssetName = "";
        public string subAssetType = "";

        public bool EqualsRef(ObjectRefDto other)
        {
            if (other == null) return kind == "none";
            return kind == other.kind
                && netId == other.netId
                && assetGuid == other.assetGuid
                && localFileId == other.localFileId
                && subAssetName == other.subAssetName
                && subAssetType == other.subAssetType;
        }
    }

    [Serializable]
    public class PropertyValueDto
    {
        public string path = "";
        public string valueType = ""; // Float|Int|Bool|String|Color|Vector2|Vector3|Vector4|Quaternion|Rect|Bounds|Enum|ObjectRef|ArraySize
        public float floatVal;
        public int intVal;
        public bool boolVal;
        public string strVal = "";
        public float[] vecVal = new float[4];
        public float[] vecVal2 = new float[4];
        public ObjectRefDto refVal = new ObjectRefDto();

        public bool ValueEquals(PropertyValueDto other)
        {
            if (other == null || valueType != other.valueType) return false;
            switch (valueType)
            {
                case "Float":
                    return Mathf.Approximately(floatVal, other.floatVal);
                case "Int":
                case "LayerMask":
                case "Enum":
                case "ArraySize":
                    return intVal == other.intVal;
                case "Bool":
                    return boolVal == other.boolVal;
                case "String":
                case "ManagedRef":
                    return strVal == other.strVal;
                case "Color":
                case "Vector4":
                case "Quaternion":
                case "Rect":
                    return ArrayApproxEqual(vecVal, other.vecVal, 4);
                case "Vector3":
                    return ArrayApproxEqual(vecVal, other.vecVal, 3);
                case "Vector2":
                    return ArrayApproxEqual(vecVal, other.vecVal, 2);
                case "Bounds":
                    return ArrayApproxEqual(vecVal, other.vecVal, 3) && ArrayApproxEqual(vecVal2, other.vecVal2, 3);
                case "ObjectRef":
                    return refVal != null ? refVal.EqualsRef(other.refVal) : (other.refVal == null || other.refVal.kind == "none");
                default:
                    return false;
            }
        }

        private static bool ArrayApproxEqual(float[] a, float[] b, int count)
        {
            if (a == null || b == null || a.Length < count || b.Length < count) return false;
            for (int i = 0; i < count; i++)
            {
                if (Mathf.Abs(a[i] - b[i]) > 1e-5f) return false;
            }
            return true;
        }
    }

    // ---- Scene & Component Mutation DTOs ----

    [Serializable]
    public class ComponentSnapshot
    {
        public string compNetId = "";
        public string typeName = "";
        public List<PropertyValueDto> properties = new List<PropertyValueDto>();
    }

    [Serializable]
    public class GoCreatePayload
    {
        public string netId = "";
        public string parentNetId = "";
        public string name = "";
        public bool activeSelf = true;
        public string tag = "Untagged";
        public int layer;
        public int siblingIndex;
        public float[] localPos = new float[3];
        public float[] localRot = new float[4] { 0, 0, 0, 1 };
        public float[] localScale = new float[3] { 1, 1, 1 };
        public string prefabAssetGuid = "";
        public List<ComponentSnapshot> components = new List<ComponentSnapshot>();
    }

    [Serializable]
    public class GoDestroyPayload
    {
        public string netId = "";
    }

    [Serializable]
    public class GoReparentPayload
    {
        public string netId = "";
        public string newParentNetId = "";
        public int siblingIndex;
        public float[] localPos = new float[3];
        public float[] localRot = new float[4] { 0, 0, 0, 1 };
        public float[] localScale = new float[3] { 1, 1, 1 };
    }

    [Serializable]
    public class GoMetaPayload
    {
        public string netId = "";
        public string name = "";
        public bool activeSelf = true;
        public string tag = "Untagged";
        public int layer;
        public int siblingIndex;
    }

    [Serializable]
    public class TransformItemDto
    {
        public string netId = "";
        public float[] localPos = new float[3];
        public float[] localRot = new float[4] { 0, 0, 0, 1 };
        public float[] localScale = new float[3] { 1, 1, 1 };
    }

    [Serializable]
    public class TransformUpdatePayload
    {
        public List<TransformItemDto> items = new List<TransformItemDto>();
    }

    [Serializable]
    public class ComponentAddPayload
    {
        public string goNetId = "";
        public string compNetId = "";
        public string typeName = "";
        public List<PropertyValueDto> properties = new List<PropertyValueDto>();
    }

    [Serializable]
    public class ComponentRemovePayload
    {
        public string goNetId = "";
        public string compNetId = "";
    }

    [Serializable]
    public class PropertyPatchPayload
    {
        public ObjectRefDto target = new ObjectRefDto();
        public string componentType = "";
        public List<PropertyValueDto> changes = new List<PropertyValueDto>();
    }

    // ---- Material Mutation DTOs (lilToon & Poiyomi optimized) ----

    [Serializable]
    public class StringKV
    {
        public string key = "";
        public string value = "";
    }

    [Serializable]
    public class MaterialFloatProp
    {
        public string name = "";
        public float value;
    }

    [Serializable]
    public class MaterialIntProp
    {
        public string name = "";
        public int value;
    }

    [Serializable]
    public class MaterialColorProp
    {
        public string name = "";
        public float[] value = new float[4] { 1, 1, 1, 1 };
    }

    [Serializable]
    public class MaterialVectorProp
    {
        public string name = "";
        public float[] value = new float[4];
    }

    [Serializable]
    public class MaterialTextureProp
    {
        public string name = "";
        public string assetGuid = "";
        public long localFileId;
        public float[] scale = new float[2] { 1, 1 };
        public float[] offset = new float[2] { 0, 0 };
    }

    [Serializable]
    public class MaterialPatchPayload
    {
        public string assetGuid = "";
        public string assetPath = "";
        public string shaderName = "";
        public int renderQueue = -1;
        public bool enableInstancing;
        public bool doubleSidedGI;
        public bool fullSync;
        public List<string> enabledKeywords = new List<string>();
        public List<string> disabledKeywords = new List<string>();
        public List<StringKV> overrideTags = new List<StringKV>();
        public List<MaterialFloatProp> floats = new List<MaterialFloatProp>();
        public List<MaterialIntProp> ints = new List<MaterialIntProp>();
        public List<MaterialColorProp> colors = new List<MaterialColorProp>();
        public List<MaterialVectorProp> vectors = new List<MaterialVectorProp>();
        public List<MaterialTextureProp> textures = new List<MaterialTextureProp>();
    }

    // ---- Full Scene Snapshot DTO ----

    [Serializable]
    public class SceneSnapshotPayload
    {
        public string sceneName = "";
        public List<GoCreatePayload> objects = new List<GoCreatePayload>();
        public List<MaterialPatchPayload> materials = new List<MaterialPatchPayload>();
    }

    // ---- Stage 2: VPM Compatibility & Asset Sync DTOs ----

    [Serializable]
    public class VpmPackageDto
    {
        public string name = "";
        public string version = "";
    }

    [Serializable]
    public class VpmManifestPayload
    {
        public string peerId = "";
        public string unityVersion = "";
        public List<VpmPackageDto> packages = new List<VpmPackageDto>();
        public List<string> detectedShaders = new List<string>();
        public List<string> vpmRepoUrls = new List<string>();
    }

    [Serializable]
    public class AssetEntryDto
    {
        public string path = "";
        public string guid = "";
        public string sha256 = "";
        public long size;
        public string metaSha256 = "";
        public long metaSize;
    }

    [Serializable]
    public class AssetManifestPayload
    {
        public string manifestId = "";
        public string scopeLabel = "";
        public int chunkIndex;
        public int totalChunks;
        public List<AssetEntryDto> entries = new List<AssetEntryDto>();
    }

    [Serializable]
    public class AssetNeedPayload
    {
        public string manifestId = "";
        public string requesterPeerId = "";
        public List<string> hashes = new List<string>();
    }

    [Serializable]
    public class AssetAvailablePayload
    {
        public string manifestId = "";
        public List<string> uploadedHashes = new List<string>();
        public List<string> failedHashes = new List<string>();
        public bool done;
    }

    [Serializable]
    public class AssetUpdatedPayload
    {
        public AssetEntryDto entry = new AssetEntryDto();
    }

    [Serializable]
    public class AssetDeletedPayload
    {
        public string path = "";
        public string guid = "";
    }

    // ---- Math Conversion Helpers ----

    public static class ProtoMath
    {
        public static float Safe(float f) => (float.IsNaN(f) || float.IsInfinity(f)) ? 0f : f;

        public static float[] ToArray(Vector2 v) => new[] { Safe(v.x), Safe(v.y) };
        public static float[] ToArray(Vector3 v) => new[] { Safe(v.x), Safe(v.y), Safe(v.z) };
        public static float[] ToArray(Vector4 v) => new[] { Safe(v.x), Safe(v.y), Safe(v.z), Safe(v.w) };
        public static float[] ToArray(Quaternion q) => new[] { Safe(q.x), Safe(q.y), Safe(q.z), Safe(q.w) };
        public static float[] ToArray(Color c) => new[] { Safe(c.r), Safe(c.g), Safe(c.b), Safe(c.a) };

        public static Vector2 ToVector2(float[] a)
        {
            if (a == null || a.Length < 2) return Vector2.zero;
            return new Vector2(a[0], a[1]);
        }

        public static Vector3 ToVector3(float[] a)
        {
            if (a == null || a.Length < 3) return Vector3.zero;
            return new Vector3(a[0], a[1], a[2]);
        }

        public static Vector4 ToVector4(float[] a)
        {
            if (a == null || a.Length < 4) return Vector4.zero;
            return new Vector4(a[0], a[1], a[2], a[3]);
        }

        public static Quaternion ToQuaternion(float[] a)
        {
            if (a == null || a.Length < 4) return Quaternion.identity;
            var q = new Quaternion(a[0], a[1], a[2], a[3]);
            return (q.x == 0f && q.y == 0f && q.z == 0f && q.w == 0f) ? Quaternion.identity : q;
        }

        public static Color ToColor(float[] a)
        {
            if (a == null || a.Length < 4) return Color.white;
            return new Color(a[0], a[1], a[2], a[3]);
        }
    }
}
