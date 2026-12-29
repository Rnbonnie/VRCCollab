using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Sync;

namespace VRCCollab.Editor.UI
{
    public sealed class VRCCollabWindow : EditorWindow
    {
        private string _joinCodeInput = "";
        private Vector2 _scrollPos;
        private Vector2 _logScrollPos;
        private bool _showAssetSync = true;
        private bool _showSyncOptions = true;
        private bool _showActivityLog = true;

        [MenuItem("VRCCollab/Collab Window", false, 10)]
        [MenuItem("Window/VRCCollab", false, 2000)]
        public static void OpenWindow()
        {
            var win = GetWindow<VRCCollabWindow>("VRCCollab");
            win.minSize = new Vector2(360f, 520f);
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
                DrawVpmCompatibilityPanel(session);
                DrawPeersPanel(session);
                EditorGUILayout.Space(6);
                DrawAssetSyncPanel(session);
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

            float prevLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 96f;
            CollabSettings.ServerUrl = EditorGUILayout.TextField("Relay URL", CollabSettings.ServerUrl);
            CollabSettings.DisplayName = EditorGUILayout.TextField("Display Name", CollabSettings.DisplayName);
            CollabSettings.PeerColor = EditorGUILayout.ColorField("User Color", CollabSettings.PeerColor);
            EditorGUIUtility.labelWidth = prevLabelWidth;

            EditorGUILayout.Space(8);

            if (GUILayout.Button("Host New Room", GUILayout.Height(30)))
            {
                session.HostRoom();
            }

            EditorGUILayout.Space(6);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Room Code", GUILayout.Width(76));
            _joinCodeInput = EditorGUILayout.TextField(_joinCodeInput);
            if (GUILayout.Button("Join Room", GUILayout.Width(92), GUILayout.Height(20)))
            {
                session.JoinRoom(_joinCodeInput);
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private static void DrawActiveRoomPanel(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // Row 1: Room Code + Copy + Disconnect (never clips on narrow windows)
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Room:", EditorStyles.boldLabel, GUILayout.Width(46));
            EditorGUILayout.SelectableLabel(session.RoomId, EditorStyles.textField, GUILayout.Height(20));

            if (GUILayout.Button("Copy", GUILayout.Width(50), GUILayout.Height(20)))
            {
                EditorGUIUtility.systemCopyBuffer = session.RoomId;
            }

            var prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.95f, 0.42f, 0.42f);
            if (GUILayout.Button("Leave", GUILayout.Width(56), GUILayout.Height(20)))
            {
                session.Disconnect(sendLeave: true);
            }
            GUI.backgroundColor = prevBg;
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.Space(4);

            // Row 2: Quick Sync Actions
            EditorGUILayout.BeginHorizontal();
            if (GUILayout.Button("Sync Selected Material", GUILayout.Height(22)))
            {
                session.ForceSyncSelectedMaterials();
            }

            if (session.IsHost)
            {
                if (GUILayout.Button("Push Scoped Assets", GUILayout.Height(22)))
                {
                    session.PushScopedAssetsNow();
                }
            }
            else
            {
                if (GUILayout.Button("Resync Snapshot", GUILayout.Height(22)))
                {
                    session.RequestSnapshotFromHost();
                }
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private static void DrawVpmCompatibilityPanel(CollabSession session)
        {
            var checker = session.VpmChecker;
            if (checker == null || !checker.HasCheckedRemote) return;

            if (checker.Issues.Count == 0)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                var prev = GUI.contentColor;
                GUI.contentColor = new Color(0.35f, 0.85f, 0.45f);
                GUILayout.Label("✓ VPM packages & shaders (lilToon / Poiyomi) match peers.", EditorStyles.miniBoldLabel);
                GUI.contentColor = prev;
                EditorGUILayout.EndVertical();
                EditorGUILayout.Space(6);
                return;
            }

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label($"VPM & Shader Compatibility ({checker.Issues.Count})", EditorStyles.boldLabel);
            for (int i = 0; i < checker.Issues.Count && i < 8; i++)
            {
                var issue = checker.Issues[i];
                var msgType = issue.Severity == VpmIssueSeverity.Error ? MessageType.Error : MessageType.Warning;
                EditorGUILayout.HelpBox($"{issue.Title}\n{issue.Detail}", msgType);
            }
            if (checker.Issues.Count > 8)
            {
                EditorGUILayout.LabelField($"... and {checker.Issues.Count - 8} more issue(s).", EditorStyles.miniLabel);
            }
            EditorGUILayout.EndVertical();
            EditorGUILayout.Space(6);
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
                GUILayout.Label($"{peer.displayName}{selfTag}{roleTag}{offlineTag}", GUILayout.ExpandWidth(true));

                if (peer.peerId != session.PeerId &&
                    session.Presence.RemotePeers.TryGetValue(peer.peerId, out var pres) &&
                    pres.HasCamera)
                {
                    if (GUILayout.Button("View", EditorStyles.miniButton, GUILayout.Width(46)))
                    {
                        session.FocusOnPeerCamera(peer.peerId);
                    }
                }

                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawAssetSyncPanel(CollabSession session)
        {
            _showAssetSync = EditorGUILayout.Foldout(_showAssetSync, "Asset Sync (SHA-256 + .meta GUIDs)", true, EditorStyles.foldoutHeader);
            if (!_showAssetSync) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            var assetSync = session.AssetSync;

            if (session.IsHost)
            {
                float prevLabel = EditorGUIUtility.labelWidth;
                EditorGUIUtility.labelWidth = 96f;
                assetSync.ScopeMode = (AssetSyncScopeMode)EditorGUILayout.EnumPopup("Sync Scope", assetSync.ScopeMode);
                if (assetSync.ScopeMode == AssetSyncScopeMode.SelectedAvatarRoot)
                {
                    assetSync.ScopedAvatarRoot = (GameObject)EditorGUILayout.ObjectField("Avatar Root", assetSync.ScopedAvatarRoot, typeof(GameObject), true);
                    if (assetSync.ScopedAvatarRoot == null)
                    {
                        EditorGUILayout.HelpBox("Assign an Avatar Root GameObject (or switch scope to Active Scene).", MessageType.Info);
                    }
                }
                EditorGUIUtility.labelWidth = prevLabel;

                CollabSettings.AutoSyncAssetsOnJoin = EditorGUILayout.ToggleLeft("Auto-sync scoped assets when a Guest joins", CollabSettings.AutoSyncAssetsOnJoin);

                if (assetSync.LastScannedAssetCount > 0)
                {
                    EditorGUILayout.LabelField(
                        $"Last scan: {assetSync.LastScannedAssetCount} safe asset(s) ({assetSync.LastBlockedAssetCount} blocked/ignored)",
                        EditorStyles.miniLabel);
                }
            }

            CollabSettings.LiveAssetFileSync = EditorGUILayout.ToggleLeft("Live file sync (textures, FBX, anims, prefabs)", CollabSettings.LiveAssetFileSync);

            var prog = assetSync.Progress;
            if (prog.IsActive)
            {
                EditorGUILayout.Space(4);
                var rect = EditorGUILayout.GetControlRect(false, 20f);
                EditorGUI.ProgressBar(rect, prog.Fraction, string.IsNullOrEmpty(prog.Label) ? prog.Direction : prog.Label);
            }

            EditorGUILayout.LabelField("Security: .cs / .dll / .exe / .asmdef are strictly blocked.", EditorStyles.miniLabel);
            EditorGUILayout.EndVertical();
        }

        private void DrawSyncOptions(CollabSession session)
        {
            _showSyncOptions = EditorGUILayout.Foldout(_showSyncOptions, "Sync Settings (VRChat / lilToon / Poiyomi)", true, EditorStyles.foldoutHeader);
            if (!_showSyncOptions) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // ToggleLeft prevents any label truncation regardless of window width!
            CollabSettings.SyncHierarchy = EditorGUILayout.ToggleLeft("Sync Hierarchy & Components", CollabSettings.SyncHierarchy);
            CollabSettings.SyncTransforms = EditorGUILayout.ToggleLeft("Sync Transforms (Smooth)", CollabSettings.SyncTransforms);
            CollabSettings.SyncProperties = EditorGUILayout.ToggleLeft("Sync Inspector Properties (PhysBones / BlendShapes / MA)", CollabSettings.SyncProperties);
            CollabSettings.SyncMaterials = EditorGUILayout.ToggleLeft("Sync Materials (lilToon / Poiyomi live)", CollabSettings.SyncMaterials);

            using (new EditorGUI.DisabledScope(!CollabSettings.SyncMaterials))
            {
                EditorGUI.indentLevel++;
                CollabSettings.AutoSaveMaterials = EditorGUILayout.ToggleLeft("Auto-Save Remote Materials (debounced)", CollabSettings.AutoSaveMaterials);
                EditorGUI.indentLevel--;
            }

            CollabSettings.ShowSceneGizmos = EditorGUILayout.ToggleLeft("Show Peer Cameras & Selection Gizmos", CollabSettings.ShowSceneGizmos);
            CollabSettings.ShowHierarchyBadges = EditorGUILayout.ToggleLeft("Show Hierarchy Selection Pills", CollabSettings.ShowHierarchyBadges);
            CollabSettings.AutoReconnectOnDomainReload = EditorGUILayout.ToggleLeft("Auto-Resume on Domain Reload", CollabSettings.AutoReconnectOnDomainReload);

            EditorGUILayout.Space(4);
            float prevLabel = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 135f;
            CollabSettings.TransformSendRateHz = EditorGUILayout.Slider("Transform Rate (Hz)", CollabSettings.TransformSendRateHz, 5f, 60f);
            CollabSettings.MaterialPollRateHz = EditorGUILayout.Slider("Material Poll (Hz)", CollabSettings.MaterialPollRateHz, 2f, 30f);
            EditorGUILayout.LabelField("Tracked Scene NetIds", session.Registry.Count.ToString(), EditorStyles.miniLabel);
            EditorGUIUtility.labelWidth = prevLabel;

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
