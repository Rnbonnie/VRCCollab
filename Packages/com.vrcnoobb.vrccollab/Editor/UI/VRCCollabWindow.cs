using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Network;
using VRCCollab.Editor.Protocol;
using VRCCollab.Editor.Sync;

namespace VRCCollab.Editor.UI
{
    public sealed class VRCCollabWindow : EditorWindow
    {
        private string _joinCodeInput = "";
        private string _chatInput = "";
        private bool _chatAttachFocus;
        private string _checkpointLabelInput = "";
        private string _vpmSearchInput = "";
        private string _manualPkgIdInput = "";
        private string _manualPkgVerInput = "";
        private string _customRepoInput = "";
        private int _vpmCatalogFilterIdx; // 0 = All, 1 = Updates, 2 = Installed
        private Vector2 _scrollPos;
        private Vector2 _vpmScrollPos;
        private Vector2 _vpmCatalogScrollPos;
        private Vector2 _chatScrollPos;
        private Vector2 _logScrollPos;
        private Vector2 _serverLogScrollPos;
        private bool _showLocalServer = true;
        private bool _showServerLogs;
        private bool _showVpmIssues = true;
        private bool _showVpmManager;
        private bool _showChatAndPings = true;
        private bool _showSoftLocks = true;
        private bool _showAssetSync = true;
        private bool _showAv3Emulator = true;
        private bool _showCheckpoints;
        private bool _showSyncOptions = true;
        private bool _showActivityLog = true;
        private int _selectedInviteEndpointIdx;
        private List<NetworkEndpointInfo> _cachedEndpoints;

        [MenuItem("VRCCollab/Collab Window", false, 10)]
        [MenuItem("Window/VRCCollab", false, 2000)]
        public static void OpenWindow()
        {
            var win = GetWindow<VRCCollabWindow>("VRCCollab");
            win.minSize = new Vector2(360f, 540f);
            win.Show();
        }

        private void OnEnable()
        {
            if (CollabSession.Instance != null)
                CollabSession.Instance.OnStateChanged += HandleSessionChanged;
        }

        private void OnDisable()
        {
            if (CollabSession.Instance != null)
                CollabSession.Instance.OnStateChanged -= HandleSessionChanged;
        }

        private void HandleSessionChanged()
        {
            _cachedEndpoints = null;
            Repaint();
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
                EditorGUILayout.Space(6);
                DrawLocalServerPanel(session);
                EditorGUILayout.Space(6);
                DrawVpmPackageManagerPanel(session);
                EditorGUILayout.Space(6);
                DrawCheckpointsPanel(session);
            }
            else if (session.Status == SessionStatus.WaitingApproval)
            {
                DrawWaitingApprovalPanel(session);
            }
            else
            {
                DrawActiveRoomPanel(session);
                if (session.IsHost && session.PendingJoinRequests.Count > 0)
                {
                    EditorGUILayout.Space(6);
                    DrawPendingJoinRequestsPanel(session);
                }
                EditorGUILayout.Space(6);
                DrawAv3EmulatorPanel(session);
                EditorGUILayout.Space(6);
                DrawVpmCompatibilityPanel(session);
                if (session.AssetSync.Conflicts.Count > 0)
                {
                    DrawAssetConflictsPanel(session);
                    EditorGUILayout.Space(6);
                }
                DrawPeersPanel(session);
                EditorGUILayout.Space(6);
                DrawChatAndPingsPanel(session);
                EditorGUILayout.Space(6);
                DrawSoftLocksPanel(session);
                EditorGUILayout.Space(6);
                DrawAssetSyncPanel(session);
                EditorGUILayout.Space(6);
                DrawVpmPackageManagerPanel(session);
                EditorGUILayout.Space(6);
                DrawCheckpointsPanel(session);
                if (session.LocalRelay.IsRunning || session.Tunnel.IsRunning)
                {
                    EditorGUILayout.Space(6);
                    DrawLocalServerPanel(session);
                }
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
                {
                    string roleLabel = session.IsHost
                        ? "HOST"
                        : (session.CanEdit ? "EDITOR" : "VIEWER (READ-ONLY)");
                    if (EditorApplication.isPlaying && CollabSettings.SyncAv3Emulator)
                    {
                        badgeColor = new Color(0.28f, 0.85f, 0.92f);
                        statusText = $"PLAY MODE (AV3 SYNC) · {roleLabel}";
                    }
                    else
                    {
                        badgeColor = session.IsPausedForPlayOrBuild
                            ? new Color(1f, 0.78f, 0.2f)
                            : (session.CanEdit ? new Color(0.32f, 0.81f, 0.4f) : new Color(0.35f, 0.72f, 1f));
                        statusText = session.IsPausedForPlayOrBuild
                            ? $"PAUSED (Play/Build) · {roleLabel}"
                            : $"CONNECTED · {roleLabel}";
                    }
                    break;
                }
                case SessionStatus.WaitingApproval:
                    badgeColor = new Color(1f, 0.78f, 0.2f);
                    statusText = "WAITING FOR HOST APPROVAL...";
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

            if (session.IsConnected && !session.CanEdit)
            {
                EditorGUILayout.HelpBox("Read-only Viewer mode: you receive all live edits and assets, but your local changes are not sent to peers.", MessageType.Info);
            }

            if (session.IsConnected && !session.HostOnline)
            {
                EditorGUILayout.HelpBox("Host is temporarily offline (likely Domain Reload / Play Mode). Waiting for Host to resume...", MessageType.Warning);
            }

            EditorGUILayout.EndVertical();
        }

        private static void DrawWaitingApprovalPanel(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            EditorGUILayout.HelpBox($"Waiting for Host of room {session.RoomId} to approve your join request...", MessageType.Info);
            if (GUILayout.Button("Cancel Join Request", GUILayout.Height(24)))
            {
                session.Disconnect(sendLeave: false);
            }
            EditorGUILayout.EndVertical();
        }

        private void DrawConnectionSetup(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label("Connect / Join", EditorStyles.boldLabel);

            float prevLabelWidth = EditorGUIUtility.labelWidth;
            EditorGUIUtility.labelWidth = 96f;
            CollabSettings.DisplayName = EditorGUILayout.TextField("Display Name", CollabSettings.DisplayName);
            CollabSettings.PeerColor = EditorGUILayout.ColorField("User Color", CollabSettings.PeerColor);
            CollabSettings.ServerUrl = EditorGUILayout.TextField("Relay URL", CollabSettings.ServerUrl);
            EditorGUIUtility.labelWidth = prevLabelWidth;

            EditorGUILayout.Space(4);
            CollabSettings.HostRequireApproval = EditorGUILayout.ToggleLeft("Require Host approval for joining guests", CollabSettings.HostRequireApproval);
            CollabSettings.HostDefaultReadOnly = EditorGUILayout.ToggleLeft("Guests join as Read-Only Viewer by default", CollabSettings.HostDefaultReadOnly);

            EditorGUILayout.Space(6);

            // Primary 1-click button: starts built-in local relay and hosts room immediately
            using (new EditorGUI.DisabledScope(session.LocalRelay.IsStarting))
            {
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.35f, 0.78f, 0.45f);
                string hostLocalLabel = session.LocalRelay.IsRunning
                    ? $"Host Room on Local Server (:{session.LocalRelay.RunningPort})"
                    : (session.LocalRelay.IsStarting ? "Starting Local Server..." : "Start Local Server & Host Room");
                if (GUILayout.Button(hostLocalLabel, GUILayout.Height(30)))
                {
                    session.StartLocalServerAndHost();
                }
                GUI.backgroundColor = prevBg;
            }

            EditorGUILayout.Space(4);
            if (GUILayout.Button("Host Room on External Relay URL", GUILayout.Height(22)))
            {
                session.HostRoom();
            }

