using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRCCollab.Editor.Network;
using VRCCollab.Editor.Presence;
using VRCCollab.Editor.Protocol;
using VRCCollab.Editor.Sync;

namespace VRCCollab.Editor.Core
{
    public enum SessionStatus
    {
        Offline,
        Connecting,
        Joining,
        Connected,
        Reconnecting
    }

    /// <summary>
    /// Central orchestrator for VRCCollab inside the Unity Editor.
    /// Survives Domain Reloads via SessionState + relay resume_session.
    /// Pauses outgoing sync automatically during Play Mode / avatar builds (NDMF-safe).
    /// </summary>
    [InitializeOnLoad]
    public sealed class CollabSession
    {
        public static CollabSession Instance { get; private set; }

        private enum PendingAction
        {
            None,
            CreateRoom,
            JoinRoom,
            ResumeSession
        }

        private readonly CollabWebSocketClient _ws;
        private readonly NetIdRegistry _registry;
        private readonly ObjectRefResolver _refResolver;
        private readonly PropertySyncHandler _propertySync;
        private readonly MaterialSyncHandler _materialSync;
        private readonly TransformSyncHandler _transformSync;
        private readonly HierarchySyncHandler _hierarchySync;
        private readonly SceneSnapshotSerializer _snapshotSerializer;
        private readonly PresenceTracker _presenceTracker;
        private readonly ScenePresenceOverlay _sceneOverlay;
        private readonly HierarchyPresenceGui _hierarchyGui;
        private readonly VpmCompatibilityChecker _vpmChecker;
        private readonly AssetSyncHandler _assetSync;
        private readonly LocalRelayServerManager _localRelay;

        private readonly Dictionary<string, PeerInfo> _peers = new Dictionary<string, PeerInfo>();
        private readonly Queue<Envelope> _pendingOpsDuringSnapshot = new Queue<Envelope>();
        private readonly List<string> _activityLog = new List<string>(128);

        private PendingAction _pendingAction = PendingAction.None;
        private string _pendingJoinRoomId = "";
        private double _lastPingTime;
        private double _reconnectAtTime;
        private bool _isPausedForPlayOrBuild;

        public SessionStatus Status { get; private set; } = SessionStatus.Offline;
        public string RoomId { get; private set; } = "";
        public string PeerId { get; private set; } = "";
        public string Role { get; private set; } = "";
        public string HostPeerId { get; private set; } = "";
        public bool HostOnline { get; private set; } = true;
        public long LastSeq { get; private set; }
        public long LastRttMs { get; private set; } = -1;
        public string LastError { get; private set; } = "";
        public bool IsHost => Role == "host";
        public bool IsConnected => Status == SessionStatus.Connected;
        public bool IsPausedForPlayOrBuild => _isPausedForPlayOrBuild;

        public IReadOnlyDictionary<string, PeerInfo> Peers => _peers;
        public IReadOnlyList<string> ActivityLog => _activityLog;
        public PresenceTracker Presence => _presenceTracker;
        public NetIdRegistry Registry => _registry;
        public VpmCompatibilityChecker VpmChecker => _vpmChecker;
        public AssetSyncHandler AssetSync => _assetSync;
        public LocalRelayServerManager LocalRelay => _localRelay;

        public event Action OnStateChanged;

        static CollabSession()
        {
            Instance = new CollabSession();
        }

