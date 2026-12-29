using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Presence
{
    public sealed class ChatEntry
    {
        public string TimeStamp;
        public string PeerId;
        public string DisplayName;
        public Color Color;
        public string Text;
        public bool IsLocal;
        public bool HasFocusPos;
        public Vector3 FocusPos;
        public string FocusNetId;
        public string FocusLabel;
    }

    /// <summary>
    /// Stage 4: Lightweight room chat with optional 3D scene location / object jump pins.
    /// Available to both Editors and Read-Only Viewers.
    /// </summary>
    public sealed class CollabChatManager
    {
        private const int MaxMessages = 100;
        private const int MaxTextLength = 1000;

        private readonly NetIdRegistry _registry;
        private readonly Action<ChatMessagePayload> _sendChat;
        private readonly Action _onChanged;

        private readonly List<ChatEntry> _messages = new List<ChatEntry>(64);

        public IReadOnlyList<ChatEntry> Messages => _messages;
        public int UnreadCount { get; private set; }

        public CollabChatManager(NetIdRegistry registry, Action<ChatMessagePayload> sendChat, Action onChanged)
        {
            _registry = registry;
            _sendChat = sendChat;
            _onChanged = onChanged;
        }

        public void Clear()
        {
            _messages.Clear();
            UnreadCount = 0;
            _onChanged?.Invoke();
        }

        public void MarkRead()
        {
            if (UnreadCount == 0) return;
            UnreadCount = 0;
            _onChanged?.Invoke();
        }

        public bool SendMessage(string rawText, bool attachFocus, string localPeerId)
        {
            string text = (rawText ?? "").Trim();
            if (string.IsNullOrEmpty(text)) return false;
            if (text.Length > MaxTextLength)
                text = text.Substring(0, MaxTextLength);

            bool hasFocus = false;
            Vector3 focusPos = Vector3.zero;
            string focusNetId = "";
            string focusLabel = "";

            if (attachFocus)
            {
                var go = Selection.activeGameObject;
                if (go != null && !EditorUtility.IsPersistent(go))
                {
                    var rend = go.GetComponent<Renderer>();
                    focusPos = rend != null ? rend.bounds.center : go.transform.position;
                    focusNetId = _registry != null && _registry.TryGetNetId(go, out string netId) ? netId : "";
                    focusLabel = go.name;
                    hasFocus = true;
                }
                else if (SceneView.lastActiveSceneView != null)
                {
                    focusPos = SceneView.lastActiveSceneView.pivot;
                    focusLabel = "View";
                    hasFocus = true;
                }
            }

            var payload = new ChatMessagePayload
            {
                peerId = localPeerId ?? "",
                displayName = CollabSettings.DisplayName,
                color = CollabSettings.PeerColorHex,
                text = text,
                hasFocusPos = hasFocus,
                focusPos = ProtoMath.ToArray(focusPos),
                focusNetId = focusNetId,
                focusLabel = focusLabel
            };

            Append(new ChatEntry
            {
                TimeStamp = DateTime.Now.ToString("HH:mm"),
                PeerId = localPeerId ?? "",
                DisplayName = CollabSettings.DisplayName,
                Color = CollabSettings.PeerColor,
                Text = text,
                IsLocal = true,
                HasFocusPos = hasFocus,
                FocusPos = focusPos,
                FocusNetId = focusNetId,
                FocusLabel = focusLabel
            });

            _sendChat?.Invoke(payload);
            _onChanged?.Invoke();
            return true;
        }

        public void OnRemoteMessage(ChatMessagePayload payload, string senderPeerId)
        {
            if (payload == null) return;
            string text = (payload.text ?? "").Trim();
            if (string.IsNullOrEmpty(text)) return;

            string pid = !string.IsNullOrEmpty(payload.peerId) ? payload.peerId : (senderPeerId ?? "");
            string name = string.IsNullOrEmpty(payload.displayName) ? pid : payload.displayName;
            Color color = ColorUtility.TryParseHtmlString(payload.color, out var parsed) ? parsed : Color.cyan;

            Append(new ChatEntry
            {
                TimeStamp = DateTime.Now.ToString("HH:mm"),
                PeerId = pid,
                DisplayName = name,
                Color = color,
                Text = text,
                IsLocal = false,
                HasFocusPos = payload.hasFocusPos,
                FocusPos = ProtoMath.ToVector3(payload.focusPos),
                FocusNetId = payload.focusNetId ?? "",
                FocusLabel = payload.focusLabel ?? ""
            });

            UnreadCount++;
            _onChanged?.Invoke();
        }

        private void Append(ChatEntry entry)
        {
            _messages.Add(entry);
            if (_messages.Count > MaxMessages)
                _messages.RemoveAt(0);
        }
    }
}
