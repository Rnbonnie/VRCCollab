using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;

namespace VRCCollab.Editor.Presence
{
    /// <summary>
    /// Draws compact colored peer pills on the right edge of Hierarchy rows when remote collaborators
    /// select a GameObject.
    /// </summary>
    public sealed class HierarchyPresenceGui
    {
        private readonly PresenceTracker _tracker;
        private readonly SoftLockManager _softLocks;
        private GUIStyle _pillStyle;

        public HierarchyPresenceGui(PresenceTracker tracker, SoftLockManager softLocks)
        {
            _tracker = tracker;
            _softLocks = softLocks;
        }

        public void OnHierarchyWindowItemOnGUI(int instanceId, Rect selectionRect)
        {
            if (!CollabSettings.ShowHierarchyBadges) return;

            SoftLockEntry lockEntry = null;
            bool hasLock = _softLocks != null && _softLocks.TryGetGameObjectLock(instanceId, out lockEntry) && lockEntry.ExplicitLock;
            bool hasPeers = _tracker.TryGetPeersSelecting(instanceId, out var peers);
            if (!hasLock && !hasPeers) return;

            EnsureStyle();

            float xRight = selectionRect.xMax - 4f;

            if (hasLock)
            {
                xRight = DrawPill(selectionRect, xRight, "[LOCK] " + lockEntry.DisplayName, lockEntry.Color, 0.42f);
            }

            if (hasPeers)
            {
                for (int i = peers.Count - 1; i >= 0; i--)
                {
                    var peer = peers[i];
                    if (hasLock && peer.PeerId == lockEntry.PeerId) continue;
                    xRight = DrawPill(selectionRect, xRight, peer.DisplayName, peer.Color, 0.28f);
                }
            }
        }

        private float DrawPill(Rect selectionRect, float xRight, string text, Color color, float bgAlpha)
        {
            var content = new GUIContent(text);
            float w = Mathf.Clamp(_pillStyle.CalcSize(content).x + 10f, 36f, 130f);
            var pillRect = new Rect(xRight - w, selectionRect.y + 1f, w, selectionRect.height - 2f);

            EditorGUI.DrawRect(pillRect, new Color(color.r, color.g, color.b, bgAlpha));
            var borderRect = new Rect(pillRect.x, pillRect.y, 2.5f, pillRect.height);
            EditorGUI.DrawRect(borderRect, color);

            var prevColor = GUI.contentColor;
            GUI.contentColor = Color.Lerp(color, Color.white, 0.65f);
            GUI.Label(pillRect, content, _pillStyle);
            GUI.contentColor = prevColor;

            return xRight - (w + 3f);
        }

        private void EnsureStyle()
        {
            if (_pillStyle != null) return;
            _pillStyle = new GUIStyle(EditorStyles.miniLabel)
            {
                alignment = TextAnchor.MiddleCenter,
                fontStyle = FontStyle.Bold,
                clipping = TextClipping.Clip
            };
        }
    }
}