        private CollabSession()
        {
            _ws = new CollabWebSocketClient();
            _registry = new NetIdRegistry();
            _refResolver = new ObjectRefResolver(_registry);
            _propertySync = new PropertySyncHandler(_registry, _refResolver, SendMutation);
            _materialSync = new MaterialSyncHandler(SendMutation, AddLog);
            _transformSync = new TransformSyncHandler(_registry, SendMutation);
            _hierarchySync = new HierarchySyncHandler(_registry, _propertySync, _transformSync, _materialSync, SendMutation, AddLog);
            _snapshotSerializer = new SceneSnapshotSerializer(_registry, _hierarchySync, _propertySync, _materialSync, AddLog);
            _presenceTracker = new PresenceTracker(_registry, SendPresence);
            _sceneOverlay = new ScenePresenceOverlay(_presenceTracker, _registry);
            _hierarchyGui = new HierarchyPresenceGui(_presenceTracker);
            _vpmChecker = new VpmCompatibilityChecker();
            _assetSync = new AssetSyncHandler(
                SendRouted,
                SendMutation,
                AddLog,
                onAssetsImported: () =>
                {
                    if (IsConnected && !IsHost)
                        RequestSnapshotFromHost();
                },
                onProgressChanged: NotifyChanged);
            _localRelay = new LocalRelayServerManager(AddLog, NotifyChanged);

            _ws.OnConnected += HandleWsConnected;
            _ws.OnDisconnected += HandleWsDisconnected;
            _ws.OnMessageReceived += HandleWsMessage;

            EditorApplication.update += OnEditorUpdate;
            EditorApplication.quitting += OnEditorQuitting;
            EditorApplication.playModeStateChanged += OnPlayModeStateChanged;
            AssemblyReloadEvents.beforeAssemblyReload += OnBeforeAssemblyReload;
            Selection.selectionChanged += OnSelectionChanged;
            ObjectChangeEvents.changesPublished += OnObjectChangesPublished;
            Undo.postprocessModifications += OnUndoPostprocess;
            SceneView.duringSceneGui += _sceneOverlay.OnSceneGUI;
            EditorApplication.hierarchyWindowItemOnGUI += _hierarchyGui.OnHierarchyWindowItemOnGUI;

            // Seamless Domain Reload recovery
            if (CollabSettings.AutoReconnectOnDomainReload &&
                CollabSettings.SessionActive &&
                !string.IsNullOrEmpty(CollabSettings.SessionRoomId) &&
                !string.IsNullOrEmpty(CollabSettings.SessionPeerId) &&
                !string.IsNullOrEmpty(CollabSettings.SessionResumeToken))
            {
                EditorApplication.delayCall += TryAutoResumeAfterReload;
            }
        }

        // ---- Public API for UI ----

        public void StartLocalServerAndHost()
        {
            int port = CollabSettings.LocalRelayPort;
            bool bindAll = CollabSettings.LocalRelayBindAll;
            _localRelay.StartServer(port, bindAll, (ok, err) =>
            {
                if (!ok)
                {
                    LastError = err;
                    NotifyChanged();
                    return;
                }
                CollabSettings.ServerUrl = $"ws://127.0.0.1:{port}/ws";
                HostRoom();
            });
        }

        public void HostRoom()
        {
            Disconnect(sendLeave: true);
            LastError = "";

            _registry.IndexActiveScene(clearExisting: true);
            _hierarchySync.PrimeSceneCache();
            _propertySync.ClearCache();
            _propertySync.PrimeSelectionCache();
            _materialSync.ClearCache();

            _pendingAction = PendingAction.CreateRoom;
            Status = SessionStatus.Connecting;
            AddLog($"Connecting to {CollabSettings.ServerUrl} to host room...");
            _ws.Connect(CollabSettings.ServerUrl);
            NotifyChanged();
        }

        public void JoinRoom(string roomCodeOrInvite)
        {
            if (!LocalRelayServerManager.TryParseInviteOrCode(roomCodeOrInvite, out string wsOverride, out string normalized))
            {
                LastError = "Enter a Room Code (VRC-XXXX-XX) or Invite URL (vrccollab://ip:port/VRC-XXXX-XX).";
                NotifyChanged();
                return;
            }

            if (!string.IsNullOrEmpty(wsOverride))
            {
                CollabSettings.ServerUrl = wsOverride;
                AddLog($"Parsed invite -> Server: {wsOverride}, Room: {normalized}");
            }

            Disconnect(sendLeave: true);
            LastError = "";

            _registry.IndexActiveScene(clearExisting: true);
            _hierarchySync.PrimeSceneCache();
            _propertySync.ClearCache();
            _materialSync.ClearCache();

            _pendingJoinRoomId = normalized;
            _pendingAction = PendingAction.JoinRoom;
            Status = SessionStatus.Connecting;
            AddLog($"Connecting to {CollabSettings.ServerUrl} to join {normalized}...");
            _ws.Connect(CollabSettings.ServerUrl);
            NotifyChanged();
        }

