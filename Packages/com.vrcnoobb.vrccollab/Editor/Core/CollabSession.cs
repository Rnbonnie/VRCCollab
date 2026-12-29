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
        WaitingApproval,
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
        private readonly SoftLockManager _softLocks;
        private readonly ScenePingManager _scenePings;
        private readonly CollabChatManager _chat;
        private readonly ScenePresenceOverlay _sceneOverlay;
        private readonly HierarchyPresenceGui _hierarchyGui;
        private readonly VpmCompatibilityChecker _vpmChecker;
        private readonly VpmAutoInstaller _vpmInstaller;
        private readonly AssetSyncHandler _assetSync;
        private readonly VrcAssetSyncHandler _vrcAssetSync;
        private readonly SceneCheckpointManager _checkpoints;
        private readonly LocalRelayServerManager _localRelay;
        private readonly TunnelManager _tunnel;
        private readonly Av3EmulatorSyncHandler _av3Sync;

        private readonly Dictionary<string, PeerInfo> _peers = new Dictionary<string, PeerInfo>();
        private readonly List<JoinRequestPayload> _pendingJoinRequests = new List<JoinRequestPayload>();
        private readonly Queue<Envelope> _pendingOpsDuringSnapshot = new Queue<Envelope>();
        private readonly List<string> _activityLog = new List<string>(128);

        private PendingAction _pendingAction = PendingAction.None;
        private string _pendingJoinRoomId = "";
        private double _lastPingTime;
        private double _reconnectAtTime;
        private bool _isPausedForPlayOrBuild;
        private bool _hasAutoCheckpointThisSession;

        public SessionStatus Status { get; private set; } = SessionStatus.Offline;
        public string RoomId { get; private set; } = "";
        public string PeerId { get; private set; } = "";
        public string Role { get; private set; } = "";
        public string MyPermission { get; private set; } = PeerPermissions.Editor;
        public bool RoomRequireApproval { get; private set; }
        public string RoomDefaultPermission { get; private set; } = PeerPermissions.Editor;
        public string HostPeerId { get; private set; } = "";
        public bool HostOnline { get; private set; } = true;
        public long LastSeq { get; private set; }
        public long LastRttMs { get; private set; } = -1;
        public string LastError { get; private set; } = "";
        public bool IsHost => Role == "host";
        public bool CanEdit => MyPermission != PeerPermissions.Viewer;
        public bool IsConnected => Status == SessionStatus.Connected;
        public bool IsPausedForPlayOrBuild => _isPausedForPlayOrBuild;

        public IReadOnlyDictionary<string, PeerInfo> Peers => _peers;
        public IReadOnlyList<JoinRequestPayload> PendingJoinRequests => _pendingJoinRequests;
        public IReadOnlyList<string> ActivityLog => _activityLog;
        public PresenceTracker Presence => _presenceTracker;
        public SoftLockManager SoftLocks => _softLocks;
        public ScenePingManager ScenePings => _scenePings;
        public CollabChatManager Chat => _chat;
        public NetIdRegistry Registry => _registry;
        public VpmCompatibilityChecker VpmChecker => _vpmChecker;
        public VpmAutoInstaller VpmInstaller => _vpmInstaller;
        public AssetSyncHandler AssetSync => _assetSync;
        public VrcAssetSyncHandler VrcAssetSync => _vrcAssetSync;
        public SceneCheckpointManager Checkpoints => _checkpoints;
        public LocalRelayServerManager LocalRelay => _localRelay;
        public TunnelManager Tunnel => _tunnel;
        public Av3EmulatorSyncHandler Av3Sync => _av3Sync;

        public event Action OnStateChanged;

        static CollabSession()
        {
            Instance = new CollabSession();
        }

        private CollabSession()
        {
            _isPausedForPlayOrBuild = EditorApplication.isPlayingOrWillChangePlaymode;
            _ws = new CollabWebSocketClient();
            _registry = new NetIdRegistry();
            _refResolver = new ObjectRefResolver(_registry);
            _propertySync = new PropertySyncHandler(_registry, _refResolver, SendMutation);
            _materialSync = new MaterialSyncHandler(SendMutation, AddLog);
            _transformSync = new TransformSyncHandler(_registry, SendMutation);
            _hierarchySync = new HierarchySyncHandler(_registry, _propertySync, _transformSync, _materialSync, SendMutation, AddLog);
            _snapshotSerializer = new SceneSnapshotSerializer(_registry, _hierarchySync, _propertySync, _materialSync, AddLog);
            _presenceTracker = new PresenceTracker(_registry, SendPresence);
            _softLocks = new SoftLockManager(_registry, SendSoftLock, FocusOnPeerCamera, NotifyChanged);
            _scenePings = new ScenePingManager(_registry, SendScenePing, AddLog, NotifyChanged);
            _chat = new CollabChatManager(_registry, SendChatMessagePayload, NotifyChanged);
            _sceneOverlay = new ScenePresenceOverlay(_presenceTracker, _registry, _softLocks, _scenePings, () => IsConnected, () => PeerId);
            _hierarchyGui = new HierarchyPresenceGui(_presenceTracker, _softLocks);
            _vpmChecker = new VpmCompatibilityChecker();
            _vpmInstaller = new VpmAutoInstaller(AddLog, NotifyChanged);
            _assetSync = new AssetSyncHandler(
                SendRouted,
                SendMutation,
                AddLog,
                onAssetsImported: () =>
                {
                    if (IsConnected && !IsHost && !EditorApplication.isPlayingOrWillChangePlaymode)
                        RequestSnapshotFromHost();
                },
                onProgressChanged: NotifyChanged);
            _vrcAssetSync = new VrcAssetSyncHandler(AddLog);
            _checkpoints = new SceneCheckpointManager(_snapshotSerializer, AddLog, NotifyChanged);
            _localRelay = new LocalRelayServerManager(AddLog, NotifyChanged);
            _tunnel = new TunnelManager(AddLog, NotifyChanged);
            _av3Sync = new Av3EmulatorSyncHandler(SendAv3Sync, () => PeerId, () => CanEdit, AddLog, NotifyChanged);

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
            UnityEditor.Editor.finishedDefaultHeaderGUI += _softLocks.OnFinishedDefaultHeaderGUI;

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
                _softLocks.ReleaseAllLocalLocks(PeerId);
                SendEnvelope(Envelope.Create(MessageTypes.LeaveRoom, RoomId, PeerId, new LeaveRoomPayload()));
            }

            _pendingAction = PendingAction.None;
            _reconnectAtTime = 0;
            _ws.Disconnect("User disconnected");

            Status = SessionStatus.Offline;
            RoomId = "";
            PeerId = "";
            Role = "";
            MyPermission = PeerPermissions.Editor;
            RoomRequireApproval = false;
            RoomDefaultPermission = PeerPermissions.Editor;
            HostPeerId = "";
            HostOnline = true;
            LastSeq = 0;
            LastRttMs = -1;

            _peers.Clear();
            _pendingJoinRequests.Clear();
            _presenceTracker.Clear();
            _softLocks.Clear();
            _scenePings.Clear();
            _chat.Clear();
            _pendingOpsDuringSnapshot.Clear();
            _snapshotSerializer.ResetIncoming();
            _transformSync.Clear();
            _propertySync.ClearCache();
            _materialSync.ClearCache();
            _hierarchySync.ClearCache();
            _vpmChecker.Clear();
            _assetSync.Reset();
            _vrcAssetSync.Clear();
            _av3Sync.Clear();
            _hasAutoCheckpointThisSession = false;

            CollabSettings.ClearSession();
            SceneView.RepaintAll();
            EditorApplication.RepaintHierarchyWindow();
            NotifyChanged();
        }

        // ---- Stage 3: Host Moderation & Soft Lock APIs ----

        public void ApproveJoinRequest(string requestId, string permission)
        {
            if (!IsConnected || !IsHost || string.IsNullOrEmpty(requestId)) return;
            RemovePendingJoinRequest(requestId);
            string perm = permission == PeerPermissions.Viewer ? PeerPermissions.Viewer : PeerPermissions.Editor;
            SendEnvelope(Envelope.Create(MessageTypes.JoinDecision, RoomId, PeerId, new JoinDecisionPayload
            {
                requestId = requestId,
                approved = true,
                permission = perm,
                reason = ""
            }));
            AddLog($"Approved join request as {perm}.");
            NotifyChanged();
        }

        public void DenyJoinRequest(string requestId, string reason = "Host declined your join request")
        {
            if (!IsConnected || !IsHost || string.IsNullOrEmpty(requestId)) return;
            RemovePendingJoinRequest(requestId);
            SendEnvelope(Envelope.Create(MessageTypes.JoinDecision, RoomId, PeerId, new JoinDecisionPayload
            {
                requestId = requestId,
                approved = false,
                permission = PeerPermissions.Viewer,
                reason = reason ?? ""
            }));
            AddLog("Declined join request.");
            NotifyChanged();
        }

        public void SetPeerPermission(string targetPeerId, string permission)
        {
            if (!IsConnected || !IsHost || string.IsNullOrEmpty(targetPeerId) || targetPeerId == PeerId) return;
            string perm = permission == PeerPermissions.Viewer ? PeerPermissions.Viewer : PeerPermissions.Editor;
            SendEnvelope(Envelope.Create(MessageTypes.SetPeerPermission, RoomId, PeerId, new SetPeerPermissionPayload
            {
                targetPeerId = targetPeerId,
                permission = perm
            }));
        }

        public void KickPeer(string targetPeerId, string reason = "Removed by Host")
        {
            if (!IsConnected || !IsHost || string.IsNullOrEmpty(targetPeerId) || targetPeerId == PeerId) return;
            SendEnvelope(Envelope.Create(MessageTypes.KickPeer, RoomId, PeerId, new KickPeerPayload
            {
                targetPeerId = targetPeerId,
                reason = reason ?? ""
            }));
        }

        public void UpdateRoomSettings(bool requireApproval, string defaultPermission)
        {
            if (!IsConnected || !IsHost) return;
            string perm = defaultPermission == PeerPermissions.Viewer ? PeerPermissions.Viewer : PeerPermissions.Editor;
            SendEnvelope(Envelope.Create(MessageTypes.RoomSettingsUpdate, RoomId, PeerId, new RoomSettingsPayload
            {
                requireApproval = requireApproval,
                defaultPermission = perm
            }));
        }

        public void ToggleManualLockOnSelection()
        {
            if (!IsConnected) return;
            if (_softLocks.ToggleManualLock(Selection.activeObject, PeerId, CanEdit, out string msg))
                AddLog($"[Lock] {msg}");
            else if (!string.IsNullOrEmpty(msg))
                AddLog($"[Lock] {msg}");
        }

        public void ReleaseManualLock(string targetKey)
        {
            if (!IsConnected) return;
            _softLocks.ReleaseManualLock(targetKey, PeerId);
        }

        public void PushScopedAssetsNow()
        {
            if (!IsConnected || !IsHost) return;
            _assetSync.SendScopedAssetManifest("");
        }

        public void OnLocalAssetsPostprocessed(string[] importedAssets, string[] deletedAssets)
        {
            if (!IsConnected || !CanEdit || _isPausedForPlayOrBuild || BuildPipeline.isBuildingPlayer || _snapshotSerializer.IsReceivingSnapshot)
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
            if (!IsConnected || !CanEdit) return;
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

        // ---- Stage 4: 3D Pings, Chat, Checkpoints & Public Tunnel APIs ----

        public void PingSelectionOrPivot(string customLabel = "")
        {
            if (!IsConnected) return;
            _scenePings.PingCurrentSelectionOrPivot(PeerId, customLabel);
        }

        public bool SendChatMessage(string text, bool attachFocus = false)
        {
            if (!IsConnected) return false;
            return _chat.SendMessage(text, attachFocus, PeerId);
        }

        public void FocusOnScenePosition(Vector3 worldPos, string targetNetId = "")
        {
            _scenePings.FocusOnPosition(worldPos, targetNetId);
        }

        public CheckpointMeta CreateCheckpoint(string label)
        {
            return _checkpoints.CreateCheckpoint(label, isAuto: false);
        }

        public bool RestoreCheckpoint(string checkpointId, bool showConfirmDialog = true)
        {
            bool restored = _checkpoints.RestoreCheckpoint(checkpointId, showConfirmDialog);
            if (restored && IsConnected && IsHost)
            {
                // Push updated snapshot to all online guests so everyone stays in sync after Host rollback
                foreach (var peer in _peers.Values)
                {
                    if (peer.online && peer.peerId != PeerId)
                        SendSnapshotToGuest(peer.peerId);
                }
            }
            return restored;
        }

        public void StartPublicTunnel()
        {
            int port = _localRelay.IsRunning ? _localRelay.RunningPort : CollabSettings.LocalRelayPort;
            if (!_localRelay.IsRunning)
            {
                _localRelay.StartServer(port, CollabSettings.LocalRelayBindAll, (ok, err) =>
                {
                    if (!ok)
                    {
                        LastError = err;
                        NotifyChanged();
                        return;
                    }
                    _tunnel.StartTunnel(port);
                });
            }
            else
            {
                _tunnel.StartTunnel(port);
            }
        }

        public void StopPublicTunnel()
        {
            _tunnel.StopTunnel();
        }

        // ---- Domain Reload & Lifecycle ----

        private void TryAutoResumeAfterReload()
        {
            if (Status != SessionStatus.Offline) return;
            if (!CollabSettings.SessionActive) return;

            RoomId = CollabSettings.SessionRoomId;
            PeerId = CollabSettings.SessionPeerId;
            Role = CollabSettings.SessionRole;
            MyPermission = CollabSettings.SessionPermission;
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

        public void InstallMissingVpmPackagesNow()
        {
            if (_vpmInstaller.IsInstalling) return;
            if (_vpmChecker.MissingInstallTargets.Count == 0)
            {
                AddLog("[VPM] No missing VPM packages to install.");
                return;
            }

            CollabSettings.LastAutoInstallSignature = $"{RoomId}:{_vpmChecker.GetMissingInstallSignature()}";
            InstallOrUpdateVpmPackages(_vpmChecker.MissingInstallTargets);
        }

        public void SyncPeerVpmVersionsNow()
        {
            if (_vpmInstaller.IsInstalling) return;
            if (_vpmChecker.VersionDiffTargets.Count == 0)
            {
                AddLog("[VPM] All VPM package versions already match peers.");
                return;
            }
            InstallOrUpdateVpmPackages(_vpmChecker.VersionDiffTargets);
        }

        public void InstallOrUpdateSingleVpmPackage(string packageId, string desiredVersion = "", bool allowOverwrite = true)
        {
            if (string.IsNullOrWhiteSpace(packageId)) return;
            InstallOrUpdateVpmPackages(new[]
            {
                new VpmInstallTarget
                {
                    PackageId = packageId.Trim(),
                    DesiredVersion = (desiredVersion ?? "").Trim(),
                    Reason = "Manual install/update",
                    AllowOverwrite = allowOverwrite
                }
            });
        }

        public void InstallOrUpdateVpmPackages(IReadOnlyList<VpmInstallTarget> targets)
        {
            if (_vpmInstaller.IsInstalling || targets == null || targets.Count == 0) return;

            _vpmInstaller.InstallMissingPackages(
                targets,
                _vpmChecker.RemoteRepoUrls,
                onFinishedOnMainThread: (installed, failed) =>
                {
                    _vpmChecker.CollectLocalManifest(PeerId);
                    if (IsConnected)
                    {
                        SendLocalVpmManifest("");
                    }
                    if (_vpmInstaller.CatalogPackages.Count > 0)
                    {
                        _vpmInstaller.RefreshCatalog(_vpmChecker.RemoteRepoUrls, forceReload: false);
                    }
                    NotifyChanged();
                });
        }

        public void RefreshVpmCatalog(bool forceReload = false)
        {
            _vpmInstaller.RefreshCatalog(_vpmChecker.RemoteRepoUrls, forceReload);
        }

        public void UpdateAllInstalledVpmPackagesNow()
        {
            var updates = _vpmInstaller.GetAvailableUpdateTargets();
            if (updates.Count == 0)
            {
                AddLog("[VPM] No installed package updates available.");
                return;
            }
            InstallOrUpdateVpmPackages(updates);
        }

        public void UpdateVrcCollabPluginNow()
        {
            _vpmInstaller.UpdateSelfPlugin(_vpmChecker.RemoteRepoUrls, onFinishedOnMainThread: (installed, failed) =>
            {
                _vpmChecker.CollectLocalManifest(PeerId);
                if (IsConnected) SendLocalVpmManifest("");
                NotifyChanged();
            });
        }

        public void RescanAndBroadcastVpmManifest()
        {
            _vpmChecker.CollectLocalManifest(PeerId);
            if (IsConnected)
            {
                SendLocalVpmManifest("");
            }
            NotifyChanged();
        }

        public void CancelVpmInstall()
        {
            _vpmInstaller.Cancel();
        }

        private void OnBeforeAssemblyReload()
        {
            if (Status == SessionStatus.Connected || Status == SessionStatus.Reconnecting)
            {
                CollabSettings.SessionActive = true;
                CollabSettings.SessionLastSeq = LastSeq;
                CollabSettings.SessionPermission = MyPermission;
                // Only persist Edit-Mode NetIds; never overwrite them with empty Play Mode clone tables
                if (!EditorApplication.isPlaying)
                    _registry.SaveToSessionState();
            }
            // Close socket cleanly without sending leave_room so relay triggers the 60s Domain Reload grace period!
            // NOTE: Do NOT call _localRelay.StopServer() or _tunnel.StopTunnel() here — both stay alive across Domain Reloads!
            _tunnel.Dispose();
            _localRelay.Dispose();
            _vpmInstaller.Dispose();
            _assetSync.Dispose();
            _ws.Dispose();
        }

        private void OnEditorQuitting()
        {
            Disconnect(sendLeave: true);
            if (_tunnel.IsRunning)
                _tunnel.StopTunnel();
            _tunnel.Dispose();
            if (_localRelay.IsRunning)
                _localRelay.StopServer();
            _localRelay.Dispose();
            _vpmInstaller.Dispose();
            _assetSync.Dispose();
            _ws.Dispose();
        }

        private void OnPlayModeStateChanged(PlayModeStateChange state)
        {
            if (state == PlayModeStateChange.ExitingEditMode && IsConnected)
            {
                _registry.SaveToSessionState();
            }

            _isPausedForPlayOrBuild =
                state == PlayModeStateChange.ExitingEditMode ||
                state == PlayModeStateChange.EnteredPlayMode ||
                state == PlayModeStateChange.ExitingPlayMode;

            if (IsConnected)
            {
                _av3Sync.OnPlayModeStateChanged(state);
            }

            if (state == PlayModeStateChange.EnteredEditMode && IsConnected)
            {
                _registry.Clear();
                _registry.RestoreFromSessionState();
                _registry.IndexActiveScene(clearExisting: false);
                _hierarchySync.PrimeSceneCache();
                _propertySync.PrimeSelectionCache();
            }
            NotifyChanged();
        }

        private void OnSelectionChanged()
        {
            if (IsConnected && !_isPausedForPlayOrBuild && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                _propertySync.PrimeSelectionCache();
                _softLocks.OnSelectionChanged(PeerId, CanEdit);
            }
        }

        private void OnObjectChangesPublished(ref ObjectChangeEventStream stream)
        {
            if (!IsConnected || !CanEdit || _isPausedForPlayOrBuild || EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer || _snapshotSerializer.IsReceivingSnapshot)
                return;
            _hierarchySync.OnObjectChangesPublished(ref stream);
            _vrcAssetSync.OnObjectChangesPublished(ref stream);
        }

        private UndoPropertyModification[] OnUndoPostprocess(UndoPropertyModification[] modifications)
        {
            if (IsConnected && CanEdit && !_isPausedForPlayOrBuild && !EditorApplication.isPlayingOrWillChangePlaymode && !BuildPipeline.isBuildingPlayer && !_snapshotSerializer.IsReceivingSnapshot)
            {
                _transformSync.OnUndoPostprocess(modifications);
                _propertySync.OnUndoPostprocess(modifications);
                _vrcAssetSync.OnUndoPostprocess(modifications);
            }
            return modifications;
        }

        private void OnEditorUpdate()
        {
            _ws.PumpMainThread();
            _assetSync.PumpMainThread();
            _vpmInstaller.PumpMainThread();
            _localRelay.PumpMainThread();
            _tunnel.PumpMainThread();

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

            // Live AV3 Emulator / Gesture Manager sync runs specifically during active Play Mode (never during ExitingPlayMode)
            if (EditorApplication.isPlaying && EditorApplication.isPlayingOrWillChangePlaymode && !BuildPipeline.isBuildingPlayer)
            {
                _av3Sync.Tick(now);
            }

            if (_isPausedForPlayOrBuild || EditorApplication.isPlayingOrWillChangePlaymode || BuildPipeline.isBuildingPlayer || _snapshotSerializer.IsReceivingSnapshot)
                return;

            _transformSync.Tick(now);
            if (CanEdit)
            {
                _propertySync.Tick(now);
                if (!_assetSync.IsBusy)
                    _materialSync.Tick(now);
                _vrcAssetSync.Tick(now);
            }
            _presenceTracker.Tick(now, PeerId);
            _scenePings.Tick(now);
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
                        projectName = projectName,
                        requireApproval = CollabSettings.HostRequireApproval,
                        defaultPermission = CollabSettings.HostDefaultReadOnly ? PeerPermissions.Viewer : PeerPermissions.Editor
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

                case MessageTypes.JoinPending:
                {
                    var jp = JsonUtility.FromJson<JoinPendingPayload>(env.payload);
                    RoomId = jp != null && !string.IsNullOrEmpty(jp.roomId) ? jp.roomId : _pendingJoinRoomId;
                    Status = SessionStatus.WaitingApproval;
                    AddLog(jp != null && !string.IsNullOrEmpty(jp.message) ? jp.message : "Waiting for Host approval...");
                    NotifyChanged();
                    break;
                }

                case MessageTypes.JoinRequest:
                {
                    var jr = JsonUtility.FromJson<JoinRequestPayload>(env.payload);
                    if (jr != null && !string.IsNullOrEmpty(jr.requestId))
                    {
                        RemovePendingJoinRequest(jr.requestId);
                        _pendingJoinRequests.Add(jr);
                        AddLog($"Join request from {jr.displayName} (Unity {jr.unityVersion}).");
                        NotifyChanged();
                    }
                    break;
                }

                case MessageTypes.PeerPermissionChanged:
                {
                    var pc = JsonUtility.FromJson<PeerPermissionChangedPayload>(env.payload);
                    if (pc != null && !string.IsNullOrEmpty(pc.peerId))
                    {
                        if (_peers.TryGetValue(pc.peerId, out var info))
                            info.permission = pc.permission;

                        if (pc.peerId == PeerId)
                        {
                            MyPermission = string.IsNullOrEmpty(pc.permission) ? PeerPermissions.Editor : pc.permission;
                            CollabSettings.SessionPermission = MyPermission;
                            if (!CanEdit)
                                _softLocks.ReleaseAllLocalLocks(PeerId);
                            else
                                _softLocks.OnSelectionChanged(PeerId, CanEdit);
                            AddLog($"Your permission changed to {MyPermission.ToUpperInvariant()}.");
                        }
                        else
                        {
                            if (pc.permission == PeerPermissions.Viewer)
                                _softLocks.RemovePeerLocks(pc.peerId);
                            string name = _peers.TryGetValue(pc.peerId, out var pi) ? pi.displayName : pc.peerId;
                            AddLog($"{name} is now {pc.permission}.");
                        }
                        NotifyChanged();
                    }
                    break;
                }

                case MessageTypes.RoomSettings:
                {
                    var rs = JsonUtility.FromJson<RoomSettingsPayload>(env.payload);
                    if (rs != null)
                    {
                        RoomRequireApproval = rs.requireApproval;
                        RoomDefaultPermission = string.IsNullOrEmpty(rs.defaultPermission) ? PeerPermissions.Editor : rs.defaultPermission;
                        AddLog($"Room settings updated: approval={(RoomRequireApproval ? "ON" : "OFF")}, default={RoomDefaultPermission}.");
                        NotifyChanged();
                    }
                    break;
                }

                case MessageTypes.SessionResumed:
                    HandleSessionResumed(JsonUtility.FromJson<SessionResumedPayload>(env.payload));
                    break;

                case MessageTypes.PeerJoined:
                {
                    var pj = JsonUtility.FromJson<PeerJoinedPayload>(env.payload);
                    if (pj?.peer != null && !string.IsNullOrEmpty(pj.peer.peerId))
                    {
                        if (string.IsNullOrEmpty(pj.peer.permission))
                            pj.peer.permission = pj.peer.role == "host" ? PeerPermissions.Host : PeerPermissions.Editor;
                        _peers[pj.peer.peerId] = pj.peer;
                        AddLog($"{pj.peer.displayName} joined ({pj.peer.permission}).");
                        if (!string.IsNullOrEmpty(pj.peer.unityVersion) && pj.peer.unityVersion != Application.unityVersion)
                        {
                            AddLog($"Warning: {pj.peer.displayName} uses Unity {pj.peer.unityVersion} (local: {Application.unityVersion}).");
                        }

                        // Send our VPM manifest, AV3 Play Mode status, & re-broadcast active soft locks to the newcomer
                        SendLocalVpmManifest(pj.peer.peerId);
                        _softLocks.RebroadcastLocalLocks(PeerId, CanEdit);
                        _av3Sync.OnPeerJoined(pj.peer.peerId);

                        // Host creates a safety checkpoint before first guest joins
                        if (IsHost && CollabSettings.AutoCheckpointOnSync && !_hasAutoCheckpointThisSession && pj.peer.peerId != PeerId)
                        {
                            _hasAutoCheckpointThisSession = true;
                            _checkpoints.CreateCheckpoint("Auto: Before guest joined", isAuto: true);
                        }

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
                        _softLocks.RemovePeerLocks(pl.peerId);
                        _vpmChecker.RemovePeer(pl.peerId);
                        _av3Sync.RemovePeer(pl.peerId);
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

                    // If resume grace period expired while Unity was compiling newly installed VPM packages, seamlessly rejoin the room!
                    if (err != null && err.code == "invalid_resume" &&
                        CollabSettings.PendingResyncAfterVpmInstall &&
                        CollabSettings.SessionRole != "host" &&
                        !string.IsNullOrEmpty(CollabSettings.SessionRoomId))
                    {
                        string rejoinRoom = CollabSettings.SessionRoomId;
                        string rejoinUrl = !string.IsNullOrEmpty(CollabSettings.SessionServerUrl)
                            ? CollabSettings.SessionServerUrl
                            : CollabSettings.ServerUrl;
                        CollabSettings.PendingResyncAfterVpmInstall = false;
                        Disconnect(sendLeave: false);
                        CollabSettings.ServerUrl = rejoinUrl;
                        AddLog($"[VPM] Rejoining room {rejoinRoom} after package compilation...");
                        JoinRoom(rejoinRoom);
                        break;
                    }

                    LastError = msg;
                    AddLog($"Server error: {msg}");
                    if (err != null && (err.code == "invalid_resume" || err.code == "host_timeout" ||
                        err.code == "room_not_found" || err.code == "room_full" ||
                        err.code == "kicked" || err.code == "join_denied"))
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

                case MessageTypes.SoftLock:
                {
                    var sl = JsonUtility.FromJson<SoftLockPayload>(env.payload);
                    _softLocks.OnRemoteSoftLock(sl, env.senderId);
                    break;
                }

                case MessageTypes.ScenePing:
                {
                    var ping = JsonUtility.FromJson<ScenePingPayload>(env.payload);
                    _scenePings.OnRemotePing(ping, env.senderId);
                    break;
                }

                case MessageTypes.ChatMessage:
                {
                    var msg = JsonUtility.FromJson<ChatMessagePayload>(env.payload);
                    _chat.OnRemoteMessage(msg, env.senderId);
                    break;
                }

                case MessageTypes.Av3Sync:
                {
                    var av3 = JsonUtility.FromJson<Av3SyncPayload>(env.payload);
                    _av3Sync.ApplyRemoteAv3Sync(av3, env.senderId);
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
                        if (!IsHost &&
                            CollabSettings.AutoInstallMissingVpmPackages &&
                            !_vpmInstaller.IsInstalling &&
                            _vpmChecker.MissingInstallTargets.Count > 0)
                        {
                            string sig = $"{RoomId}:{_vpmChecker.GetMissingInstallSignature()}";
                            if (!string.Equals(sig, CollabSettings.LastAutoInstallSignature, StringComparison.Ordinal))
                            {
                                AddLog($"[VPM] Auto-installing {_vpmChecker.MissingInstallTargets.Count} missing VPM package(s)/shader(s)...");
                                InstallMissingVpmPackagesNow();
                            }
                        }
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
            MyPermission = PeerPermissions.Host;
            RoomRequireApproval = p.requireApproval;
            RoomDefaultPermission = string.IsNullOrEmpty(p.defaultPermission) ? PeerPermissions.Editor : p.defaultPermission;
            HostPeerId = p.peerId;
            HostOnline = true;
            LastSeq = p.currentSeq;
            Status = SessionStatus.Connected;
            _pendingAction = PendingAction.None;

            SyncPeerList(p.peers);
            PersistSession(p.resumeToken);
            _vpmChecker.CollectLocalManifest(PeerId);
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
                _softLocks.OnSelectionChanged(PeerId, CanEdit);
            _av3Sync.OnConnectedOrResumed();
            AddLog($"Hosted room {RoomId} as {CollabSettings.DisplayName}.");
            NotifyChanged();
        }

        private void HandleRoomJoined(RoomJoinedPayload p)
        {
            if (p == null) return;
            RoomId = p.roomId;
            PeerId = p.peerId;
            Role = p.role;
            MyPermission = string.IsNullOrEmpty(p.permission) ? PeerPermissions.Editor : p.permission;
            RoomRequireApproval = p.requireApproval;
            RoomDefaultPermission = string.IsNullOrEmpty(p.defaultPermission) ? PeerPermissions.Editor : p.defaultPermission;
            HostPeerId = p.hostPeerId;
            HostOnline = true;
            LastSeq = p.currentSeq;
            Status = SessionStatus.Connected;
            _pendingAction = PendingAction.None;
            CollabSettings.PendingResyncAfterVpmInstall = false;

            SyncPeerList(p.peers);
            PersistSession(p.resumeToken);
            SendLocalVpmManifest("");
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
                _softLocks.OnSelectionChanged(PeerId, CanEdit);
            _av3Sync.OnConnectedOrResumed();
            AddLog($"Joined room {RoomId} as {MyPermission.ToUpperInvariant()} (Host: {HostPeerId}, seq={LastSeq})." +
                (!EditorApplication.isPlayingOrWillChangePlaymode ? " Requesting snapshot..." : " (Play Mode active)"));

            // Request initial full snapshot from Host (never overwrite runtime clones while in Play Mode)
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
                RequestSnapshotFromHost();
            NotifyChanged();
        }

        private void HandleSessionResumed(SessionResumedPayload p)
        {
            if (p == null) return;
            RoomId = p.roomId;
            PeerId = p.peerId;
            Role = p.role;
            MyPermission = string.IsNullOrEmpty(p.permission)
                ? (Role == "host" ? PeerPermissions.Host : PeerPermissions.Editor)
                : p.permission;
            RoomRequireApproval = p.requireApproval;
            RoomDefaultPermission = string.IsNullOrEmpty(p.defaultPermission) ? PeerPermissions.Editor : p.defaultPermission;
            HostPeerId = p.hostPeerId;
            HostOnline = true;
            Status = SessionStatus.Connected;
            _pendingAction = PendingAction.None;

            SyncPeerList(p.peers);
            SendLocalVpmManifest("");
            if (!EditorApplication.isPlayingOrWillChangePlaymode)
                _softLocks.OnSelectionChanged(PeerId, CanEdit);
            _av3Sync.OnConnectedOrResumed();
            AddLog($"Session resumed ({Role}/{MyPermission}) in {RoomId}. Replaying {p.replayedCount} missed ops.");

            bool resyncAfterVpm = CollabSettings.PendingResyncAfterVpmInstall;
            if (resyncAfterVpm)
                CollabSettings.PendingResyncAfterVpmInstall = false;

            if ((p.needSnapshot || resyncAfterVpm) && !IsHost && !EditorApplication.isPlayingOrWillChangePlaymode)
            {
                AddLog(resyncAfterVpm
                    ? "[VPM] New packages & shaders compiled — requesting fresh scene snapshot..."
                    : "History buffer wrapped — requesting fresh snapshot from Host.");
                RequestSnapshotFromHost();
            }
            NotifyChanged();
        }

        private void RemovePendingJoinRequest(string requestId)
        {
            for (int i = _pendingJoinRequests.Count - 1; i >= 0; i--)
            {
                if (_pendingJoinRequests[i].requestId == requestId)
                    _pendingJoinRequests.RemoveAt(i);
            }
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
                    {
                        if (string.IsNullOrEmpty(peer.permission))
                            peer.permission = peer.role == "host" ? PeerPermissions.Host : PeerPermissions.Editor;
                        _peers[peer.peerId] = peer;
                    }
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
                    permission = MyPermission,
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
            CollabSettings.SessionPermission = MyPermission;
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
                if (!IsHost && CollabSettings.AutoCheckpointOnSync && !_hasAutoCheckpointThisSession)
                {
                    _hasAutoCheckpointThisSession = true;
                    _checkpoints.CreateCheckpoint("Auto: Before first remote sync", isAuto: true);
                }

                _snapshotSerializer.ApplySnapshot(snapshot, removeExtraObjects: true);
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
            if (!IsConnected || !CanEdit || _isPausedForPlayOrBuild) return;
            SendEnvelope(Envelope.Create(type, RoomId, PeerId, payloadObj));
        }

        private void SendPresence(PresenceUpdatePayload payload)
        {
            if (!IsConnected) return;
            SendEnvelope(Envelope.Create(MessageTypes.PresenceUpdate, RoomId, PeerId, payload));
        }

        private void SendSoftLock(SoftLockPayload payload)
        {
            if (!IsConnected) return;
            if (payload != null && payload.locked && !CanEdit) return;
            SendEnvelope(Envelope.Create(MessageTypes.SoftLock, RoomId, PeerId, payload));
        }

        private void SendScenePing(ScenePingPayload payload)
        {
            if (!IsConnected || payload == null) return;
            SendEnvelope(Envelope.Create(MessageTypes.ScenePing, RoomId, PeerId, payload));
        }

        private void SendChatMessagePayload(ChatMessagePayload payload)
        {
            if (!IsConnected || payload == null) return;
            SendEnvelope(Envelope.Create(MessageTypes.ChatMessage, RoomId, PeerId, payload));
        }

        private void SendAv3Sync(Av3SyncPayload payload, string targetPeerId)
        {
            if (!IsConnected || payload == null) return;
            if (!CanEdit && (payload.action == "state" || payload.action == "reset")) return;
            SendEnvelope(Envelope.Create(MessageTypes.Av3Sync, RoomId, PeerId, payload, targetPeerId ?? ""));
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
