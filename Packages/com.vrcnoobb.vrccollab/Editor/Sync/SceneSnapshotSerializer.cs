using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Builds and applies full scene + referenced material snapshots in 192 KB chunks,
    /// reconciling with existing local scene objects cleanly.
    /// </summary>
    public sealed class SceneSnapshotSerializer
    {
        private const int ChunkSizeChars = 192 * 1024;

        private readonly NetIdRegistry _registry;
        private readonly HierarchySyncHandler _hierarchySync;
        private readonly PropertySyncHandler _propertySync;
        private readonly MaterialSyncHandler _materialSync;
        private readonly Action<string> _log;

        private sealed class IncomingSnapshotAssembly
        {
            public string SnapshotId;
            public long BaseSeq;
            public int TotalChunks;
            public string[] Chunks;
            public int ReceivedCount;
        }

        private IncomingSnapshotAssembly _incoming;

        public bool IsReceivingSnapshot => _incoming != null;

        public SceneSnapshotSerializer(
            NetIdRegistry registry,
            HierarchySyncHandler hierarchySync,
            PropertySyncHandler propertySync,
            MaterialSyncHandler materialSync,
            Action<string> log)
        {
            _registry = registry;
            _hierarchySync = hierarchySync;
            _propertySync = propertySync;
            _materialSync = materialSync;
            _log = log;
        }

        public void ResetIncoming()
        {
            _incoming = null;
        }

        public SceneSnapshotPayload CaptureCurrentSceneSnapshot()
        {
            var scene = SceneManager.GetActiveScene();
            var snapshot = new SceneSnapshotPayload
            {
                sceneName = scene.IsValid() ? scene.name : ""
            };

            var referencedMats = new HashSet<Material>();

            if (scene.IsValid() && scene.isLoaded)
            {
                var roots = scene.GetRootGameObjects();
                for (int i = 0; i < roots.Length; i++)
                {
                    CollectSubtree(roots[i], snapshot.objects, referencedMats);
                }
            }

            if (CollabSettings.SyncMaterials)
            {
                foreach (var mat in referencedMats)
                {
                    var patch = _materialSync.CaptureFullPatch(mat);
                    if (patch != null)
                        snapshot.materials.Add(patch);
                }
            }

            return snapshot;
        }

        private const string GzipPrefix = "gz:";

        public List<SnapshotChunkPayload> BuildSnapshotChunks(long currentSeq)
        {
            var snapshot = CaptureCurrentSceneSnapshot();
            string fullJson = JsonUtility.ToJson(snapshot);
            string wirePayload = CompressToWireString(fullJson, out int rawBytes, out int wireChars);
            string snapId = "snap_" + Guid.NewGuid().ToString("N").Substring(0, 8);

            int totalChunks = Mathf.Max(1, (wirePayload.Length + ChunkSizeChars - 1) / ChunkSizeChars);
            var chunks = new List<SnapshotChunkPayload>(totalChunks);

            for (int idx = 0; idx < totalChunks; idx++)
            {
                int start = idx * ChunkSizeChars;
                int len = Mathf.Min(ChunkSizeChars, wirePayload.Length - start);
                chunks.Add(new SnapshotChunkPayload
                {
                    snapshotId = snapId,
                    baseSeq = currentSeq,
                    chunkIndex = idx,
                    totalChunks = totalChunks,
                    data = wirePayload.Substring(start, len)
                });
            }

            _log?.Invoke($"Built scene snapshot: {snapshot.objects.Count} objects, {snapshot.materials.Count} materials ({totalChunks} chunks, {wireChars / 1024} KB wire / {rawBytes / 1024} KB raw).");
            return chunks;
        }

        private static string CompressToWireString(string json, out int rawBytes, out int wireChars)
        {
            byte[] utf8 = Encoding.UTF8.GetBytes(json ?? "");
            rawBytes = utf8.Length;
            try
            {
                using (var ms = new MemoryStream(Mathf.Max(1024, utf8.Length / 10)))
                {
                    using (var gz = new GZipStream(ms, System.IO.Compression.CompressionLevel.Fastest, leaveOpen: true))
                    {
                        gz.Write(utf8, 0, utf8.Length);
                    }
                    string b64 = Convert.ToBase64String(ms.GetBuffer(), 0, (int)ms.Length);
                    if (b64.Length + GzipPrefix.Length < json.Length)
                    {
                        string compressed = GzipPrefix + b64;
                        wireChars = compressed.Length;
                        return compressed;
                    }
                }
            }
            catch { }

            wireChars = json != null ? json.Length : 0;
            return json ?? "";
        }

        private static string DecompressWireString(string wire)
        {
            if (string.IsNullOrEmpty(wire) || !wire.StartsWith(GzipPrefix, StringComparison.Ordinal))
                return wire;

            byte[] compressed = Convert.FromBase64String(wire.Substring(GzipPrefix.Length));
            using (var input = new MemoryStream(compressed))
            using (var gz = new GZipStream(input, CompressionMode.Decompress))
            using (var output = new MemoryStream(compressed.Length * 8))
            {
                gz.CopyTo(output);
                return Encoding.UTF8.GetString(output.GetBuffer(), 0, (int)output.Length);
            }
        }

        private void CollectSubtree(GameObject go, List<GoCreatePayload> list, HashSet<Material> mats)
        {
            if (NetIdRegistry.ShouldIgnore(go)) return;

            list.Add(_hierarchySync.BuildGoCreatePayload(go, includePrefabGuid: true));

            var renderers = go.GetComponents<Renderer>();
            for (int i = 0; i < renderers.Length; i++)
            {
                var shared = renderers[i].sharedMaterials;
                if (shared == null) continue;
                for (int m = 0; m < shared.Length; m++)
                {
                    if (shared[m] != null && EditorUtility.IsPersistent(shared[m]))
                        mats.Add(shared[m]);
                }
            }

            var t = go.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                CollectSubtree(t.GetChild(i).gameObject, list, mats);
            }
        }

        /// <summary>
        /// Feeds an incoming SnapshotChunkPayload. Returns true + parsed snapshot + baseSeq when complete.
        /// </summary>
        public bool ReceiveChunk(SnapshotChunkPayload chunk, out SceneSnapshotPayload completeSnapshot, out long baseSeq)
        {
            completeSnapshot = null;
            baseSeq = 0;

            if (chunk == null || chunk.totalChunks <= 0 || chunk.chunkIndex < 0 || chunk.chunkIndex >= chunk.totalChunks)
                return false;

            if (_incoming == null || _incoming.SnapshotId != chunk.snapshotId)
            {
                _incoming = new IncomingSnapshotAssembly
                {
                    SnapshotId = chunk.snapshotId,
                    BaseSeq = chunk.baseSeq,
                    TotalChunks = chunk.totalChunks,
                    Chunks = new string[chunk.totalChunks],
                    ReceivedCount = 0
                };
            }

            if (_incoming.Chunks[chunk.chunkIndex] == null)
            {
                _incoming.Chunks[chunk.chunkIndex] = chunk.data ?? "";
                _incoming.ReceivedCount++;
            }

            if (_incoming.ReceivedCount < _incoming.TotalChunks)
                return false;

            var sb = new StringBuilder();
            for (int i = 0; i < _incoming.TotalChunks; i++)
                sb.Append(_incoming.Chunks[i]);

            baseSeq = _incoming.BaseSeq;
            _incoming = null;

            try
            {
                string json = DecompressWireString(sb.ToString());
                completeSnapshot = JsonUtility.FromJson<SceneSnapshotPayload>(json);
                return completeSnapshot != null;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[Snapshot] Failed to parse snapshot JSON: {ex.Message}");
                return false;
            }
        }

        public void ApplySnapshot(SceneSnapshotPayload snapshot, bool removeExtraObjects = false)
        {
            if (snapshot == null) return;

            using (EchoGuard.BeginRemoteApply())
            {
                // First deterministically index local scene so identical objects share NetIds!
                _registry.IndexActiveScene(clearExisting: false);

                // Pass 1: Create / bind all GameObjects & Components (without applying cross-object refs yet)
                var snapshotNetIds = new HashSet<string>(StringComparer.Ordinal);
                if (snapshot.objects != null)
                {
                    for (int i = 0; i < snapshot.objects.Count; i++)
                    {
                        var obj = snapshot.objects[i];
                        if (obj != null && !string.IsNullOrEmpty(obj.netId))
                            snapshotNetIds.Add(obj.netId);
                        _hierarchySync.ApplyRemoteGoCreate(obj, applyComponentProps: false);
                    }

                    // Remove unmatched extra objects:
                    // - When removeExtraObjects=true (checkpoint restore): prune all unmatched scene objects.
                    // - When removeExtraObjects=false (host snapshot): still prune unmatched DESCENDANTS
                    //   inside snapshot-matched roots (e.g. Prefab child GameObjects deleted on Host),
                    //   while preserving any unrelated local root objects.
                    var scene = SceneManager.GetActiveScene();
                    if (scene.IsValid() && scene.isLoaded)
                    {
                        var toDestroy = new List<GameObject>();
                        var roots = scene.GetRootGameObjects();
                        for (int i = 0; i < roots.Length; i++)
                        {
                            var root = roots[i];
                            if (root == null || NetIdRegistry.ShouldIgnore(root)) continue;

                            if (removeExtraObjects)
                            {
                                CollectUnmatchedObjects(root, snapshotNetIds, toDestroy);
                            }
                            else if (_registry.TryGetNetId(root, out string rootNetId) && snapshotNetIds.Contains(rootNetId))
                            {
                                var rt = root.transform;
                                for (int c = 0; c < rt.childCount; c++)
                                    CollectUnmatchedObjects(rt.GetChild(c).gameObject, snapshotNetIds, toDestroy);
                            }
                        }

                        // Destroy bottom-up (children first)
                        for (int i = toDestroy.Count - 1; i >= 0; i--)
                        {
                            DestroyExtraObjectSafe(toDestroy[i]);
                        }
                    }

                    // Pass 2: Now that ALL GameObjects & Components are registered in NetIdRegistry,
                    // apply component properties so cross-references (PhysBone colliders, RootTransform, etc.) resolve!
                    for (int i = 0; i < snapshot.objects.Count; i++)
                    {
                        var objSnap = snapshot.objects[i];
                        if (objSnap.components == null) continue;
                        for (int c = 0; c < objSnap.components.Count; c++)
                        {
                            var cSnap = objSnap.components[c];
                            if (cSnap.properties == null || cSnap.properties.Count == 0) continue;
                            var comp = _registry.GetComponent(cSnap.compNetId);
                            if (comp != null)
                            {
                                _propertySync.ApplyPropertiesToObject(comp, cSnap.properties);
                            }
                        }
                    }

                    // Rebuild baseline lazily for current selection instead of caching every component in huge avatars
                    _propertySync.ClearCache();
                    _propertySync.PrimeSelectionCache();
                }

                // Pass 3: Apply live materials (lilToon / Poiyomi / Standard)
                if (CollabSettings.SyncMaterials && snapshot.materials != null)
                {
                    for (int i = 0; i < snapshot.materials.Count; i++)
                    {
                        _materialSync.ApplyRemotePatch(snapshot.materials[i]);
                    }
                }

                _hierarchySync.PrimeSceneCache();
                SceneView.RepaintAll();
                EditorApplication.RepaintHierarchyWindow();
            }

            _log?.Invoke($"Applied scene snapshot: {snapshot.objects?.Count ?? 0} objects, {snapshot.materials?.Count ?? 0} materials.");
        }

        private void CollectUnmatchedObjects(GameObject go, HashSet<string> keepNetIds, List<GameObject> toDestroy)
        {
            if (go == null || NetIdRegistry.ShouldIgnore(go)) return;
            var t = go.transform;
            for (int i = 0; i < t.childCount; i++)
                CollectUnmatchedObjects(t.GetChild(i).gameObject, keepNetIds, toDestroy);

            if (!_registry.TryGetNetId(go, out string netId) || !keepNetIds.Contains(netId))
                toDestroy.Add(go);
        }

        private void DestroyExtraObjectSafe(GameObject extra)
        {
            if (extra == null) return;
            try
            {
                // Unity forbids DestroyImmediate on a non-root child of a Prefab instance.
                // Unpack only the nearest nested prefab root that contains this removed child.
                if (PrefabUtility.IsPartOfPrefabInstance(extra) && !PrefabUtility.IsAnyPrefabInstanceRoot(extra))
                {
                    var nearestRoot = PrefabUtility.GetNearestPrefabInstanceRoot(extra);
                    if (nearestRoot != null)
                    {
                        PrefabUtility.UnpackPrefabInstance(nearestRoot, PrefabUnpackMode.OutermostRoot, InteractionMode.AutomatedAction);
                    }
                }
                _registry.UnregisterSubtree(extra);
                UnityEngine.Object.DestroyImmediate(extra);
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[Snapshot] Could not remove extra prefab child '{extra.name}': {ex.Message}");
            }
        }
    }
}
