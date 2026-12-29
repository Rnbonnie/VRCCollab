using System;
using UnityEditor;
using UnityEngine;

namespace VRCCollab.Editor.Core
{
    public static class CollabSettings
    {
        private const string PrefPrefix = "VRCCollab.";
        private const string SessionPrefix = "VRCCollab.Session.";

        private static readonly string[] DefaultPalette =
        {
            "#4EA1FF", "#FF6B6B", "#51CF66", "#FCC419",
            "#CC5DE8", "#22B8CF", "#FF922B", "#F06595"
        };

        // ---- Persistent EditorPrefs ----

        public static string ServerUrl
        {
            get => EditorPrefs.GetString(PrefPrefix + "ServerUrl", "ws://127.0.0.1:8765/ws");
            set => EditorPrefs.SetString(PrefPrefix + "ServerUrl", value ?? "ws://127.0.0.1:8765/ws");
        }

        public static string DisplayName
        {
            get => EditorPrefs.GetString(PrefPrefix + "DisplayName", Environment.UserName);
            set => EditorPrefs.SetString(PrefPrefix + "DisplayName", string.IsNullOrWhiteSpace(value) ? "Creator" : value.Trim());
        }

        public static string PeerColorHex
        {
            get
            {
                string val = EditorPrefs.GetString(PrefPrefix + "PeerColorHex", "");
                if (string.IsNullOrEmpty(val))
                {
                    int idx = Mathf.Abs(Environment.UserName.GetHashCode()) % DefaultPalette.Length;
                    val = DefaultPalette[idx];
                    EditorPrefs.SetString(PrefPrefix + "PeerColorHex", val);
                }
                return val;
            }
            set => EditorPrefs.SetString(PrefPrefix + "PeerColorHex", value ?? "#4EA1FF");
        }

        public static Color PeerColor
        {
            get => ColorUtility.TryParseHtmlString(PeerColorHex, out var c) ? c : new Color(0.31f, 0.63f, 1f);
            set => PeerColorHex = "#" + ColorUtility.ToHtmlStringRGB(value);
        }

        public static bool AutoReconnectOnDomainReload
        {
            get => EditorPrefs.GetBool(PrefPrefix + "AutoReconnect", true);
            set => EditorPrefs.SetBool(PrefPrefix + "AutoReconnect", value);
        }

        public static bool SyncHierarchy
        {
            get => EditorPrefs.GetBool(PrefPrefix + "SyncHierarchy", true);
            set => EditorPrefs.SetBool(PrefPrefix + "SyncHierarchy", value);
        }

        public static bool SyncTransforms
        {
            get => EditorPrefs.GetBool(PrefPrefix + "SyncTransforms", true);
            set => EditorPrefs.SetBool(PrefPrefix + "SyncTransforms", value);
        }

        public static bool SyncProperties
        {
            get => EditorPrefs.GetBool(PrefPrefix + "SyncProperties", true);
            set => EditorPrefs.SetBool(PrefPrefix + "SyncProperties", value);
        }

        public static bool SyncMaterials
        {
            get => EditorPrefs.GetBool(PrefPrefix + "SyncMaterials", true);
            set => EditorPrefs.SetBool(PrefPrefix + "SyncMaterials", value);
        }

        public static bool AutoSaveMaterials
        {
            get => EditorPrefs.GetBool(PrefPrefix + "AutoSaveMaterials", true);
            set => EditorPrefs.SetBool(PrefPrefix + "AutoSaveMaterials", value);
        }

        public static bool SyncAv3Emulator
        {
            get => EditorPrefs.GetBool(PrefPrefix + "SyncAv3Emulator", true);
            set => EditorPrefs.SetBool(PrefPrefix + "SyncAv3Emulator", value);
        }

        public static bool AutoFollowPlayMode
        {
            get => EditorPrefs.GetBool(PrefPrefix + "AutoFollowPlayMode", false);
            set => EditorPrefs.SetBool(PrefPrefix + "AutoFollowPlayMode", value);
        }

        public static bool AutoSyncAssetsOnJoin
        {
            get => EditorPrefs.GetBool(PrefPrefix + "AutoSyncAssetsOnJoin", true);
            set => EditorPrefs.SetBool(PrefPrefix + "AutoSyncAssetsOnJoin", value);
        }

        public static bool LiveAssetFileSync
        {
            get => EditorPrefs.GetBool(PrefPrefix + "LiveAssetFileSync", true);
            set => EditorPrefs.SetBool(PrefPrefix + "LiveAssetFileSync", value);
        }

