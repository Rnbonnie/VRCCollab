using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;

namespace VRCCollab.Editor.UI
{
    public sealed class VRCCollabWindow : EditorWindow
    {
        private string _joinCodeInput = "";
        private Vector2 _scrollPos;
        private Vector2 _logScrollPos;
        private bool _showSyncOptions = true;
        private bool _showActivityLog = true;

        [MenuItem("VRCCollab/Collab Window", false, 10)]
        [MenuItem("Window/VRCCollab", false, 2000)]
        public static void OpenWindow()
        {
            var win = GetWindow<VRCCollabWindow>("VRCCollab");
            win.minSize = new Vector2(340f, 460f);
            win.Show();
        }

        private void OnEnable()
        {
            if (CollabSession.Instance != null)
                CollabSession.Instance.OnStateChanged += Repaint;
        }

        private void OnDisable()
        {
            if (CollabSession.Instance != null)
                CollabSession.Instance.OnStateChanged -= Repaint;
        }

        private void OnGUI()
        {
            var session = CollabSession.Instance;
            if (session == null)
            {
                EditorGUILayout.HelpBox("CollabSession initializing...", MessageType.Info);
                return;
            }

            _scrollPos = EditorGUILayout.BeginScrollView(_scrollPos);

            DrawHeader(session);
            EditorGUILayout.Space(6);

            if (session.Status == SessionStatus.Offline)
            {
                DrawConnectionSetup(session);
            }
            else
            {
                DrawActiveRoomPanel(session);
                EditorGUILayout.Space(6);
                DrawPeersPanel(session);
            }

            if (!string.IsNullOrEmpty(session.LastError))
            {
                EditorGUILayout.Space(4);
                EditorGUILayout.HelpBox(session.LastError, MessageType.Warning);
            }

            EditorGUILayout.Space(6);
            DrawSyncOptions(session);

            EditorGUILayout.Space(6);
            DrawActivityLog(session);

            EditorGUILayout.EndScrollView();
        }

