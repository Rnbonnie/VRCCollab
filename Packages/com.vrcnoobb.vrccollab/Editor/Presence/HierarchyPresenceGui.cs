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
        private GUIStyle _pillStyle;

        public HierarchyPresenceGui(PresenceTracker tracker)
        {
            _tracker = tracker;
        }

        public void OnHierarchyWindowItemOnGUI(int instanceId, Rect selectionRect)
        {
            if (!CollabSettings.ShowHierarchyBadges) return;
            if (!_tracker.TryGetPeersSelecting(instanceId, out var peers)) return;

            EnsureStyle();

            float xRight = selectionRect.xMax - 4f;
            for (int i = peers.Count - 1; i >= 0; i--)
            {
                var peer = peers[i];
                var content = new GUIContent(peer.DisplayName);
                float w = Mathf.Clamp(_pillStyle.CalcSize(content).x + 8f, 34f, 110f);
                var pillRect = new Rect(xRight - w, selectionRect.y + 1f, w, selectionRect.height - 2f);
                xRight -= (w + 3f);

                EditorGUI.DrawRect(pillRect, new Color(peer.Color.r, peer.Color.g, peer.Color.b, 0.28f));
                var borderRect = new Rect(pillRect.x, pillRect.y, 2.5f, pillRect.height);
                EditorGUI.DrawRect(borderRect, peer.Color);

                var prevColor = GUI.contentColor;
                GUI.contentColor = Color.Lerp(peer.Color, Color.white, 0.65f);
                GUI.Label(pillRect, content, _pillStyle);
                GUI.contentColor = prevColor;
            }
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
