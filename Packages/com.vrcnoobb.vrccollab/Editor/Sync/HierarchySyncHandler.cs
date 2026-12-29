using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using UnityEngine.SceneManagement;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Captures and applies Hierarchy & Component lifecycle changes via Unity's ObjectChangeEvents API:
    /// GameObject create/destroy/reparent/meta and Component add/remove.
    /// </summary>
    public sealed class HierarchySyncHandler
    {
        private readonly NetIdRegistry _registry;
        private readonly PropertySyncHandler _propertySync;
        private readonly TransformSyncHandler _transformSync;
        private readonly MaterialSyncHandler _materialSync;
        private readonly Action<string, object> _sendMutation;
        private readonly Action<string> _log;

        private struct GoMetaState
        {
            public string Name;
            public bool ActiveSelf;
            public string Tag;
            public int Layer;
            public int SiblingIndex;

            public static GoMetaState From(GameObject go) => new GoMetaState
            {
                Name = go.name,
                ActiveSelf = go.activeSelf,
                Tag = go.tag,
                Layer = go.layer,
                SiblingIndex = go.transform.GetSiblingIndex()
            };

            public bool EqualsState(GoMetaState other)
            {
                return Name == other.Name
                    && ActiveSelf == other.ActiveSelf
                    && Tag == other.Tag
                    && Layer == other.Layer
                    && SiblingIndex == other.SiblingIndex;
            }
        }

        // Cached component NetIds per GameObject InstanceID to detect add/remove diffs cleanly
        private readonly Dictionary<int, HashSet<string>> _knownComponentsByGoInst = new Dictionary<int, HashSet<string>>(512);
        private readonly Dictionary<int, GoMetaState> _knownMetaByGoInst = new Dictionary<int, GoMetaState>(512);

        public HierarchySyncHandler(
            NetIdRegistry registry,
            PropertySyncHandler propertySync,
            TransformSyncHandler transformSync,
            MaterialSyncHandler materialSync,
            Action<string, object> sendMutation,
            Action<string> log)
        {
            _registry = registry;
            _propertySync = propertySync;
            _transformSync = transformSync;
            _materialSync = materialSync;
            _sendMutation = sendMutation;
            _log = log;
        }

        public void ClearCache()
        {
            _knownComponentsByGoInst.Clear();
            _knownMetaByGoInst.Clear();
        }

        /// <summary>
        /// Snapshots current scene GameObject meta & component sets so future diffs are exact.
        /// </summary>
        public void PrimeSceneCache()
        {
            ClearCache();
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded) return;

            var roots = scene.GetRootGameObjects();
            for (int i = 0; i < roots.Length; i++)
            {
                PrimeSubtree(roots[i]);
            }
        }

        public void PrimeSubtree(GameObject go)
        {
            if (NetIdRegistry.ShouldIgnore(go)) return;

            int goInst = go.GetInstanceID();
            _knownMetaByGoInst[goInst] = GoMetaState.From(go);
            _transformSync.RecordBaseline(go.transform);

            var compSet = new HashSet<string>();
            var comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null || c is Transform || NetIdRegistry.ShouldIgnoreComponent(c)) continue;
                compSet.Add(_registry.GetOrCreateNetId(c));
            }
            _knownComponentsByGoInst[goInst] = compSet;

            var t = go.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                PrimeSubtree(t.GetChild(i).gameObject);
            }
        }

        public void OnObjectChangesPublished(ref ObjectChangeEventStream stream)
        {
            if (EchoGuard.IsApplyingRemote) return;

            for (int i = 0; i < stream.length; i++)
            {
                var kind = stream.GetEventType(i);
                switch (kind)
                {
                    case ObjectChangeKind.CreateGameObjectHierarchy:
                    {
                        if (!CollabSettings.SyncHierarchy) break;
                        stream.GetCreateGameObjectHierarchyEvent(i, out var ev);
                        var go = EditorUtility.InstanceIDToObject(ev.instanceId) as GameObject;
                        if (go != null && !NetIdRegistry.ShouldIgnore(go))
                        {
                            BroadcastCreatedSubtree(go);
                        }
                        break;
                    }

                    case ObjectChangeKind.DestroyGameObjectHierarchy:
                    {
                        if (!CollabSettings.SyncHierarchy) break;
                        stream.GetDestroyGameObjectHierarchyEvent(i, out var ev);
                        if (_registry.TryGetNetIdByInstanceId(ev.instanceId, out string netId))
                        {
                            _registry.UnregisterByInstanceId(ev.instanceId);
                            _knownComponentsByGoInst.Remove(ev.instanceId);
                            _knownMetaByGoInst.Remove(ev.instanceId);
                            _sendMutation?.Invoke(MessageTypes.GoDestroy, new GoDestroyPayload { netId = netId });
                        }
                        break;
                    }

                    case ObjectChangeKind.ChangeGameObjectParent:
                    {
                        if (!CollabSettings.SyncHierarchy) break;
                        stream.GetChangeGameObjectParentEvent(i, out var ev);
                        var go = EditorUtility.InstanceIDToObject(ev.instanceId) as GameObject;
                        if (go != null && !NetIdRegistry.ShouldIgnore(go))
                        {
                            string netId = _registry.GetOrCreateNetId(go);
                            string newParentNetId = go.transform.parent != null
                                ? _registry.GetOrCreateNetId(go.transform.parent.gameObject)
                                : "";
                            _transformSync.RecordBaseline(go.transform);
                            _knownMetaByGoInst[go.GetInstanceID()] = GoMetaState.From(go);
                            _sendMutation?.Invoke(MessageTypes.GoReparent, new GoReparentPayload
                            {
                                netId = netId,
                                newParentNetId = newParentNetId,
                                siblingIndex = go.transform.GetSiblingIndex(),
                                localPos = ProtoMath.ToArray(go.transform.localPosition),
                                localRot = ProtoMath.ToArray(go.transform.localRotation),
                                localScale = ProtoMath.ToArray(go.transform.localScale)
                            });
                        }
                        break;
                    }

                    case ObjectChangeKind.ChangeGameObjectStructure:
                    case ObjectChangeKind.ChangeGameObjectStructureHierarchy:
                    {
                        if (!CollabSettings.SyncHierarchy) break;
                        int instId;
                        if (kind == ObjectChangeKind.ChangeGameObjectStructure)
                        {
                            stream.GetChangeGameObjectStructureEvent(i, out var ev);
                            instId = ev.instanceId;
                        }
                        else
                        {
                            stream.GetChangeGameObjectStructureHierarchyEvent(i, out var ev);
                            instId = ev.instanceId;
                        }
                        var go = EditorUtility.InstanceIDToObject(instId) as GameObject;
                        if (go != null && !NetIdRegistry.ShouldIgnore(go))
                        {
                            DiffComponentsOnGameObject(go);
                            CheckAndBroadcastMeta(go);
                        }
                        break;
                    }

                    case ObjectChangeKind.ChangeGameObjectOrComponentProperties:
                    {
                        stream.GetChangeGameObjectOrComponentPropertiesEvent(i, out var ev);
                        var obj = EditorUtility.InstanceIDToObject(ev.instanceId);
                        if (obj is GameObject go)
                        {
                            if (CollabSettings.SyncHierarchy && !NetIdRegistry.ShouldIgnore(go))
                                CheckAndBroadcastMeta(go);
                        }
                        else if (obj is Transform tr)
                        {
                            if (CollabSettings.SyncTransforms)
                                _transformSync.MarkDirty(tr);
                        }
                        else if (obj is Component comp)
                        {
                            if (CollabSettings.SyncProperties)
                                _propertySync.MarkComponentDirty(comp);
                        }
                        break;
                    }

                    case ObjectChangeKind.ChangeAssetObjectProperties:
                    {
                        if (!CollabSettings.SyncMaterials) break;
                        stream.GetChangeAssetObjectPropertiesEvent(i, out var ev);
                        var obj = EditorUtility.InstanceIDToObject(ev.instanceId);
                        if (obj is Material mat)
                        {
                            _materialSync.MarkMaterialDirty(mat);
                        }
                        break;
                    }
                }
            }
        }

        public GoCreatePayload BuildGoCreatePayload(GameObject go, bool includePrefabGuid = true)
        {
            string netId = _registry.GetOrCreateNetId(go);
            string parentNetId = go.transform.parent != null
                ? _registry.GetOrCreateNetId(go.transform.parent.gameObject)
                : "";

            string prefabGuid = "";
            if (includePrefabGuid && PrefabUtility.IsAnyPrefabInstanceRoot(go))
            {
                string prefabPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
                if (!string.IsNullOrEmpty(prefabPath))
                    prefabGuid = AssetDatabase.AssetPathToGUID(prefabPath) ?? "";
            }

            var payload = new GoCreatePayload
            {
                netId = netId,
                parentNetId = parentNetId,
                name = go.name,
                activeSelf = go.activeSelf,
                tag = go.tag,
                layer = go.layer,
                siblingIndex = go.transform.GetSiblingIndex(),
                localPos = ProtoMath.ToArray(go.transform.localPosition),
                localRot = ProtoMath.ToArray(go.transform.localRotation),
                localScale = ProtoMath.ToArray(go.transform.localScale),
                prefabAssetGuid = prefabGuid
            };

            var comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null || c is Transform || NetIdRegistry.ShouldIgnoreComponent(c)) continue;
                payload.components.Add(new ComponentSnapshot
                {
                    compNetId = _registry.GetOrCreateNetId(c),
                    typeName = ObjectRefResolver.GetPortableTypeName(c.GetType()),
                    properties = _propertySync.CaptureAllProperties(c)
                });
            }

            return payload;
        }

        private void BroadcastCreatedSubtree(GameObject root)
        {
            // Broadcast parent before children so remote clients can attach cleanly
            var payload = BuildGoCreatePayload(root, includePrefabGuid: true);
            PrimeSingleGoCache(root);
            _sendMutation?.Invoke(MessageTypes.GoCreate, payload);

            var t = root.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                var child = t.GetChild(i).gameObject;
                if (!NetIdRegistry.ShouldIgnore(child))
                {
                    BroadcastCreatedSubtree(child);
                }
            }
        }

        private void PrimeSingleGoCache(GameObject go)
        {
            int goInst = go.GetInstanceID();
            _knownMetaByGoInst[goInst] = GoMetaState.From(go);
            _transformSync.RecordBaseline(go.transform);
            var set = new HashSet<string>();
            var comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                var c = comps[i];
                if (c == null || c is Transform || NetIdRegistry.ShouldIgnoreComponent(c)) continue;
                set.Add(_registry.GetOrCreateNetId(c));
            }
            _knownComponentsByGoInst[goInst] = set;
        }

        private void CheckAndBroadcastMeta(GameObject go)
        {
            int goInst = go.GetInstanceID();
            var cur = GoMetaState.From(go);
            if (_knownMetaByGoInst.TryGetValue(goInst, out var prev) && prev.EqualsState(cur))
                return;

            _knownMetaByGoInst[goInst] = cur;
            string netId = _registry.GetOrCreateNetId(go);
            _sendMutation?.Invoke(MessageTypes.GoMeta, new GoMetaPayload
            {
                netId = netId,
                name = cur.Name,
                activeSelf = cur.ActiveSelf,
                tag = cur.Tag,
                layer = cur.Layer,
                siblingIndex = cur.SiblingIndex
            });
        }

        private void DiffComponentsOnGameObject(GameObject go)
        {
            int goInst = go.GetInstanceID();
            string goNetId = _registry.GetOrCreateNetId(go);

            if (!_knownComponentsByGoInst.TryGetValue(goInst, out var prevSet))
            {
                PrimeSingleGoCache(go);
                return;
            }

            var currentComps = go.GetComponents<Component>();
            var currentSet = new HashSet<string>();
            var added = new List<Component>();

            for (int i = 0; i < currentComps.Length; i++)
            {
                var c = currentComps[i];
                if (c == null || c is Transform || NetIdRegistry.ShouldIgnoreComponent(c)) continue;
                string cNetId = _registry.GetOrCreateNetId(c);
                currentSet.Add(cNetId);
                if (!prevSet.Contains(cNetId))
                {
                    added.Add(c);
                }
            }

            foreach (var oldCompNetId in prevSet)
            {
                if (!currentSet.Contains(oldCompNetId))
                {
                    _registry.UnregisterByNetId(oldCompNetId);
                    _sendMutation?.Invoke(MessageTypes.ComponentRemove, new ComponentRemovePayload
                    {
                        goNetId = goNetId,
                        compNetId = oldCompNetId
                    });
                }
            }

            for (int i = 0; i < added.Count; i++)
            {
                var c = added[i];
                string cNetId = _registry.GetOrCreateNetId(c);
                _sendMutation?.Invoke(MessageTypes.ComponentAdd, new ComponentAddPayload
                {
                    goNetId = goNetId,
                    compNetId = cNetId,
                    typeName = ObjectRefResolver.GetPortableTypeName(c.GetType()),
                    properties = _propertySync.CaptureAllProperties(c)
                });
            }

            _knownComponentsByGoInst[goInst] = currentSet;
        }

        // ---- Remote Apply Methods ----

        public GameObject ApplyRemoteGoCreate(GoCreatePayload payload, bool applyComponentProps = true)
        {
            if (payload == null || string.IsNullOrEmpty(payload.netId)) return null;

            using (EchoGuard.BeginRemoteApply())
            {
                var existing = _registry.GetGameObject(payload.netId);
                GameObject prefabAsset = LoadPrefabAssetByGuid(payload.prefabAssetGuid);

                // Upgrade path: if this object was previously created as a plain (grey) GameObject before AssetSync
                // downloaded the .prefab file (or bound to a different prefab), replace it with a real Prefab Instance
                // so all prefab assets, meshes, and Modular Avatar / VRCFury references work identically to Host!
                if (existing != null && prefabAsset != null && !IsMatchingPrefabInstanceRoot(existing, payload.prefabAssetGuid))
                {
                    bool canDestroyForUpgrade =
                        !PrefabUtility.IsPartOfPrefabInstance(existing) ||
                        (PrefabUtility.IsAnyPrefabInstanceRoot(existing) &&
                            (existing.transform.parent == null || !PrefabUtility.IsPartOfPrefabInstance(existing.transform.parent.gameObject)));

                    if (canDestroyForUpgrade)
                    {
                        UnregisterSubtree(existing);
                        UnityEngine.Object.DestroyImmediate(existing);
                        existing = null;
                    }
                }

                GameObject go = existing;

                if (go == null)
                {
                    // If this object has a parent already in the scene (e.g. freshly instantiated from a Prefab),
                    // match an unbound existing child with the same name so we bind the prefab's real children
                    // instead of creating duplicate GameObject trees!
                    if (!string.IsNullOrEmpty(payload.parentNetId))
                    {
                        var parentGo = _registry.GetGameObject(payload.parentNetId);
                        if (parentGo != null)
                        {
                            go = FindUnboundChildMatch(parentGo.transform, payload.name, payload.siblingIndex, payload.components);
                        }
                    }
                    else
                    {
                        go = FindUnboundRootMatch(payload.name, payload.prefabAssetGuid, prefabAsset != null, payload.siblingIndex, payload.components);
                    }

                    // If this is a prefab root and the prefab exists locally, instantiate it cleanly as a Prefab Instance!
                    if (go == null && prefabAsset != null)
                    {
                        go = PrefabUtility.InstantiatePrefab(prefabAsset) as GameObject;
                    }

                    if (go == null)
                    {
                        go = new GameObject(payload.name ?? "GameObject");
                    }

                    _registry.Bind(payload.netId, go);
                }

                // Parent & Transform
                if (!string.IsNullOrEmpty(payload.parentNetId))
                {
                    var parent = _registry.GetGameObject(payload.parentNetId);
                    if (parent != null && go.transform.parent != parent.transform)
                    {
                        go.transform.SetParent(parent.transform, false);
                    }
                }
                else if (go.transform.parent != null)
                {
                    go.transform.SetParent(null, false);
                }

                go.name = payload.name ?? go.name;
                if (go.activeSelf != payload.activeSelf) go.SetActive(payload.activeSelf);
                TrySetTagSafe(go, payload.tag);
                go.layer = payload.layer;

                go.transform.localPosition = ProtoMath.ToVector3(payload.localPos);
                go.transform.localRotation = ProtoMath.ToQuaternion(payload.localRot);
                go.transform.localScale = ProtoMath.ToVector3(payload.localScale);

                if (payload.siblingIndex >= 0)
                {
                    int maxSib = go.transform.parent != null ? go.transform.parent.childCount - 1 : go.scene.rootCount - 1;
                    if (maxSib >= 0)
                        go.transform.SetSiblingIndex(Mathf.Clamp(payload.siblingIndex, 0, maxSib));
                }

                // Reconcile components
                if (payload.components != null)
                {
                    var existingComps = new List<Component>(go.GetComponents<Component>());
                    var matched = new HashSet<int>();

                    for (int i = 0; i < payload.components.Count; i++)
                    {
                        var cSnap = payload.components[i];
                        Component comp = _registry.GetComponent(cSnap.compNetId);

                        if (comp == null)
                        {
                            var targetType = ObjectRefResolver.ResolveComponentType(cSnap.typeName);
                            if (targetType == null)
                            {
                                _log?.Invoke($"[Component] Missing type locally: {cSnap.typeName}");
                                continue;
                            }

                            // Reuse matching unbound component on this GO (e.g. from prefab instantiation or shared scene)
                            for (int e = 0; e < existingComps.Count; e++)
                            {
                                var candidate = existingComps[e];
                                if (candidate == null || matched.Contains(candidate.GetInstanceID())) continue;
                                if (candidate.GetType() == targetType)
                                {
                                    comp = candidate;
                                    break;
                                }
                            }

                            if (comp == null && typeof(Component).IsAssignableFrom(targetType) && !typeof(Transform).IsAssignableFrom(targetType))
                            {
                                try
                                {
                                    comp = go.AddComponent(targetType);
                                }
                                catch (Exception ex)
                                {
                                    _log?.Invoke($"[Component] Could not add {cSnap.typeName} to {go.name}: {ex.Message}");
                                    continue;
                                }
                            }

                            if (comp != null)
                            {
                                _registry.Bind(cSnap.compNetId, comp);
                            }
                        }

                        if (comp != null)
                        {
                            matched.Add(comp.GetInstanceID());
                            if (applyComponentProps && cSnap.properties != null && cSnap.properties.Count > 0)
                            {
                                _propertySync.ApplyPropertiesToObject(comp, cSnap.properties);
                                _propertySync.RefreshBaseline(comp);
                            }
                        }
                    }

                    // Remove extra components that exist locally (e.g. from a freshly instantiated Prefab)
                    // but were removed on the Host (Prefab RemovedComponent overrides such as stripped PhysBones / AudioSources).
                    var extras = new List<Component>();
                    for (int e = existingComps.Count - 1; e >= 0; e--)
                    {
                        var candidate = existingComps[e];
                        if (candidate == null || candidate is Transform || NetIdRegistry.ShouldIgnoreComponent(candidate))
                            continue;
                        if (!matched.Contains(candidate.GetInstanceID()))
                            extras.Add(candidate);
                    }

                    if (extras.Count > 0)
                    {
                        // Up to 4 passes, deferring components still required by another [RequireComponent] on this GO
                        // so dependent scripts (e.g. VRCSpatialAudioSource -> AudioSource) are removed cleanly first
                        // without triggering Unity's "Can't remove X because Y depends on it" console error.
                        for (int pass = 0; pass < 4 && extras.Count > 0; pass++)
                        {
                            bool removedAny = false;
                            for (int x = extras.Count - 1; x >= 0; x--)
                            {
                                var extra = extras[x];
                                if (extra == null)
                                {
                                    extras.RemoveAt(x);
                                    continue;
                                }
                                if (IsRequiredByAnotherComponent(go, extra))
                                    continue;

                                int instId = extra.GetInstanceID();
                                try
                                {
                                    UnityEngine.Object.DestroyImmediate(extra);
                                }
                                catch { }
                                if (extra == null)
                                {
                                    _registry.UnregisterByInstanceId(instId);
                                    extras.RemoveAt(x);
                                    removedAny = true;
                                }
                            }
                            if (!removedAny) break;
                        }
                    }
                }

                PrimeSingleGoCache(go);
                SceneView.RepaintAll();
                EditorApplication.RepaintHierarchyWindow();
                return go;
            }
        }

        public void ApplyRemoteGoDestroy(GoDestroyPayload payload)
        {
            if (payload == null || string.IsNullOrEmpty(payload.netId)) return;

            var go = _registry.GetGameObject(payload.netId);
            if (go == null) return;

            using (EchoGuard.BeginRemoteApply())
            {
                UnregisterSubtree(go);
                UnityEngine.Object.DestroyImmediate(go);
                SceneView.RepaintAll();
                EditorApplication.RepaintHierarchyWindow();
            }
        }

        public void ApplyRemoteGoReparent(GoReparentPayload payload)
        {
            if (payload == null || string.IsNullOrEmpty(payload.netId)) return;
            var go = _registry.GetGameObject(payload.netId);
            if (go == null) return;

            using (EchoGuard.BeginRemoteApply())
            {
                Transform newParent = string.IsNullOrEmpty(payload.newParentNetId)
                    ? null
                    : _registry.GetGameObject(payload.newParentNetId)?.transform;

                go.transform.SetParent(newParent, false);
                go.transform.localPosition = ProtoMath.ToVector3(payload.localPos);
                go.transform.localRotation = ProtoMath.ToQuaternion(payload.localRot);
                go.transform.localScale = ProtoMath.ToVector3(payload.localScale);

                if (payload.siblingIndex >= 0)
                {
                    int maxSib = newParent != null ? newParent.childCount - 1 : go.scene.rootCount - 1;
                    if (maxSib >= 0)
                        go.transform.SetSiblingIndex(Mathf.Clamp(payload.siblingIndex, 0, maxSib));
                }

                _transformSync.RecordBaseline(go.transform);
                _knownMetaByGoInst[go.GetInstanceID()] = GoMetaState.From(go);
                SceneView.RepaintAll();
                EditorApplication.RepaintHierarchyWindow();
            }
        }

        public void ApplyRemoteGoMeta(GoMetaPayload payload)
        {
            if (payload == null || string.IsNullOrEmpty(payload.netId)) return;
            var go = _registry.GetGameObject(payload.netId);
            if (go == null) return;

            using (EchoGuard.BeginRemoteApply())
            {
                if (!string.IsNullOrEmpty(payload.name) && go.name != payload.name)
                    go.name = payload.name;
                if (go.activeSelf != payload.activeSelf)
                    go.SetActive(payload.activeSelf);
                TrySetTagSafe(go, payload.tag);
                go.layer = payload.layer;

                if (payload.siblingIndex >= 0)
                {
                    int maxSib = go.transform.parent != null ? go.transform.parent.childCount - 1 : go.scene.rootCount - 1;
                    if (maxSib >= 0 && go.transform.GetSiblingIndex() != payload.siblingIndex)
                        go.transform.SetSiblingIndex(Mathf.Clamp(payload.siblingIndex, 0, maxSib));
                }

                _knownMetaByGoInst[go.GetInstanceID()] = GoMetaState.From(go);
                SceneView.RepaintAll();
                EditorApplication.RepaintHierarchyWindow();
            }
        }

        public void ApplyRemoteComponentAdd(ComponentAddPayload payload)
        {
            if (payload == null || string.IsNullOrEmpty(payload.goNetId)) return;
            var go = _registry.GetGameObject(payload.goNetId);
            if (go == null) return;

            var compType = ObjectRefResolver.ResolveComponentType(payload.typeName);
            if (compType == null || !typeof(Component).IsAssignableFrom(compType))
            {
                _log?.Invoke($"[Component] Cannot add unknown type '{payload.typeName}' on {go.name}");
                return;
            }

            using (EchoGuard.BeginRemoteApply())
            {
                var comp = _registry.GetComponent(payload.compNetId);
                if (comp == null)
                {
                    try
                    {
                        comp = go.AddComponent(compType);
                    }
                    catch (Exception ex)
                    {
                        _log?.Invoke($"[Component] Failed adding {payload.typeName}: {ex.Message}");
                        return;
                    }
                    _registry.Bind(payload.compNetId, comp);
                }

                if (payload.properties != null && payload.properties.Count > 0)
                {
                    _propertySync.ApplyPropertiesToObject(comp, payload.properties);
                    _propertySync.RefreshBaseline(comp);
                }

                PrimeSingleGoCache(go);
                SceneView.RepaintAll();
            }
        }

        public void ApplyRemoteComponentRemove(ComponentRemovePayload payload)
        {
            if (payload == null || string.IsNullOrEmpty(payload.compNetId)) return;
            var comp = _registry.GetComponent(payload.compNetId);
            if (comp == null || comp is Transform) return;

            using (EchoGuard.BeginRemoteApply())
            {
                var go = comp.gameObject;
                _registry.UnregisterByNetId(payload.compNetId);
                UnityEngine.Object.DestroyImmediate(comp);
                if (go != null) PrimeSingleGoCache(go);
                SceneView.RepaintAll();
            }
        }

        private void UnregisterSubtree(GameObject go)
        {
            int goInst = go.GetInstanceID();
            _registry.UnregisterByInstanceId(goInst);
            _knownComponentsByGoInst.Remove(goInst);
            _knownMetaByGoInst.Remove(goInst);

            var comps = go.GetComponents<Component>();
            for (int i = 0; i < comps.Length; i++)
            {
                if (comps[i] != null)
                    _registry.UnregisterByInstanceId(comps[i].GetInstanceID());
            }

            var t = go.transform;
            for (int i = 0; i < t.childCount; i++)
            {
                UnregisterSubtree(t.GetChild(i).gameObject);
            }
        }

        private GameObject FindUnboundChildMatch(
            Transform parent,
            string targetName,
            int preferredSiblingIndex,
            List<ComponentSnapshot> expectedComponents)
        {
            if (parent == null || string.IsNullOrEmpty(targetName)) return null;

            GameObject firstMatch = null;
            int firstIdx = -1;
            List<(GameObject go, int idx)> candidates = null;
            int childCount = parent.childCount;

            for (int i = 0; i < childCount; i++)
            {
                var childGo = parent.GetChild(i).gameObject;
                if (childGo == null || NetIdRegistry.ShouldIgnore(childGo)) continue;
                if (childGo.name != targetName) continue;
                if (_registry.TryGetNetId(childGo, out _)) continue;

                if (firstMatch == null)
                {
                    firstMatch = childGo;
                    firstIdx = i;
                }
                else
                {
                    if (candidates == null)
                    {
                        candidates = new List<(GameObject, int)>(4) { (firstMatch, firstIdx) };
                    }
                    candidates.Add((childGo, i));
                }
            }

            if (candidates == null)
                return firstMatch;

            // Multiple unbound siblings share the exact same name (e.g. an MA toggle child and a mesh child).
            // Prefer the candidate whose existing non-Transform component types best match expectedComponents,
            // breaking ties by smallest sibling index distance.
            HashSet<string> expectedTypes = null;
            if (expectedComponents != null && expectedComponents.Count > 0)
            {
                expectedTypes = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < expectedComponents.Count; i++)
                {
                    if (!string.IsNullOrEmpty(expectedComponents[i].typeName))
                        expectedTypes.Add(expectedComponents[i].typeName);
                }
            }

            GameObject best = null;
            int bestScore = int.MinValue;
            int bestDistance = int.MaxValue;

            for (int c = 0; c < candidates.Count; c++)
            {
                var (candGo, idx) = candidates[c];
                int score = 0;
                var comps = candGo.GetComponents<Component>();
                for (int k = 0; k < comps.Length; k++)
                {
                    var comp = comps[k];
                    if (comp == null || comp is Transform) continue;
                    string tn = ObjectRefResolver.GetPortableTypeName(comp.GetType());
                    if (expectedTypes != null && expectedTypes.Contains(tn))
                        score += 2;
                    else
                        score -= 1;
                }

                int dist = preferredSiblingIndex >= 0 ? Mathf.Abs(idx - preferredSiblingIndex) : idx;
                if (score > bestScore || (score == bestScore && dist < bestDistance))
                {
                    bestScore = score;
                    bestDistance = dist;
                    best = candGo;
                }
            }

            return best;
        }

        private static GameObject LoadPrefabAssetByGuid(string prefabAssetGuid)
        {
            if (string.IsNullOrEmpty(prefabAssetGuid)) return null;
            string prefabPath = AssetDatabase.GUIDToAssetPath(prefabAssetGuid);
            if (string.IsNullOrEmpty(prefabPath)) return null;
            return AssetDatabase.LoadAssetAtPath<GameObject>(prefabPath);
        }

        private static bool IsMatchingPrefabInstanceRoot(GameObject go, string expectedPrefabGuid)
        {
            if (go == null || string.IsNullOrEmpty(expectedPrefabGuid)) return false;
            if (!PrefabUtility.IsAnyPrefabInstanceRoot(go)) return false;
            string prefabPath = PrefabUtility.GetPrefabAssetPathOfNearestInstanceRoot(go);
            if (string.IsNullOrEmpty(prefabPath)) return false;
            string guid = AssetDatabase.AssetPathToGUID(prefabPath);
            return string.Equals(guid, expectedPrefabGuid, StringComparison.OrdinalIgnoreCase);
        }

        private GameObject FindUnboundRootMatch(
            string targetName,
            string expectedPrefabGuid,
            bool localPrefabExists,
            int preferredSiblingIndex,
            List<ComponentSnapshot> expectedComponents)
        {
            if (string.IsNullOrEmpty(targetName)) return null;
            var scene = SceneManager.GetActiveScene();
            if (!scene.IsValid() || !scene.isLoaded) return null;

            var roots = scene.GetRootGameObjects();
            var candidates = new List<(GameObject go, int idx)>(4);
            for (int i = 0; i < roots.Length; i++)
            {
                var root = roots[i];
                if (root == null || NetIdRegistry.ShouldIgnore(root)) continue;
                if (root.name != targetName) continue;
                if (_registry.TryGetNetId(root, out _)) continue;

                // Never match a plain non-prefab root when a matching Prefab Asset is available locally,
                // and never match a Prefab Instance root when the remote object is a non-prefab object.
                if (localPrefabExists)
                {
                    if (!IsMatchingPrefabInstanceRoot(root, expectedPrefabGuid))
                        continue;
                }
                else if (string.IsNullOrEmpty(expectedPrefabGuid) && PrefabUtility.IsAnyPrefabInstanceRoot(root))
                {
                    continue;
                }

                candidates.Add((root, i));
            }

            if (candidates.Count == 0) return null;
            if (candidates.Count == 1) return candidates[0].go;

            return PickBestCandidate(candidates, preferredSiblingIndex, expectedComponents);
        }

        private static GameObject PickBestCandidate(
            List<(GameObject go, int idx)> candidates,
            int preferredSiblingIndex,
            List<ComponentSnapshot> expectedComponents)
        {
            HashSet<string> expectedTypes = null;
            if (expectedComponents != null && expectedComponents.Count > 0)
            {
                expectedTypes = new HashSet<string>(StringComparer.Ordinal);
                for (int i = 0; i < expectedComponents.Count; i++)
                {
                    if (!string.IsNullOrEmpty(expectedComponents[i].typeName))
                        expectedTypes.Add(expectedComponents[i].typeName);
                }
            }

            GameObject best = null;
            int bestScore = int.MinValue;
            int bestDistance = int.MaxValue;

            for (int c = 0; c < candidates.Count; c++)
            {
                var (candGo, idx) = candidates[c];
                int score = 0;
                var comps = candGo.GetComponents<Component>();
                for (int k = 0; k < comps.Length; k++)
                {
                    var comp = comps[k];
                    if (comp == null || comp is Transform) continue;
                    string tn = ObjectRefResolver.GetPortableTypeName(comp.GetType());
                    if (expectedTypes != null && expectedTypes.Contains(tn))
                        score += 2;
                    else
                        score -= 1;
                }

                int dist = preferredSiblingIndex >= 0 ? Mathf.Abs(idx - preferredSiblingIndex) : idx;
                if (score > bestScore || (score == bestScore && dist < bestDistance))
                {
                    bestScore = score;
                    bestDistance = dist;
                    best = candGo;
                }
            }

            return best;
        }

        private static bool IsRequiredByAnotherComponent(GameObject go, Component target)
        {
            if (go == null || target == null) return false;
            var targetType = target.GetType();
            var all = go.GetComponents<Component>();
            for (int i = 0; i < all.Length; i++)
            {
                var other = all[i];
                if (other == null || other == target) continue;
                var attrs = other.GetType().GetCustomAttributes(typeof(RequireComponent), inherit: true);
                for (int a = 0; a < attrs.Length; a++)
                {
                    var req = attrs[a] as RequireComponent;
                    if (req == null) continue;
                    if ((req.m_Type0 != null && req.m_Type0.IsAssignableFrom(targetType)) ||
                        (req.m_Type1 != null && req.m_Type1.IsAssignableFrom(targetType)) ||
                        (req.m_Type2 != null && req.m_Type2.IsAssignableFrom(targetType)))
                    {
                        return true;
                    }
                }
            }
            return false;
        }

        private static void TrySetTagSafe(GameObject go, string tag)
        {
            if (string.IsNullOrEmpty(tag) || go.tag == tag) return;
            try { go.tag = tag; } catch { /* Tag might not exist in Guest's TagManager */ }
        }
    }
}
