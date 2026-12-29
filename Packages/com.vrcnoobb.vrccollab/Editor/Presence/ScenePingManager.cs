using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Presence
{
    public sealed class ScenePingEntry
    {
        public string PeerId;
        public string DisplayName;
        public Color Color;
        public Vector3 Position;
        public string Label;
        public string TargetNetId;
        public double CreatedAt;
        public double Duration;
        public string TimeStamp;
    }

    /// <summary>
    /// Stage 4: Manages 3D "Look Here!" Scene View pings for all collaborators (including Read-Only Viewers).
    /// Supports Alt+MiddleClick in Scene View, button trigger on Selection, and 1-click camera jump.
    /// </summary>
    public sealed class ScenePingManager
    {
        public const double DefaultPingDuration = 6.0;
        private const int MaxRecentPings = 8;

        private readonly NetIdRegistry _registry;
        private readonly Action<ScenePingPayload> _sendPing;
        private readonly Action<string> _log;
        private readonly Action _onChanged;

        private readonly List<ScenePingEntry> _activePings = new List<ScenePingEntry>(8);
        private readonly List<ScenePingEntry> _recentPings = new List<ScenePingEntry>(MaxRecentPings);
        private double _lastRepaintTime;

        public IReadOnlyList<ScenePingEntry> ActivePings => _activePings;
        public IReadOnlyList<ScenePingEntry> RecentPings => _recentPings;

        public ScenePingManager(
            NetIdRegistry registry,
            Action<ScenePingPayload> sendPing,
            Action<string> log,
            Action onChanged)
        {
            _registry = registry;
            _sendPing = sendPing;
            _log = log;
            _onChanged = onChanged;
        }

        public void Clear()
        {
            _activePings.Clear();
            _recentPings.Clear();
            _onChanged?.Invoke();
        }

        public void SendPing(Vector3 worldPos, string label, string targetNetId, string localPeerId)
        {
            string safeLabel = TrimLabel(label);
            var payload = new ScenePingPayload
            {
                peerId = localPeerId ?? "",
                displayName = CollabSettings.DisplayName,
                color = CollabSettings.PeerColorHex,
                position = ProtoMath.ToArray(worldPos),
                label = safeLabel,
                targetNetId = targetNetId ?? ""
            };

            AddPingEntry(
                localPeerId ?? "",
                CollabSettings.DisplayName,
                CollabSettings.PeerColor,
                worldPos,
                safeLabel,
                targetNetId ?? "");

            _sendPing?.Invoke(payload);
            SceneView.RepaintAll();
            _onChanged?.Invoke();
        }

        public bool PingCurrentSelectionOrPivot(string localPeerId, string customLabel = "")
        {
            Vector3 pos;
            string netId = "";
            string label = customLabel;

            var go = Selection.activeGameObject;
            if (go != null && !EditorUtility.IsPersistent(go))
            {
                var rend = go.GetComponent<Renderer>();
                pos = rend != null ? rend.bounds.center : go.transform.position;
                netId = _registry != null && _registry.TryGetNetId(go, out string existingNetId) ? existingNetId : "";
                if (string.IsNullOrWhiteSpace(label))
                    label = go.name;
            }
            else if (SceneView.lastActiveSceneView != null)
            {
                pos = SceneView.lastActiveSceneView.pivot;
                if (string.IsNullOrWhiteSpace(label))
                    label = "Look here";
            }
            else
            {
                return false;
            }

            SendPing(pos, label, netId, localPeerId);
            return true;
        }

        public void OnRemotePing(ScenePingPayload payload, string senderPeerId)
        {
            if (payload == null) return;
            string pid = !string.IsNullOrEmpty(payload.peerId) ? payload.peerId : (senderPeerId ?? "");
            string name = string.IsNullOrEmpty(payload.displayName) ? pid : payload.displayName;
            Color color = ColorUtility.TryParseHtmlString(payload.color, out var parsed) ? parsed : Color.cyan;
            Vector3 pos = ProtoMath.ToVector3(payload.position);
            string label = TrimLabel(payload.label);

            AddPingEntry(pid, name, color, pos, label, payload.targetNetId ?? "");
            string suffix = string.IsNullOrEmpty(label) ? "" : $" ({label})";
            _log?.Invoke($"[Ping] {name} pinged the scene{suffix}.");
            SceneView.RepaintAll();
            _onChanged?.Invoke();
        }

        public void Tick(double now)
        {
            if (_activePings.Count == 0) return;

            bool removedAny = false;
            for (int i = _activePings.Count - 1; i >= 0; i--)
            {
                if (now - _activePings[i].CreatedAt >= _activePings[i].Duration)
                {
                    _activePings.RemoveAt(i);
                    removedAny = true;
                }
            }

            if (removedAny || now - _lastRepaintTime >= 0.033)
            {
                _lastRepaintTime = now;
                SceneView.RepaintAll();
            }
        }

        public void FocusOnPosition(Vector3 worldPos, string targetNetId = "")
        {
            GameObject targetGo = null;
            if (!string.IsNullOrEmpty(targetNetId) && _registry != null)
            {
                targetGo = _registry.GetGameObject(targetNetId);
                if (targetGo != null)
                {
                    EditorGUIUtility.PingObject(targetGo);
                }
            }

            var sv = SceneView.lastActiveSceneView;
            if (sv == null) return;

            float viewSize = 0.85f;
            if (targetGo != null)
            {
                var rend = targetGo.GetComponent<Renderer>();
                if (rend != null)
                    viewSize = Mathf.Clamp(rend.bounds.extents.magnitude * 2.2f, 0.35f, 6f);
            }

            sv.LookAt(worldPos, sv.rotation, viewSize);
            sv.Repaint();
        }

        private void AddPingEntry(string peerId, string name, Color color, Vector3 pos, string label, string targetNetId)
        {
            var entry = new ScenePingEntry
            {
                PeerId = peerId,
                DisplayName = name,
                Color = color,
                Position = pos,
                Label = label,
                TargetNetId = targetNetId,
                CreatedAt = EditorApplication.timeSinceStartup,
                Duration = DefaultPingDuration,
                TimeStamp = DateTime.Now.ToString("HH:mm:ss")
            };

            _activePings.Add(entry);
            if (_activePings.Count > 16)
                _activePings.RemoveAt(0);

            _recentPings.Add(entry);
            if (_recentPings.Count > MaxRecentPings)
                _recentPings.RemoveAt(0);
        }

        private static string TrimLabel(string label)
        {
            string trimmed = (label ?? "").Trim();
            if (trimmed.Length > 100)
                trimmed = trimmed.Substring(0, 100);
            return trimmed;
        }
    }
}