        public void Disconnect(bool sendLeave = true)
        {
            if (sendLeave && _ws.State == ConnectionState.Connected && !string.IsNullOrEmpty(RoomId))
            {
                SendEnvelope(Envelope.Create(MessageTypes.LeaveRoom, RoomId, PeerId, new LeaveRoomPayload()));
            }

            _pendingAction = PendingAction.None;
            _reconnectAtTime = 0;
            _ws.Disconnect("User disconnected");

            Status = SessionStatus.Offline;
            RoomId = "";
            PeerId = "";
            Role = "";
            HostPeerId = "";
            HostOnline = true;
            LastSeq = 0;
            LastRttMs = -1;

            _peers.Clear();
            _presenceTracker.Clear();
            _pendingOpsDuringSnapshot.Clear();
            _snapshotSerializer.ResetIncoming();
            _transformSync.Clear();
            _propertySync.ClearCache();
            _materialSync.ClearCache();
            _hierarchySync.ClearCache();
            _vpmChecker.Clear();
            _assetSync.Reset();

            CollabSettings.ClearSession();
            SceneView.RepaintAll();
            EditorApplication.RepaintHierarchyWindow();
            NotifyChanged();
        }

        public void PushScopedAssetsNow()
        {
            if (!IsConnected || !IsHost) return;
            _assetSync.SendScopedAssetManifest("");
        }

        public void OnLocalAssetsPostprocessed(string[] importedAssets, string[] deletedAssets)
        {
            if (!IsConnected || _isPausedForPlayOrBuild || BuildPipeline.isBuildingPlayer || _snapshotSerializer.IsReceivingSnapshot)
                return;
            _assetSync.OnLocalAssetsPostprocessed(
                importedAssets,
                deletedAssets,
                ActiveServerUrl(),
                RoomId,
                PeerId,
                CollabSettings.SessionResumeToken);
        }

        public void RequestSnapshotFromHost()
        {
            if (!IsConnected || IsHost) return;
            var req = new SnapshotRequestPayload
            {
                requesterPeerId = PeerId,
                sceneName = SceneManager.GetActiveScene().name
            };
            SendEnvelope(Envelope.Create(MessageTypes.SnapshotRequest, RoomId, PeerId, req, HostPeerId));
            AddLog("Requested full scene snapshot from Host...");
        }

        public void ForceSyncSelectedMaterials()
        {
            if (!IsConnected) return;
            var mats = new HashSet<Material>();
            foreach (var obj in Selection.objects)
            {
                if (obj is Material m) mats.Add(m);
            }
            foreach (var go in Selection.gameObjects)
            {
                foreach (var r in go.GetComponents<Renderer>())
                {
                    if (r.sharedMaterials == null) continue;
                    foreach (var m in r.sharedMaterials)
                    {
                        if (m != null) mats.Add(m);
                    }
                }
            }
            if (mats.Count == 0)
            {
                AddLog("No materials selected to sync.");
                return;
            }
            foreach (var m in mats)
            {
                _materialSync.ForceSyncMaterial(m);
            }
        }

        public void FocusOnPeerCamera(string peerId)
        {
            if (!_presenceTracker.RemotePeers.TryGetValue(peerId, out var p) || !p.HasCamera) return;
            var sv = SceneView.lastActiveSceneView;
            if (sv == null) return;
            sv.LookAt(p.Pivot, p.CamRot, Mathf.Max(0.5f, Vector3.Distance(p.CamPos, p.Pivot)));
            sv.Repaint();
        }

        // ---- Domain Reload & Lifecycle ----

        private void TryAutoResumeAfterReload()
        {
            if (Status != SessionStatus.Offline) return;
            if (!CollabSettings.SessionActive) return;

            RoomId = CollabSettings.SessionRoomId;
            PeerId = CollabSettings.SessionPeerId;
            Role = CollabSettings.SessionRole;
            HostPeerId = CollabSettings.SessionHostPeerId;
            LastSeq = CollabSettings.SessionLastSeq;

            int restored = _registry.RestoreFromSessionState();
            _registry.IndexActiveScene(clearExisting: false);
            _hierarchySync.PrimeSceneCache();
            _propertySync.PrimeSelectionCache();

            _pendingAction = PendingAction.ResumeSession;
            Status = SessionStatus.Reconnecting;
            AddLog($"Resuming room {RoomId} after Domain Reload (restored {restored} NetIds, seq={LastSeq})...");
            _ws.Connect(ActiveServerUrl());
            NotifyChanged();
        }

        private void OnBeforeAssemblyReload()
        {
            if (Status == SessionStatus.Connected || Status == SessionStatus.Reconnecting)
            {
                CollabSettings.SessionActive = true;
                CollabSettings.SessionLastSeq = LastSeq;
                _registry.SaveToSessionState();
            }
            // Close socket cleanly without sending leave_room so relay triggers the 60s Domain Reload grace period!
            // NOTE: Do NOT call _localRelay.StopServer() here — the sidecar stays alive across Domain Reloads!
            _localRelay.Dispose();
            _assetSync.Dispose();
            _ws.Dispose();
        }