            EditorGUILayout.Space(8);
            GUILayout.Label("Join with Room Code or Invite Link", EditorStyles.miniBoldLabel);
            EditorGUILayout.BeginHorizontal();
            _joinCodeInput = EditorGUILayout.TextField(_joinCodeInput);
            if (GUILayout.Button("Paste & Join", GUILayout.Width(84), GUILayout.Height(20)))
            {
                _joinCodeInput = (EditorGUIUtility.systemCopyBuffer ?? "").Trim();
                if (!string.IsNullOrEmpty(_joinCodeInput))
                    session.JoinRoom(_joinCodeInput);
            }
            if (GUILayout.Button("Join", GUILayout.Width(52), GUILayout.Height(20)))
            {
                session.JoinRoom(_joinCodeInput);
            }
            EditorGUILayout.EndHorizontal();
            EditorGUILayout.LabelField("Accepts VRC-XXXX-XX, vrccollab://ip:port/..., or vrccollabs://host/...", EditorStyles.miniLabel);

            EditorGUILayout.EndVertical();
        }

        private void DrawLocalServerPanel(CollabSession session)
        {
            var relay = session.LocalRelay;
            var tunnel = session.Tunnel;
            string header = relay.IsRunning
                ? (tunnel.IsRunning
                    ? $"Built-in Relay (:{relay.RunningPort}) + Public Tunnel"
                    : $"Built-in Local Relay Server (RUNNING :{relay.RunningPort})")
                : "Built-in Local Relay Server & Internet Tunnel";

            _showLocalServer = EditorGUILayout.Foldout(_showLocalServer, header, true, EditorStyles.foldoutHeader);
            if (!_showLocalServer) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            using (new EditorGUI.DisabledScope(relay.IsRunning || relay.IsStarting))
            {
                float prevLabel = EditorGUIUtility.labelWidth;
                EditorGUIUtility.labelWidth = 96f;
                CollabSettings.LocalRelayPort = EditorGUILayout.IntField("Listen Port", CollabSettings.LocalRelayPort);
                EditorGUIUtility.labelWidth = prevLabel;
                CollabSettings.LocalRelayBindAll = EditorGUILayout.ToggleLeft("Allow LAN / VPN connections (0.0.0.0)", CollabSettings.LocalRelayBindAll);
            }

            // Binary detection / browse / GitHub Releases download
            string binPath = relay.ResolvedBinaryPath;
            if (!string.IsNullOrEmpty(binPath))
            {
                EditorGUILayout.LabelField($"Binary: {Path.GetFileName(binPath)}", EditorStyles.miniLabel);
            }
            else
            {
                EditorGUILayout.HelpBox("Relay binary not found automatically. Download from GitHub Releases or select the compiled vrccollab-relay binary.", MessageType.Info);
            }

            EditorGUILayout.BeginHorizontal();
            if (!relay.IsRunning)
            {
                using (new EditorGUI.DisabledScope(relay.IsStarting || string.IsNullOrEmpty(binPath)))
                {
                    if (GUILayout.Button(relay.IsStarting ? "Starting..." : "Start Server", GUILayout.Height(22)))
                    {
                        relay.StartServer(CollabSettings.LocalRelayPort, CollabSettings.LocalRelayBindAll);
                    }
                }
            }
            else
            {
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.95f, 0.45f, 0.45f);
                if (GUILayout.Button("Stop Server", GUILayout.Height(22)))
                {
                    if (tunnel.IsRunning)
                        tunnel.StopTunnel();
                    relay.StopServer();
                }
                GUI.backgroundColor = prevBg;
            }

            if (GUILayout.Button("Browse...", GUILayout.Width(72), GUILayout.Height(22)))
            {
                string ext = Application.platform == RuntimePlatform.WindowsEditor ? "exe" : "";
                string picked = EditorUtility.OpenFilePanel("Select vrccollab-relay binary", "", ext);
                if (!string.IsNullOrEmpty(picked))
                {
                    CollabSettings.LocalRelayBinaryPath = picked;
                    relay.RefreshBinaryPath();
                }
            }

            using (new EditorGUI.DisabledScope(relay.IsDownloadingBinary))
            {
                if (GUILayout.Button(relay.IsDownloadingBinary ? "..." : "Download", GUILayout.Width(72), GUILayout.Height(22)))
                {
                    relay.DownloadBinaryFromGitHub();
                }
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(relay.LastError))
            {
                EditorGUILayout.HelpBox(relay.LastError, MessageType.Warning);
            }

            // Stage 4: Built-in 1-click Internet Tunnel (Cloudflare Quick Tunnel, no port forwarding)
            EditorGUILayout.Space(6);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label("Public Internet Tunnel (No Port Forwarding)", EditorStyles.miniBoldLabel);

            if (tunnel.IsRunning && !string.IsNullOrEmpty(tunnel.PublicHost))
            {
                var prevColor = GUI.contentColor;
                GUI.contentColor = new Color(0.35f, 0.85f, 0.45f);
                GUILayout.Label($"● LIVE: {tunnel.PublicHost}", EditorStyles.miniBoldLabel);
                GUI.contentColor = prevColor;

                if (session.IsConnected && !string.IsNullOrEmpty(session.RoomId))
                {
                    string publicInvite = LocalRelayServerManager.BuildInviteString(tunnel.PublicWsUrl, session.RoomId);
                    EditorGUILayout.BeginHorizontal();
                    EditorGUILayout.SelectableLabel(publicInvite, EditorStyles.textField, GUILayout.Height(19));
                    if (GUILayout.Button("Copy", GUILayout.Width(52), GUILayout.Height(19)))
                    {
                        EditorGUIUtility.systemCopyBuffer = publicInvite;
                    }
                    EditorGUILayout.EndHorizontal();
                }
            }
            else if (tunnel.IsStarting)
            {
                GUILayout.Label("Starting Cloudflare Quick Tunnel (obtaining HTTPS/WSS URL)...", EditorStyles.wordWrappedMiniLabel);
            }
            else
            {
                string cfStatus = !string.IsNullOrEmpty(tunnel.ResolvedBinaryPath)
                    ? $"Ready ({Path.GetFileName(tunnel.ResolvedBinaryPath)}). Share over Internet without router setup."
                    : "Download cloudflared (1 click) to share your room over the Internet without port forwarding.";
                GUILayout.Label(cfStatus, EditorStyles.wordWrappedMiniLabel);
            }