        public static bool ShowSceneGizmos
        {
            get => EditorPrefs.GetBool(PrefPrefix + "ShowSceneGizmos", true);
            set => EditorPrefs.SetBool(PrefPrefix + "ShowSceneGizmos", value);
        }

        public static bool ShowHierarchyBadges
        {
            get => EditorPrefs.GetBool(PrefPrefix + "ShowHierarchyBadges", true);
            set => EditorPrefs.SetBool(PrefPrefix + "ShowHierarchyBadges", value);
        }

        public static bool AutoSoftLockOnSelect
        {
            get => EditorPrefs.GetBool(PrefPrefix + "AutoSoftLockOnSelect", true);
            set => EditorPrefs.SetBool(PrefPrefix + "AutoSoftLockOnSelect", value);
        }

        public static bool ShowInspectorLockBanner
        {
            get => EditorPrefs.GetBool(PrefPrefix + "ShowInspectorLockBanner", true);
            set => EditorPrefs.SetBool(PrefPrefix + "ShowInspectorLockBanner", value);
        }

        public static bool HostRequireApproval
        {
            get => EditorPrefs.GetBool(PrefPrefix + "HostRequireApproval", false);
            set => EditorPrefs.SetBool(PrefPrefix + "HostRequireApproval", value);
        }

        public static bool HostDefaultReadOnly
        {
            get => EditorPrefs.GetBool(PrefPrefix + "HostDefaultReadOnly", false);
            set => EditorPrefs.SetBool(PrefPrefix + "HostDefaultReadOnly", value);
        }

        public static float TransformSendRateHz
        {
            get => EditorPrefs.GetFloat(PrefPrefix + "TransformRateHz", 25f);
            set => EditorPrefs.SetFloat(PrefPrefix + "TransformRateHz", Mathf.Clamp(value, 5f, 60f));
        }

        public static float MaterialPollRateHz
        {
            get => EditorPrefs.GetFloat(PrefPrefix + "MaterialPollRateHz", 12f);
            set => EditorPrefs.SetFloat(PrefPrefix + "MaterialPollRateHz", Mathf.Clamp(value, 2f, 30f));
        }

        // ---- Built-in Local Relay Server Prefs ----

        public static int LocalRelayPort
        {
            get => EditorPrefs.GetInt(PrefPrefix + "LocalRelayPort", 8765);
            set => EditorPrefs.SetInt(PrefPrefix + "LocalRelayPort", Mathf.Clamp(value, 1024, 65535));
        }

        public static bool LocalRelayBindAll
        {
            get => EditorPrefs.GetBool(PrefPrefix + "LocalRelayBindAll", true);
            set => EditorPrefs.SetBool(PrefPrefix + "LocalRelayBindAll", value);
        }

        public static string LocalRelayBinaryPath
        {
            get => EditorPrefs.GetString(PrefPrefix + "LocalRelayBinaryPath", "");
            set => EditorPrefs.SetString(PrefPrefix + "LocalRelayBinaryPath", value ?? "");
        }

        public static int LocalRelayPid
        {
            get => SessionState.GetInt(SessionPrefix + "LocalRelayPid", -1);
            set => SessionState.SetInt(SessionPrefix + "LocalRelayPid", value);
        }

        public static int LocalRelayRunningPort
        {
            get => SessionState.GetInt(SessionPrefix + "LocalRelayRunningPort", 0);
            set => SessionState.SetInt(SessionPrefix + "LocalRelayRunningPort", value);
        }

        public static bool LocalRelayRunningBindAll
        {
            get => SessionState.GetBool(SessionPrefix + "LocalRelayRunningBindAll", true);
            set => SessionState.SetBool(SessionPrefix + "LocalRelayRunningBindAll", value);
        }

        // ---- Stage 4: Checkpoints, VRChat Auto-Sync & Public Tunnel ----

        public static bool AutoCheckpointOnSync
        {
            get => EditorPrefs.GetBool(PrefPrefix + "AutoCheckpointOnSync", true);
            set => EditorPrefs.SetBool(PrefPrefix + "AutoCheckpointOnSync", value);
        }

        public static bool AutoSyncVrcAssets
        {
            get => EditorPrefs.GetBool(PrefPrefix + "AutoSyncVrcAssets", true);
            set => EditorPrefs.SetBool(PrefPrefix + "AutoSyncVrcAssets", value);
        }

        public static string CloudflaredBinaryPath
        {
            get => EditorPrefs.GetString(PrefPrefix + "CloudflaredBinaryPath", "");
            set => EditorPrefs.SetString(PrefPrefix + "CloudflaredBinaryPath", value ?? "");
        }

