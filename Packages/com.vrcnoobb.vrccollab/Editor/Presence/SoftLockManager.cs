using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Presence
{
    public sealed class SoftLockEntry
    {
        public string TargetKey;
        public string TargetLabel;
        public string PeerId;
        public string DisplayName;
        public Color Color;
        public bool ExplicitLock;
        public bool IsLocal;
    }

    /// <summary>
    /// Coordinates automatic selection soft-locks and explicit manual locks on GameObjects,
    /// Materials, AnimatorControllers, AnimationClips, and VRChat Expression assets.
    /// Renders an Inspector header warning banner whenever a remote collaborator holds a lock.
    /// </summary>
    public sealed class SoftLockManager
    {
        private readonly NetIdRegistry _registry;
        private readonly Action<SoftLockPayload> _sendSoftLock;
        private readonly Action<string> _focusPeerCamera;
        private readonly Action _onChanged;

        // targetKey -> remote peer lock entry
        private readonly Dictionary<string, SoftLockEntry> _remoteLocks = new Dictionary<string, SoftLockEntry>();
        // targetKey -> local explicit manual lock entry
        private readonly Dictionary<string, SoftLockEntry> _localManualLocks = new Dictionary<string, SoftLockEntry>();
        // Currently held local auto-selection lock key (empty if none)
        private string _localAutoLockKey = "";
        private string _localAutoLockLabel = "";

        public IReadOnlyDictionary<string, SoftLockEntry> RemoteLocks => _remoteLocks;
        public IReadOnlyDictionary<string, SoftLockEntry> LocalManualLocks => _localManualLocks;

        public SoftLockManager(
            NetIdRegistry registry,
            Action<SoftLockPayload> sendSoftLock,
            Action<string> focusPeerCamera,
            Action onChanged)
        {
            _registry = registry;
            _sendSoftLock = sendSoftLock;
            _focusPeerCamera = focusPeerCamera;
            _onChanged = onChanged;
        }

        public bool TryBuildTargetKey(UnityEngine.Object obj, out string targetKey, out string targetLabel)
        {
            targetKey = "";
            targetLabel = "";
            if (obj == null) return false;

            if (obj is Component comp && comp.gameObject != null)
                obj = comp.gameObject;

            if (obj is GameObject go && !EditorUtility.IsPersistent(go))
            {
                if (!_registry.TryGetNetId(go, out string netId) || string.IsNullOrEmpty(netId)) return false;
                targetKey = "go:" + netId;
                targetLabel = go.name;
                return true;
            }

            if (EditorUtility.IsPersistent(obj))
            {
                string path = AssetDatabase.GetAssetPath(obj);
                if (string.IsNullOrEmpty(path) || !path.StartsWith("Assets/", StringComparison.OrdinalIgnoreCase))
                    return false;
                string guid = AssetDatabase.AssetPathToGUID(path);
                if (string.IsNullOrEmpty(guid)) return false;
                targetKey = "asset:" + guid;
                targetLabel = Path.GetFileName(path);
                return true;
            }

            return false;
        }

        public bool TryGetObjectLock(UnityEngine.Object obj, out SoftLockEntry entry)
        {
            entry = null;
            if (!TryBuildTargetKey(obj, out string key, out _)) return false;
            return _remoteLocks.TryGetValue(key, out entry);
        }

        public bool TryGetNetIdLock(string netId, out SoftLockEntry entry)
        {
            entry = null;
            if (string.IsNullOrEmpty(netId)) return false;
            return _remoteLocks.TryGetValue("go:" + netId, out entry);
        }

        public bool TryGetGameObjectLock(int instanceId, out SoftLockEntry entry)
        {
            entry = null;
            if (!_registry.TryGetNetIdByInstanceId(instanceId, out string netId) || string.IsNullOrEmpty(netId))
                return false;
            return _remoteLocks.TryGetValue("go:" + netId, out entry);
        }

        public bool IsLocallyLocked(UnityEngine.Object obj)
        {
            if (!TryBuildTargetKey(obj, out string key, out _)) return false;
            return _localManualLocks.ContainsKey(key);
        }

        public void OnSelectionChanged(string myPeerId, bool canEdit)
        {
            if (string.IsNullOrEmpty(myPeerId) || !canEdit || !CollabSettings.AutoSoftLockOnSelect)
            {
                ReleaseAutoLock(myPeerId);
                return;
            }

            string newKey = "";
            string newLabel = "";
            if (Selection.activeObject != null && TryBuildTargetKey(Selection.activeObject, out string k, out string l))
            {
                newKey = k;
                newLabel = l;
            }

            if (newKey == _localAutoLockKey) return;

            // Release previous auto lock unless it is also explicitly manually locked
            ReleaseAutoLock(myPeerId);

            if (!string.IsNullOrEmpty(newKey) && !_localManualLocks.ContainsKey(newKey))
            {
                _localAutoLockKey = newKey;
                _localAutoLockLabel = newLabel;
                BroadcastLock(myPeerId, newKey, newLabel, locked: true, explicitLock: false);
            }
        }

        public bool ToggleManualLock(UnityEngine.Object obj, string myPeerId, bool canEdit, out string message)
        {
            message = "";
            if (!canEdit)
            {
                message = "Read-only viewers cannot lock objects.";
                return false;
            }
            if (!TryBuildTargetKey(obj, out string key, out string label))
            {
                message = "Select a Scene GameObject or an Asset under Assets/ to lock.";
                return false;
            }

            if (_localManualLocks.ContainsKey(key))
            {
                _localManualLocks.Remove(key);
                BroadcastLock(myPeerId, key, label, locked: false, explicitLock: true);
                message = $"Unlocked {label}.";
                _onChanged?.Invoke();
                RepaintViews();
                return true;
            }

            if (_remoteLocks.TryGetValue(key, out var existing) && existing.ExplicitLock)
            {
                message = $"{label} is already explicitly locked by {existing.DisplayName}.";
                return false;
            }

            // Promote from auto-lock if it was auto-locked
            if (_localAutoLockKey == key)
            {
                _localAutoLockKey = "";
                _localAutoLockLabel = "";
            }

            _localManualLocks[key] = new SoftLockEntry
            {
                TargetKey = key,
                TargetLabel = label,
                PeerId = myPeerId,
                DisplayName = CollabSettings.DisplayName,
                Color = CollabSettings.PeerColor,
                ExplicitLock = true,
                IsLocal = true
            };

            BroadcastLock(myPeerId, key, label, locked: true, explicitLock: true);
            message = $"Locked {label} for exclusive editing.";
            _onChanged?.Invoke();
            RepaintViews();
            return true;
        }

        public void ReleaseManualLock(string targetKey, string myPeerId)
        {
            if (!_localManualLocks.TryGetValue(targetKey, out var entry)) return;
            _localManualLocks.Remove(targetKey);
            BroadcastLock(myPeerId, targetKey, entry.TargetLabel, locked: false, explicitLock: true);
            _onChanged?.Invoke();
            RepaintViews();
        }

        public void ReleaseAllLocalLocks(string myPeerId)
        {
            ReleaseAutoLock(myPeerId);

            if (_localManualLocks.Count > 0)
            {
                var keys = new List<SoftLockEntry>(_localManualLocks.Values);
                _localManualLocks.Clear();
                for (int i = 0; i < keys.Count; i++)
                {
                    if (!string.IsNullOrEmpty(myPeerId))
                        BroadcastLock(myPeerId, keys[i].TargetKey, keys[i].TargetLabel, locked: false, explicitLock: true);
                }
                _onChanged?.Invoke();
                RepaintViews();
            }
        }

        public void RebroadcastLocalLocks(string myPeerId, bool canEdit)
        {
            if (string.IsNullOrEmpty(myPeerId) || !canEdit) return;

            foreach (var entry in _localManualLocks.Values)
            {
                BroadcastLock(myPeerId, entry.TargetKey, entry.TargetLabel, locked: true, explicitLock: true);
            }
            if (!string.IsNullOrEmpty(_localAutoLockKey))
            {
                BroadcastLock(myPeerId, _localAutoLockKey, _localAutoLockLabel, locked: true, explicitLock: false);
            }
        }

        public void OnRemoteSoftLock(SoftLockPayload payload, string senderId)
        {
            if (payload == null || string.IsNullOrEmpty(payload.targetKey)) return;
            string pid = !string.IsNullOrEmpty(senderId) ? senderId : payload.peerId;
            if (string.IsNullOrEmpty(pid)) return;

            if (!payload.locked)
            {
                if (_remoteLocks.TryGetValue(payload.targetKey, out var existing) && existing.PeerId == pid)
                {
                    _remoteLocks.Remove(payload.targetKey);
                    _onChanged?.Invoke();
                    RepaintViews();
                }
                return;
            }

            Color col = ColorUtility.TryParseHtmlString(payload.color, out var parsed) ? parsed : Color.yellow;
            string label = !string.IsNullOrEmpty(payload.targetLabel) ? payload.targetLabel : ResolveLabelFromKey(payload.targetKey);
            _remoteLocks[payload.targetKey] = new SoftLockEntry
            {
                TargetKey = payload.targetKey,
                TargetLabel = label,
                PeerId = pid,
                DisplayName = string.IsNullOrEmpty(payload.displayName) ? pid : payload.displayName,
                Color = col,
                ExplicitLock = payload.explicitLock,
                IsLocal = false
            };

            _onChanged?.Invoke();
            RepaintViews();
        }

        public void RemovePeerLocks(string peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return;
            List<string> toRemove = null;
            foreach (var kv in _remoteLocks)
            {
                if (kv.Value.PeerId == peerId)
                {
                    if (toRemove == null) toRemove = new List<string>();
                    toRemove.Add(kv.Key);
                }
            }
            if (toRemove == null) return;
            for (int i = 0; i < toRemove.Count; i++)
                _remoteLocks.Remove(toRemove[i]);
            _onChanged?.Invoke();
            RepaintViews();
        }

        public void Clear()
        {
            _remoteLocks.Clear();
            _localManualLocks.Clear();
            _localAutoLockKey = "";
            _localAutoLockLabel = "";
        }

        public void OnFinishedDefaultHeaderGUI(UnityEditor.Editor editor)
        {
            if (!CollabSettings.ShowInspectorLockBanner) return;
            if (editor == null || editor.target == null) return;
            if (_remoteLocks.Count == 0) return;

            if (!TryGetObjectLock(editor.target, out var lockEntry)) return;

            var prevBg = GUI.backgroundColor;
            GUI.backgroundColor = new Color(lockEntry.Color.r, lockEntry.Color.g, lockEntry.Color.b, 0.35f);
            EditorGUILayout.BeginHorizontal(EditorStyles.helpBox);
            GUI.backgroundColor = prevBg;

            string verb = lockEntry.ExplicitLock ? "LOCKED by" : "Currently editing:";
            string detail = lockEntry.ExplicitLock
                ? "Explicit lock — avoid conflicting edits."
                : "Live selection — coordinate to avoid overwrites.";

            EditorGUILayout.BeginVertical();
            var prevContent = GUI.contentColor;
            GUI.contentColor = Color.Lerp(lockEntry.Color, Color.white, 0.55f);
            GUILayout.Label($"[VRCCollab] {verb} {lockEntry.DisplayName}", EditorStyles.boldLabel);
            GUI.contentColor = prevContent;
            GUILayout.Label(detail, EditorStyles.miniLabel);
            EditorGUILayout.EndVertical();

            GUILayout.FlexibleSpace();
            if (GUILayout.Button("View Peer", EditorStyles.miniButton, GUILayout.Width(72), GUILayout.Height(22)))
            {
                _focusPeerCamera?.Invoke(lockEntry.PeerId);
            }

            EditorGUILayout.EndHorizontal();
        }

        public UnityEngine.Object ResolveObjectFromKey(string targetKey)
        {
            if (string.IsNullOrEmpty(targetKey)) return null;
            if (targetKey.StartsWith("go:", StringComparison.Ordinal))
            {
                return _registry.GetGameObject(targetKey.Substring(3));
            }
            if (targetKey.StartsWith("asset:", StringComparison.Ordinal))
            {
                string path = AssetDatabase.GUIDToAssetPath(targetKey.Substring(6));
                if (!string.IsNullOrEmpty(path))
                    return AssetDatabase.LoadMainAssetAtPath(path);
            }
            return null;
        }

        private void ReleaseAutoLock(string myPeerId)
        {
            if (string.IsNullOrEmpty(_localAutoLockKey)) return;
            string prevKey = _localAutoLockKey;
            string prevLabel = _localAutoLockLabel;
            _localAutoLockKey = "";
            _localAutoLockLabel = "";

            if (!_localManualLocks.ContainsKey(prevKey) && !string.IsNullOrEmpty(myPeerId))
            {
                BroadcastLock(myPeerId, prevKey, prevLabel, locked: false, explicitLock: false);
            }
        }

        private void BroadcastLock(string myPeerId, string key, string label, bool locked, bool explicitLock)
        {
            _sendSoftLock?.Invoke(new SoftLockPayload
            {
                peerId = myPeerId,
                displayName = CollabSettings.DisplayName,
                color = CollabSettings.PeerColorHex,
                targetKey = key,
                targetLabel = label ?? "",
                locked = locked,
                explicitLock = explicitLock
            });
        }

        private string ResolveLabelFromKey(string targetKey)
        {
            var obj = ResolveObjectFromKey(targetKey);
            return obj != null ? obj.name : targetKey;
        }

        private static void RepaintViews()
        {
            EditorApplication.RepaintHierarchyWindow();
            SceneView.RepaintAll();
            InternalEditorUtilityRepaintAll();
        }

        private static void InternalEditorUtilityRepaintAll()
        {
            try { UnityEditorInternal.InternalEditorUtility.RepaintAllViews(); }
            catch { }
        }
    }
}
