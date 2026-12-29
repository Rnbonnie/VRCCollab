using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEditorInternal;
using UnityEngine;
using UnityEngine.Rendering;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Real-time Material synchronization tailored for VRChat shaders:
    /// lilToon (including dynamic shader switching Opaque/Cutout/Transparent/Outline),
    /// Poiyomi 9/10 + ThryEditor (keywords, floats, ints, colors, vectors, textures, renderQueue, tags),
    /// and Standard/custom shaders.
    /// </summary>
    public sealed class MaterialSyncHandler
    {
        private readonly Action<string, object> _sendMutation;
        private readonly Action<string> _log;

        private sealed class MaterialSnapshot
        {
            public string ShaderName = "";
            public int RenderQueue = -1;
            public bool EnableInstancing;
            public bool DoubleSidedGI;
            public HashSet<string> Keywords = new HashSet<string>();
            public Dictionary<string, string> OverrideTags = new Dictionary<string, string>();
            public Dictionary<string, float> Floats = new Dictionary<string, float>();
            public Dictionary<string, int> Ints = new Dictionary<string, int>();
            public Dictionary<string, Color> Colors = new Dictionary<string, Color>();
            public Dictionary<string, Vector4> Vectors = new Dictionary<string, Vector4>();
            public Dictionary<string, TexState> Textures = new Dictionary<string, TexState>();
        }

        private struct TexState : IEquatable<TexState>
        {
            public string Guid;
            public long LocalFileId;
            public Vector2 Scale;
            public Vector2 Offset;

            public bool Equals(TexState other)
            {
                return Guid == other.Guid
                    && LocalFileId == other.LocalFileId
                    && (Scale - other.Scale).sqrMagnitude < 1e-8f
                    && (Offset - other.Offset).sqrMagnitude < 1e-8f;
            }
        }

        private static readonly string[] TrackedOverrideTags =
        {
            "RenderType",
            "Queue",
            "IgnoreProjector",
            "VRCFallback",
            "DisableBatching",
            "PerformanceChecks",
            "PreviewType"
        };

        private readonly Dictionary<string, MaterialSnapshot> _cacheByGuid = new Dictionary<string, MaterialSnapshot>(64);
        private readonly HashSet<Material> _explicitDirty = new HashSet<Material>();
        private readonly Dictionary<Material, double> _pendingSaveTime = new Dictionary<Material, double>();

        private double _lastPollTime;
        private const double SaveDebounceSeconds = 1.5;

        public MaterialSyncHandler(Action<string, object> sendMutation, Action<string> log)
        {
            _sendMutation = sendMutation;
            _log = log;
        }

        public void ClearCache()
        {
            _cacheByGuid.Clear();
            _explicitDirty.Clear();
            _pendingSaveTime.Clear();
        }

        public void MarkMaterialDirty(Material mat)
        {
            if (mat == null || !EditorUtility.IsPersistent(mat)) return;
            _explicitDirty.Add(mat);
        }

        public void ForceSyncMaterial(Material mat)
        {
            if (mat == null || !EditorUtility.IsPersistent(mat)) return;
            var patch = CaptureFullPatch(mat);
            if (patch != null)
            {
                _cacheByGuid[patch.assetGuid] = CaptureSnapshot(mat);
                _sendMutation?.Invoke(MessageTypes.MaterialPatch, patch);
                _log?.Invoke($"Full material synced: {mat.name} ({patch.shaderName})");
            }
        }

        public void Tick(double editorTime)
        {
            FlushDebouncedSaves(editorTime);

            if (EchoGuard.IsApplyingRemote || !CollabSettings.SyncMaterials)
                return;

            double interval = 1.0 / Mathf.Max(2f, CollabSettings.MaterialPollRateHz);
            if (editorTime - _lastPollTime < interval)
                return;
            _lastPollTime = editorTime;

            var watched = CollectWatchedMaterials();
            foreach (var mat in _explicitDirty)
            {
                if (mat != null) watched.Add(mat);
            }
            _explicitDirty.Clear();

            foreach (var mat in watched)
            {
                if (mat == null || !EditorUtility.IsPersistent(mat)) continue;
                CheckAndBroadcastDiff(mat);
            }
        }

        private HashSet<Material> CollectWatchedMaterials()
        {
            var mats = new HashSet<Material>();

            // 1. Directly selected Material assets in Project/Inspector
            var selectedObjs = Selection.objects;
            if (selectedObjs != null)
            {
                for (int i = 0; i < selectedObjs.Length; i++)
                {
                    if (selectedObjs[i] is Material m && EditorUtility.IsPersistent(m))
                        mats.Add(m);
                }
            }

            // 2. Materials on selected GameObjects (typical VRC workflow: click Body/Hair mesh & edit lilToon/Poiyomi inline)
            var selectedGos = Selection.gameObjects;
            if (selectedGos != null)
            {
                for (int i = 0; i < selectedGos.Length; i++)
                {
                    var go = selectedGos[i];
                    if (go == null) continue;
                    var renderers = go.GetComponents<Renderer>();
                    for (int r = 0; r < renderers.Length; r++)
                    {
                        var shared = renderers[r].sharedMaterials;
                        if (shared == null) continue;
                        for (int m = 0; m < shared.Length; m++)
                        {
                            if (shared[m] != null && EditorUtility.IsPersistent(shared[m]))
                                mats.Add(shared[m]);
                        }
                    }
                }
            }

            return mats;
        }

        private void CheckAndBroadcastDiff(Material mat)
        {
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mat, out string guid, out long _) || string.IsNullOrEmpty(guid))
                return;

            var current = CaptureSnapshot(mat);

            if (!_cacheByGuid.TryGetValue(guid, out var prev))
            {
                // First observation: establish baseline without spamming network
                _cacheByGuid[guid] = current;
                return;
            }

            // If shader changed (very common in lilToon Opaque/Transparent/Outline toggle or Poiyomi lock/unlock),
            // emit a full sync so all shader properties & keywords arrive consistently.
            if (current.ShaderName != prev.ShaderName)
            {
                _cacheByGuid[guid] = current;
                var full = BuildPatchFromSnapshot(guid, AssetDatabase.GetAssetPath(mat), current, fullSync: true);
                _sendMutation?.Invoke(MessageTypes.MaterialPatch, full);
                return;
            }

            var delta = BuildDeltaPatch(guid, AssetDatabase.GetAssetPath(mat), prev, current);
            _cacheByGuid[guid] = current;

            if (delta != null)
            {
                _sendMutation?.Invoke(MessageTypes.MaterialPatch, delta);
            }
        }

        private static bool IsUnityBuiltinMaterialPath(string path, string guid)
        {
            if (string.Equals(guid, "0000000000000000f000000000000000", StringComparison.OrdinalIgnoreCase))
                return true;
            if (string.IsNullOrEmpty(path)) return false;
            return path.StartsWith("Resources/", StringComparison.OrdinalIgnoreCase)
                || path.StartsWith("Library/", StringComparison.OrdinalIgnoreCase);
        }

        public MaterialPatchPayload CaptureFullPatch(Material mat)
        {
            if (mat == null || !EditorUtility.IsPersistent(mat)) return null;
            if (!AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mat, out string guid, out long _) || string.IsNullOrEmpty(guid))
                return null;
            string assetPath = AssetDatabase.GetAssetPath(mat);
            if (IsUnityBuiltinMaterialPath(assetPath, guid))
                return null;

            var snap = CaptureSnapshot(mat);
            _cacheByGuid[guid] = snap;
            return BuildPatchFromSnapshot(guid, assetPath, snap, fullSync: true);
        }

        public void ApplyRemotePatch(MaterialPatchPayload patch)
        {
            if (patch == null) return;
            if (IsUnityBuiltinMaterialPath(patch.assetPath, patch.assetGuid)) return;

            Material mat = ResolveMaterial(patch.assetGuid, patch.assetPath);
            if (mat == null)
            {
                _log?.Invoke($"[Material] Missing local material: {patch.assetPath} (guid={patch.assetGuid})");
                return;
            }

            using (EchoGuard.BeginRemoteApply())
            {
                // 1. Shader switch (e.g., lilToon -> Hidden/lilToonTransparent, Poiyomi locked/unlocked)
                bool usedFallbackShader = false;
                if (!string.IsNullOrEmpty(patch.shaderName) && (mat.shader == null || mat.shader.name != patch.shaderName))
                {
                    var targetShader = FindShaderWithFallback(patch, out usedFallbackShader);
                    if (targetShader != null)
                    {
                        mat.shader = targetShader;
                        if (usedFallbackShader)
                        {
                            _log?.Invoke($"[Material] Resolved locked/missing shader '{patch.shaderName}' -> '{targetShader.name}' on {mat.name}");
                        }
                    }
                    else
                    {
                        _log?.Invoke($"[Material] Missing local shader '{patch.shaderName}' for {mat.name}. Check lilToon/Poiyomi versions!");
                    }
                }

                // 2. Render state (preserve -1 = From Shader vs explicit custom queue)
                if (patch.renderQueue >= -1)
                {
                    var soQueue = new SerializedObject(mat);
                    var queueProp = soQueue.FindProperty("m_CustomRenderQueue");
                    if (queueProp != null && queueProp.intValue != patch.renderQueue)
                    {
                        queueProp.intValue = patch.renderQueue;
                        soQueue.ApplyModifiedPropertiesWithoutUndo();
                    }
                }

                mat.enableInstancing = patch.enableInstancing;
                mat.doubleSidedGI = patch.doubleSidedGI;

                // 3. Keywords (preserve saved unlocked keywords when falling back from a locked Poiyomi shader)
                if (patch.fullSync && !usedFallbackShader)
                {
                    mat.shaderKeywords = patch.enabledKeywords != null ? patch.enabledKeywords.ToArray() : Array.Empty<string>();
                }
                else
                {
                    if (!usedFallbackShader && patch.disabledKeywords != null)
                    {
                        for (int i = 0; i < patch.disabledKeywords.Count; i++)
                            mat.DisableKeyword(patch.disabledKeywords[i]);
                    }
                    if (patch.enabledKeywords != null)
                    {
                        for (int i = 0; i < patch.enabledKeywords.Count; i++)
                            mat.EnableKeyword(patch.enabledKeywords[i]);
                    }
                }

                // 4. Override tags (supports Poiyomi ThryEditor *Animated / OriginalShader tags + lilToon + RenderType/VRCFallback)
                if (patch.overrideTags != null)
                {
                    for (int i = 0; i < patch.overrideTags.Count; i++)
                    {
                        var kv = patch.overrideTags[i];
                        if (!string.IsNullOrEmpty(kv.key))
                            mat.SetOverrideTag(kv.key, kv.value ?? "");
                    }
                }

                // 5. Floats
                if (patch.floats != null)
                {
                    for (int i = 0; i < patch.floats.Count; i++)
                    {
                        var f = patch.floats[i];
                        if (mat.HasProperty(f.name))
                            mat.SetFloat(f.name, f.value);
                    }
                }

                // 6. Ints
                if (patch.ints != null)
                {
                    for (int i = 0; i < patch.ints.Count; i++)
                    {
                        var iv = patch.ints[i];
                        if (mat.HasProperty(iv.name))
                            mat.SetInteger(iv.name, iv.value);
                    }
                }

                // 7. Colors
                if (patch.colors != null)
                {
                    for (int i = 0; i < patch.colors.Count; i++)
                    {
                        var c = patch.colors[i];
                        if (mat.HasProperty(c.name))
                            mat.SetColor(c.name, ProtoMath.ToColor(c.value));
                    }
                }

                // 8. Vectors
                if (patch.vectors != null)
                {
                    for (int i = 0; i < patch.vectors.Count; i++)
                    {
                        var v = patch.vectors[i];
                        if (mat.HasProperty(v.name))
                            mat.SetVector(v.name, ProtoMath.ToVector4(v.value));
                    }
                }

                // 9. Textures + Tiling/Offset
                if (patch.textures != null)
                {
                    for (int i = 0; i < patch.textures.Count; i++)
                    {
                        var t = patch.textures[i];
                        if (!mat.HasProperty(t.name)) continue;

                        Texture tex = null;
                        if (!string.IsNullOrEmpty(t.assetGuid))
                        {
                            tex = ObjectRefResolver.ResolveAsset(t.assetGuid, t.localFileId) as Texture;
                        }
                        mat.SetTexture(t.name, tex);
                        mat.SetTextureScale(t.name, ProtoMath.ToVector2(t.scale));
                        mat.SetTextureOffset(t.name, ProtoMath.ToVector2(t.offset));
                    }
                }

                EditorUtility.SetDirty(mat);

                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(mat, out string localGuid, out long _) && !string.IsNullOrEmpty(localGuid))
                {
                    _cacheByGuid[localGuid] = CaptureSnapshot(mat);
                }

                if (CollabSettings.AutoSaveMaterials)
                {
                    _pendingSaveTime[mat] = EditorApplication.timeSinceStartup + SaveDebounceSeconds;
                }

                SceneView.RepaintAll();
                InternalEditorUtility.RepaintAllViews();
            }
        }

        private void FlushDebouncedSaves(double editorTime)
        {
            if (_pendingSaveTime.Count == 0) return;

            List<Material> ready = null;
            foreach (var kv in _pendingSaveTime)
            {
                if (editorTime >= kv.Value)
                {
                    if (ready == null) ready = new List<Material>();
                    ready.Add(kv.Key);
                }
            }

            if (ready == null) return;
            for (int i = 0; i < ready.Count; i++)
            {
                var mat = ready[i];
                _pendingSaveTime.Remove(mat);
                if (mat != null && EditorUtility.IsPersistent(mat))
                {
                    using (EchoGuard.BeginRemoteApply())
                    {
                        AssetDatabase.SaveAssetIfDirty(mat);
                    }
                }
            }
        }

        private static Shader FindShaderWithFallback(MaterialPatchPayload patch, out bool usedFallback)
        {
            usedFallback = false;
            if (patch == null || string.IsNullOrEmpty(patch.shaderName))
                return null;

            var exact = Shader.Find(patch.shaderName);
            if (exact != null)
                return exact;

            // 1. Poiyomi / ThryEditor stores the unlocked base shader name in the OriginalShader override tag
            if (patch.overrideTags != null)
            {
                for (int i = 0; i < patch.overrideTags.Count; i++)
                {
                    var kv = patch.overrideTags[i];
                    if (string.Equals(kv.key, "OriginalShader", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(kv.value))
                    {
                        var orig = Shader.Find(kv.value);
                        if (orig != null)
                        {
                            usedFallback = true;
                            return orig;
                        }
                    }
                }
            }

            // 2. Poiyomi locked shaders follow "Hidden/Locked/<originalShaderName>/<uniqueHash>"
            const string lockedPrefix = "Hidden/Locked/";
            if (patch.shaderName.StartsWith(lockedPrefix, StringComparison.Ordinal))
            {
                string remainder = patch.shaderName.Substring(lockedPrefix.Length);
                int lastSlash = remainder.LastIndexOf('/');
                if (lastSlash > 0)
                {
                    string candidate = remainder.Substring(0, lastSlash);
                    var unlocked = Shader.Find(candidate);
                    if (unlocked != null)
                    {
                        usedFallback = true;
                        return unlocked;
                    }
                }
                var directUnlocked = Shader.Find(remainder);
                if (directUnlocked != null)
                {
                    usedFallback = true;
                    return directUnlocked;
                }
            }

            // 3. lilToon hidden variant fallback
            if (patch.shaderName.StartsWith("Hidden/lilToon", StringComparison.Ordinal))
            {
                var lil = Shader.Find("lilToon");
                if (lil != null)
                {
                    usedFallback = true;
                    return lil;
                }
            }

            return null;
        }

        private static Material ResolveMaterial(string assetGuid, string assetPath)
        {
            if (!string.IsNullOrEmpty(assetGuid))
            {
                string path = AssetDatabase.GUIDToAssetPath(assetGuid);
                if (!string.IsNullOrEmpty(path))
                {
                    var m = AssetDatabase.LoadAssetAtPath<Material>(path);
                    if (m != null) return m;
                }
            }
            if (!string.IsNullOrEmpty(assetPath))
            {
                return AssetDatabase.LoadAssetAtPath<Material>(assetPath);
            }
            return null;
        }

        private static MaterialSnapshot CaptureSnapshot(Material mat)
        {
            var so = new SerializedObject(mat);
            so.UpdateIfRequiredOrScript();

            int customQueue = -1;
            var queueProp = so.FindProperty("m_CustomRenderQueue");
            if (queueProp != null) customQueue = queueProp.intValue;

            var snap = new MaterialSnapshot
            {
                ShaderName = mat.shader != null ? mat.shader.name : "",
                RenderQueue = customQueue,
                EnableInstancing = mat.enableInstancing,
                DoubleSidedGI = mat.doubleSidedGI
            };

            var kws = mat.shaderKeywords;
            if (kws != null)
            {
                for (int i = 0; i < kws.Length; i++)
                {
                    if (!string.IsNullOrEmpty(kws[i]))
                        snap.Keywords.Add(kws[i]);
                }
            }

            // Capture ALL stringTagMap entries dynamically (covers Poiyomi ThryEditor Animated/OriginalShader tags + lilToon + standard override tags)
            var tagMapProp = so.FindProperty("stringTagMap");
            if (tagMapProp != null && tagMapProp.isArray)
            {
                for (int i = 0; i < tagMapProp.arraySize; i++)
                {
                    var elem = tagMapProp.GetArrayElementAtIndex(i);
                    var first = elem.FindPropertyRelative("first");
                    var second = elem.FindPropertyRelative("second");
                    if (first != null && second != null && !string.IsNullOrEmpty(first.stringValue))
                    {
                        snap.OverrideTags[first.stringValue] = second.stringValue ?? "";
                    }
                }
            }

            // Ensure standard tracked tags are also present for removal detection
            for (int i = 0; i < TrackedOverrideTags.Length; i++)
            {
                string tag = TrackedOverrideTags[i];
                if (!snap.OverrideTags.ContainsKey(tag))
                    snap.OverrideTags[tag] = mat.GetTag(tag, false, "");
            }

            var shader = mat.shader;
            if (shader == null) return snap;

            int propCount = shader.GetPropertyCount();
            for (int i = 0; i < propCount; i++)
            {
                string propName = shader.GetPropertyName(i);
                var propType = shader.GetPropertyType(i);

                switch (propType)
                {
                    case ShaderPropertyType.Float:
                    case ShaderPropertyType.Range:
                        snap.Floats[propName] = mat.GetFloat(propName);
                        break;

                    case ShaderPropertyType.Int:
                        snap.Ints[propName] = mat.GetInteger(propName);
                        break;

                    case ShaderPropertyType.Color:
                        snap.Colors[propName] = mat.GetColor(propName);
                        break;

                    case ShaderPropertyType.Vector:
                        snap.Vectors[propName] = mat.GetVector(propName);
                        break;

                    case ShaderPropertyType.Texture:
                        var tex = mat.GetTexture(propName);
                        string texGuid = "";
                        long texLocalId = 0;
                        if (tex != null && EditorUtility.IsPersistent(tex))
                        {
                            AssetDatabase.TryGetGUIDAndLocalFileIdentifier(tex, out texGuid, out texLocalId);
                        }
                        snap.Textures[propName] = new TexState
                        {
                            Guid = texGuid ?? "",
                            LocalFileId = texLocalId,
                            Scale = mat.GetTextureScale(propName),
                            Offset = mat.GetTextureOffset(propName)
                        };
                        break;
                }
            }

            return snap;
        }

        private static MaterialPatchPayload BuildPatchFromSnapshot(string guid, string path, MaterialSnapshot snap, bool fullSync)
        {
            var patch = new MaterialPatchPayload
            {
                assetGuid = guid,
                assetPath = path ?? "",
                shaderName = snap.ShaderName,
                renderQueue = snap.RenderQueue,
                enableInstancing = snap.EnableInstancing,
                doubleSidedGI = snap.DoubleSidedGI,
                fullSync = fullSync
            };

            foreach (var kw in snap.Keywords)
                patch.enabledKeywords.Add(kw);

            foreach (var kv in snap.OverrideTags)
            {
                if (!string.IsNullOrEmpty(kv.Value))
                    patch.overrideTags.Add(new StringKV { key = kv.Key, value = kv.Value });
            }

            foreach (var kv in snap.Floats)
                patch.floats.Add(new MaterialFloatProp { name = kv.Key, value = kv.Value });

            foreach (var kv in snap.Ints)
                patch.ints.Add(new MaterialIntProp { name = kv.Key, value = kv.Value });

            foreach (var kv in snap.Colors)
                patch.colors.Add(new MaterialColorProp { name = kv.Key, value = ProtoMath.ToArray(kv.Value) });

            foreach (var kv in snap.Vectors)
                patch.vectors.Add(new MaterialVectorProp { name = kv.Key, value = ProtoMath.ToArray(kv.Value) });

            foreach (var kv in snap.Textures)
            {
                patch.textures.Add(new MaterialTextureProp
                {
                    name = kv.Key,
                    assetGuid = kv.Value.Guid,
                    localFileId = kv.Value.LocalFileId,
                    scale = ProtoMath.ToArray(kv.Value.Scale),
                    offset = ProtoMath.ToArray(kv.Value.Offset)
                });
            }

            return patch;
        }

        private static MaterialPatchPayload BuildDeltaPatch(string guid, string path, MaterialSnapshot prev, MaterialSnapshot curr)
        {
            bool changed = false;
            var patch = new MaterialPatchPayload
            {
                assetGuid = guid,
                assetPath = path ?? "",
                shaderName = curr.ShaderName,
                renderQueue = curr.RenderQueue,
                enableInstancing = curr.EnableInstancing,
                doubleSidedGI = curr.DoubleSidedGI,
                fullSync = false
            };

            if (prev.RenderQueue != curr.RenderQueue ||
                prev.EnableInstancing != curr.EnableInstancing ||
                prev.DoubleSidedGI != curr.DoubleSidedGI)
            {
                changed = true;
            }

            foreach (var kw in curr.Keywords)
            {
                if (!prev.Keywords.Contains(kw))
                {
                    patch.enabledKeywords.Add(kw);
                    changed = true;
                }
            }
            foreach (var kw in prev.Keywords)
            {
                if (!curr.Keywords.Contains(kw))
                {
                    patch.disabledKeywords.Add(kw);
                    changed = true;
                }
            }

            foreach (var kv in curr.OverrideTags)
            {
                if (!prev.OverrideTags.TryGetValue(kv.Key, out var oldVal) || oldVal != kv.Value)
                {
                    patch.overrideTags.Add(new StringKV { key = kv.Key, value = kv.Value });
                    changed = true;
                }
            }
            foreach (var kv in prev.OverrideTags)
            {
                if (!curr.OverrideTags.ContainsKey(kv.Key) && !string.IsNullOrEmpty(kv.Value))
                {
                    patch.overrideTags.Add(new StringKV { key = kv.Key, value = "" });
                    changed = true;
                }
            }

            foreach (var kv in curr.Floats)
            {
                if (!prev.Floats.TryGetValue(kv.Key, out var oldVal) || Mathf.Abs(oldVal - kv.Value) > 1e-5f)
                {
                    patch.floats.Add(new MaterialFloatProp { name = kv.Key, value = kv.Value });
                    changed = true;
                }
            }

            foreach (var kv in curr.Ints)
            {
                if (!prev.Ints.TryGetValue(kv.Key, out var oldVal) || oldVal != kv.Value)
                {
                    patch.ints.Add(new MaterialIntProp { name = kv.Key, value = kv.Value });
                    changed = true;
                }
            }

            foreach (var kv in curr.Colors)
            {
                if (!prev.Colors.TryGetValue(kv.Key, out var oldVal) ||
                    Mathf.Abs(oldVal.r - kv.Value.r) > 1e-4f ||
                    Mathf.Abs(oldVal.g - kv.Value.g) > 1e-4f ||
                    Mathf.Abs(oldVal.b - kv.Value.b) > 1e-4f ||
                    Mathf.Abs(oldVal.a - kv.Value.a) > 1e-4f)
                {
                    patch.colors.Add(new MaterialColorProp { name = kv.Key, value = ProtoMath.ToArray(kv.Value) });
                    changed = true;
                }
            }

            foreach (var kv in curr.Vectors)
            {
                if (!prev.Vectors.TryGetValue(kv.Key, out var oldVal) || (oldVal - kv.Value).sqrMagnitude > 1e-8f)
                {
                    patch.vectors.Add(new MaterialVectorProp { name = kv.Key, value = ProtoMath.ToArray(kv.Value) });
                    changed = true;
                }
            }

            foreach (var kv in curr.Textures)
            {
                if (!prev.Textures.TryGetValue(kv.Key, out var oldVal) || !oldVal.Equals(kv.Value))
                {
                    patch.textures.Add(new MaterialTextureProp
                    {
                        name = kv.Key,
                        assetGuid = kv.Value.Guid,
                        localFileId = kv.Value.LocalFileId,
                        scale = ProtoMath.ToArray(kv.Value.Scale),
                        offset = ProtoMath.ToArray(kv.Value.Offset)
                    });
                    changed = true;
                }
            }

            return changed ? patch : null;
        }
    }
}
