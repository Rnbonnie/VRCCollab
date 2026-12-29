using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Network;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    public enum AssetSyncScopeMode
    {
        ActiveScene,
        SelectedAvatarRoot
    }

    public sealed class AssetTransferProgress
    {
        public bool IsActive;
        public string Direction = ""; // Uploading | Downloading | Importing
        public string Label = "";
        public int FilesDone;
        public int FilesTotal;
        public long BytesDone;
        public long BytesTotal;

        public float Fraction => FilesTotal > 0 ? Mathf.Clamp01((float)FilesDone / FilesTotal) : 0f;
    }

    public sealed class AssetConflictEntry
    {
        public string Id = "";
        public string AssetPath = "";
        public string LocalBackupPath = "";
        public string DetectedAt = "";
        public AssetEntryDto RemoteEntry;
        public string WsUrl = "";
        public string RoomId = "";
        public string PeerId = "";
        public string ResumeToken = "";
    }

    /// <summary>
    /// Stage 2/4 Content-Addressed Asset Sync engine:
    /// - Discovers dependencies for the Active Scene or a specific Avatar Root GameObject
    /// - Filters strictly through AssetSecurityPolicy (no .cs/.dll/.exe)
    /// - Preserves exact Unity GUIDs by syncing .meta files alongside every asset
    /// - Streams missing blobs via relay HTTP store with 4-way concurrency and SHA-256 verification
    /// - Watches live local asset imports (new/modified textures, mats, FBX, anims) without echo loops
    /// - Guards locally dirty assets against silent overwrite with non-destructive conflict resolution
    /// </summary>
    public sealed class AssetSyncHandler : IDisposable
    {
        private const int ManifestEntriesPerChunk = 120;
        private const int MaxConcurrentTransfers = 6;

        private struct CachedHash
        {
            public long Length;
            public long LastWriteTicks;
            public string Sha256;
        }

        private sealed class IncomingManifestAssembly
        {
            public string ManifestId;
            public string ScopeLabel;
            public int TotalChunks;
            public int ReceivedChunks;
            public readonly List<AssetEntryDto> Entries = new List<AssetEntryDto>();
        }

        private readonly CollabBlobClient _blobClient;
        private readonly Action<string, object, string> _sendRouted;   // (type, payload, targetId)
        private readonly Action<string, object> _sendMutation;         // (type, payload)
        private readonly Action<string> _log;
        private readonly Action _onAssetsImported;
        private readonly Action _onProgressChanged;

        private readonly Dictionary<string, CachedHash> _shaCache = new Dictionary<string, CachedHash>(512);
        private readonly Dictionary<string, string> _hashToLocalFile = new Dictionary<string, string>(512);
        private readonly Dictionary<string, AssetEntryDto> _pendingDownloadByHash = new Dictionary<string, AssetEntryDto>(256);
        private readonly Dictionary<string, AssetEntryDto> _pendingMetaByHash = new Dictionary<string, AssetEntryDto>(256);
        private readonly Dictionary<string, AssetEntryDto> _activeManifestEntries = new Dictionary<string, AssetEntryDto>(256);
        private readonly HashSet<string> _recentlyWrittenHashes = new HashSet<string>();
        private readonly List<AssetConflictEntry> _conflicts = new List<AssetConflictEntry>(8);
        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

        private readonly string _stagingBaseDir;
        private IncomingManifestAssembly _incomingManifest;
        private string _activeGuestManifestId = "";
        private CancellationTokenSource _cts = new CancellationTokenSource();
        private int _activeSingleDownloads;
        private bool _disposed;

        public AssetSyncScopeMode ScopeMode { get; set; } = AssetSyncScopeMode.ActiveScene;
        public GameObject ScopedAvatarRoot { get; set; }
        public AssetTransferProgress Progress { get; } = new AssetTransferProgress();
        public bool IsBusy => Progress.IsActive || Volatile.Read(ref _activeSingleDownloads) > 0;
        public IReadOnlyList<AssetConflictEntry> Conflicts => _conflicts;
        public int LastScannedAssetCount { get; private set; }
        public int LastBlockedAssetCount { get; private set; }

        public AssetSyncHandler(
            Action<string, object, string> sendRouted,
            Action<string, object> sendMutation,
            Action<string> log,
            Action onAssetsImported,
            Action onProgressChanged)
        {
            _blobClient = new CollabBlobClient();
            _sendRouted = sendRouted;
            _sendMutation = sendMutation;
            _log = log;
            _onAssetsImported = onAssetsImported;
            _onProgressChanged = onProgressChanged;
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            _stagingBaseDir = Path.Combine(projectRoot, "Library", "VRCCollabStaging");
        }

        public void Reset()
        {
            CancelInFlight();
            _incomingManifest = null;
            _activeGuestManifestId = "";
            _pendingDownloadByHash.Clear();
            _pendingMetaByHash.Clear();
            _activeManifestEntries.Clear();
            _hashToLocalFile.Clear();
            _recentlyWrittenHashes.Clear();
            _conflicts.Clear();
            Progress.IsActive = false;
            Progress.Label = "";
            Progress.FilesDone = 0;
            Progress.FilesTotal = 0;
            Progress.BytesDone = 0;
            Progress.BytesTotal = 0;
            _onProgressChanged?.Invoke();
        }

        public void PumpMainThread()
        {
            while (_mainThreadQueue.TryDequeue(out var action))
            {
                try { action?.Invoke(); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
        }

        // ---- Host: Collect & Broadcast Asset Manifest ----

        public void SendScopedAssetManifest(string targetPeerId = "")
        {
            var entries = CollectScopedAssets(out string scopeLabel, out int blockedCount);
            LastScannedAssetCount = entries.Count;
            LastBlockedAssetCount = blockedCount;

            if (entries.Count == 0)
            {
                _log?.Invoke($"[Assets] No syncable assets found in scope '{scopeLabel}' (blocked: {blockedCount}).");
                return;
            }

            string manifestId = "mf_" + Guid.NewGuid().ToString("N").Substring(0, 8);
            int totalChunks = Mathf.Max(1, (entries.Count + ManifestEntriesPerChunk - 1) / ManifestEntriesPerChunk);

            for (int i = 0; i < totalChunks; i++)
            {
                int start = i * ManifestEntriesPerChunk;
                int count = Mathf.Min(ManifestEntriesPerChunk, entries.Count - start);
                var payload = new AssetManifestPayload
                {
                    manifestId = manifestId,
                    scopeLabel = scopeLabel,
                    chunkIndex = i,
                    totalChunks = totalChunks,
                    entries = entries.GetRange(start, count)
                };
                _sendRouted?.Invoke(MessageTypes.AssetManifest, payload, targetPeerId);
            }

            _log?.Invoke($"[Assets] Sent manifest '{scopeLabel}': {entries.Count} safe assets ({totalChunks} chunk(s), {blockedCount} blocked/ignored).");
        }

        public List<AssetEntryDto> CollectScopedAssets(out string scopeLabel, out int blockedCount)
        {
            blockedCount = 0;
            var seedPaths = new HashSet<string>(StringComparer.Ordinal);

            if (ScopeMode == AssetSyncScopeMode.SelectedAvatarRoot && ScopedAvatarRoot != null)
            {
                scopeLabel = $"Avatar: {ScopedAvatarRoot.name}";
                CollectGameObjectAssetSeeds(ScopedAvatarRoot, seedPaths);
            }
            else
            {
                var scene = SceneManager.GetActiveScene();
                scopeLabel = scene.IsValid() ? $"Scene: {scene.name}" : "Active Scene";

                if (scene.IsValid() && !string.IsNullOrEmpty(scene.path))
                    seedPaths.Add(scene.path);

                if (scene.IsValid() && scene.isLoaded)
                {
                    var roots = scene.GetRootGameObjects();
                    for (int i = 0; i < roots.Length; i++)
                    {
                        if (!NetIdRegistry.ShouldIgnore(roots[i]))
                            CollectGameObjectAssetSeeds(roots[i], seedPaths);
                    }
                }
            }

            // Expand recursive dependencies (meshes -> materials -> textures, controllers -> anims, prefabs -> sub-assets)
            var allPaths = new HashSet<string>(StringComparer.Ordinal);
            if (seedPaths.Count > 0)
            {
                var seedArr = new string[seedPaths.Count];
                seedPaths.CopyTo(seedArr);
                string[] deps = AssetDatabase.GetDependencies(seedArr, true);
                for (int i = 0; i < deps.Length; i++)
                {
                    allPaths.Add(AssetSecurityPolicy.NormalizeAssetPath(deps[i]));
                }
                for (int i = 0; i < seedArr.Length; i++)
                {
                    allPaths.Add(AssetSecurityPolicy.NormalizeAssetPath(seedArr[i]));
                }
            }

            var result = new List<AssetEntryDto>(allPaths.Count);
            foreach (var assetPath in allPaths)
            {
                if (!AssetSecurityPolicy.IsAllowedAssetPath(assetPath, out _))
                {
                    if (assetPath.StartsWith("Assets/", StringComparison.Ordinal) && !assetPath.EndsWith(".unity", StringComparison.OrdinalIgnoreCase))
                        blockedCount++;
                    continue;
                }

                var entry = BuildAssetEntry(assetPath);
                if (entry != null)
                {
                    result.Add(entry);
                }
            }

            result.Sort((a, b) => string.Compare(a.path, b.path, StringComparison.Ordinal));
            return result;
        }

        private static void CollectGameObjectAssetSeeds(GameObject root, HashSet<string> seedPaths)
        {
            if (root == null || NetIdRegistry.ShouldIgnore(root)) return;

            if (PrefabUtility.IsAnyPrefabInstanceRoot(root))
            {
                string prefabPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(root);
                if (!string.IsNullOrEmpty(prefabPath)) seedPaths.Add(prefabPath);
            }

            var comps = root.GetComponents<Component>();
            for (int c = 0; c < comps.Length; c++)
            {
                var comp = comps[c];
                if (comp == null || comp is Transform) continue;

                // Fast paths for Renderers & SkinnedMeshRenderers
                if (comp is Renderer rend)
                {
                    var mats = rend.sharedMaterials;
                    if (mats != null)
                    {
                        for (int m = 0; m < mats.Length; m++)
                            AddObjectAssetPath(mats[m], seedPaths);
                    }
                    if (comp is SkinnedMeshRenderer smr)
                        AddObjectAssetPath(smr.sharedMesh, seedPaths);
                }
                else if (comp is MeshFilter mf)
                {
                    AddObjectAssetPath(mf.sharedMesh, seedPaths);
                }
                else if (comp is Animator anim)
                {
                    AddObjectAssetPath(anim.runtimeAnimatorController, seedPaths);
                    AddObjectAssetPath(anim.avatar, seedPaths);
                }

                // Generic SerializedObject scan for VRChat AvatarDescriptor, ExpressionsMenu, ExpressionParameters,
                // Modular Avatar, VRCFury, VRCQuestTools, AudioSource, etc.
                var so = new SerializedObject(comp);
                var iter = so.GetIterator();
                bool enterChildren = true;
                int limit = 4096;
                while (iter.Next(enterChildren) && limit-- > 0)
                {
                    enterChildren = true;
                    if (iter.propertyType == SerializedPropertyType.String)
                    {
                        enterChildren = false;
                        continue;
                    }
                    if (iter.isArray && iter.arraySize > 1024)
                    {
                        enterChildren = false;
                        continue;
                    }
                    if (iter.propertyType == SerializedPropertyType.ObjectReference && iter.objectReferenceValue != null)
                    {
                        AddObjectAssetPath(iter.objectReferenceValue, seedPaths);
                        enterChildren = false;
                    }
                }
            }

            var t = root.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                CollectGameObjectAssetSeeds(t.GetChild(i).gameObject, seedPaths);
            }
        }

        private static void AddObjectAssetPath(UnityEngine.Object obj, HashSet<string> paths)
        {
            if (obj == null || !EditorUtility.IsPersistent(obj)) return;
            string p = AssetDatabase.GetAssetPath(obj);
            if (!string.IsNullOrEmpty(p) && p.StartsWith("Assets/", StringComparison.Ordinal))
                paths.Add(p);
        }

        public AssetEntryDto BuildAssetEntry(string assetPath)
        {
            string normPath = AssetSecurityPolicy.NormalizeAssetPath(assetPath);
            if (!AssetSecurityPolicy.TryResolveAbsolutePath(normPath, out string fullPath))
                return null;
            if (!File.Exists(fullPath))
                return null;

            string metaFullPath = fullPath + ".meta";
            if (!File.Exists(metaFullPath))
                return null;

            string assetSha = GetOrComputeSha256(fullPath, out long assetSize);
            string metaSha = GetOrComputeSha256(metaFullPath, out long metaSize);
            if (string.IsNullOrEmpty(assetSha) || string.IsNullOrEmpty(metaSha))
                return null;

            string guid = AssetDatabase.AssetPathToGUID(normPath) ?? "";

            _hashToLocalFile[assetSha] = fullPath;
            _hashToLocalFile[metaSha] = metaFullPath;

            return new AssetEntryDto
            {
                path = normPath,
                guid = guid,
                sha256 = assetSha,
                size = assetSize,
                metaSha256 = metaSha,
                metaSize = metaSize
            };
        }

        // ---- Guest: Receive Manifest & Request Missing Blobs ----

        public void OnRemoteAssetManifest(AssetManifestPayload chunk, string senderPeerId, string localPeerId)
        {
            if (chunk == null || chunk.totalChunks <= 0) return;

            if (_incomingManifest == null || _incomingManifest.ManifestId != chunk.manifestId)
            {
                _incomingManifest = new IncomingManifestAssembly
                {
                    ManifestId = chunk.manifestId,
                    ScopeLabel = chunk.scopeLabel ?? "Scene",
                    TotalChunks = chunk.totalChunks,
                    ReceivedChunks = 0
                };
            }

            if (chunk.entries != null)
                _incomingManifest.Entries.AddRange(chunk.entries);
            _incomingManifest.ReceivedChunks++;

            if (_incomingManifest.ReceivedChunks < _incomingManifest.TotalChunks)
                return;

            var assembled = _incomingManifest;
            _incomingManifest = null;
            ProcessReceivedManifest(assembled, senderPeerId, localPeerId);
        }

        private void ProcessReceivedManifest(IncomingManifestAssembly manifest, string senderPeerId, string localPeerId)
        {
            _activeGuestManifestId = manifest.ManifestId;
            _activeManifestEntries.Clear();
            _pendingDownloadByHash.Clear();
            _pendingMetaByHash.Clear();

            var neededHashes = new HashSet<string>(StringComparer.Ordinal);
            long neededBytes = 0;
            int missingAssets = 0;

            for (int i = 0; i < manifest.Entries.Count; i++)
            {
                var entry = manifest.Entries[i];
                if (entry == null) continue;
                if (!AssetSecurityPolicy.IsAllowedAssetPath(entry.path, out string reason))
                {
                    _log?.Invoke($"[Assets] Skipped blocked path '{entry.path}': {reason}");
                    continue;
                }
                if (!AssetSecurityPolicy.IsValidSha256(entry.sha256) || !AssetSecurityPolicy.IsValidSha256(entry.metaSha256))
                    continue;
                if (!AssetSecurityPolicy.TryResolveAbsolutePath(entry.path, out string fullPath))
                    continue;

                string metaPath = fullPath + ".meta";
                bool assetMatches = File.Exists(fullPath) && GetOrComputeSha256(fullPath, out _) == entry.sha256;
                bool metaMatches = File.Exists(metaPath) && GetOrComputeSha256(metaPath, out _) == entry.metaSha256;

                if (assetMatches && metaMatches)
                    continue;

                missingAssets++;
                _activeManifestEntries[entry.path] = entry;

                if (!assetMatches)
                {
                    _pendingDownloadByHash[entry.sha256] = entry;
                    if (neededHashes.Add(entry.sha256))
                        neededBytes += entry.size;
                }
                if (!metaMatches)
                {
                    _pendingMetaByHash[entry.metaSha256] = entry;
                    if (neededHashes.Add(entry.metaSha256))
                        neededBytes += entry.metaSize;
                }
            }

            if (neededHashes.Count == 0)
            {
                _log?.Invoke($"[Assets] Up to date with '{manifest.ScopeLabel}' ({manifest.Entries.Count} assets verified).");
                return;
            }

            _log?.Invoke($"[Assets] Missing {missingAssets} asset(s) ({FormatBytes(neededBytes)}) from '{manifest.ScopeLabel}'. Requesting from Host...");
            UpdateProgress(true, "Downloading", $"Waiting for Host ({missingAssets} assets)...", 0, neededHashes.Count, 0, neededBytes);

            var needPayload = new AssetNeedPayload
            {
                manifestId = manifest.ManifestId,
                requesterPeerId = localPeerId,
                hashes = new List<string>(neededHashes)
            };
            _sendRouted?.Invoke(MessageTypes.AssetNeed, needPayload, senderPeerId);
        }

        // ---- Host: Upload Requested Blobs ----

        public void OnRemoteAssetNeed(AssetNeedPayload need, string senderPeerId, string wsUrl, string roomId, string peerId, string resumeToken)
        {
            if (need == null || need.hashes == null || need.hashes.Count == 0) return;

            string requester = !string.IsNullOrEmpty(need.requesterPeerId) ? need.requesterPeerId : senderPeerId;
            string httpBase = CollabBlobClient.DeriveHttpBaseUrl(wsUrl);

            // Resolve local files on main thread
            var toUpload = new List<(string sha, string path, long size)>();
            long totalBytes = 0;
            for (int i = 0; i < need.hashes.Count; i++)
            {
                string h = need.hashes[i];
                if (_hashToLocalFile.TryGetValue(h, out string localPath) && File.Exists(localPath))
                {
                    long sz = new FileInfo(localPath).Length;
                    toUpload.Add((h, localPath, sz));
                    totalBytes += sz;
                }
            }

            if (toUpload.Count == 0)
            {
                _sendRouted?.Invoke(MessageTypes.AssetAvailable, new AssetAvailablePayload
                {
                    manifestId = need.manifestId,
                    failedHashes = need.hashes,
                    done = true
                }, requester);
                return;
            }

            _log?.Invoke($"[Assets] Uploading {toUpload.Count} blob(s) ({FormatBytes(totalBytes)}) for peer {requester}...");
            UpdateProgress(true, "Uploading", $"Uploading {toUpload.Count} blobs...", 0, toUpload.Count, 0, totalBytes);

            var ct = _cts.Token;
            Task.Run(() => UploadBlobsBatchAsync(httpBase, roomId, peerId, resumeToken, need.manifestId, requester, toUpload, totalBytes, ct));
        }

        private async Task UploadBlobsBatchAsync(
            string httpBase,
            string roomId,
            string peerId,
            string resumeToken,
            string manifestId,
            string requester,
            List<(string sha, string path, long size)> items,
            long totalBytes,
            CancellationToken ct)
        {
            var uploaded = new ConcurrentBag<string>();
            var failed = new ConcurrentBag<string>();
            int doneCount = 0;
            long doneBytes = 0;
            long lastUiTicks = 0;

            using (var sem = new SemaphoreSlim(MaxConcurrentTransfers))
            {
                var tasks = new List<Task>(items.Count);
                for (int i = 0; i < items.Count; i++)
                {
                    var item = items[i];
                    tasks.Add(Task.Run(async () =>
                    {
                        await sem.WaitAsync(ct).ConfigureAwait(false);
                        try
                        {
                            var res = await _blobClient.UploadFileAsync(httpBase, roomId, peerId, resumeToken, item.sha, item.path, ct).ConfigureAwait(false);
                            if (res.ok)
                            {
                                uploaded.Add(item.sha);
                            }
                            else
                            {
                                failed.Add(item.sha);
                                _mainThreadQueue.Enqueue(() => _log?.Invoke($"[Assets] Upload failed for {Path.GetFileName(item.path)}: {res.error}"));
                            }

                            int d = Interlocked.Increment(ref doneCount);
                            long b = Interlocked.Add(ref doneBytes, item.size);
                            long nowTicks = DateTime.UtcNow.Ticks;
                            long prevTicks = Interlocked.Read(ref lastUiTicks);
                            if (d == items.Count || (nowTicks - prevTicks) >= TimeSpan.TicksPerMillisecond * 100)
                            {
                                Interlocked.Exchange(ref lastUiTicks, nowTicks);
                                _mainThreadQueue.Enqueue(() =>
                                    UpdateProgress(true, "Uploading", $"Uploaded {d}/{items.Count} ({FormatBytes(b)} / {FormatBytes(totalBytes)})", d, items.Count, b, totalBytes));
                            }
                        }
                        finally
                        {
                            sem.Release();
                        }
                    }, ct));
                }

                try { await Task.WhenAll(tasks).ConfigureAwait(false); }
                catch (OperationCanceledException) { return; }
            }

            _mainThreadQueue.Enqueue(() =>
            {
                UpdateProgress(false, "", "", 0, 0, 0, 0);
                var avail = new AssetAvailablePayload
                {
                    manifestId = manifestId,
                    uploadedHashes = new List<string>(uploaded),
                    failedHashes = new List<string>(failed),
                    done = true
                };
                _sendRouted?.Invoke(MessageTypes.AssetAvailable, avail, requester);
                _log?.Invoke($"[Assets] Upload finished: {avail.uploadedHashes.Count} ok, {avail.failedHashes.Count} failed.");
            });
        }

        // ---- Guest: Download Available Blobs, Write .meta First, Refresh & Re-apply Snapshot ----

        public void OnRemoteAssetAvailable(AssetAvailablePayload avail, string wsUrl, string roomId, string peerId, string resumeToken)
        {
            if (avail == null || avail.manifestId != _activeGuestManifestId) return;

            string httpBase = CollabBlobClient.DeriveHttpBaseUrl(wsUrl);
            var availableSet = new HashSet<string>(avail.uploadedHashes ?? new List<string>(), StringComparer.Ordinal);

            // Build download plan: .meta files first, then asset files
            var downloads = new List<(string sha, string destPath, long size, bool isMeta)>();
            long totalBytes = 0;

            foreach (var entry in _activeManifestEntries.Values)
            {
                if (!AssetSecurityPolicy.TryResolveAbsolutePath(entry.path, out string fullPath)) continue;

                if (_pendingMetaByHash.ContainsKey(entry.metaSha256) && availableSet.Contains(entry.metaSha256))
                {
                    downloads.Add((entry.metaSha256, fullPath + ".meta", entry.metaSize, true));
                    totalBytes += entry.metaSize;
                }
                if (_pendingDownloadByHash.ContainsKey(entry.sha256) && availableSet.Contains(entry.sha256))
                {
                    downloads.Add((entry.sha256, fullPath, entry.size, false));
                    totalBytes += entry.size;
                }
            }

            if (downloads.Count == 0)
            {
                UpdateProgress(false, "", "", 0, 0, 0, 0);
                if (avail.failedHashes != null && avail.failedHashes.Count > 0)
                    _log?.Invoke($"[Assets] Host failed to supply {avail.failedHashes.Count} blob(s).");
                return;
            }

            _log?.Invoke($"[Assets] Downloading {downloads.Count} blob(s) ({FormatBytes(totalBytes)})...");
            UpdateProgress(true, "Downloading", $"Downloading 0/{downloads.Count}...", 0, downloads.Count, 0, totalBytes);

            var ct = _cts.Token;
            Task.Run(() => DownloadBlobsBatchAsync(httpBase, roomId, peerId, resumeToken, downloads, totalBytes, ct));
        }

        private async Task DownloadBlobsBatchAsync(
            string httpBase,
            string roomId,
            string peerId,
            string resumeToken,
            List<(string sha, string destPath, long size, bool isMeta)> items,
            long totalBytes,
            CancellationToken ct)
        {
            int doneCount = 0;
            long doneBytes = 0;
            long lastUiTicks = 0;

            string batchStagingDir = Path.Combine(_stagingBaseDir, "batch_" + Guid.NewGuid().ToString("N").Substring(0, 12));
            try { Directory.CreateDirectory(batchStagingDir); } catch { }

            var stagedPaths = new string[items.Count];
            var succeeded = new bool[items.Count];

            try
            {
                using (var sem = new SemaphoreSlim(MaxConcurrentTransfers))
                {
                    var tasks = new List<Task>(items.Count);
                    for (int i = 0; i < items.Count; i++)
                    {
                        int idx = i;
                        var item = items[idx];
                        string stagedPath = Path.Combine(batchStagingDir, (item.isMeta ? "m_" : "a_") + idx + ".blob");
                        stagedPaths[idx] = stagedPath;

                        tasks.Add(Task.Run(async () =>
                        {
                            await sem.WaitAsync(ct).ConfigureAwait(false);
                            try
                            {
                                var res = await _blobClient.DownloadFileAsync(httpBase, roomId, peerId, resumeToken, item.sha, stagedPath, ct).ConfigureAwait(false);
                                if (res.ok)
                                {
                                    succeeded[idx] = true;
                                }
                                else
                                {
                                    _mainThreadQueue.Enqueue(() => _log?.Invoke($"[Assets] Download failed for {Path.GetFileName(item.destPath)}: {res.error}"));
                                }

                                int d = Interlocked.Increment(ref doneCount);
                                long b = Interlocked.Add(ref doneBytes, item.size);
                                long nowTicks = DateTime.UtcNow.Ticks;
                                long prevTicks = Interlocked.Read(ref lastUiTicks);
                                if (d == items.Count || (nowTicks - prevTicks) >= TimeSpan.TicksPerMillisecond * 100)
                                {
                                    Interlocked.Exchange(ref lastUiTicks, nowTicks);
                                    _mainThreadQueue.Enqueue(() =>
                                        UpdateProgress(true, "Downloading", $"Downloaded {d}/{items.Count} ({FormatBytes(b)} / {FormatBytes(totalBytes)})", d, items.Count, b, totalBytes));
                                }
                            }
                            finally
                            {
                                sem.Release();
                            }
                        }, ct));
                    }
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                TryDeleteDirectoryQuiet(batchStagingDir);
                return;
            }

            _mainThreadQueue.Enqueue(() =>
            {
                UpdateProgress(true, "Importing", "Committing staged files & refreshing AssetDatabase...", items.Count, items.Count, totalBytes, totalBytes);
                _shaCache.Clear();

                int committedCount = 0;
                using (EchoGuard.BeginRemoteApply())
                {
                    AssetDatabase.StartAssetEditing();
                    try
                    {
                        // Phase 1: commit .meta files first so Unity ALWAYS adopts exact Host GUIDs on import!
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (!succeeded[i] || !items[i].isMeta) continue;
                            if (CommitStagedFile(stagedPaths[i], items[i].destPath, out string err))
                            {
                                _recentlyWrittenHashes.Add(items[i].sha);
                                committedCount++;
                            }
                            else
                            {
                                _log?.Invoke($"[Assets] Failed to commit {Path.GetFileName(items[i].destPath)}: {err}");
                            }
                        }

                        // Phase 2: commit asset files while AssetDatabase auto-import is paused
                        for (int i = 0; i < items.Count; i++)
                        {
                            if (!succeeded[i] || items[i].isMeta) continue;
                            if (CommitStagedFile(stagedPaths[i], items[i].destPath, out string err))
                            {
                                _recentlyWrittenHashes.Add(items[i].sha);
                                committedCount++;
                            }
                            else
                            {
                                _log?.Invoke($"[Assets] Failed to commit {Path.GetFileName(items[i].destPath)}: {err}");
                            }
                        }
                    }
                    finally
                    {
                        AssetDatabase.StopAssetEditing();
                    }

                    TryDeleteDirectoryQuiet(batchStagingDir);
                    AssetDatabase.Refresh(ImportAssetOptions.ForceSynchronousImport);
                }

                UpdateProgress(false, "", "", 0, 0, 0, 0);
                _activeManifestEntries.Clear();
                _pendingDownloadByHash.Clear();
                _pendingMetaByHash.Clear();

                _log?.Invoke($"[Assets] Imported {committedCount} file(s) with exact GUIDs. Re-syncing scene snapshot...");
                _onAssetsImported?.Invoke();
            });
        }

        // ---- Live Single-Asset Watch & Sync ----

        public void OnLocalAssetsPostprocessed(string[] importedAssets, string[] deletedAssets, string wsUrl, string roomId, string peerId, string resumeToken)
        {
            if (EchoGuard.IsApplyingRemote || !CollabSettings.LiveAssetFileSync)
                return;

            string httpBase = CollabBlobClient.DeriveHttpBaseUrl(wsUrl);

            if (importedAssets != null)
            {
                for (int i = 0; i < importedAssets.Length; i++)
                {
                    string path = AssetSecurityPolicy.NormalizeAssetPath(importedAssets[i]);
                    if (!AssetSecurityPolicy.IsAllowedAssetPath(path, out _)) continue;
                    // Material .mat edits are already handled smoothly in-memory by MaterialSyncHandler;
                    // only upload .mat via blob if it's brand-new or explicitly changed on disk after save.
                    var entry = BuildAssetEntry(path);
                    if (entry == null) continue;

                    if (_recentlyWrittenHashes.Remove(entry.sha256))
                    {
                        _recentlyWrittenHashes.Remove(entry.metaSha256);
                        continue; // Ignore echo from our own download!
                    }

                    if (!AssetSecurityPolicy.TryResolveAbsolutePath(entry.path, out string fullPath)) continue;
                    string metaPath = fullPath + ".meta";
                    var ct = _cts.Token;

                    Task.Run(async () =>
                    {
                        var r1 = await _blobClient.UploadFileAsync(httpBase, roomId, peerId, resumeToken, entry.metaSha256, metaPath, ct).ConfigureAwait(false);
                        var r2 = await _blobClient.UploadFileAsync(httpBase, roomId, peerId, resumeToken, entry.sha256, fullPath, ct).ConfigureAwait(false);
                        if (r1.ok && r2.ok)
                        {
                            _mainThreadQueue.Enqueue(() =>
                            {
                                _sendMutation?.Invoke(MessageTypes.AssetUpdated, new AssetUpdatedPayload { entry = entry });
                                _log?.Invoke($"[Assets] Synced live asset: {entry.path}");
                            });
                        }
                    }, ct);
                }
            }

            if (deletedAssets != null)
            {
                for (int i = 0; i < deletedAssets.Length; i++)
                {
                    string path = AssetSecurityPolicy.NormalizeAssetPath(deletedAssets[i]);
                    if (!AssetSecurityPolicy.IsAllowedAssetPath(path, out _)) continue;
                    _sendMutation?.Invoke(MessageTypes.AssetDeleted, new AssetDeletedPayload { path = path, guid = "" });
                }
            }
        }

        public void ApplyRemoteAssetUpdated(AssetUpdatedPayload payload, string wsUrl, string roomId, string peerId, string resumeToken, bool forceOverwrite = false)
        {
            if (payload?.entry == null) return;
            var entry = payload.entry;
            if (!AssetSecurityPolicy.IsAllowedAssetPath(entry.path, out string reason))
            {
                _log?.Invoke($"[Assets] Blocked remote asset '{entry.path}': {reason}");
                return;
            }
            if (!AssetSecurityPolicy.IsValidSha256(entry.sha256) || !AssetSecurityPolicy.IsValidSha256(entry.metaSha256))
                return;
            if (!AssetSecurityPolicy.TryResolveAbsolutePath(entry.path, out string fullPath))
                return;

            string metaPath = fullPath + ".meta";
            bool assetMatches = File.Exists(fullPath) && GetOrComputeSha256(fullPath, out _) == entry.sha256;
            bool metaMatches = File.Exists(metaPath) && GetOrComputeSha256(metaPath, out _) == entry.metaSha256;
            if (assetMatches && metaMatches) return;

            // Stage 4 Conflict Guard: if the local asset currently has unsaved dirty edits in Unity,
            // do NOT silently overwrite it — save a safety copy and let the user choose Keep Remote / Keep Local!
            if (!forceOverwrite && File.Exists(fullPath) && VrcAssetSyncHandler.IsAssetOrSubAssetDirty(entry.path))
            {
                string backupPath = SaveConflictBackupCopy(fullPath, entry.path);
                RecordConflict(entry, backupPath, wsUrl, roomId, peerId, resumeToken);
                return;
            }

            DownloadAndImportSingleAsset(entry, fullPath, metaPath, assetMatches, metaMatches, wsUrl, roomId, peerId, resumeToken);
        }

        public void ResolveConflictKeepRemote(string conflictId)
        {
            var c = RemoveConflictById(conflictId);
            if (c == null || c.RemoteEntry == null) return;

            if (!AssetSecurityPolicy.TryResolveAbsolutePath(c.RemoteEntry.path, out string fullPath))
                return;
            string metaPath = fullPath + ".meta";
            DownloadAndImportSingleAsset(c.RemoteEntry, fullPath, metaPath, false, false, c.WsUrl, c.RoomId, c.PeerId, c.ResumeToken);
            _log?.Invoke($"[Conflict] Kept Remote version of {c.AssetPath}.");
            _onProgressChanged?.Invoke();
        }

        public void ResolveConflictKeepLocal(string conflictId)
        {
            var c = RemoveConflictById(conflictId);
            if (c == null) return;

            var main = AssetDatabase.LoadMainAssetAtPath(c.AssetPath);
            if (main != null)
            {
                try { AssetDatabase.SaveAssetIfDirty(main); } catch { }
            }

            var localEntry = BuildAssetEntry(c.AssetPath);
            if (localEntry != null && AssetSecurityPolicy.TryResolveAbsolutePath(localEntry.path, out string fullPath))
            {
                string metaPath = fullPath + ".meta";
                string httpBase = CollabBlobClient.DeriveHttpBaseUrl(c.WsUrl);
                var ct = _cts.Token;
                Task.Run(async () =>
                {
                    var r1 = await _blobClient.UploadFileAsync(httpBase, c.RoomId, c.PeerId, c.ResumeToken, localEntry.metaSha256, metaPath, ct).ConfigureAwait(false);
                    var r2 = await _blobClient.UploadFileAsync(httpBase, c.RoomId, c.PeerId, c.ResumeToken, localEntry.sha256, fullPath, ct).ConfigureAwait(false);
                    if (r1.ok && r2.ok)
                    {
                        _mainThreadQueue.Enqueue(() =>
                        {
                            _sendMutation?.Invoke(MessageTypes.AssetUpdated, new AssetUpdatedPayload { entry = localEntry });
                            _log?.Invoke($"[Conflict] Kept Local version and pushed {localEntry.path} to peers.");
                        });
                    }
                }, ct);
            }

            _onProgressChanged?.Invoke();
        }

        private void DownloadAndImportSingleAsset(
            AssetEntryDto entry,
            string fullPath,
            string metaPath,
            bool assetMatches,
            bool metaMatches,
            string wsUrl,
            string roomId,
            string peerId,
            string resumeToken)
        {
            string httpBase = CollabBlobClient.DeriveHttpBaseUrl(wsUrl);
            var ct = _cts.Token;
            string singleStagingDir = Path.Combine(_stagingBaseDir, "single_" + Guid.NewGuid().ToString("N").Substring(0, 12));
            string stagedMeta = Path.Combine(singleStagingDir, "meta.blob");
            string stagedAsset = Path.Combine(singleStagingDir, "asset.blob");

            Interlocked.Increment(ref _activeSingleDownloads);

            Task.Run(async () =>
            {
                bool queuedMainThread = false;
                try
                {
                    if (!metaMatches)
                    {
                        var rMeta = await _blobClient.DownloadFileAsync(httpBase, roomId, peerId, resumeToken, entry.metaSha256, stagedMeta, ct).ConfigureAwait(false);
                        if (!rMeta.ok) return;
                    }
                    if (!assetMatches)
                    {
                        var rAsset = await _blobClient.DownloadFileAsync(httpBase, roomId, peerId, resumeToken, entry.sha256, stagedAsset, ct).ConfigureAwait(false);
                        if (!rAsset.ok) return;
                    }

                    queuedMainThread = true;
                    _mainThreadQueue.Enqueue(() =>
                    {
                        try
                        {
                            _recentlyWrittenHashes.Add(entry.sha256);
                            _recentlyWrittenHashes.Add(entry.metaSha256);
                            _shaCache.Remove(fullPath);
                            _shaCache.Remove(metaPath);

                            using (EchoGuard.BeginRemoteApply())
                            {
                                bool committed = true;
                                AssetDatabase.StartAssetEditing();
                                try
                                {
                                    if (!metaMatches && !CommitStagedFile(stagedMeta, metaPath, out string metaErr))
                                    {
                                        _log?.Invoke($"[Assets] Failed to commit meta for {entry.path}: {metaErr}");
                                        committed = false;
                                    }
                                    if (committed && !assetMatches && !CommitStagedFile(stagedAsset, fullPath, out string assetErr))
                                    {
                                        _log?.Invoke($"[Assets] Failed to commit {entry.path}: {assetErr}");
                                        committed = false;
                                    }
                                }
                                finally
                                {
                                    AssetDatabase.StopAssetEditing();
                                }

                                TryDeleteDirectoryQuiet(singleStagingDir);

                                if (committed)
                                {
                                    AssetDatabase.ImportAsset(entry.path, ImportAssetOptions.ForceSynchronousImport);
                                    _log?.Invoke($"[Assets] Updated from peer: {entry.path}");
                                    SceneView.RepaintAll();
                                }
                            }
                        }
                        finally
                        {
                            Interlocked.Decrement(ref _activeSingleDownloads);
                        }
                    });
                }
                finally
                {
                    if (!queuedMainThread)
                    {
                        TryDeleteDirectoryQuiet(singleStagingDir);
                        Interlocked.Decrement(ref _activeSingleDownloads);
                    }
                }
            }, ct);
        }

        private static bool CommitStagedFile(string stagedPath, string destPath, out string error)
        {
            error = "";
            try
            {
                if (!File.Exists(stagedPath))
                {
                    error = "Staged file missing";
                    return false;
                }

                string dir = Path.GetDirectoryName(destPath);
                if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                    Directory.CreateDirectory(dir);

                if (File.Exists(destPath))
                {
                    var attrs = File.GetAttributes(destPath);
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(destPath, attrs & ~FileAttributes.ReadOnly);
                }

                // Copy+overwrite avoids transient delete/move gaps and works reliably across Windows drives/junctions
                File.Copy(stagedPath, destPath, overwrite: true);
                TryDeleteFileQuiet(stagedPath);
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        private static void TryDeleteFileQuiet(string path)
        {
            try
            {
                if (!string.IsNullOrEmpty(path) && File.Exists(path))
                    File.Delete(path);
            }
            catch { }
        }

        private static void TryDeleteDirectoryQuiet(string dir)
        {
            try
            {
                if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                    Directory.Delete(dir, recursive: true);
            }
            catch { }
        }

        private void RecordConflict(AssetEntryDto entry, string backupPath, string wsUrl, string roomId, string peerId, string resumeToken)
        {
            for (int i = _conflicts.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_conflicts[i].AssetPath, entry.path, StringComparison.OrdinalIgnoreCase))
                    _conflicts.RemoveAt(i);
            }

            _conflicts.Add(new AssetConflictEntry
            {
                Id = "cf_" + Guid.NewGuid().ToString("N").Substring(0, 8),
                AssetPath = entry.path,
                LocalBackupPath = backupPath,
                DetectedAt = DateTime.Now.ToString("HH:mm:ss"),
                RemoteEntry = entry,
                WsUrl = wsUrl ?? "",
                RoomId = roomId ?? "",
                PeerId = peerId ?? "",
                ResumeToken = resumeToken ?? ""
            });

            _log?.Invoke($"[Conflict] Remote update arrived for locally modified '{entry.path}'. Resolve in VRCCollab Window (Keep Remote / Keep Local).");
            _onProgressChanged?.Invoke();
        }

        private AssetConflictEntry RemoveConflictById(string conflictId)
        {
            for (int i = 0; i < _conflicts.Count; i++)
            {
                if (_conflicts[i].Id == conflictId)
                {
                    var item = _conflicts[i];
                    _conflicts.RemoveAt(i);
                    return item;
                }
            }
            return null;
        }

        private static string SaveConflictBackupCopy(string sourceFullPath, string assetPath)
        {
            try
            {
                string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
                string dir = Path.Combine(projectRoot, "Library", "VRCCollabCheckpoints", "conflicts");
                if (!Directory.Exists(dir)) Directory.CreateDirectory(dir);
                string fileName = DateTime.Now.ToString("yyyyMMdd_HHmmss") + "_" + Path.GetFileName(assetPath);
                string dest = Path.Combine(dir, fileName);
                File.Copy(sourceFullPath, dest, overwrite: true);
                return dest;
            }
            catch
            {
                return "";
            }
        }

        public void ApplyRemoteAssetDeleted(AssetDeletedPayload payload)
        {
            if (payload == null) return;
            if (!AssetSecurityPolicy.IsAllowedAssetPath(payload.path, out _)) return;

            using (EchoGuard.BeginRemoteApply())
            {
                if (AssetDatabase.LoadMainAssetAtPath(payload.path) != null)
                {
                    AssetDatabase.DeleteAsset(payload.path);
                    _log?.Invoke($"[Assets] Deleted by peer: {payload.path}");
                }
            }
        }

        // ---- Helpers ----

        private string GetOrComputeSha256(string fullPath, out long size)
        {
            size = 0;
            try
            {
                var fi = new FileInfo(fullPath);
                if (!fi.Exists) return "";
                size = fi.Length;
                long ticks = fi.LastWriteTimeUtc.Ticks;

                if (_shaCache.TryGetValue(fullPath, out var cached) &&
                    cached.Length == size &&
                    cached.LastWriteTicks == ticks)
                {
                    return cached.Sha256;
                }

                string sha = CollabBlobClient.ComputeFileSha256(fullPath);
                _shaCache[fullPath] = new CachedHash { Length = size, LastWriteTicks = ticks, Sha256 = sha };
                return sha;
            }
            catch
            {
                return "";
            }
        }

        private void UpdateProgress(bool active, string dir, string label, int filesDone, int filesTotal, long bytesDone, long bytesTotal)
        {
            Progress.IsActive = active;
            Progress.Direction = dir;
            Progress.Label = label;
            Progress.FilesDone = filesDone;
            Progress.FilesTotal = filesTotal;
            Progress.BytesDone = bytesDone;
            Progress.BytesTotal = bytesTotal;
            _onProgressChanged?.Invoke();
        }

        public static string FormatBytes(long bytes)
        {
            if (bytes < 1024) return $"{bytes} B";
            if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F1} KB";
            return $"{bytes / (1024.0 * 1024.0):F1} MB";
        }

        private void CancelInFlight()
        {
            var old = Interlocked.Exchange(ref _cts, new CancellationTokenSource());
            if (old != null)
            {
                try { old.Cancel(); } catch { }
                try { old.Dispose(); } catch { }
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts.Cancel(); } catch { }
            try { _cts.Dispose(); } catch { }
            _blobClient.Dispose();
        }
    }
}