        private void OnEditorQuitting()
        {
            Disconnect(sendLeave: true);
            if (_localRelay.IsRunning)
                _localRelay.StopServer();
            _localRelay.Dispose();
            _assetSync.Dispose();
            _ws.Dispose();
        }

        private void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            _isPausedForPlayOrBuild =
                state == PlayModeStateChange.ExitingEditMode ||
                state == PlayModeStateChange.EnteredPlayMode ||
                state == PlayModeStateChange.ExitingPlayMode;

            if (state == PlayModeStateChange.EnteredEditMode && IsConnected)
            {
                _registry.IndexActiveScene(clearExisting: false);
                _hierarchySync.PrimeSceneCache();
                _propertySync.PrimeSelectionCache();
            }
            NotifyChanged();
        }

        private void OnSelectionChanged()
        {
            if (IsConnected && !_isPausedForPlayOrBuild)
            {
                _propertySync.PrimeSelectionCache();
            }
        }

        private void OnObjectChangesPublished(ref ObjectChangeEventStream stream)
        {
            if (!IsConnected || _isPausedForPlayOrBuild || BuildPipeline.isBuildingPlayer || _snapshotSerializer.IsReceivingSnapshot)
                return;
            _hierarchySync.OnObjectChangesPublished(ref stream);
        }

        private UndoPropertyModification[] OnUndoPostprocess(UndoPropertyModification[] modifications)
        {
            if (IsConnected && !_isPausedForPlayOrBuild && !BuildPipeline.isBuildingPlayer && !_snapshotSerializer.IsReceivingSnapshot)
            {
                _transformSync.OnUndoPostprocess(modifications);
                _propertySync.OnUndoPostprocess(modifications);
            }
            return modifications;
        }

        private void OnEditorUpdate()
        {
            _ws.PumpMainThread();
            _assetSync.PumpMainThread();
            _localRelay.PumpMainThread();

            double now = EditorApplication.timeSinceStartup;

            // Scheduled reconnect attempt
            if (Status == SessionStatus.Reconnecting && _reconnectAtTime > 0 && now >= _reconnectAtTime)
            {
                _reconnectAtTime = 0;
                if (CollabSettings.SessionActive)
                {
                    _pendingAction = PendingAction.ResumeSession;
                    string url = !string.IsNullOrEmpty(CollabSettings.SessionServerUrl) ? CollabSettings.SessionServerUrl : CollabSettings.ServerUrl;
                    _ws.Connect(url);
                }
            }

            if (!IsConnected) return;

            // Keepalive ping every 10s
            if (now - _lastPingTime >= 10.0)
            {
                _lastPingTime = now;
                SendEnvelope(Envelope.Create(MessageTypes.Ping, RoomId, PeerId, new PingPongPayload
                {
                    clientTime = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()
                }));
            }

            if (_isPausedForPlayOrBuild || BuildPipeline.isBuildingPlayer || _snapshotSerializer.IsReceivingSnapshot)
                return;

            _transformSync.Tick(now);
            _propertySync.Tick(now);
            _materialSync.Tick(now);
            _presenceTracker.Tick(now, PeerId);
        }

        // ---- WebSocket Handlers ----

        private void HandleWsConnected()
        {
            Status = SessionStatus.Joining;
            string projectName = Application.productName;
            if (string.IsNullOrEmpty(projectName)) projectName = "UnityProject";

            switch (_pendingAction)
            {
                case PendingAction.CreateRoom:
                    SendEnvelope(Envelope.Create(MessageTypes.CreateRoom, "", "", new CreateRoomPayload
                    {
                        displayName = CollabSettings.DisplayName,
                        color = CollabSettings.PeerColorHex,
                        unityVersion = Application.unityVersion,
                        projectName = projectName
                    }));
                    break;

                case PendingAction.JoinRoom:
                    SendEnvelope(Envelope.Create(MessageTypes.JoinRoom, _pendingJoinRoomId, "", new JoinRoomPayload
                    {
                        roomId = _pendingJoinRoomId,
                        displayName = CollabSettings.DisplayName,
                        color = CollabSettings.PeerColorHex,
                        unityVersion = Application.unityVersion,
                        projectName = projectName
                    }));
                    break;

                case PendingAction.ResumeSession:
                    SendEnvelope(Envelope.Create(MessageTypes.ResumeSession, CollabSettings.SessionRoomId, CollabSettings.SessionPeerId, new ResumeSessionPayload
                    {
                        roomId = CollabSettings.SessionRoomId,
                        peerId = CollabSettings.SessionPeerId,
                        resumeToken = CollabSettings.SessionResumeToken,
                        lastSeq = LastSeq
                    }));
                    break;
            }
            NotifyChanged();
        }