        private static void DrawHeader(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();

            Color badgeColor;
            string statusText;
            switch (session.Status)
            {
                case SessionStatus.Connected:
                    badgeColor = session.IsPausedForPlayOrBuild ? new Color(1f, 0.78f, 0.2f) : new Color(0.32f, 0.81f, 0.4f);
                    statusText = session.IsPausedForPlayOrBuild
                        ? $"PAUSED (Play/Build) · {session.Role.ToUpperInvariant()}"
                        : $"CONNECTED · {session.Role.ToUpperInvariant()}";
                    break;
                case SessionStatus.Connecting:
                case SessionStatus.Joining:
                    badgeColor = new Color(0.31f, 0.63f, 1f);
                    statusText = session.Status.ToString().ToUpperInvariant() + "...";
                    break;
                case SessionStatus.Reconnecting:
                    badgeColor = new Color(1f, 0.6f, 0.2f);
                    statusText = "RECONNECTING...";
                    break;
                default:
                    badgeColor = Color.gray;
                    statusText = "OFFLINE";
                    break;
            }

            var prevColor = GUI.contentColor;
            GUI.contentColor = badgeColor;
            GUILayout.Label("● " + statusText, EditorStyles.boldLabel);
            GUI.contentColor = prevColor;

            GUILayout.FlexibleSpace();
            if (session.IsConnected)
            {
                string pingStr = session.LastRttMs >= 0 ? $"{session.LastRttMs} ms" : "-- ms";
                GUILayout.Label($"seq #{session.LastSeq}  |  {pingStr}", EditorStyles.miniLabel);
            }
            EditorGUILayout.EndHorizontal();

            if (session.IsConnected && !session.HostOnline)
            {
                EditorGUILayout.HelpBox("Host is temporarily offline (likely Domain Reload / Play Mode). Waiting for Host to resume...", MessageType.Warning);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawConnectionSetup(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label("Profile & Relay Server", EditorStyles.boldLabel);

            CollabSettings.ServerUrl = EditorGUILayout.TextField("Relay URL", CollabSettings.ServerUrl);
            CollabSettings.DisplayName = EditorGUILayout.TextField("Display Name", CollabSettings.DisplayName);
            CollabSettings.PeerColor = EditorGUILayout.ColorField("User Color", CollabSettings.PeerColor);

            EditorGUILayout.Space(8);

            if (GUILayout.Button("Host New Room", GUILayout.Height(30)))
            {
                session.HostRoom();
            }

            EditorGUILayout.Space(6);
            EditorGUILayout.BeginHorizontal();
            _joinCodeInput = EditorGUILayout.TextField("Room Code", _joinCodeInput);
            if (GUILayout.Button("Join Room", GUILayout.Width(100), GUILayout.Height(20)))
            {
                session.JoinRoom(_joinCodeInput);
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private static void DrawActiveRoomPanel(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Room Code:", EditorStyles.boldLabel, GUILayout.Width(82));
            EditorGUILayout.SelectableLabel(session.RoomId, EditorStyles.textField, GUILayout.Height(20));

            if (GUILayout.Button("Copy", GUILayout.Width(56)))
            {
                EditorGUIUtility.systemCopyBuffer = session.RoomId;
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(4);
            EditorGUILayout.BeginHorizontal();

            if (GUILayout.Button("Sync Selected Material"))
            {
                session.ForceSyncSelectedMaterials();
            }

            if (!session.IsHost)
            {
                if (GUILayout.Button("Resync Snapshot"))
                {
                    session.RequestSnapshotFromHost();
                }
            }

            var prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.95f, 0.42f, 0.42f);
            if (GUILayout.Button("Disconnect", GUILayout.Width(90)))
            {
                session.Disconnect(sendLeave: true);
            }
            GUI.backgroundColor = prevBg;

            EditorGUILayout.EndHorizontal();
            EditorGUILayout.EndVertical();
        }

        private static void DrawPeersPanel(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label($"Collaborators ({session.Peers.Count})", EditorStyles.boldLabel);

            foreach (var peer in session.Peers.Values)
            {
                EditorGUILayout.BeginHorizontal();

                Color c = ColorUtility.TryParseHtmlString(peer.color, out var parsed) ? parsed : Color.cyan;
                var prev = GUI.contentColor;
                GUI.contentColor = peer.online ? c : Color.gray;
                GUILayout.Label("●", GUILayout.Width(14));
                GUI.contentColor = prev;

                string selfTag = peer.peerId == session.PeerId ? " (You)" : "";
                string roleTag = peer.role == "host" ? " [Host]" : "";
                string offlineTag = peer.online ? "" : " (Reconnecting)";
                GUILayout.Label($"{peer.displayName}{selfTag}{roleTag}{offlineTag}");

                GUILayout.FlexibleSpace();

                if (peer.peerId != session.PeerId &&
                    session.Presence.RemotePeers.TryGetValue(peer.peerId, out var pres) &&
                    pres.HasCamera)
                {
                    if (GUILayout.Button("View", EditorStyles.miniButton, GUILayout.Width(44)))
                    {
                        session.FocusOnPeerCamera(peer.peerId);
                    }
                }

                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSyncOptions(CollabSession session)
        {
            _showSyncOptions = EditorGUILayout.Foldout(_showSyncOptions, "Sync Settings (VRChat / lilToon / Poiyomi)", true, EditorStyles.foldoutHeader);
            if (!_showSyncOptions) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            CollabSettings.SyncHierarchy = EditorGUILayout.Toggle("Sync Hierarchy & Components", CollabSettings.SyncHierarchy);
            CollabSettings.SyncTransforms = EditorGUILayout.Toggle("Sync Transforms (Smooth)", CollabSettings.SyncTransforms);
            CollabSettings.SyncProperties = EditorGUILayout.Toggle("Sync Inspector Properties", CollabSettings.SyncProperties);
            CollabSettings.SyncMaterials = EditorGUILayout.Toggle("Sync Materials (lilToon / Poiyomi)", CollabSettings.SyncMaterials);
            using (new EditorGUI.DisabledScope(!CollabSettings.SyncMaterials))
            {
                CollabSettings.AutoSaveMaterials = EditorGUILayout.Toggle("  Auto-Save Remote Materials", CollabSettings.AutoSaveMaterials);
            }
            CollabSettings.ShowSceneGizmos = EditorGUILayout.Toggle("Show Peer Cameras & Selection", CollabSettings.ShowSceneGizmos);
            CollabSettings.ShowHierarchyBadges = EditorGUILayout.Toggle("Show Hierarchy Selection Pills", CollabSettings.ShowHierarchyBadges);
            CollabSettings.AutoReconnectOnDomainReload = EditorGUILayout.Toggle("Auto-Resume on Domain Reload", CollabSettings.AutoReconnectOnDomainReload);

            CollabSettings.TransformSendRateHz = EditorGUILayout.Slider("Transform Rate (Hz)", CollabSettings.TransformSendRateHz, 5f, 60f);
            CollabSettings.MaterialPollRateHz = EditorGUILayout.Slider("Material Poll Rate (Hz)", CollabSettings.MaterialPollRateHz, 2f, 30f);

            EditorGUILayout.LabelField("Tracked Scene NetIds", session.Registry.Count.ToString(), EditorStyles.miniLabel);
            EditorGUILayout.EndVertical();
        }

        private void DrawActivityLog(CollabSession session)
        {
            _showActivityLog = EditorGUILayout.Foldout(_showActivityLog, "Activity Log", true, EditorStyles.foldoutHeader);
            if (!_showActivityLog) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            _logScrollPos = EditorGUILayout.BeginScrollView(_logScrollPos, GUILayout.Height(140));
            var logs = session.ActivityLog;
            for (int i = logs.Count - 1; i >= 0; i--)
            {
                GUILayout.Label(logs[i], EditorStyles.wordWrappedMiniLabel);
            }
            EditorGUILayout.EndScrollView();
            EditorGUILayout.EndVertical();
        }
    }
}
