using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRCCollab.Editor.Protocol;
using VRCCollab.Editor.Sync;

namespace VRCCollab.Editor.Core
{
    [Serializable]
    public sealed class CheckpointMeta
    {
        public string id = "";
        public string label = "";
        public string sceneName = "";
        public string createdLocal = "";
        public long createdUtcTicks;
        public int objectCount;
        public int materialCount;
        public long compressedBytes;
        public bool isAuto;
        public string fileName = "";
    }

    [Serializable]
    internal sealed class CheckpointIndexFile
    {
        public List<CheckpointMeta> items = new List<CheckpointMeta>();
    }

    /// <summary>
    /// Stage 4: 1-Click Safe Scene Checkpoints stored in Library/VRCCollabCheckpoints/.
    /// Never touches Assets/, never triggers AssetDatabase reimports, and never pollutes Git.
    /// Captures complete scene hierarchy, components, PhysBones, BlendShapes, and referenced materials.
    /// </summary>
    public sealed class SceneCheckpointManager
    {
        private const int MaxCheckpoints = 15;
        private const string IndexFileName = "index.json";

        private readonly SceneSnapshotSerializer _serializer;
        private readonly Action<string> _log;
        private readonly Action _onChanged;

        private readonly List<CheckpointMeta> _checkpoints = new List<CheckpointMeta>(16);

        public IReadOnlyList<CheckpointMeta> Checkpoints => _checkpoints;
        public string CheckpointsDirectory { get; }

        public SceneCheckpointManager(SceneSnapshotSerializer serializer, Action<string> log, Action onChanged)
        {
            _serializer = serializer;
            _log = log;
            _onChanged = onChanged;

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            CheckpointsDirectory = Path.Combine(projectRoot, "Library", "VRCCollabCheckpoints");
            LoadIndex();
        }

        public CheckpointMeta CreateCheckpoint(string label, bool isAuto = false)
        {
            try
            {
                if (!Directory.Exists(CheckpointsDirectory))
                    Directory.CreateDirectory(CheckpointsDirectory);

                var snapshot = _serializer.CaptureCurrentSceneSnapshot();
                if (snapshot == null)
                {
                    _log?.Invoke("[Checkpoint] Failed to capture active scene.");
                    return null;
                }

                string sceneName = string.IsNullOrEmpty(snapshot.sceneName)
                    ? (SceneManager.GetActiveScene().IsValid() ? SceneManager.GetActiveScene().name : "Untitled")
                    : snapshot.sceneName;

                string id = "cp_" + DateTime.UtcNow.ToString("yyyyMMdd_HHmmss") + "_" + Guid.NewGuid().ToString("N").Substring(0, 6);
                string fileName = id + ".snap.gz";
                string fullPath = Path.Combine(CheckpointsDirectory, fileName);

                string json = JsonUtility.ToJson(snapshot);
                byte[] utf8 = Encoding.UTF8.GetBytes(json);

                using (var fs = new FileStream(fullPath, FileMode.Create, FileAccess.Write, FileShare.None))
                using (var gz = new GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest))
                {
                    gz.Write(utf8, 0, utf8.Length);
                }

                long compressedLen = new FileInfo(fullPath).Length;
                var meta = new CheckpointMeta
                {
                    id = id,
                    label = string.IsNullOrWhiteSpace(label) ? "Manual Checkpoint" : label.Trim(),
                    sceneName = sceneName,
                    createdLocal = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
                    createdUtcTicks = DateTime.UtcNow.Ticks,
                    objectCount = snapshot.objects != null ? snapshot.objects.Count : 0,
                    materialCount = snapshot.materials != null ? snapshot.materials.Count : 0,
                    compressedBytes = compressedLen,
                    isAuto = isAuto,
                    fileName = fileName
                };

                _checkpoints.Insert(0, meta);
                PruneOldCheckpoints();
                SaveIndex();

                _log?.Invoke($"[Checkpoint] Saved '{meta.label}' ({meta.objectCount} objs, {meta.materialCount} mats, {AssetSyncHandler.FormatBytes(compressedLen)}).");
                _onChanged?.Invoke();
                return meta;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[Checkpoint] Save failed: {ex.Message}");
                return null;
            }
        }

