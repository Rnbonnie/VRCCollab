using System;
using System.Collections.Generic;
using System.Security.Cryptography;
using System.Text;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;

namespace VRCCollab.Editor.Core
{
    /// <summary>
    /// Session-scoped bidirectional mapping between network IDs and Unity Editor InstanceIDs.
    /// Never adds any components or metadata to the scene or avatar.
    /// Persists across Unity Domain Reloads using GlobalObjectId in SessionState.
    /// </summary>
    public sealed class NetIdRegistry
    {
        private readonly Dictionary<string, int> _netToInst = new Dictionary<string, int>(1024);
        private readonly Dictionary<int, string> _instToNet = new Dictionary<int, string>(1024);

        [Serializable]
        private class NetIdPersistEntry
        {
            public string netId;
            public string globalId;
        }

        [Serializable]
        private class NetIdPersistTable
        {
            public List<NetIdPersistEntry> entries = new List<NetIdPersistEntry>();
        }

        public int Count => _netToInst.Count;

        public void Clear()
        {
            _netToInst.Clear();
            _instToNet.Clear();
        }

        /// <summary>
        /// Checks whether a GameObject should be ignored (hidden editor objects, NDMF/build temps, DontSave objects).
        /// </summary>
        public static bool ShouldIgnore(GameObject go)
        {
            if (go == null) return true;
            if (!go.scene.IsValid() || !go.scene.isLoaded) return true;
            var flags = go.hideFlags;
            if ((flags & HideFlags.DontSaveInEditor) != 0 || (flags & HideFlags.HideAndDontSave) == HideFlags.HideAndDontSave)
                return true;
            // Ignore common VRChat / NDMF temporary preview roots
            string name = go.name;
            if (name.StartsWith("NDMF_", StringComparison.Ordinal) || name.StartsWith("__VRCCollab_", StringComparison.Ordinal))
                return true;
            return false;
        }

        public static bool ShouldIgnoreComponent(Component comp)
        {
            if (comp == null) return true;
            if (ShouldIgnore(comp.gameObject)) return true;
            if ((comp.hideFlags & HideFlags.DontSaveInEditor) != 0) return true;
            return false;
        }

        /// <summary>
        /// Deterministically indexes all valid GameObjects and Components in the active scene.
        /// If both Host and Guest open the same base avatar scene, initial NetIds match 1-to-1 automatically.
        /// </summary>
        public void IndexActiveScene(bool clearExisting = false)
        {
            if (clearExisting) Clear();

            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded) return;

            var roots = scene.GetRootGameObjects();
            var nameCounts = new Dictionary<string, int>();
            for (int i = 0; i < roots.Length; i++)
            {
                var root = roots[i];
                if (ShouldIgnore(root)) continue;
                string key = NextDisambiguatedKey(scene.name, root.name, nameCounts);
                IndexSubtreeDeterministic(root, key);
            }
        }

        private void IndexSubtreeDeterministic(GameObject go, string pathKey)
        {
            int goInst = go.GetInstanceID();
            if (!_instToNet.ContainsKey(goInst))
            {
                string goNetId = "go_" + ShortHash(pathKey);
                BindInternal(EnsureUniqueNetId(goNetId, goInst), goInst);
            }

            var comps = go.GetComponents<Component>();
            var compCounts = new Dictionary<string, int>();
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null || ShouldIgnoreComponent(c)) continue;
                int cInst = c.GetInstanceID();
                if (_instToNet.ContainsKey(cInst)) continue;

                string typeKey = c.GetType().FullName ?? c.GetType().Name;
                compCounts.TryGetValue(typeKey, out int idx);
                compCounts[typeKey] = idx + 1;

