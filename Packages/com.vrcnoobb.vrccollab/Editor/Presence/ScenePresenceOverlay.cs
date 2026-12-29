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
        private GUIStyle _badgeStyle;

        public ScenePresenceOverlay(PresenceTracker tracker, NetIdRegistry registry, SoftLockManager softLocks)
        {
            _tracker = tracker;
            _registry = registry;
            _softLocks = softLocks;
        }

        public void OnSceneGUI(SceneView sceneView)
        {
            if (!CollabSettings.ShowSceneGizmos) return;
            if (_tracker.RemotePeers.Count == 0 && (_softLocks == null || _softLocks.RemoteLocks.Count == 0)) return;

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

            Handles.color = prevColor;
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