        private void HandleWsDisconnected(string reason)
        {
            if (Status == SessionStatus.Offline) return;

            if (CollabSettings.SessionActive && !string.IsNullOrEmpty(CollabSettings.SessionResumeToken))
            {
                Status = SessionStatus.Reconnecting;
                LastError = reason;
                _reconnectAtTime = EditorApplication.timeSinceStartup + 2.0;
                AddLog($"Disconnected ({reason}). Retrying resume in 2s...");
            }
            else
            {
                Status = SessionStatus.Offline;
                LastError = reason;
                AddLog($"Disconnected: {reason}");
            }
            NotifyChanged();
        }

        private void HandleWsMessage(string rawJson)
        {
            Envelope env;
            try
            {
                env = JsonUtility.FromJson<Envelope>(rawJson);
            }
            catch (Exception ex)
            {
                AddLog($"Bad envelope JSON: {ex.Message}");
                return;
            }
            if (env == null || string.IsNullOrEmpty(env.type)) return;

            switch (env.type)
            {
                case MessageTypes.RoomCreated:
                    HandleRoomCreated(JsonUtility.FromJson<RoomCreatedPayload>(env.payload));
                    break;

                case MessageTypes.RoomJoined:
                    HandleRoomJoined(JsonUtility.FromJson<RoomJoinedPayload>(env.payload));
                    break;

                case MessageTypes.SessionResumed:
                    HandleSessionResumed(JsonUtility.FromJson<SessionResumedPayload>(env.payload));
                    break;

                case MessageTypes.PeerJoined:
                {
                    var pj = JsonUtility.FromJson<PeerJoinedPayload>(env.payload);
                    if (pj?.peer != null && !string.IsNullOrEmpty(pj.peer.peerId))
                    {
                        _peers[pj.peer.peerId] = pj.peer;
                        AddLog($"{pj.peer.displayName} joined ({pj.peer.role}).");
                        if (!string.IsNullOrEmpty(pj.peer.unityVersion) && pj.peer.unityVersion != Application.unityVersion)
                        {
                            AddLog($"Warning: {pj.peer.displayName} uses Unity {pj.peer.unityVersion} (local: {Application.unityVersion}).");
                        }

                        // Send our VPM manifest to the newcomer
                        SendLocalVpmManifest(pj.peer.peerId);

                        // Host auto-syncs scoped avatar/scene assets to joining guests
                        if (IsHost && CollabSettings.AutoSyncAssetsOnJoin && pj.peer.peerId != PeerId)
                        {
                            _assetSync.SendScopedAssetManifest(pj.peer.peerId);
                        }

                        NotifyChanged();
                    }
                    break;
                }

                case MessageTypes.PeerLeft:
                {
                    var pl = JsonUtility.FromJson<PeerLeftPayload>(env.payload);
                    if (pl != null && !string.IsNullOrEmpty(pl.peerId))
                    {
                        string name = _peers.TryGetValue(pl.peerId, out var info) ? info.displayName : pl.peerId;
                        _peers.Remove(pl.peerId);
                        _presenceTracker.RemovePeer(pl.peerId);
                        _vpmChecker.RemovePeer(pl.peerId);
                        AddLog($"{name} left ({pl.reason}).");
                        NotifyChanged();
                    }
                    break;
                }

                case MessageTypes.HostStatus:
                {
                    var hs = JsonUtility.FromJson<HostStatusPayload>(env.payload);
                    if (hs != null)
                    {
                        HostOnline = hs.online;
                        AddLog(hs.online ? "Host is back online." : $"Host temporarily offline (grace {hs.graceSeconds}s, likely Domain Reload).");
                        NotifyChanged();
                    }
                    break;
                }

                case MessageTypes.OpAck:
                {
                    var ack = JsonUtility.FromJson<OpAckPayload>(env.payload);
                    if (ack != null && ack.seq > LastSeq)
                    {
                        LastSeq = ack.seq;
                        CollabSettings.SessionLastSeq = LastSeq;
                    }
                    break;
                }

                case MessageTypes.Pong:
                {
                    var pong = JsonUtility.FromJson<PingPongPayload>(env.payload);
                    if (pong != null && pong.clientTime > 0)
                    {
                        LastRttMs = Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() - pong.clientTime);
                        NotifyChanged();
                    }
                    break;
                }

                case MessageTypes.Error:
                {
                    var err = JsonUtility.FromJson<ErrorPayload>(env.payload);
                    string msg = err != null ? $"{err.code}: {err.message}" : "Unknown error";
                    LastError = msg;
                    AddLog($"Server error: {msg}");
                    if (err != null && (err.code == "invalid_resume" || err.code == "host_timeout" || err.code == "room_not_found" || err.code == "room_full"))
                    {
                        Disconnect(sendLeave: false);
                        LastError = msg;
                    }
                    NotifyChanged();
                    break;
                }

                case MessageTypes.PresenceUpdate:
                {
                    var p = JsonUtility.FromJson<PresenceUpdatePayload>(env.payload);
                    _presenceTracker.OnRemotePresence(p, env.senderId);
                    break;
                }

                case MessageTypes.VpmManifest:
                {
                    var vm = JsonUtility.FromJson<VpmManifestPayload>(env.payload);
                    string peerName = _peers.TryGetValue(env.senderId, out var info) ? info.displayName : env.senderId;
                    _vpmChecker.OnRemoteManifest(vm, env.senderId, peerName, env.senderId == HostPeerId);
                    if (_vpmChecker.Issues.Count > 0)
                    {
                        AddLog($"[VPM] Detected {_vpmChecker.Issues.Count} package/shader compatibility notice(s) with {peerName}.");
                    }
                    else
                    {
                        AddLog($"[VPM] Packages & shaders match {peerName}.");
                    }
                    NotifyChanged();
                    break;
                }

                case MessageTypes.AssetManifest:
                {
                    var am = JsonUtility.FromJson<AssetManifestPayload>(env.payload);
                    _assetSync.OnRemoteAssetManifest(am, env.senderId, PeerId);
                    break;
                }

                case MessageTypes.AssetNeed:
                {
                    var need = JsonUtility.FromJson<AssetNeedPayload>(env.payload);
                    _assetSync.OnRemoteAssetNeed(need, env.senderId, ActiveServerUrl(), RoomId, PeerId, CollabSettings.SessionResumeToken);
                    break;
                }

                case MessageTypes.AssetAvailable:
                {
                    var avail = JsonUtility.FromJson<AssetAvailablePayload>(env.payload);
                    _assetSync.OnRemoteAssetAvailable(avail, ActiveServerUrl(), RoomId, PeerId, CollabSettings.SessionResumeToken);
                    break;
                }

                case MessageTypes.SnapshotRequest:
                    if (IsHost)
                    {
                        var req = JsonUtility.FromJson<SnapshotRequestPayload>(env.payload);
                        string requester = !string.IsNullOrEmpty(req?.requesterPeerId) ? req.requesterPeerId : env.senderId;
                        SendSnapshotToGuest(requester);
                    }
                    break;

                case MessageTypes.SnapshotChunk:
                    HandleSnapshotChunk(JsonUtility.FromJson<SnapshotChunkPayload>(env.payload));
                    break;

                // Sequenced Mutation Operations
                case MessageTypes.GoCreate:
                case MessageTypes.GoDestroy:
                case MessageTypes.GoReparent:
                case MessageTypes.GoMeta:
                case MessageTypes.TransformUpdate:
                case MessageTypes.ComponentAdd:
                case MessageTypes.ComponentRemove:
                case MessageTypes.PropertyPatch:
                case MessageTypes.MaterialPatch:
                case MessageTypes.AssetUpdated:
                case MessageTypes.AssetDeleted:
                    HandleIncomingMutation(env);
                    break;
            }
        }

        private void HandleRoomCreated(RoomCreatedPayload p)
        {
            if (p == null) return;
            RoomId = p.roomId;
            PeerId = p.peerId;
            Role = "host";
            HostPeerId = p.peerId;
            HostOnline = true;
            LastSeq = p.currentSeq;
            Status = SessionStatus.Connected;
            _pendingAction = PendingAction.None;

            SyncPeerList(p.peers);
            PersistSession(p.resumeToken);
            _vpmChecker.CollectLocalManifest(PeerId);
            AddLog($"Hosted room {RoomId} as {CollabSettings.DisplayName}.");
            NotifyChanged();
        }

        private void HandleRoomJoined(RoomJoinedPayload p)
        {
            if (p == null) return;
            RoomId = p.roomId;
            PeerId = p.peerId;
            Role = p.role;
            HostPeerId = p.hostPeerId;
            HostOnline = true;
            LastSeq = p.currentSeq;
            Status = SessionStatus.Connected;
            _pendingAction = PendingAction.None;

            SyncPeerList(p.peers);
            PersistSession(p.resumeToken);
            SendLocalVpmManifest("");
            AddLog($"Joined room {RoomId} (Host: {HostPeerId}, seq={LastSeq}). Requesting snapshot...");

            // Request initial full snapshot from Host
            RequestSnapshotFromHost();
            NotifyChanged();
        }

        private void HandleSessionResumed(SessionResumedPayload p)
        {
            if (p == null) return;
            RoomId = p.roomId;
            PeerId = p.peerId;
            Role = p.role;
            HostPeerId = p.hostPeerId;
            HostOnline = true;
            Status = SessionStatus.Connected;
            _pendingAction = PendingAction.None;

            SyncPeerList(p.peers);
            SendLocalVpmManifest("");
            AddLog($"Session resumed ({Role}) in {RoomId}. Replaying {p.replayedCount} missed ops.");

            if (p.needSnapshot && !IsHost)
            {
                AddLog("History buffer wrapped — requesting fresh snapshot from Host.");
                RequestSnapshotFromHost();
            }
            NotifyChanged();
        }

        private void SendLocalVpmManifest(string targetPeerId)
        {
            var manifest = _vpmChecker.CollectLocalManifest(PeerId);
            SendRouted(MessageTypes.VpmManifest, manifest, targetPeerId);
        }

        private void SyncPeerList(List<PeerInfo> list)
        {
            _peers.Clear();
            if (list != null)
            {
                for (int i = 0; i < list.Count; i++)
                {
                    var peer = list[i];
                    if (peer != null && !string.IsNullOrEmpty(peer.peerId))
                        _peers[peer.peerId] = peer;
                }
            }

            if (!string.IsNullOrEmpty(PeerId) && !_peers.ContainsKey(PeerId))
            {
                _peers[PeerId] = new PeerInfo
                {
                    peerId = PeerId,
                    displayName = CollabSettings.DisplayName,
                    color = CollabSettings.PeerColorHex,
                    role = Role,
                    online = true,
                    unityVersion = Application.unityVersion,
                    projectName = Application.productName
                };
            }
        }

        private void PersistSession(string resumeToken)
        {
            CollabSettings.SessionActive = true;
            CollabSettings.SessionServerUrl = CollabSettings.ServerUrl;
            CollabSettings.SessionRoomId = RoomId;
            CollabSettings.SessionPeerId = PeerId;
            CollabSettings.SessionResumeToken = resumeToken ?? "";
            CollabSettings.SessionRole = Role;
            CollabSettings.SessionHostPeerId = HostPeerId;
            CollabSettings.SessionLastSeq = LastSeq;
        }

        private void SendSnapshotToGuest(string targetPeerId)
        {
            if (string.IsNullOrEmpty(targetPeerId)) return;
            var chunks = _snapshotSerializer.BuildSnapshotChunks(LastSeq);
            for (int i = 0; i < chunks.Count; i++)
            {
                SendEnvelope(Envelope.Create(MessageTypes.SnapshotChunk, RoomId, PeerId, chunks[i], targetPeerId));
            }
        }

        private void HandleSnapshotChunk(SnapshotChunkPayload chunk)
        {
            if (_snapshotSerializer.ReceiveChunk(chunk, out var snapshot, out long baseSeq))
            {
                _snapshotSerializer.ApplySnapshot(snapshot);
                if (baseSeq > LastSeq)
                {
                    LastSeq = baseSeq;
                    CollabSettings.SessionLastSeq = LastSeq;
                }

                // Drain any mutations received while chunks were in flight
                while (_pendingOpsDuringSnapshot.Count > 0)
                {
                    var queued = _pendingOpsDuringSnapshot.Dequeue();
                    if (queued.seq > baseSeq)
                    {
                        ApplyMutationEnvelope(queued);
                    }
                }
                NotifyChanged();
            }
        }

        private void HandleIncomingMutation(Envelope env)
        {
            if (_snapshotSerializer.IsReceivingSnapshot)
            {
                _pendingOpsDuringSnapshot.Enqueue(env);
                return;
            }

            if (env.seq > 0 && env.seq <= LastSeq)
            {
                return; // Already applied (e.g. duplicate during reconnect)
            }

            ApplyMutationEnvelope(env);
        }

        private void ApplyMutationEnvelope(Envelope env)
        {
            if (env.seq > LastSeq)
            {
                LastSeq = env.seq;
                CollabSettings.SessionLastSeq = LastSeq;
            }

            switch (env.type)
            {
                case MessageTypes.GoCreate:
                    _hierarchySync.ApplyRemoteGoCreate(JsonUtility.FromJson<GoCreatePayload>(env.payload));
                    break;
                case MessageTypes.GoDestroy:
                    _hierarchySync.ApplyRemoteGoDestroy(JsonUtility.FromJson<GoDestroyPayload>(env.payload));
                    break;
                case MessageTypes.GoReparent:
                    _hierarchySync.ApplyRemoteGoReparent(JsonUtility.FromJson<GoReparentPayload>(env.payload));
                    break;
                case MessageTypes.GoMeta:
                    _hierarchySync.ApplyRemoteGoMeta(JsonUtility.FromJson<GoMetaPayload>(env.payload));
                    break;
                case MessageTypes.TransformUpdate:
                    _transformSync.ApplyRemoteUpdate(JsonUtility.FromJson<TransformUpdatePayload>(env.payload));
                    break;
                case MessageTypes.ComponentAdd:
                    _hierarchySync.ApplyRemoteComponentAdd(JsonUtility.FromJson<ComponentAddPayload>(env.payload));
                    break;
                case MessageTypes.ComponentRemove:
                    _hierarchySync.ApplyRemoteComponentRemove(JsonUtility.FromJson<ComponentRemovePayload>(env.payload));
                    break;
                case MessageTypes.PropertyPatch:
                    _propertySync.ApplyRemotePatch(JsonUtility.FromJson<PropertyPatchPayload>(env.payload));
                    break;
                case MessageTypes.MaterialPatch:
                    if (CollabSettings.SyncMaterials)
                        _materialSync.ApplyRemotePatch(JsonUtility.FromJson<MaterialPatchPayload>(env.payload));
                    break;
                case MessageTypes.AssetUpdated:
                    if (CollabSettings.LiveAssetFileSync)
                        _assetSync.ApplyRemoteAssetUpdated(
                            JsonUtility.FromJson<AssetUpdatedPayload>(env.payload),
                            ActiveServerUrl(),
                            RoomId,
                            PeerId,
                            CollabSettings.SessionResumeToken);
                    break;
                case MessageTypes.AssetDeleted:
                    if (CollabSettings.LiveAssetFileSync)
                        _assetSync.ApplyRemoteAssetDeleted(JsonUtility.FromJson<AssetDeletedPayload>(env.payload));
                    break;
            }
        }

        // ---- Outgoing Senders ----

        private string ActiveServerUrl()
        {
            return !string.IsNullOrEmpty(CollabSettings.SessionServerUrl)
                ? CollabSettings.SessionServerUrl
                : CollabSettings.ServerUrl;
        }

        private void SendRouted(string type, object payloadObj, string targetPeerId)
        {
            if (!IsConnected) return;
            SendEnvelope(Envelope.Create(type, RoomId, PeerId, payloadObj, targetPeerId ?? ""));
        }

        private void SendMutation(string type, object payloadObj)
        {
            if (!IsConnected || _isPausedForPlayOrBuild) return;
            SendEnvelope(Envelope.Create(type, RoomId, PeerId, payloadObj));
        }

        private void SendPresence(PresenceUpdatePayload payload)
        {
            if (!IsConnected) return;
            SendEnvelope(Envelope.Create(MessageTypes.PresenceUpdate, RoomId, PeerId, payload));
        }

        private void SendEnvelope(Envelope env)
        {
            if (_ws.State != ConnectionState.Connected) return;
            _ws.SendText(JsonUtility.ToJson(env));
        }

        private void AddLog(string line)
        {
            string stamp = DateTime.Now.ToString("HH:mm:ss");
            _activityLog.Add($"[{stamp}] {line}");
            if (_activityLog.Count > 100)
                _activityLog.RemoveAt(0);
            NotifyChanged();
        }

        private void NotifyChanged()
        {
            OnStateChanged?.Invoke();
        }
    }
}
