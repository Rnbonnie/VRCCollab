using System;
using System.Collections.Generic;
using System.IO;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Stage 4: Smart VRChat Asset Auto-Sync.
    /// Watches AnimatorControllers, AnimatorOverrideControllers, AnimationClips, AvatarMasks,
    /// VRCExpressionsMenu, and VRCExpressionParameters for local Inspector/Animator edits
    /// and flushes debounced saves (AssetDatabase.SaveAssetIfDirty) so AssetSyncHandler
    /// automatically propagates changes to collaborators without manual Ctrl+S.
    /// </summary>
    public sealed class VrcAssetSyncHandler
    {
        private const double SaveDebounceSeconds = 1.25;
        private const double DirtyPollIntervalSeconds = 0.75;

        private static readonly HashSet<string> TrackedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".controller",
            ".overridecontroller",
            ".anim",
            ".mask"
        };

        private readonly Action<string> _log;
        private readonly Dictionary<string, double> _pendingSaveAtByPath = new Dictionary<string, double>(32, StringComparer.Ordinal);
        private double _lastPollTime;

        public int PendingSaveCount => _pendingSaveAtByPath.Count;

        public VrcAssetSyncHandler(Action<string> log)
        {
            _log = log;
        }

        public void Clear()
        {
            _pendingSaveAtByPath.Clear();
        }

        public bool HasPendingLocalEdits(string assetPath)
        {
            string norm = AssetSecurityPolicy.NormalizeAssetPath(assetPath);
            return !string.IsNullOrEmpty(norm) && _pendingSaveAtByPath.ContainsKey(norm);
        }

        public void OnUndoPostprocess(UndoPropertyModification[] modifications)
        {
            if (EchoGuard.IsApplyingRemote || !CollabSettings.AutoSyncVrcAssets || !CollabSettings.LiveAssetFileSync)
                return;
            if (modifications == null || modifications.Length == 0)
                return;

            double now = EditorApplication.timeSinceStartup;
            for (int i = 0; i < modifications.Length; i++)
            {
                var target = modifications[i].currentValue?.target ?? modifications[i].previousValue?.target;
                ConsiderObject(target, now);
            }
        }

        public void OnObjectChangesPublished(ref ObjectChangeEventStream stream)
        {
            if (EchoGuard.IsApplyingRemote || !CollabSettings.AutoSyncVrcAssets || !CollabSettings.LiveAssetFileSync)
                return;

            double now = EditorApplication.timeSinceStartup;
            for (int i = 0; i < stream.length; i++)
            {
                if (stream.GetEventType(i) == ObjectChangeKind.ChangeAssetObjectProperties)
                {
                    stream.GetChangeAssetObjectPropertiesEvent(i, out var ev);
                    var obj = EditorUtility.InstanceIDToObject(ev.instanceId);
                    ConsiderObject(obj, now);
                }
            }
        }

        public void Tick(double now)
        {
            if (EchoGuard.IsApplyingRemote || !CollabSettings.AutoSyncVrcAssets || !CollabSettings.LiveAssetFileSync)
                return;

            if (now - _lastPollTime >= DirtyPollIntervalSeconds)
            {
                _lastPollTime = now;
                PollSelectedDirtyAssets(now);
            }

            if (_pendingSaveAtByPath.Count == 0) return;

            List<string> ready = null;
            foreach (var kv in _pendingSaveAtByPath)
            {
                if (now >= kv.Value)
                {
                    if (ready == null) ready = new List<string>(4);
                    ready.Add(kv.Key);
                }
            }

            if (ready == null) return;

            for (int i = 0; i < ready.Count; i++)
            {
                string path = ready[i];
                _pendingSaveAtByPath.Remove(path);

                var main = AssetDatabase.LoadMainAssetAtPath(path);
                if (main == null) continue;

                if (IsAssetOrSubAssetDirty(path, main))
                {
                    try
                    {
                        AssetDatabase.SaveAssetIfDirty(main);
                        _log?.Invoke($"[VRC Sync] Auto-saved {Path.GetFileName(path)} for live sync.");
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[VRC Sync] Failed to save {path}: {ex.Message}");
                    }
                }
            }
        }

        public static bool IsAssetOrSubAssetDirty(string assetPath, UnityEngine.Object mainAsset = null)
        {
            if (string.IsNullOrEmpty(assetPath)) return false;
            var main = mainAsset != null ? mainAsset : AssetDatabase.LoadMainAssetAtPath(assetPath);
            if (main == null) return false;
            if (EditorUtility.IsDirty(main)) return true;

            // AnimatorController states, transitions, and blend trees are sub-assets whose dirty flags live on sub-objects
            string ext = Path.GetExtension(assetPath);
            if (string.Equals(ext, ".controller", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(ext, ".overridecontroller", StringComparison.OrdinalIgnoreCase))
            {
                var all = AssetDatabase.LoadAllAssetsAtPath(assetPath);
                for (int i = 0; i < all.Length; i++)
                {
                    if (all[i] != null && EditorUtility.IsDirty(all[i]))
                        return true;
                }
            }

            return false;
        }

        public static bool IsTrackedVrcAsset(UnityEngine.Object obj, out string assetPath)
        {
            assetPath = "";
            if (obj == null || !EditorUtility.IsPersistent(obj)) return false;
            if (obj is Material || obj is Texture) return false; // Handled by MaterialSyncHandler

            string rawPath = AssetDatabase.GetAssetPath(obj);
            string norm = AssetSecurityPolicy.NormalizeAssetPath(rawPath);
            if (!AssetSecurityPolicy.IsAllowedAssetPath(norm, out _))
                return false;

            string ext = Path.GetExtension(norm);
            if (TrackedExtensions.Contains(ext))
            {
                assetPath = norm;
                return true;
            }

            // VRChat ScriptableObjects (.asset) such as VRCExpressionsMenu, VRCExpressionParameters, ModularAvatar/VRCFury assets
            if (string.Equals(ext, ".asset", StringComparison.OrdinalIgnoreCase))
            {
                string typeName = obj.GetType().FullName ?? obj.GetType().Name;
                if (typeName.IndexOf("VRCExpressionsMenu", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    typeName.IndexOf("VRCExpressionParameters", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    typeName.IndexOf("Animator", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    typeName.IndexOf("BlendTree", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    typeName.IndexOf("AvatarMask", StringComparison.OrdinalIgnoreCase) >= 0)
                {
                    assetPath = norm;
                    return true;
                }
            }

            return false;
        }

        private void PollSelectedDirtyAssets(double now)
        {
            var selected = Selection.objects;
            if (selected == null || selected.Length == 0) return;

            for (int i = 0; i < selected.Length; i++)
            {
                var obj = selected[i];
                if (!IsTrackedVrcAsset(obj, out string path)) continue;
                if (IsAssetOrSubAssetDirty(path))
                {
                    if (!_pendingSaveAtByPath.ContainsKey(path))
                        _pendingSaveAtByPath[path] = now + SaveDebounceSeconds;
                }
            }
        }

        private void ConsiderObject(UnityEngine.Object obj, double now)
        {
            if (!IsTrackedVrcAsset(obj, out string path)) return;
            _pendingSaveAtByPath[path] = now + SaveDebounceSeconds;
        }
    }
}
