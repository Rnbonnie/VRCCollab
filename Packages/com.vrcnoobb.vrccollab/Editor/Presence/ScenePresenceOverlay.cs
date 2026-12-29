using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;

namespace VRCCollab.Editor.Presence
{
    /// <summary>
    /// Draws remote collaborators' SceneView camera frustums, floating name badges,
    /// and colored selection bounding wireframes inside the Unity Scene View.
    /// </summary>
    public sealed class ScenePresenceOverlay
    {
        private readonly PresenceTracker _tracker;
        private readonly NetIdRegistry _registry;
        private readonly SoftLockManager _softLocks;
        private readonly ScenePingManager _pings;
        private readonly System.Func<bool> _isConnected;
        private readonly System.Func<string> _getLocalPeerId;
        private GUIStyle _badgeStyle;

        public ScenePresenceOverlay(
            PresenceTracker tracker,
            NetIdRegistry registry,
            SoftLockManager softLocks,
            ScenePingManager pings,
            System.Func<bool> isConnected,
            System.Func<string> getLocalPeerId)
        {
            _tracker = tracker;
            _registry = registry;
            _softLocks = softLocks;
            _pings = pings;
            _isConnected = isConnected;
            _getLocalPeerId = getLocalPeerId;
        }

        public void OnSceneGUI(SceneView sceneView)
        {
            HandlePingInput(sceneView);

            if (!CollabSettings.ShowSceneGizmos) return;
            bool hasPings = _pings != null && _pings.ActivePings.Count > 0;
            if (_tracker.RemotePeers.Count == 0 &&
                (_softLocks == null || _softLocks.RemoteLocks.Count == 0) &&
                !hasPings)
                return;

            EnsureStyle();

            var prevColor = Handles.color;
            foreach (var peer in _tracker.RemotePeers.Values)
            {
                Color c = peer.Color;
                Handles.color = c;

                if (peer.HasCamera)
                {
                    DrawCameraFrustum(peer.SmoothedCamPos, peer.SmoothedCamRot, c);
                    DrawPeerBadge(peer.SmoothedCamPos + Vector3.up * 0.22f, peer.DisplayName, peer.ActiveTool, c);
                }

                // Highlight remote peer's selected objects with a subtle colored box/dot
                if (peer.SelectedNetIds != null)
                {
                    for (int i = 0; i < peer.SelectedNetIds.Count; i++)
                    {
                        var go = _registry.GetGameObject(peer.SelectedNetIds[i]);
                        if (go == null) continue;
                        DrawSelectionHighlight(go, peer.DisplayName, c);
                    }
                }
            }

            if (_softLocks != null)
            {
                foreach (var entry in _softLocks.RemoteLocks.Values)
                {
                    if (!entry.ExplicitLock) continue;
                    if (!entry.TargetKey.StartsWith("go:", System.StringComparison.Ordinal)) continue;
                    var go = _registry.GetGameObject(entry.TargetKey.Substring(3));
                    if (go == null) continue;
                    DrawSelectionHighlight(go, entry.DisplayName, entry.Color);
                    DrawPeerBadge(go.transform.position + Vector3.up * 0.16f, "[LOCK] " + entry.DisplayName, "", entry.Color);
                }
            }

            if (hasPings)
            {
                double now = EditorApplication.timeSinceStartup;
                for (int i = 0; i < _pings.ActivePings.Count; i++)
                {
                    DrawScenePing(_pings.ActivePings[i], now, sceneView);
                }
            }

            Handles.color = prevColor;
        }

        private void HandlePingInput(SceneView sceneView)
        {
            if (_pings == null || _isConnected == null || !_isConnected()) return;
            var e = Event.current;
            if (e == null) return;

            // Alt + Middle Click drops a 3D ping at the hovered object or pivot plane
            if (e.type == EventType.MouseDown && e.button == 2 && e.alt && !e.control && !e.shift)
            {
                Vector3 hitPos;
                string label = "Look here";
                string netId = "";

                var picked = HandleUtility.PickGameObject(e.mousePosition, false);
                if (picked != null && !NetIdRegistry.ShouldIgnore(picked))
                {
                    var rend = picked.GetComponent<Renderer>();
                    hitPos = rend != null ? rend.bounds.center : picked.transform.position;
                    label = picked.name;
                    netId = _registry != null && _registry.TryGetNetId(picked, out string existingNetId) ? existingNetId : "";
                }
                else
                {
                    Ray ray = HandleUtility.GUIPointToWorldRay(e.mousePosition);
                    Vector3 pivot = sceneView != null ? sceneView.pivot : Vector3.zero;
                    Vector3 camFwd = sceneView != null && sceneView.camera != null
                        ? sceneView.camera.transform.forward
                        : Vector3.forward;
                    var plane = new Plane(-camFwd, pivot);
                    hitPos = plane.Raycast(ray, out float enter) && enter > 0.01f
                        ? ray.GetPoint(enter)
                        : pivot;
                }

                string peerId = _getLocalPeerId != null ? _getLocalPeerId() : "";
                _pings.SendPing(hitPos, label, netId, peerId);
                e.Use();
            }
        }