        public static string CustomVpmRepoUrls
        {
            get => EditorPrefs.GetString(PrefPrefix + "CustomVpmRepoUrls", "");
            set => EditorPrefs.SetString(PrefPrefix + "CustomVpmRepoUrls", value ?? "");
        }

        public static int TunnelPid
        {
            get => SessionState.GetInt(SessionPrefix + "TunnelPid", -1);
            set => SessionState.SetInt(SessionPrefix + "TunnelPid", value);
        }

        public static string TunnelPublicUrl
        {
            get => SessionState.GetString(SessionPrefix + "TunnelPublicUrl", "");
            set => SessionState.SetString(SessionPrefix + "TunnelPublicUrl", value ?? "");
        }

        public static int TunnelTargetPort
        {
            get => SessionState.GetInt(SessionPrefix + "TunnelTargetPort", 0);
            set => SessionState.SetInt(SessionPrefix + "TunnelTargetPort", value);
        }

        // ---- Domain-Reload Surviving SessionState ----

        public static bool SessionActive
        {
            get => SessionState.GetBool(SessionPrefix + "Active", false);
            set => SessionState.SetBool(SessionPrefix + "Active", value);
        }

        public static string SessionServerUrl
        {
            get => SessionState.GetString(SessionPrefix + "ServerUrl", "");
            set => SessionState.SetString(SessionPrefix + "ServerUrl", value ?? "");
        }

        public static string SessionRoomId
        {
            get => SessionState.GetString(SessionPrefix + "RoomId", "");
            set => SessionState.SetString(SessionPrefix + "RoomId", value ?? "");
        }

        public static string SessionPeerId
        {
            get => SessionState.GetString(SessionPrefix + "PeerId", "");
            set => SessionState.SetString(SessionPrefix + "PeerId", value ?? "");
        }

        public static string SessionResumeToken
        {
            get => SessionState.GetString(SessionPrefix + "ResumeToken", "");
            set => SessionState.SetString(SessionPrefix + "ResumeToken", value ?? "");
        }

        public static string SessionRole
        {
            get => SessionState.GetString(SessionPrefix + "Role", "");
            set => SessionState.SetString(SessionPrefix + "Role", value ?? "");
        }

        public static string SessionPermission
        {
            get => SessionState.GetString(SessionPrefix + "Permission", "editor");
            set => SessionState.SetString(SessionPrefix + "Permission", value ?? "editor");
        }

        public static string SessionHostPeerId
        {
            get => SessionState.GetString(SessionPrefix + "HostPeerId", "");
            set => SessionState.SetString(SessionPrefix + "HostPeerId", value ?? "");
        }

        public static long SessionLastSeq
        {
            get => long.TryParse(SessionState.GetString(SessionPrefix + "LastSeq", "0"), out long v) ? v : 0;
            set => SessionState.SetString(SessionPrefix + "LastSeq", value.ToString());
        }

        public static bool AutoInstallMissingVpmPackages
        {
            get => EditorPrefs.GetBool(PrefPrefix + "AutoInstallMissingVpmPackages", true);
            set => EditorPrefs.SetBool(PrefPrefix + "AutoInstallMissingVpmPackages", value);
        }

        public static bool PendingResyncAfterVpmInstall
        {
            get => SessionState.GetBool(SessionPrefix + "PendingResyncAfterVpmInstall", false);
            set => SessionState.SetBool(SessionPrefix + "PendingResyncAfterVpmInstall", value);
        }

        public static string LastAutoInstallSignature
        {
            get => SessionState.GetString(SessionPrefix + "LastAutoInstallSignature", "");
            set => SessionState.SetString(SessionPrefix + "LastAutoInstallSignature", value ?? "");
        }

        public static string SessionNetIdMapJson
        {
            get => SessionState.GetString(SessionPrefix + "NetIdMap", "");
            set => SessionState.SetString(SessionPrefix + "NetIdMap", value ?? "");
        }

        public static void ClearSession()
        {
            SessionActive = false;
            SessionServerUrl = "";
            SessionRoomId = "";
            SessionPeerId = "";
            SessionResumeToken = "";
            SessionRole = "";
            SessionPermission = "editor";
            SessionHostPeerId = "";
            SessionLastSeq = 0;
            SessionNetIdMapJson = "";
            PendingResyncAfterVpmInstall = false;
            LastAutoInstallSignature = "";
        }
    }
}