                string compNetId = "cmp_" + ShortHash(pathKey + "::" + typeKey + "#" + idx);
                BindInternal(EnsureUniqueNetId(compNetId, cInst), cInst);
            }

            Transform t = go.transform;
            int childCount = t.childCount;
            if (childCount == 0) return;

            var childCounts = new Dictionary<string, int>();
            for (int i = 0; i < childCount; i++)
            {
                var child = t.GetChild(i).gameObject;
                if (ShouldIgnore(child)) continue;
                string childKey = NextDisambiguatedKey(pathKey, child.name, childCounts);
                IndexSubtreeDeterministic(child, childKey);
            }
        }

        private static string NextDisambiguatedKey(string parentKey, string name, Dictionary<string, int> counts)
        {
            counts.TryGetValue(name, out int occ);
            counts[name] = occ + 1;
            return occ == 0 ? $"{parentKey}/{name}" : $"{parentKey}/{name}[{occ}]";
        }

        private string EnsureUniqueNetId(string candidate, int instanceId)
        {
            if (!_netToInst.TryGetValue(candidate, out int existing) || existing == instanceId)
                return candidate;

            int suffix = 1;
            while (_netToInst.ContainsKey(candidate + "_" + suffix))
                suffix++;
            return candidate + "_" + suffix;
        }

        public void Bind(string netId, UnityEngine.Object obj)
        {
            if (string.IsNullOrEmpty(netId) || obj == null) return;
            BindInternal(netId, obj.GetInstanceID());
        }

        private void BindInternal(string netId, int instanceId)
        {
            if (_instToNet.TryGetValue(instanceId, out string oldNet) && oldNet != netId)
            {
                _netToInst.Remove(oldNet);
            }
            if (_netToInst.TryGetValue(netId, out int oldInst) && oldInst != instanceId)
            {
                _instToNet.Remove(oldInst);
            }
            _netToInst[netId] = instanceId;
            _instToNet[instanceId] = netId;
        }

        public string GetOrCreateNetId(GameObject go)
        {
            if (go == null) return "";
            int inst = go.GetInstanceID();
            if (_instToNet.TryGetValue(inst, out string id)) return id;

            string fresh = "go_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            BindInternal(fresh, inst);
            return fresh;
        }

        public string GetOrCreateNetId(Component comp)
        {
            if (comp == null) return "";
            int inst = comp.GetInstanceID();
            if (_instToNet.TryGetValue(inst, out string id)) return id;

            string fresh = "cmp_" + Guid.NewGuid().ToString("N").Substring(0, 12);
            BindInternal(fresh, inst);
            return fresh;
        }

        public bool TryGetNetId(UnityEngine.Object obj, out string netId)
        {
            if (obj == null)
            {
                netId = "";
                return false;
            }
            return _instToNet.TryGetValue(obj.GetInstanceID(), out netId);
        }

        public bool TryGetNetIdByInstanceId(int instanceId, out string netId)
        {
            return _instToNet.TryGetValue(instanceId, out netId);
        }

        public UnityEngine.Object GetObject(string netId)
        {
            if (string.IsNullOrEmpty(netId)) return null;
            if (!_netToInst.TryGetValue(netId, out int inst)) return null;
            var obj = EditorUtility.InstanceIDToObject(inst);
            if (obj == null)
            {
                _netToInst.Remove(netId);
                _instToNet.Remove(inst);
            }
            return obj;
        }

        public GameObject GetGameObject(string netId) => GetObject(netId) as GameObject;
        public Component GetComponent(string netId) => GetObject(netId) as Component;

        public void UnregisterByNetId(string netId)
        {
            if (string.IsNullOrEmpty(netId)) return;
            if (_netToInst.TryGetValue(netId, out int inst))
            {
                _netToInst.Remove(netId);
                _instToNet.Remove(inst);
            }
        }

        public void UnregisterByInstanceId(int instanceId)
        {
            if (_instToNet.TryGetValue(instanceId, out string netId))
            {
                _instToNet.Remove(instanceId);
                _netToInst.Remove(netId);
            }
        }

        /// <summary>
        /// Saves all live mappings to SessionState via GlobalObjectId so they survive Domain Reloads.
        /// </summary>
        public void SaveToSessionState()
        {
            var table = new NetIdPersistTable();
            foreach (var kv in _netToInst)
            {
                var obj = EditorUtility.InstanceIDToObject(kv.Value);
                if (obj == null) continue;
                var gid = GlobalObjectId.GetGlobalObjectIdSlow(obj);
                if (gid.identifierType == 0) continue;
                table.entries.Add(new NetIdPersistEntry
                {
                    netId = kv.Key,
                    globalId = gid.ToString()
                });
            }
            CollabSettings.SessionNetIdMapJson = JsonUtility.ToJson(table);
        }

        /// <summary>
        /// Restores mappings from SessionState after Domain Reload.
        /// </summary>
        public int RestoreFromSessionState()
        {
            string json = CollabSettings.SessionNetIdMapJson;
            if (string.IsNullOrEmpty(json)) return 0;

            NetIdPersistTable table;
            try
            {
                table = JsonUtility.FromJson<NetIdPersistTable>(json);
            }
            catch
            {
                return 0;
            }
            if (table == null || table.entries == null || table.entries.Count == 0) return 0;

            var validNetIds = new List<string>(table.entries.Count);
            var gids = new List<GlobalObjectId>(table.entries.Count);
            for (int i = 0; i < table.entries.Count; i++)
            {
                var e = table.entries[i];
                if (GlobalObjectId.TryParse(e.globalId, out var gid))
                {
                    validNetIds.Add(e.netId);
                    gids.Add(gid);
                }
            }

            if (gids.Count == 0) return 0;

            var resolved = new UnityEngine.Object[gids.Count];
            GlobalObjectId.GlobalObjectIdentifiersToObjectsSlow(gids.ToArray(), resolved);

            int restored = 0;
            for (int i = 0; i < resolved.Length; i++)
            {
                if (resolved[i] != null)
                {
                    BindInternal(validNetIds[i], resolved[i].GetInstanceID());
                    restored++;
                }
            }
            return restored;
        }

        private static string ShortHash(string input)
        {
            using (var sha = SHA256.Create())
            {
                byte[] bytes = sha.ComputeHash(Encoding.UTF8.GetBytes(input));
                var sb = new StringBuilder(12);
                for (int i = 0; i < 6; i++)
                    sb.Append(bytes[i].ToString("x2"));
                return sb.ToString();
            }
        }
    }
}