        private void DrawScenePing(ScenePingEntry ping, double now, SceneView sceneView)
        {
            if (ping == null) return;
            double age = now - ping.CreatedAt;
            if (age < 0 || age >= ping.Duration) return;

            float normAge = (float)(age / ping.Duration);
            float fade = normAge > 0.72f ? Mathf.Clamp01(1f - (normAge - 0.72f) / 0.28f) : 1f;
            float baseSize = HandleUtility.GetHandleSize(ping.Position) * 0.14f;

            Vector3 camFwd = sceneView != null && sceneView.camera != null
                ? sceneView.camera.transform.forward
                : Vector3.forward;

            // Core glowing sphere
            Handles.color = new Color(ping.Color.r, ping.Color.g, ping.Color.b, 0.92f * fade);
            Handles.SphereHandleCap(0, ping.Position, Quaternion.identity, baseSize * 0.42f, EventType.Repaint);

            // Two staggered expanding pulse rings
            for (int r = 0; r < 2; r++)
            {
                float cycle = (float)((age * 1.15 + r * 0.5) % 1.0);
                float radius = baseSize * (0.4f + cycle * 2.4f);
                float ringAlpha = (1f - cycle) * fade * 0.9f;
                Handles.color = new Color(ping.Color.r, ping.Color.g, ping.Color.b, ringAlpha);
                Handles.DrawWireDisc(ping.Position, camFwd, radius);
                Handles.DrawWireDisc(ping.Position, Vector3.up, radius * 0.85f);
            }

            // Vertical beacon stem + floating badge
            Vector3 topPos = ping.Position + Vector3.up * (baseSize * 1.9f);
            Handles.color = new Color(ping.Color.r, ping.Color.g, ping.Color.b, 0.8f * fade);
            Handles.DrawAAPolyLine(3f, ping.Position, topPos);

            string badgeText = string.IsNullOrEmpty(ping.Label)
                ? $"[PING] {ping.DisplayName}"
                : $"[PING] {ping.DisplayName}: {ping.Label}";
            DrawPeerBadge(topPos + Vector3.up * (baseSize * 0.35f), badgeText, "", new Color(ping.Color.r, ping.Color.g, ping.Color.b, fade));
        }

        private static void DrawCameraFrustum(Vector3 pos, Quaternion rot, Color color)
        {
            float size = HandleUtility.GetHandleSize(pos) * 0.14f;
            float depth = size * 1.5f;
            float halfW = size * 0.9f;
            float halfH = size * 0.6f;

            Vector3 fl = pos + rot * new Vector3(-halfW, halfH, depth);
            Vector3 fr = pos + rot * new Vector3(halfW, halfH, depth);
            Vector3 bl = pos + rot * new Vector3(-halfW, -halfH, depth);
            Vector3 br = pos + rot * new Vector3(halfW, -halfH, depth);

            Handles.color = color;
            Handles.SphereHandleCap(0, pos, rot, size * 0.45f, EventType.Repaint);

            Handles.DrawAAPolyLine(2.5f, pos, fl, fr, pos);
            Handles.DrawAAPolyLine(2.5f, pos, bl, br, pos);
            Handles.DrawAAPolyLine(2.5f, fl, bl);
            Handles.DrawAAPolyLine(2.5f, fr, br);
        }

        private void DrawSelectionHighlight(GameObject go, string peerName, Color color)
        {
            var renderer = go.GetComponent<Renderer>();
            Handles.color = new Color(color.r, color.g, color.b, 0.85f);

            if (renderer != null)
            {
                var b = renderer.bounds;
                Handles.DrawWireCube(b.center, b.size);
            }
            else
            {
                Vector3 p = go.transform.position;
                float r = HandleUtility.GetHandleSize(p) * 0.08f;
                Handles.DrawWireDisc(p, SceneView.currentDrawingSceneView != null ? SceneView.currentDrawingSceneView.camera.transform.forward : Vector3.forward, r);
            }
        }

        private void DrawPeerBadge(Vector3 worldPos, string name, string tool, Color color)
        {
            string label = string.IsNullOrEmpty(tool) ? name : $"{name} ({tool})";
            var prevBg = GUI.backgroundColor;
            var prevContent = GUI.contentColor;

            GUI.backgroundColor = new Color(color.r * 0.25f, color.g * 0.25f, color.b * 0.25f, 0.9f);
            GUI.contentColor = Color.Lerp(color, Color.white, 0.45f);
            Handles.Label(worldPos, label, _badgeStyle);

            GUI.backgroundColor = prevBg;
            GUI.contentColor = prevContent;
        }

        private void EnsureStyle()
        {
            if (_badgeStyle != null) return;
            _badgeStyle = new GUIStyle(EditorStyles.helpBox)
            {
                fontSize = 11,
                fontStyle = FontStyle.Bold,
                alignment = TextAnchor.MiddleCenter,
                padding = new RectOffset(6, 6, 2, 2)
            };
        }
    }
}
