using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Presence
{
    public sealed class RemotePeerPresence
    {
        public string PeerId;
        public string DisplayName;
        public Color Color;
        public bool HasCamera;
        public Vector3 CamPos;
        public Quaternion CamRot;
        public Vector3 Pivot;
        public Vector3 SmoothedCamPos;
        public Quaternion SmoothedCamRot;
        public List<string> SelectedNetIds = new List<string>();
        public List<string> SelectedAssetGuids = new List<string>();
        public string ActiveTool = "";
        public double LastUpdateTime;
    }

    /// <summary>
    /// Broadcasts local SceneView camera + selection state and maintains remote peer presence state.
    /// </summary>
    public sealed class PresenceTracker
    {
        private readonly NetIdRegistry _registry;
        private readonly Action<PresenceUpdatePayload> _sendPresence;

        private readonly Dictionary<string, RemotePeerPresence> _remotePeers = new Dictionary<string, RemotePeerPresence>();
        private readonly Dictionary<int, List<RemotePeerPresence>> _peersBySelectedInstanceId = new Dictionary<int, List<RemotePeerPresence>>();

        private double _lastSendTime;
        private Vector3 _lastSentCamPos;
        private Quaternion _lastSentCamRot = Quaternion.identity;
        private string _lastSentSelKey = "";
        private string _lastSentTool = "";
        private double _lastHeartbeatTime;

        private const double SendIntervalSec = 0.1; // 10 Hz
        private const double HeartbeatIntervalSec = 2.0;

        public IReadOnlyDictionary<string, RemotePeerPresence> RemotePeers => _remotePeers;

        public PresenceTracker(NetIdRegistry registry, Action<PresenceUpdatePayload> sendPresence)
        {
            _registry = registry;
            _sendPresence = sendPresence;
        }

        public void Clear()
        {
            _remotePeers.Clear();
            _peersBySelectedInstanceId.Clear();
        }

        public void RemovePeer(string peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return;
            if (_remotePeers.Remove(peerId))
            {
                RebuildSelectionIndex();
                SceneView.RepaintAll();
                EditorApplication.RepaintHierarchyWindow();
            }
        }

        public void OnRemotePresence(PresenceUpdatePayload payload, string fallbackPeerId)
        {
            if (payload == null) return;
            string pid = !string.IsNullOrEmpty(payload.peerId) ? payload.peerId : fallbackPeerId;
            if (string.IsNullOrEmpty(pid)) return;

            if (!_remotePeers.TryGetValue(pid, out var state))
            {
                state = new RemotePeerPresence
                {
                    PeerId = pid,
                    SmoothedCamPos = ProtoMath.ToVector3(payload.camPos),
                    SmoothedCamRot = ProtoMath.ToQuaternion(payload.camRot)
                };
                _remotePeers[pid] = state;
            }

            state.DisplayName = string.IsNullOrEmpty(payload.displayName) ? pid : payload.displayName;
            state.Color = ColorUtility.TryParseHtmlString(payload.color, out var c) ? c : new Color(0.31f, 0.63f, 1f);
            state.HasCamera = payload.hasCamera;
            state.CamPos = ProtoMath.ToVector3(payload.camPos);
            state.CamRot = ProtoMath.ToQuaternion(payload.camRot);
            state.Pivot = ProtoMath.ToVector3(payload.pivot);
            state.SelectedNetIds = payload.selectedNetIds ?? new List<string>();
            state.SelectedAssetGuids = payload.selectedAssetGuids ?? new List<string>();
            state.ActiveTool = payload.activeTool ?? "";
            state.LastUpdateTime = EditorApplication.timeSinceStartup;

            RebuildSelectionIndex();
            SceneView.RepaintAll();
            EditorApplication.RepaintHierarchyWindow();
        }

        public bool TryGetPeersSelecting(int instanceId, out List<RemotePeerPresence> peers)
        {
            return _peersBySelectedInstanceId.TryGetValue(instanceId, out peers) && peers.Count > 0;
        }

        public void Tick(double editorTime, string localPeerId)
        {
            // Smooth remote peer camera positions
            if (_remotePeers.Count > 0)
            {
                foreach (var p in _remotePeers.Values)
                {
                    if (!p.HasCamera) continue;
                    p.SmoothedCamPos = Vector3.Lerp(p.SmoothedCamPos, p.CamPos, 0.28f);
                    p.SmoothedCamRot = Quaternion.Slerp(p.SmoothedCamRot, p.CamRot, 0.28f);
                }
            }

            if (editorTime - _lastSendTime < SendIntervalSec)
                return;
            _lastSendTime = editorTime;

            var sv = SceneView.lastActiveSceneView;
            bool hasCam = sv != null && sv.camera != null;
            Vector3 camPos = hasCam ? sv.camera.transform.position : Vector3.zero;
            Quaternion camRot = hasCam ? sv.camera.transform.rotation : Quaternion.identity;
            Vector3 pivot = hasCam ? sv.pivot : Vector3.zero;

            var selNetIds = new List<string>();
            var selGos = Selection.gameObjects;
            if (selGos != null)
            {
                for (int i = 0; i < selGos.Length && selNetIds.Count < 16; i++)
                {
                    if (selGos[i] != null && !NetIdRegistry.ShouldIgnore(selGos[i]))
                    {
                        string nid = _registry.GetOrCreateNetId(selGos[i]);
                        if (!string.IsNullOrEmpty(nid)) selNetIds.Add(nid);
                    }
                }
            }

            var selAssetGuids = new List<string>();
            var selObjs = Selection.objects;
            if (selObjs != null)
            {
                for (int i = 0; i < selObjs.Length && selAssetGuids.Count < 8; i++)
                {
                    if (selObjs[i] != null && EditorUtility.IsPersistent(selObjs[i]))
                    {
                        if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(selObjs[i], out string guid, out long _) && !string.IsNullOrEmpty(guid))
                            selAssetGuids.Add(guid);
                    }
                }
            }

            string toolName = Tools.current.ToString();
            string selKey = string.Join(",", selNetIds) + "|" + string.Join(",", selAssetGuids);

            bool moved = hasCam && ((camPos - _lastSentCamPos).sqrMagnitude > 0.0004f || Quaternion.Angle(camRot, _lastSentCamRot) > 0.5f);
            bool changed = moved || selKey != _lastSentSelKey || toolName != _lastSentTool || (editorTime - _lastHeartbeatTime >= HeartbeatIntervalSec);

            if (!changed) return;

            _lastSentCamPos = camPos;
            _lastSentCamRot = camRot;
            _lastSentSelKey = selKey;
            _lastSentTool = toolName;
            _lastHeartbeatTime = editorTime;

            _sendPresence?.Invoke(new PresenceUpdatePayload
            {
                peerId = localPeerId ?? "",
                displayName = CollabSettings.DisplayName,
                color = CollabSettings.PeerColorHex,
                hasCamera = hasCam,
                camPos = ProtoMath.ToArray(camPos),
                camRot = ProtoMath.ToArray(camRot),
                pivot = ProtoMath.ToArray(pivot),
                selectedNetIds = selNetIds,
                selectedAssetGuids = selAssetGuids,
                activeTool = toolName
            });
        }

        public void RebuildSelectionIndex()
        {
            _peersBySelectedInstanceId.Clear();
            foreach (var peer in _remotePeers.Values)
            {
                if (peer.SelectedNetIds == null) continue;
                for (int i = 0; i < peer.SelectedNetIds.Count; i++)
                {
                    var go = _registry.GetGameObject(peer.SelectedNetIds[i]);
                    if (go == null) continue;
                    int inst = go.GetInstanceID();
                    if (!_peersBySelectedInstanceId.TryGetValue(inst, out var list))
                    {
                        list = new List<RemotePeerPresence>(2);
                        _peersBySelectedInstanceId[inst] = list;
                    }
                    list.Add(peer);
                }
            }
        }
    }
}