            EditorGUILayout.BeginHorizontal();
            if (!tunnel.IsRunning)
            {
                using (new EditorGUI.DisabledScope(tunnel.IsStarting || tunnel.IsDownloading || string.IsNullOrEmpty(tunnel.ResolvedBinaryPath)))
                {
                    var prevBg = GUI.backgroundColor;
                    GUI.backgroundColor = new Color(0.35f, 0.72f, 0.98f);
                    if (GUILayout.Button(tunnel.IsStarting ? "Starting Tunnel..." : "Start Public Tunnel", GUILayout.Height(22)))
                    {
                        session.StartPublicTunnel();
                    }
                    GUI.backgroundColor = prevBg;
                }
            }
            else
            {
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.95f, 0.55f, 0.35f);
                if (GUILayout.Button("Stop Tunnel", GUILayout.Height(22)))
                {
                    session.StopPublicTunnel();
                }
                GUI.backgroundColor = prevBg;
            }

            if (GUILayout.Button("Browse...", GUILayout.Width(72), GUILayout.Height(22)))
            {
                string ext = Application.platform == RuntimePlatform.WindowsEditor ? "exe" : "";
                string picked = EditorUtility.OpenFilePanel("Select cloudflared binary", "", ext);
                if (!string.IsNullOrEmpty(picked))
                {
                    CollabSettings.CloudflaredBinaryPath = picked;
                    tunnel.RefreshBinaryPath();
                }
            }

            using (new EditorGUI.DisabledScope(tunnel.IsDownloading))
            {
                if (GUILayout.Button(tunnel.IsDownloading ? "..." : "Download", GUILayout.Width(72), GUILayout.Height(22)))
                {
                    tunnel.DownloadCloudflared();
                }
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(tunnel.LastError))
            {
                EditorGUILayout.HelpBox(tunnel.LastError, MessageType.Warning);
            }
            EditorGUILayout.EndVertical();

            if (relay.ServerLogs.Count > 0)
            {
                _showServerLogs = EditorGUILayout.Foldout(_showServerLogs, $"Server Output ({relay.ServerLogs.Count})", true);
                if (_showServerLogs)
                {
                    _serverLogScrollPos = EditorGUILayout.BeginScrollView(_serverLogScrollPos, GUILayout.Height(84));
                    for (int i = relay.ServerLogs.Count - 1; i >= 0; i--)
                        GUILayout.Label(relay.ServerLogs[i], EditorStyles.wordWrappedMiniLabel);
                    EditorGUILayout.EndScrollView();
                }
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawActiveRoomPanel(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // Row 1: Room Code + Copy + Leave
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

            // Row 2 (Host only): 1-click Invite Link generator + live Room Access toggles
            if (session.IsHost)
            {
                EditorGUILayout.Space(4);
                DrawHostInviteRow(session);

                EditorGUILayout.Space(4);
                EditorGUILayout.BeginHorizontal();
                bool nextApproval = EditorGUILayout.ToggleLeft("Require Approval", session.RoomRequireApproval, GUILayout.Width(128));
                bool isDefaultViewer = session.RoomDefaultPermission == PeerPermissions.Viewer;
                bool nextDefaultViewer = EditorGUILayout.ToggleLeft("Default Read-Only", isDefaultViewer);
                if (nextApproval != session.RoomRequireApproval || nextDefaultViewer != isDefaultViewer)
                {
                    CollabSettings.HostRequireApproval = nextApproval;
                    CollabSettings.HostDefaultReadOnly = nextDefaultViewer;
                    session.UpdateRoomSettings(nextApproval, nextDefaultViewer ? PeerPermissions.Viewer : PeerPermissions.Editor);
                }
                EditorGUILayout.EndHorizontal();
            }

            EditorGUILayout.Space(4);

            // Row 3: Quick Sync Actions
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(!session.CanEdit))
            {
                if (GUILayout.Button("Sync Selected Material", GUILayout.Height(22)))
                {
                    session.ForceSyncSelectedMaterials();
                }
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

        private static void DrawPendingJoinRequestsPanel(CollabSession session)
        {
            var prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(1f, 0.88f, 0.45f, 0.45f);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUI.backgroundColor = prevBg;

            GUILayout.Label($"Pending Join Requests ({session.PendingJoinRequests.Count})", EditorStyles.boldLabel);

            for (int i = 0; i < session.PendingJoinRequests.Count; i++)
            {
                var req = session.PendingJoinRequests[i];
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                GUILayout.Label($"{req.displayName}  (Unity {req.unityVersion})", EditorStyles.miniBoldLabel);
                EditorGUILayout.BeginHorizontal();

                var bg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.4f, 0.85f, 0.45f);
                if (GUILayout.Button("Allow Editor", EditorStyles.miniButton, GUILayout.Height(20)))
                {
                    session.ApproveJoinRequest(req.requestId, PeerPermissions.Editor);
                    GUI.backgroundColor = bg;
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.EndVertical();
                    break;
                }

                GUI.backgroundColor = new Color(0.45f, 0.78f, 1f);
                if (GUILayout.Button("Allow Viewer", EditorStyles.miniButton, GUILayout.Height(20)))
                {
                    session.ApproveJoinRequest(req.requestId, PeerPermissions.Viewer);
                    GUI.backgroundColor = bg;
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.EndVertical();
                    break;
                }

                GUI.backgroundColor = new Color(0.95f, 0.45f, 0.45f);
                if (GUILayout.Button("Deny", EditorStyles.miniButton, GUILayout.Width(52), GUILayout.Height(20)))
                {
                    session.DenyJoinRequest(req.requestId);
                    GUI.backgroundColor = bg;
                    EditorGUILayout.EndHorizontal();
                    EditorGUILayout.EndVertical();
                    break;
                }
                GUI.backgroundColor = bg;

                EditorGUILayout.EndHorizontal();
                EditorGUILayout.EndVertical();
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawHostInviteRow(CollabSession session)
        {
            string inviteUrl;
            if (session.LocalRelay.IsRunning)
            {
                if (_cachedEndpoints == null)
                {
                    _cachedEndpoints = new List<NetworkEndpointInfo>();
                    if (session.Tunnel.IsRunning && !string.IsNullOrEmpty(session.Tunnel.PublicWsUrl))
                    {
                        _cachedEndpoints.Add(new NetworkEndpointInfo
                        {
                            Label = "Internet Tunnel",
                            IpAddress = session.Tunnel.PublicHost,
                            WsUrl = session.Tunnel.PublicWsUrl
                        });
                    }
                    _cachedEndpoints.AddRange(session.LocalRelay.GetShareableEndpoints());
                }

                if (_cachedEndpoints.Count > 0)
                {
                    _selectedInviteEndpointIdx = Mathf.Clamp(_selectedInviteEndpointIdx, 0, _cachedEndpoints.Count - 1);
                    string[] labels = new string[_cachedEndpoints.Count];
                    for (int i = 0; i < _cachedEndpoints.Count; i++)
                        labels[i] = $"{_cachedEndpoints[i].Label} ({_cachedEndpoints[i].IpAddress})";

                    EditorGUILayout.BeginHorizontal();
                    GUILayout.Label("Invite:", EditorStyles.miniBoldLabel, GUILayout.Width(46));
                    _selectedInviteEndpointIdx = EditorGUILayout.Popup(_selectedInviteEndpointIdx, labels);
                    inviteUrl = LocalRelayServerManager.BuildInviteString(_cachedEndpoints[_selectedInviteEndpointIdx].WsUrl, session.RoomId);
                    if (GUILayout.Button("Copy Invite", GUILayout.Width(84), GUILayout.Height(19)))
                    {
                        EditorGUIUtility.systemCopyBuffer = inviteUrl;
                    }
                    EditorGUILayout.EndHorizontal();
                    return;
                }
            }

            inviteUrl = LocalRelayServerManager.BuildInviteString(CollabSettings.ServerUrl, session.RoomId);
            EditorGUILayout.BeginHorizontal();
            GUILayout.Label("Invite:", EditorStyles.miniBoldLabel, GUILayout.Width(46));
            EditorGUILayout.SelectableLabel(inviteUrl, EditorStyles.textField, GUILayout.Height(19));
            if (GUILayout.Button("Copy Invite", GUILayout.Width(84), GUILayout.Height(19)))
            {
                EditorGUIUtility.systemCopyBuffer = inviteUrl;
            }
            EditorGUILayout.EndHorizontal();
        }

        private void DrawAv3EmulatorPanel(CollabSession session)
        {
            var av3 = session.Av3Sync;
            bool localPlaying = EditorApplication.isPlaying;
            int remotePlayingCount = 0;
            foreach (var kv in av3.PeerPlayStates)
            {
                if (kv.Value != null && kv.Value.InPlayMode)
                    remotePlayingCount++;
            }

            string header;
            if (localPlaying)
                header = $"AV3 Emulator Sync (PLAYING · {av3.TrackedAvatarCount} avatar{(av3.TrackedAvatarCount == 1 ? "" : "s")})";
            else if (remotePlayingCount > 0)
                header = $"AV3 Emulator Sync ({remotePlayingCount} peer{(remotePlayingCount == 1 ? "" : "s")} in Play Mode)";
            else
                header = "AV3 Emulator (Play Mode Sync)";

            _showAv3Emulator = EditorGUILayout.Foldout(_showAv3Emulator, header, true, EditorStyles.foldoutHeader);
            if (!_showAv3Emulator) return;

            var prevBoxBg = GUI.backgroundColor;
            if (localPlaying || remotePlayingCount > 0)
                GUI.backgroundColor = new Color(0.68f, 0.94f, 1f, 0.35f);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUI.backgroundColor = prevBoxBg;

            CollabSettings.SyncAv3Emulator = EditorGUILayout.ToggleLeft("Sync Lyuma AV3 Emulator & Gesture Manager in Play Mode", CollabSettings.SyncAv3Emulator);
            using (new EditorGUI.DisabledScope(!CollabSettings.SyncAv3Emulator))
            {
                CollabSettings.AutoFollowPlayMode = EditorGUILayout.ToggleLeft("Auto-follow peers entering/exiting Play Mode", CollabSettings.AutoFollowPlayMode);
            }

            if (remotePlayingCount > 0)
            {
                EditorGUILayout.Space(3);
                foreach (var kv in av3.PeerPlayStates)
                {
                    var info = kv.Value;
                    if (info == null || !info.InPlayMode) continue;
                    string emuLabel = string.IsNullOrEmpty(info.EmulatorType) || info.EmulatorType == "none"
                        ? "Play Mode"
                        : info.EmulatorType;
                    GUILayout.Label($"● {info.DisplayName} is testing in Play Mode ({emuLabel})", EditorStyles.miniBoldLabel);
                }
            }

            if (localPlaying)
            {
                EditorGUILayout.Space(3);
                EditorGUILayout.LabelField($"Local Emulator: {av3.DetectedEmulatorName}  ({av3.TrackedAvatarCount} active)", EditorStyles.miniLabel);

                EditorGUILayout.BeginHorizontal();
                using (new EditorGUI.DisabledScope(!CollabSettings.SyncAv3Emulator || !session.CanEdit || av3.TrackedAvatarCount == 0))
                {
                    if (GUILayout.Button("Sync Parameters Now", GUILayout.Height(22)))
                    {
                        av3.PushFullStateNow();
                    }
                    if (GUILayout.Button("Reset Avatar", GUILayout.Width(92), GUILayout.Height(22)))
                    {
                        av3.ResetAllAvatarsAndBroadcast();
                    }
                }
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.95f, 0.55f, 0.45f);
                if (GUILayout.Button("Stop Play", GUILayout.Width(72), GUILayout.Height(22)))
                {
                    EditorApplication.isPlaying = false;
                }
                GUI.backgroundColor = prevBg;
                EditorGUILayout.EndHorizontal();
            }
            else if (remotePlayingCount > 0)
            {
                EditorGUILayout.Space(3);
                var prevBg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.32f, 0.84f, 0.55f);
                if (GUILayout.Button("Enter Play Mode to Test Together", GUILayout.Height(24)))
                {
                    EditorApplication.isPlaying = true;
                }
                GUI.backgroundColor = prevBg;
            }
            else
            {
                GUILayout.Label("Enter Play Mode to live-sync Expression Parameters, Gestures, Visemes, and Reset across peers.", EditorStyles.wordWrappedMiniLabel);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawVpmCompatibilityPanel(CollabSession session)
        {
            var checker = session.VpmChecker;
            var installer = session.VpmInstaller;
            bool isInstalling = installer != null && installer.IsInstalling;
            if ((checker == null || !checker.HasCheckedRemote) && !isInstalling) return;

            bool hasLocalIssues = checker != null && checker.Issues.Count > 0;
            bool hasPeerMissing = checker != null && checker.PeerMissingSummaries.Count > 0;
            bool hasInstallTargets = checker != null && checker.MissingInstallTargets.Count > 0;
            bool hasVersionDiffs = checker != null && checker.VersionDiffTargets.Count > 0;

            if (!hasLocalIssues && !hasPeerMissing && !isInstalling)
            {
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                EditorGUILayout.BeginHorizontal();
                var prev = GUI.contentColor;
                GUI.contentColor = new Color(0.35f, 0.85f, 0.45f);
                GUILayout.Label("✓ VPM packages & shaders (lilToon / Poiyomi) match peers.", EditorStyles.miniBoldLabel, GUILayout.ExpandWidth(true));
                GUI.contentColor = prev;
                if (GUILayout.Button("Rescan", EditorStyles.miniButton, GUILayout.Width(52)))
                {
                    session.RescanAndBroadcastVpmManifest();
                }
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.EndVertical();
                EditorGUILayout.Space(6);
                return;
            }

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // Live VPM Auto-Installer progress bar
            if (isInstalling)
            {
                GUILayout.Label("Installing / Updating VPM Packages & Shaders...", EditorStyles.boldLabel);
                var rect = EditorGUILayout.GetControlRect(false, 20f);
                EditorGUI.ProgressBar(rect, installer.Progress, string.IsNullOrEmpty(installer.StatusText) ? "Working..." : installer.StatusText);
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label("Packages download from official & peer VPM repos (SHA-256 verified).", EditorStyles.wordWrappedMiniLabel);
                if (GUILayout.Button("Cancel", EditorStyles.miniButton, GUILayout.Width(60)))
                {
                    session.CancelVpmInstall();
                }
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.Space(4);
            }
            else if (hasInstallTargets || hasVersionDiffs)
            {
                EditorGUILayout.BeginHorizontal();
                var bg = GUI.backgroundColor;
                if (hasInstallTargets)
                {
                    GUI.backgroundColor = new Color(0.35f, 0.85f, 0.50f);
                    if (GUILayout.Button($"Install Missing ({checker.MissingInstallTargets.Count})", GUILayout.Height(24)))
                    {
                        session.InstallMissingVpmPackagesNow();
                    }
                }
                if (hasVersionDiffs)
                {
                    GUI.backgroundColor = new Color(0.40f, 0.76f, 0.98f);
                    if (GUILayout.Button($"Sync Versions ({checker.VersionDiffTargets.Count})", GUILayout.Height(24)))
                    {
                        session.SyncPeerVpmVersionsNow();
                    }
                }
                GUI.backgroundColor = bg;
                if (GUILayout.Button("Rescan", GUILayout.Width(58), GUILayout.Height(24)))
                {
                    session.RescanAndBroadcastVpmManifest();
                }
                EditorGUILayout.EndHorizontal();

                if (hasInstallTargets)
                {
                    CollabSettings.AutoInstallMissingVpmPackages = EditorGUILayout.ToggleLeft(
                        "Auto-install missing VPM packages & shaders on join",
                        CollabSettings.AutoInstallMissingVpmPackages);
                }
                EditorGUILayout.Space(2);
            }

            if (!isInstalling && installer != null && !string.IsNullOrEmpty(installer.LastSummary))
            {
                var msgType = installer.UnresolvedPackages.Count > 0 ? MessageType.Warning : MessageType.Info;
                string extra = installer.UnresolvedPackages.Count > 0
                    ? $"\nNot in public VPM repos (install manually if paid/custom): {string.Join(", ", installer.UnresolvedPackages)}"
                    : "";
                EditorGUILayout.HelpBox(installer.LastSummary + extra, msgType);
            }

            // Compact peer-missing summaries (so Host immediately knows why a Guest sees pink shaders!)
            if (hasPeerMissing)
            {
                for (int i = 0; i < checker.PeerMissingSummaries.Count; i++)
                {
                    var s = checker.PeerMissingSummaries[i];
                    string preview = string.IsNullOrEmpty(s.PreviewNames) ? "" : $"\nMissing: {s.PreviewNames}";
                    EditorGUILayout.HelpBox(
                        $"{s.PeerLabel} is missing {s.MissingPackageCount} VPM package(s) / {s.MissingShaderCount} shader(s).{preview}",
                        MessageType.Warning);
                }
            }

            // Collapsible & scrollable local issues list with 1-click per-package Install / Update / Match buttons
            if (hasLocalIssues)
            {
                _showVpmIssues = EditorGUILayout.Foldout(
                    _showVpmIssues,
                    $"Package & Shader Notices ({checker.Issues.Count})",
                    true,
                    EditorStyles.foldoutHeader);

                if (_showVpmIssues)
                {
                    float scrollH = Mathf.Min(185f, checker.Issues.Count * 46f + 8f);
                    _vpmScrollPos = EditorGUILayout.BeginScrollView(_vpmScrollPos, GUILayout.Height(scrollH));
                    for (int i = 0; i < checker.Issues.Count; i++)
                    {
                        var issue = checker.Issues[i];
                        var msgType = issue.Severity == VpmIssueSeverity.Error ? MessageType.Error : MessageType.Warning;

                        EditorGUILayout.BeginHorizontal();
                        EditorGUILayout.HelpBox($"{issue.Title}\n{issue.Detail}", msgType);

                        if (!isInstalling && !string.IsNullOrEmpty(issue.PackageId))
                        {
                            var bg = GUI.backgroundColor;
                            if (issue.IsSelfPlugin)
                            {
                                GUI.backgroundColor = new Color(0.40f, 0.76f, 0.98f);
                                if (GUILayout.Button("Update\nPlugin", GUILayout.Width(68), GUILayout.Height(36)))
                                {
                                    session.UpdateVrcCollabPluginNow();
                                }
                            }
                            else if (!issue.IsVersionDiff)
                            {
                                GUI.backgroundColor = new Color(0.35f, 0.85f, 0.50f);
                                if (GUILayout.Button("Install", GUILayout.Width(68), GUILayout.Height(36)))
                                {
                                    session.InstallOrUpdateSingleVpmPackage(issue.PackageId, issue.RemoteVersion, allowOverwrite: false);
                                }
                            }
                            else if (issue.IsRemoteNewer)
                            {
                                GUI.backgroundColor = new Color(0.35f, 0.85f, 0.50f);
                                if (GUILayout.Button($"Update\nv{issue.RemoteVersion}", GUILayout.Width(68), GUILayout.Height(36)))
                                {
                                    session.InstallOrUpdateSingleVpmPackage(issue.PackageId, issue.RemoteVersion, allowOverwrite: true);
                                }
                            }
                            else
                            {
                                GUI.backgroundColor = new Color(0.65f, 0.78f, 0.95f);
                                if (GUILayout.Button($"Match\nv{issue.RemoteVersion}", GUILayout.Width(68), GUILayout.Height(36)))
                                {
                                    session.InstallOrUpdateSingleVpmPackage(issue.PackageId, issue.RemoteVersion, allowOverwrite: true);
                                }
                            }
                            GUI.backgroundColor = bg;
                        }
                        EditorGUILayout.EndHorizontal();
                    }
                    EditorGUILayout.EndScrollView();
                }
            }

            EditorGUILayout.EndVertical();
            EditorGUILayout.Space(6);
        }

        private void DrawVpmPackageManagerPanel(CollabSession session)
        {
            var installer = session.VpmInstaller;
            if (installer == null) return;

            int updates = installer.AvailableUpdatesCount;
            string header = updates > 0
                ? $"VPM Packages: Install & Update ({updates} update(s))"
                : "VPM Packages: Install & Update";

            bool nextShow = EditorGUILayout.Foldout(_showVpmManager, header, true, EditorStyles.foldoutHeader);
            if (nextShow != _showVpmManager)
            {
                _showVpmManager = nextShow;
                if (_showVpmManager && installer.CatalogPackages.Count == 0 && !installer.IsLoadingCatalog)
                {
                    session.RefreshVpmCatalog(forceReload: false);
                }
            }
            if (!_showVpmManager) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // Show progress bar when installing/updating offline as well
            if (installer.IsInstalling)
            {
                var rect = EditorGUILayout.GetControlRect(false, 20f);
                EditorGUI.ProgressBar(rect, installer.Progress, string.IsNullOrEmpty(installer.StatusText) ? "Working..." : installer.StatusText);
                if (GUILayout.Button("Cancel", EditorStyles.miniButton, GUILayout.Width(64)))
                    session.CancelVpmInstall();
                EditorGUILayout.Space(4);
            }

            // Top action bar: Refresh Catalog / Check Updates + Update All
            EditorGUILayout.BeginHorizontal();
            using (new EditorGUI.DisabledScope(installer.IsLoadingCatalog || installer.IsInstalling))
            {
                string refreshLabel = installer.IsLoadingCatalog
                    ? "Loading VPM Repos..."
                    : (installer.CatalogPackages.Count > 0 ? "Check Updates" : "Load VPM Catalog");
                if (GUILayout.Button(refreshLabel, GUILayout.Height(22)))
                {
                    session.RefreshVpmCatalog(forceReload: true);
                }
            }

            if (updates > 0)
            {
                using (new EditorGUI.DisabledScope(installer.IsInstalling))
                {
                    var bg = GUI.backgroundColor;
                    GUI.backgroundColor = new Color(0.35f, 0.85f, 0.50f);
                    if (GUILayout.Button($"Update All ({updates})", GUILayout.Width(110), GUILayout.Height(22)))
                    {
                        session.UpdateAllInstalledVpmPackagesNow();
                    }
                    GUI.backgroundColor = bg;
                }
            }
            EditorGUILayout.EndHorizontal();

            if (!string.IsNullOrEmpty(installer.CatalogStatus))
            {
                GUILayout.Label(installer.CatalogStatus, EditorStyles.wordWrappedMiniLabel);
            }

            if (!installer.IsInstalling && !string.IsNullOrEmpty(installer.LastSummary) && !session.IsConnected)
            {
                EditorGUILayout.HelpBox(installer.LastSummary, installer.UnresolvedPackages.Count > 0 ? MessageType.Warning : MessageType.Info);
            }

            // Search + filter bar
            if (installer.CatalogPackages.Count > 0)
            {
                EditorGUILayout.Space(2);
                EditorGUILayout.BeginHorizontal();
                GUILayout.Label("Search:", EditorStyles.miniLabel, GUILayout.Width(44));
                _vpmSearchInput = EditorGUILayout.TextField(_vpmSearchInput);
                if (!string.IsNullOrEmpty(_vpmSearchInput) && GUILayout.Button("X", EditorStyles.miniButton, GUILayout.Width(20)))
                    _vpmSearchInput = "";
                EditorGUILayout.EndHorizontal();

                _vpmCatalogFilterIdx = GUILayout.Toolbar(
                    _vpmCatalogFilterIdx,
                    new[] { "All", updates > 0 ? $"Updates ({updates})" : "Updates", "Installed" },
                    EditorStyles.miniButton);

                string query = (_vpmSearchInput ?? "").Trim();
                int shown = 0;

                _vpmCatalogScrollPos = EditorGUILayout.BeginScrollView(_vpmCatalogScrollPos, GUILayout.Height(170f));
                for (int i = 0; i < installer.CatalogPackages.Count; i++)
                {
                    var pkg = installer.CatalogPackages[i];
                    if (_vpmCatalogFilterIdx == 1 && !pkg.HasUpdate) continue;
                    if (_vpmCatalogFilterIdx == 2 && !pkg.IsInstalled) continue;

                    if (!string.IsNullOrEmpty(query) &&
                        pkg.DisplayName.IndexOf(query, System.StringComparison.OrdinalIgnoreCase) < 0 &&
                        pkg.PackageId.IndexOf(query, System.StringComparison.OrdinalIgnoreCase) < 0 &&
                        pkg.Description.IndexOf(query, System.StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        continue;
                    }

                    shown++;
                    if (shown > 60)
                    {
                        GUILayout.Label("Refine search to see more packages...", EditorStyles.centeredGreyMiniLabel);
                        break;
                    }

                    EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
                    EditorGUILayout.BeginVertical();
                    GUILayout.Label(pkg.DisplayName, EditorStyles.miniBoldLabel);
                    string verLine = pkg.IsInstalled
                        ? (pkg.HasUpdate ? $"{pkg.PackageId}  (v{pkg.InstalledVersion} -> v{pkg.LatestVersion})" : $"{pkg.PackageId}  (v{pkg.InstalledVersion})")
                        : $"{pkg.PackageId}  (v{pkg.LatestVersion})";
                    GUILayout.Label(verLine, EditorStyles.miniLabel);
                    EditorGUILayout.EndVertical();

                    using (new EditorGUI.DisabledScope(installer.IsInstalling))
                    {
                        var bg = GUI.backgroundColor;
                        if (string.Equals(pkg.PackageId, "com.vrcnoobb.vrccollab", System.StringComparison.OrdinalIgnoreCase))
                        {
                            if (pkg.HasUpdate)
                            {
                                GUI.backgroundColor = new Color(0.40f, 0.76f, 0.98f);
                                if (GUILayout.Button("Update", EditorStyles.miniButton, GUILayout.Width(58), GUILayout.Height(26)))
                                    session.UpdateVrcCollabPluginNow();
                            }
                            else
                            {
                                GUILayout.Label("Current", EditorStyles.centeredGreyMiniLabel, GUILayout.Width(58));
                            }
                        }
                        else if (pkg.HasUpdate)
                        {
                            GUI.backgroundColor = new Color(0.35f, 0.85f, 0.50f);
                            if (GUILayout.Button("Update", EditorStyles.miniButton, GUILayout.Width(58), GUILayout.Height(26)))
                                session.InstallOrUpdateSingleVpmPackage(pkg.PackageId, pkg.LatestVersion, allowOverwrite: true);
                        }
                        else if (!pkg.IsInstalled)
                        {
                            GUI.backgroundColor = new Color(0.42f, 0.76f, 0.98f);
                            if (GUILayout.Button("Install", EditorStyles.miniButton, GUILayout.Width(58), GUILayout.Height(26)))
                                session.InstallOrUpdateSingleVpmPackage(pkg.PackageId, pkg.LatestVersion, allowOverwrite: false);
                        }
                        else
                        {
                            GUILayout.Label("Installed", EditorStyles.centeredGreyMiniLabel, GUILayout.Width(58));
                        }
                        GUI.backgroundColor = bg;
                    }
                    EditorGUILayout.EndHorizontal();
                }

                if (shown == 0)
                {
                    GUILayout.Label("No matching packages found.", EditorStyles.centeredGreyMiniLabel);
                }
                EditorGUILayout.EndScrollView();
            }

            // Manual Install by Package ID + Add Custom VPM Repository URL
            EditorGUILayout.Space(4);
            GUILayout.Label("Install / Update by Package ID (optional version)", EditorStyles.miniBoldLabel);
            EditorGUILayout.BeginHorizontal();
            _manualPkgIdInput = EditorGUILayout.TextField(_manualPkgIdInput);
            _manualPkgVerInput = EditorGUILayout.TextField(_manualPkgVerInput, GUILayout.Width(68));
            using (new EditorGUI.DisabledScope(installer.IsInstalling || string.IsNullOrWhiteSpace(_manualPkgIdInput)))
            {
                if (GUILayout.Button("Install", EditorStyles.miniButton, GUILayout.Width(54), GUILayout.Height(19)))
                {
                    session.InstallOrUpdateSingleVpmPackage(_manualPkgIdInput, _manualPkgVerInput, allowOverwrite: true);
                    _manualPkgIdInput = "";
                    _manualPkgVerInput = "";
                }
            }
            EditorGUILayout.EndHorizontal();

            GUILayout.Label("Add Custom VPM Repo URL (HTTPS index.json / vpm.json)", EditorStyles.miniBoldLabel);
            EditorGUILayout.BeginHorizontal();
            _customRepoInput = EditorGUILayout.TextField(_customRepoInput);
            using (new EditorGUI.DisabledScope(installer.IsLoadingCatalog || !VpmCompatibilityChecker.IsSafeHttpsUrl(_customRepoInput)))
            {
                if (GUILayout.Button("Add Repo", EditorStyles.miniButton, GUILayout.Width(68), GUILayout.Height(19)))
                {
                    string existing = (CollabSettings.CustomVpmRepoUrls ?? "").Trim();
                    string trimmed = _customRepoInput.Trim();
                    if (existing.IndexOf(trimmed, System.StringComparison.OrdinalIgnoreCase) < 0)
                    {
                        CollabSettings.CustomVpmRepoUrls = string.IsNullOrEmpty(existing)
                            ? trimmed
                            : existing + "\n" + trimmed;
                    }
                    _customRepoInput = "";
                    session.RefreshVpmCatalog(forceReload: true);
                }
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private static void DrawPeersPanel(CollabSession session)
        {
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUILayout.Label($"Collaborators ({session.Peers.Count})", EditorStyles.boldLabel);

            string kickTargetId = null;
            foreach (var peer in session.Peers.Values)
            {
                EditorGUILayout.BeginHorizontal();

                Color c = ColorUtility.TryParseHtmlString(peer.color, out var parsed) ? parsed : Color.cyan;
                var prev = GUI.contentColor;
                GUI.contentColor = peer.online ? c : Color.gray;
                GUILayout.Label("●", GUILayout.Width(14));
                GUI.contentColor = prev;

                string selfTag = peer.peerId == session.PeerId ? " (You)" : "";
                string permLabel = peer.role == "host"
                    ? " [Host]"
                    : (peer.permission == PeerPermissions.Viewer ? " [Viewer]" : " [Editor]");
                string offlineTag = peer.online ? "" : " (Reconnecting)";
                GUILayout.Label($"{peer.displayName}{selfTag}{permLabel}{offlineTag}", GUILayout.ExpandWidth(true));

                if (peer.peerId != session.PeerId &&
                    session.Presence.RemotePeers.TryGetValue(peer.peerId, out var pres) &&
                    pres.HasCamera)
                {
                    if (GUILayout.Button("View", EditorStyles.miniButton, GUILayout.Width(42)))
                    {
                        session.FocusOnPeerCamera(peer.peerId);
                    }
                }

                // Host moderation controls (toggle Editor <-> Viewer, or Kick)
                if (session.IsHost && peer.peerId != session.PeerId && peer.role != "host")
                {
                    bool isViewer = peer.permission == PeerPermissions.Viewer;
                    string permBtn = isViewer ? "Make Editor" : "Read-Only";
                    if (GUILayout.Button(permBtn, EditorStyles.miniButton, GUILayout.Width(76)))
                    {
                        session.SetPeerPermission(peer.peerId, isViewer ? PeerPermissions.Editor : PeerPermissions.Viewer);
                    }

                    var bg = GUI.backgroundColor;
                    GUI.backgroundColor = new Color(0.95f, 0.45f, 0.45f);
                    if (GUILayout.Button("Kick", EditorStyles.miniButton, GUILayout.Width(40)))
                    {
                        kickTargetId = peer.peerId;
                    }
                    GUI.backgroundColor = bg;
                }

                EditorGUILayout.EndHorizontal();
            }

            if (!string.IsNullOrEmpty(kickTargetId))
            {
                session.KickPeer(kickTargetId);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSoftLocksPanel(CollabSession session)
        {
            var locks = session.SoftLocks;
            int totalLocks = locks.LocalManualLocks.Count + locks.RemoteLocks.Count;
            _showSoftLocks = EditorGUILayout.Foldout(
                _showSoftLocks,
                totalLocks > 0 ? $"Soft Locks ({totalLocks} active)" : "Soft Locks (Objects / Materials / Animators)",
                true,
                EditorStyles.foldoutHeader);
            if (!_showSoftLocks) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            using (new EditorGUI.DisabledScope(!session.CanEdit || Selection.activeObject == null))
            {
                bool isSelLocked = Selection.activeObject != null && locks.IsLocallyLocked(Selection.activeObject);
                string selName = Selection.activeObject != null ? Selection.activeObject.name : "Nothing selected";
                string btnLabel = isSelLocked ? $"Unlock Selected ({selName})" : $"Lock Selected ({selName})";
                if (GUILayout.Button(btnLabel, GUILayout.Height(22)))
                {
                    session.ToggleManualLockOnSelection();
                }
            }

            if (locks.LocalManualLocks.Count > 0)
            {
                EditorGUILayout.Space(2);
                string unlockKey = null;
                foreach (var entry in locks.LocalManualLocks.Values)
                {
                    EditorGUILayout.BeginHorizontal();
                    GUILayout.Label($"[YOUR LOCK] {entry.TargetLabel}", EditorStyles.miniBoldLabel, GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("Ping", EditorStyles.miniButton, GUILayout.Width(42)))
                    {
                        var targetObj = locks.ResolveObjectFromKey(entry.TargetKey);
                        if (targetObj != null) EditorGUIUtility.PingObject(targetObj);
                    }
                    if (GUILayout.Button("Unlock", EditorStyles.miniButton, GUILayout.Width(52)))
                    {
                        unlockKey = entry.TargetKey;
                    }
                    EditorGUILayout.EndHorizontal();
                }
                if (!string.IsNullOrEmpty(unlockKey))
                    session.ReleaseManualLock(unlockKey);
            }

            if (locks.RemoteLocks.Count > 0)
            {
                EditorGUILayout.Space(2);
                foreach (var entry in locks.RemoteLocks.Values)
                {
                    EditorGUILayout.BeginHorizontal();
                    var prev = GUI.contentColor;
                    GUI.contentColor = Color.Lerp(entry.Color, Color.white, 0.45f);
                    string kind = entry.ExplicitLock ? "LOCK" : "Editing";
                    GUILayout.Label($"[{kind}] {entry.TargetLabel} — {entry.DisplayName}", EditorStyles.miniLabel, GUILayout.ExpandWidth(true));
                    GUI.contentColor = prev;

                    if (GUILayout.Button("Ping", EditorStyles.miniButton, GUILayout.Width(42)))
                    {
                        var targetObj = locks.ResolveObjectFromKey(entry.TargetKey);
                        if (targetObj != null) EditorGUIUtility.PingObject(targetObj);
                    }
                    EditorGUILayout.EndHorizontal();
                }
            }
            else if (locks.LocalManualLocks.Count == 0)
            {
                GUILayout.Label("Lock AnimatorControllers, Materials, or GameObjects to warn teammates.", EditorStyles.wordWrappedMiniLabel);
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
                    GUILayout.Label(
                        $"Last scan: {assetSync.LastScannedAssetCount} safe asset(s) ({assetSync.LastBlockedAssetCount} blocked/ignored)",
                        EditorStyles.wordWrappedMiniLabel);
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

            GUILayout.Label("Security: .cs / .dll / .exe / .asmdef are strictly blocked.", EditorStyles.wordWrappedMiniLabel);
            EditorGUILayout.EndVertical();
        }

        private static void DrawAssetConflictsPanel(CollabSession session)
        {
            var conflicts = session.AssetSync.Conflicts;
            if (conflicts.Count == 0) return;

            var prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(1f, 0.72f, 0.35f, 0.55f);
            EditorGUILayout.BeginVertical(EditorStyles.helpBox);
            GUI.backgroundColor = prevBg;

            GUILayout.Label($"Asset Conflicts Protected ({conflicts.Count})", EditorStyles.boldLabel);
            GUILayout.Label("Remote changes arrived for locally modified files. Safety backups were saved in Library/VRCCollabCheckpoints/conflicts/.", EditorStyles.wordWrappedMiniLabel);

            string keepRemoteId = null;
            string keepLocalId = null;
            for (int i = 0; i < conflicts.Count; i++)
            {
                var c = conflicts[i];
                EditorGUILayout.BeginVertical(EditorStyles.helpBox);
                GUILayout.Label($"{c.AssetPath}  ({c.DetectedAt})", EditorStyles.miniBoldLabel);

                EditorGUILayout.BeginHorizontal();
                var bg = GUI.backgroundColor;
                GUI.backgroundColor = new Color(0.45f, 0.78f, 1f);
                if (GUILayout.Button("Keep Remote", EditorStyles.miniButton, GUILayout.Height(20)))
                    keepRemoteId = c.Id;

                GUI.backgroundColor = new Color(0.4f, 0.85f, 0.45f);
                if (GUILayout.Button("Keep Local & Push", EditorStyles.miniButton, GUILayout.Height(20)))
                    keepLocalId = c.Id;
                GUI.backgroundColor = bg;

                if (!string.IsNullOrEmpty(c.LocalBackupPath) && File.Exists(c.LocalBackupPath))
                {
                    if (GUILayout.Button("Backup", EditorStyles.miniButton, GUILayout.Width(54), GUILayout.Height(20)))
                        EditorUtility.RevealInFinder(c.LocalBackupPath);
                }
                EditorGUILayout.EndHorizontal();
                EditorGUILayout.EndVertical();
            }

            if (!string.IsNullOrEmpty(keepRemoteId))
                session.AssetSync.ResolveConflictKeepRemote(keepRemoteId);
            else if (!string.IsNullOrEmpty(keepLocalId))
                session.AssetSync.ResolveConflictKeepLocal(keepLocalId);

            EditorGUILayout.EndVertical();
        }

        private void DrawChatAndPingsPanel(CollabSession session)
        {
            var chat = session.Chat;
            var pings = session.ScenePings;
            int unread = chat.UnreadCount;
            string header = unread > 0
                ? $"Chat & 3D Pings ({unread} unread)"
                : $"Chat & 3D Pings ({chat.Messages.Count})";

            bool nextShow = EditorGUILayout.Foldout(_showChatAndPings, header, true, EditorStyles.foldoutHeader);
            if (nextShow != _showChatAndPings)
            {
                _showChatAndPings = nextShow;
                if (_showChatAndPings) chat.MarkRead();
            }
            if (!_showChatAndPings) return;

            if (unread > 0) chat.MarkRead();

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            // 3D Ping controls
            EditorGUILayout.BeginHorizontal();
            var prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.38f, 0.82f, 0.95f);
            string selLabel = Selection.activeGameObject != null ? Selection.activeGameObject.name : "Scene Pivot";
            if (GUILayout.Button($"Ping 3D ({selLabel})", GUILayout.Height(22)))
            {
                session.PingSelectionOrPivot();
            }
            GUI.backgroundColor = prevBg;
            EditorGUILayout.EndHorizontal();
            GUILayout.Label("Tip: Alt + Middle-Click anywhere in Scene View to drop a 3D ping.", EditorStyles.miniLabel);

            // Recent 3D pings with [Go] camera focus button
            if (pings.RecentPings.Count > 0)
            {
                EditorGUILayout.Space(2);
                int showCount = Mathf.Min(3, pings.RecentPings.Count);
                for (int i = 0; i < showCount; i++)
                {
                    var p = pings.RecentPings[i];
                    EditorGUILayout.BeginHorizontal();
                    var prev = GUI.contentColor;
                    GUI.contentColor = Color.Lerp(p.Color, Color.white, 0.4f);
                    GUILayout.Label($"[{p.TimeStamp}] {p.DisplayName}: {p.Label}", EditorStyles.miniLabel, GUILayout.ExpandWidth(true));
                    GUI.contentColor = prev;
                    if (GUILayout.Button("Go", EditorStyles.miniButton, GUILayout.Width(32)))
                    {
                        session.FocusOnScenePosition(p.Position, p.TargetNetId);
                    }
                    EditorGUILayout.EndHorizontal();
                }
            }

            EditorGUILayout.Space(4);

            // Scrollable chat messages
            if (chat.Messages.Count > 0)
            {
                float chatH = Mathf.Min(130f, Mathf.Max(54f, chat.Messages.Count * 22f + 10f));
                _chatScrollPos = EditorGUILayout.BeginScrollView(_chatScrollPos, GUILayout.Height(chatH));
                for (int i = 0; i < chat.Messages.Count; i++)
                {
                    var m = chat.Messages[i];
                    EditorGUILayout.BeginHorizontal();
                    var prev = GUI.contentColor;
                    GUI.contentColor = Color.Lerp(m.Color, Color.white, 0.45f);
                    GUILayout.Label($"[{m.TimeStamp}] {m.DisplayName}:", EditorStyles.miniBoldLabel, GUILayout.ExpandWidth(false));
                    GUI.contentColor = prev;
                    GUILayout.Label(m.Text, EditorStyles.wordWrappedMiniLabel, GUILayout.ExpandWidth(true));
                    if (m.HasFocusPos)
                    {
                        string goTip = string.IsNullOrEmpty(m.FocusLabel) ? "Go" : m.FocusLabel;
                        if (GUILayout.Button(new GUIContent("Go", $"Focus camera on {goTip}"), EditorStyles.miniButton, GUILayout.Width(30)))
                        {
                            session.FocusOnScenePosition(m.FocusPos, m.FocusNetId);
                        }
                    }
                    EditorGUILayout.EndHorizontal();
                }
                EditorGUILayout.EndScrollView();
            }
            else
            {
                GUILayout.Label("No chat messages yet. Say hi or pin a 3D spot for your team!", EditorStyles.wordWrappedMiniLabel);
            }

            // Input bar with Enter-to-send support
            EditorGUILayout.BeginHorizontal();
            GUI.SetNextControlName("VRCCollabChatInput");
            _chatInput = EditorGUILayout.TextField(_chatInput);
            _chatAttachFocus = GUILayout.Toggle(_chatAttachFocus, new GUIContent("Pin", "Attach selected object / Scene View pivot to this message"), "Button", GUILayout.Width(36), GUILayout.Height(19));

            bool enterPressed = Event.current.type == EventType.KeyDown
                && (Event.current.keyCode == KeyCode.Return || Event.current.keyCode == KeyCode.KeypadEnter)
                && GUI.GetNameOfFocusedControl() == "VRCCollabChatInput";

            if (GUILayout.Button("Send", GUILayout.Width(48), GUILayout.Height(19)) || enterPressed)
            {
                if (session.SendChatMessage(_chatInput, _chatAttachFocus))
                {
                    _chatInput = "";
                    _chatScrollPos.y = float.MaxValue;
                    GUI.FocusControl(null);
                    if (enterPressed) Event.current.Use();
                }
            }
            EditorGUILayout.EndHorizontal();

            EditorGUILayout.EndVertical();
        }

        private void DrawCheckpointsPanel(CollabSession session)
        {
            var cp = session.Checkpoints;
            int count = cp.Checkpoints.Count;
            string header = count > 0
                ? $"Scene Checkpoints ({count} saved in Library/)"
                : "Scene Checkpoints (1-Click Safe Rollback)";

            _showCheckpoints = EditorGUILayout.Foldout(_showCheckpoints, header, true, EditorStyles.foldoutHeader);
            if (!_showCheckpoints) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

            EditorGUILayout.BeginHorizontal();
            _checkpointLabelInput = EditorGUILayout.TextField(_checkpointLabelInput);
            var prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(0.42f, 0.80f, 0.52f);
            if (GUILayout.Button("Save", GUILayout.Width(56), GUILayout.Height(19)))
            {
                session.CreateCheckpoint(string.IsNullOrWhiteSpace(_checkpointLabelInput) ? "Manual Checkpoint" : _checkpointLabelInput);
                _checkpointLabelInput = "";
            }
            GUI.backgroundColor = prevBg;
            if (GUILayout.Button("Folder", GUILayout.Width(52), GUILayout.Height(19)))
            {
                cp.RevealInFileManager();
            }
            EditorGUILayout.EndHorizontal();

            GUILayout.Label("Stored gzipped in Library/VRCCollabCheckpoints/ (never touches Assets/ or Git).", EditorStyles.wordWrappedMiniLabel);

            if (count > 0)
            {
                EditorGUILayout.Space(4);
                string restoreId = null;
                string deleteId = null;
                for (int i = 0; i < count; i++)
                {
                    var item = cp.Checkpoints[i];
                    EditorGUILayout.BeginHorizontal();
                    string tag = item.isAuto ? "[Auto] " : "";
                    string info = $"{tag}{item.label}  ({item.createdLocal} · {item.objectCount} obj · {AssetSyncHandler.FormatBytes(item.compressedBytes)})";
                    GUILayout.Label(info, EditorStyles.wordWrappedMiniLabel, GUILayout.ExpandWidth(true));
                    if (GUILayout.Button("Restore", EditorStyles.miniButton, GUILayout.Width(54)))
                        restoreId = item.id;
                    if (GUILayout.Button("X", EditorStyles.miniButton, GUILayout.Width(22)))
                        deleteId = item.id;
                    EditorGUILayout.EndHorizontal();
                }

                if (!string.IsNullOrEmpty(restoreId))
                    session.RestoreCheckpoint(restoreId, showConfirmDialog: true);
                else if (!string.IsNullOrEmpty(deleteId))
                    cp.DeleteCheckpoint(deleteId);
            }

            EditorGUILayout.EndVertical();
        }

        private void DrawSyncOptions(CollabSession session)
        {
            _showSyncOptions = EditorGUILayout.Foldout(_showSyncOptions, "Sync Settings (VRChat / lilToon / Poiyomi)", true, EditorStyles.foldoutHeader);
            if (!_showSyncOptions) return;

            EditorGUILayout.BeginVertical(EditorStyles.helpBox);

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

            CollabSettings.AutoSyncVrcAssets = EditorGUILayout.ToggleLeft("Auto-Sync VRChat Animators / Menus / Params", CollabSettings.AutoSyncVrcAssets);
            CollabSettings.SyncAv3Emulator = EditorGUILayout.ToggleLeft("Sync AV3 Emulator / Gesture Manager in Play Mode", CollabSettings.SyncAv3Emulator);
            CollabSettings.AutoCheckpointOnSync = EditorGUILayout.ToggleLeft("Auto-Checkpoint Before Remote Sync (Library/)", CollabSettings.AutoCheckpointOnSync);
            CollabSettings.ShowSceneGizmos = EditorGUILayout.ToggleLeft("Show Peer Cameras & Selection Gizmos", CollabSettings.ShowSceneGizmos);
            CollabSettings.ShowHierarchyBadges = EditorGUILayout.ToggleLeft("Show Hierarchy Selection & Lock Pills", CollabSettings.ShowHierarchyBadges);
            CollabSettings.AutoSoftLockOnSelect = EditorGUILayout.ToggleLeft("Auto Soft-Lock Selected Object / Asset", CollabSettings.AutoSoftLockOnSelect);
            CollabSettings.ShowInspectorLockBanner = EditorGUILayout.ToggleLeft("Show Inspector Lock Warning Banner", CollabSettings.ShowInspectorLockBanner);
            CollabSettings.AutoReconnectOnDomainReload = EditorGUILayout.ToggleLeft("Auto-Resume on Domain Reload", CollabSettings.AutoReconnectOnDomainReload);
            CollabSettings.AutoInstallMissingVpmPackages = EditorGUILayout.ToggleLeft("Auto-Install Missing VPM Packages & Shaders (Guest)", CollabSettings.AutoInstallMissingVpmPackages);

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