        public bool RestoreCheckpoint(string checkpointId, bool showConfirmDialog = true)
        {
            var meta = FindById(checkpointId);
            if (meta == null)
            {
                _log?.Invoke($"[Checkpoint] Checkpoint '{checkpointId}' not found.");
                return false;
            }

            string fullPath = Path.Combine(CheckpointsDirectory, meta.fileName);
            if (!File.Exists(fullPath))
            {
                _log?.Invoke($"[Checkpoint] Backup file missing on disk: {meta.fileName}");
                _checkpoints.Remove(meta);
                SaveIndex();
                _onChanged?.Invoke();
                return false;
            }

            if (showConfirmDialog)
            {
                bool ok = EditorUtility.DisplayDialog(
                    "Restore Scene Checkpoint?",
                    $"Restore '{meta.label}' ({meta.createdLocal})?\n\n" +
                    $"Scene: {meta.sceneName} ({meta.objectCount} objects, {meta.materialCount} materials)\n\n" +
                    "A safety backup of your current scene will be created automatically first.",
                    "Restore Checkpoint",
                    "Cancel");
                if (!ok) return false;
            }

            try
            {
                // Safety net: always back up current scene state before overwriting
                CreateCheckpoint($"Auto: Before restoring '{meta.label}'", isAuto: true);

                string json;
                using (var fs = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var gz = new GZipStream(fs, CompressionMode.Decompress))
                using (var reader = new StreamReader(gz, Encoding.UTF8))
                {
                    json = reader.ReadToEnd();
                }

                var snapshot = JsonUtility.FromJson<SceneSnapshotPayload>(json);
                if (snapshot == null)
                {
                    _log?.Invoke($"[Checkpoint] Failed to deserialize '{meta.label}'.");
                    return false;
                }

                _serializer.ApplySnapshot(snapshot, removeExtraObjects: true);
                _log?.Invoke($"[Checkpoint] Restored '{meta.label}' ({meta.objectCount} objs, {meta.materialCount} mats).");
                _onChanged?.Invoke();
                return true;
            }
            catch (Exception ex)
            {
                _log?.Invoke($"[Checkpoint] Restore failed: {ex.Message}");
                return false;
            }
        }

        public void DeleteCheckpoint(string checkpointId)
        {
            var meta = FindById(checkpointId);
            if (meta == null) return;

            _checkpoints.Remove(meta);
            try
            {
                string fullPath = Path.Combine(CheckpointsDirectory, meta.fileName);
                if (File.Exists(fullPath)) File.Delete(fullPath);
            }
            catch { }

            SaveIndex();
            _onChanged?.Invoke();
        }

        public void RevealInFileManager()
        {
            try
            {
                if (!Directory.Exists(CheckpointsDirectory))
                    Directory.CreateDirectory(CheckpointsDirectory);
                EditorUtility.RevealInFinder(CheckpointsDirectory);
            }
            catch { }
        }

        private CheckpointMeta FindById(string id)
        {
            if (string.IsNullOrEmpty(id)) return null;
            for (int i = 0; i < _checkpoints.Count; i++)
            {
                if (_checkpoints[i].id == id)
                    return _checkpoints[i];
            }
            return null;
        }

        private void PruneOldCheckpoints()
        {
            while (_checkpoints.Count > MaxCheckpoints)
            {
                int lastIdx = _checkpoints.Count - 1;
                var victim = _checkpoints[lastIdx];
                _checkpoints.RemoveAt(lastIdx);
                try
                {
                    string fullPath = Path.Combine(CheckpointsDirectory, victim.fileName);
                    if (File.Exists(fullPath)) File.Delete(fullPath);
                }
                catch { }
            }
        }

        private void LoadIndex()
        {
            _checkpoints.Clear();
            string indexPath = Path.Combine(CheckpointsDirectory, IndexFileName);
            if (!File.Exists(indexPath)) return;

            try
            {
                string raw = File.ReadAllText(indexPath, Encoding.UTF8);
                var data = JsonUtility.FromJson<CheckpointIndexFile>(raw);
                if (data?.items != null)
                {
                    for (int i = 0; i < data.items.Count; i++)
                    {
                        var item = data.items[i];
                        if (item == null || string.IsNullOrEmpty(item.fileName)) continue;
                        if (File.Exists(Path.Combine(CheckpointsDirectory, item.fileName)))
                            _checkpoints.Add(item);
                    }
                }
            }
            catch { }
        }

        private void SaveIndex()
        {
            try
            {
                if (!Directory.Exists(CheckpointsDirectory))
                    Directory.CreateDirectory(CheckpointsDirectory);

                var data = new CheckpointIndexFile { items = new List<CheckpointMeta>(_checkpoints) };
                string indexPath = Path.Combine(CheckpointsDirectory, IndexFileName);
                File.WriteAllText(indexPath, JsonUtility.ToJson(data, prettyPrint: true), Encoding.UTF8);
            }
            catch { }
        }
    }
}
