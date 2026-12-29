using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Universal SerializedObject / SerializedProperty diff & patch engine.
    /// Supports VRChat PhysBones, Contacts, AvatarDescriptor, SkinnedMeshRenderer BlendShapes,
    /// Modular Avatar, VRCFury, Constraints, Lights, and any custom MonoBehaviour.
    /// </summary>
    public sealed class PropertySyncHandler
    {
        private readonly NetIdRegistry _registry;
        private readonly ObjectRefResolver _refResolver;
        private readonly Action<string, object> _sendMutation;

        // Per-component property snapshot cache keyed by InstanceID -> (propertyPath -> PropertyValueDto)
        private readonly Dictionary<int, Dictionary<string, PropertyValueDto>> _cache =
            new Dictionary<int, Dictionary<string, PropertyValueDto>>(256);

        private readonly HashSet<int> _dirtyComponents = new HashSet<int>();
        private double _lastFlushTime;
        private const double FlushIntervalSec = 0.05; // 20 Hz max flush for continuous Inspector drags

        private static readonly HashSet<string> IgnoredPaths = new HashSet<string>
        {
            "m_ObjectHideFlags",
            "m_CorrespondingSourceObject",
            "m_PrefabInstance",
            "m_PrefabAsset",
            "m_GameObject",
            "m_Script",
            "m_Father",
            "m_Children",
            "m_RootOrder",
            "m_LocalPosition",
            "m_LocalRotation",
            "m_LocalScale",
            "m_LocalEulerAnglesHint",
            "m_ConstrainProportionsScale",
            "m_EditorHideFlags",
            "m_EditorClassIdentifier"
        };

        public PropertySyncHandler(NetIdRegistry registry, ObjectRefResolver refResolver, Action<string, object> sendMutation)
        {
            _registry = registry;
            _refResolver = refResolver;
            _sendMutation = sendMutation;
        }

        public void ClearCache()
        {
            _cache.Clear();
            _dirtyComponents.Clear();
        }

        public void PrimeSelectionCache()
        {
            var gos = Selection.gameObjects;
            if (gos == null) return;
            for (int i = 0; i < gos.Length; i++)
            {
                var go = gos[i];
                if (NetIdRegistry.ShouldIgnore(go)) continue;
                var comps = go.GetComponents<Component>();
                for (int c = 0; c < comps.Length; c++)
                {
                    var comp = comps[c];
                    if (comp == null || comp is Transform || NetIdRegistry.ShouldIgnoreComponent(comp)) continue;
                    int inst = comp.GetInstanceID();
                    if (!_cache.ContainsKey(inst))
                    {
                        _cache[inst] = CapturePropertyMap(comp);
                    }
                }
            }
        }

        public void MarkComponentDirty(Component comp)
        {
            if (comp == null || comp is Transform || NetIdRegistry.ShouldIgnoreComponent(comp)) return;
            _dirtyComponents.Add(comp.GetInstanceID());
        }

        public void OnUndoPostprocess(UndoPropertyModification[] modifications)
        {
            if (EchoGuard.IsApplyingRemote || !CollabSettings.SyncProperties || modifications == null)
                return;

            for (int i = 0; i < modifications.Length; i++)
            {
                var target = modifications[i].currentValue?.target;
                if (target is Component comp && !(comp is Transform) && !NetIdRegistry.ShouldIgnoreComponent(comp))
                {
                    _dirtyComponents.Add(comp.GetInstanceID());
                }
            }
        }

        public void Tick(double editorTime)
        {
            if (EchoGuard.IsApplyingRemote || !CollabSettings.SyncProperties)
                return;

            if (_dirtyComponents.Count == 0)
                return;

            if (editorTime - _lastFlushTime < FlushIntervalSec)
                return;

            _lastFlushTime = editorTime;

            var toProcess = new List<int>(_dirtyComponents);
            _dirtyComponents.Clear();

            for (int i = 0; i < toProcess.Count; i++)
            {
                var obj = EditorUtility.InstanceIDToObject(toProcess[i]);
                if (obj is Component comp && !(comp is Transform) && !NetIdRegistry.ShouldIgnoreComponent(comp))
                {
                    DiffAndBroadcastComponent(comp);
                }
            }
        }

        public void RefreshBaseline(Component comp)
        {
            if (comp == null || comp is Transform) return;
            _cache[comp.GetInstanceID()] = CapturePropertyMap(comp);
        }

        public List<PropertyValueDto> CaptureAllProperties(Component comp)
        {
            var map = CapturePropertyMap(comp);
            _cache[comp.GetInstanceID()] = map;
            return new List<PropertyValueDto>(map.Values);
        }

        private void DiffAndBroadcastComponent(Component comp)
        {
            int inst = comp.GetInstanceID();
            var current = CapturePropertyMap(comp);

            if (!_cache.TryGetValue(inst, out var prev))
            {
                // First time seeing this component during session: cache baseline and send all props
                // if this was an active edit so remote catches up even if baseline wasn't primed.
                _cache[inst] = current;
                if (current.Count > 0)
                {
                    SendPatch(comp, new List<PropertyValueDto>(current.Values));
                }
                return;
            }

            var changes = new List<PropertyValueDto>();
            foreach (var kv in current)
            {
                if (!prev.TryGetValue(kv.Key, out var oldVal) || !kv.Value.ValueEquals(oldVal))
                {
                    changes.Add(kv.Value);
                }
            }

            _cache[inst] = current;

            if (changes.Count > 0)
            {
                SendPatch(comp, changes);
            }
        }

        private void SendPatch(Component comp, List<PropertyValueDto> changes)
        {
            var targetDto = _refResolver.ToDto(comp);
            if (targetDto.kind == "none") return;

            var patch = new PropertyPatchPayload
            {
                target = targetDto,
                componentType = ObjectRefResolver.GetPortableTypeName(comp.GetType()),
                changes = changes
            };
            _sendMutation?.Invoke(MessageTypes.PropertyPatch, patch);
        }

        public void ApplyRemotePatch(PropertyPatchPayload patch)
        {
            if (patch == null || patch.target == null || patch.changes == null || patch.changes.Count == 0)
                return;

            var targetObj = _refResolver.Resolve(patch.target);
            if (targetObj == null) return;

            ApplyPropertiesToObject(targetObj, patch.changes);

            if (targetObj is Component comp)
            {
                RefreshBaseline(comp);
            }
        }

        public void ApplyPropertiesToObject(UnityEngine.Object targetObj, List<PropertyValueDto> props)
        {
            if (targetObj == null || props == null || props.Count == 0) return;

            using (EchoGuard.BeginRemoteApply())
            {
                var so = new SerializedObject(targetObj);
                so.UpdateIfRequiredOrScript();

                bool anyApplied = false;

                // Pass 1: apply ArraySize changes first so child array element paths exist!
                for (int i = 0; i < props.Count; i++)
                {
                    var dto = props[i];
                    if (dto.valueType != "ArraySize") continue;
                    var sp = so.FindProperty(dto.path);
                    if (sp != null && sp.propertyType == SerializedPropertyType.ArraySize)
                    {
                        int desired = Mathf.Max(0, dto.intVal);
                        if (sp.intValue != desired)
                        {
                            sp.intValue = desired;
                            anyApplied = true;
                        }
                    }
                }

                // Pass 2: apply value and reference properties
                if (props.Count <= 24)
                {
                    // Fast direct lookup for small live Inspector diffs
                    for (int i = 0; i < props.Count; i++)
                    {
                        var dto = props[i];
                        if (dto.valueType == "ArraySize") continue;
                        var sp = so.FindProperty(dto.path);
                        if (sp == null) continue;

                        if (!PropertyAlreadyMatches(sp, dto) && WriteSerializedProperty(sp, dto))
                        {
                            anyApplied = true;
                        }
                    }
                }
                else
                {
                    // Single O(N) linear iterator pass for large scene snapshots (e.g. ParticleSystem, SMR, PhysBone)
                    var lookup = new Dictionary<string, PropertyValueDto>(props.Count, StringComparer.Ordinal);
                    for (int i = 0; i < props.Count; i++)
                    {
                        var dto = props[i];
                        if (dto != null && dto.valueType != "ArraySize" && !string.IsNullOrEmpty(dto.path))
                            lookup[dto.path] = dto;
                    }

                    int remaining = lookup.Count;
                    if (remaining > 0)
                    {
                        var iter = so.GetIterator();
                        bool enterChildren = true;
                        int safetyLimit = 16384;

                        while (remaining > 0 && iter.Next(enterChildren) && safetyLimit-- > 0)
                        {
                            enterChildren = true;
                            string path = iter.propertyPath;
                            if (IsIgnoredPath(path))
                            {
                                enterChildren = false;
                                continue;
                            }
                            if (iter.propertyType == SerializedPropertyType.String)
                                enterChildren = false;
                            if (iter.isArray && iter.propertyType != SerializedPropertyType.String && iter.arraySize > 1024)
                            {
                                enterChildren = false;
                                continue;
                            }

                            if (lookup.TryGetValue(path, out var dto))
                            {
                                remaining--;
                                if (!PropertyAlreadyMatches(iter, dto) && WriteSerializedProperty(iter, dto))
                                {
                                    anyApplied = true;
                                }
                                if (iter.propertyType != SerializedPropertyType.Generic)
                                    enterChildren = false;
                            }
                            else if (iter.propertyType != SerializedPropertyType.Generic)
                            {
                                enterChildren = false;
                            }
                        }
                    }
                }

                if (anyApplied)
                {
                    so.ApplyModifiedPropertiesWithoutUndo();
                    if (PrefabUtility.IsPartOfPrefabInstance(targetObj))
                    {
                        PrefabUtility.RecordPrefabInstancePropertyModifications(targetObj);
                    }
                    EditorUtility.SetDirty(targetObj);
                    SceneView.RepaintAll();
                }
            }
        }

        private bool PropertyAlreadyMatches(SerializedProperty sp, PropertyValueDto dto)
        {
            return TryReadSerializedProperty(sp, out var current) && current != null && current.ValueEquals(dto);
        }

        private Dictionary<string, PropertyValueDto> CapturePropertyMap(UnityEngine.Object obj)
        {
            var result = new Dictionary<string, PropertyValueDto>(64);
            if (obj == null) return result;

            bool isParticleSystem = obj is ParticleSystem;
            var so = new SerializedObject(obj);
            so.UpdateIfRequiredOrScript();

            var iter = so.GetIterator();
            bool enterChildren = true;
            int safetyLimit = 16384;

            while (iter.Next(enterChildren) && safetyLimit-- > 0)
            {
                enterChildren = true;
                string path = iter.propertyPath;

                if (IsIgnoredPath(path))
                {
                    enterChildren = false;
                    continue;
                }

                // Skip disabled ParticleSystem sub-modules (saves ~3,500 unused curve/gradient props per ParticleSystem)
                if (isParticleSystem && iter.depth == 0 && iter.propertyType == SerializedPropertyType.Generic && path.EndsWith("Module", StringComparison.Ordinal))
                {
                    var enabledProp = iter.FindPropertyRelative("enabled");
                    if (enabledProp != null && enabledProp.propertyType == SerializedPropertyType.Boolean && !enabledProp.boolValue)
                    {
                        string enPath = enabledProp.propertyPath;
                        result[enPath] = new PropertyValueDto { path = enPath, valueType = "Bool", boolVal = false };
                        enterChildren = false;
                        continue;
                    }
                }

                // Avoid recursing into string's char array
                if (iter.propertyType == SerializedPropertyType.String)
                {
                    enterChildren = false;
                }

                // Cap massive arrays (e.g. huge baked mesh/weight buffers) to avoid bloating JSON
                if (iter.isArray && iter.propertyType != SerializedPropertyType.String && iter.arraySize > 1024)
                {
                    enterChildren = false;
                    continue;
                }

                if (TryReadSerializedProperty(iter, out var dto))
                {
                    result[path] = dto;
                    // Leaf types don't need child traversal
                    if (iter.propertyType != SerializedPropertyType.Generic)
                    {
                        enterChildren = false;
                    }
                }
            }

            return result;
        }

        private static bool IsIgnoredPath(string path)
        {
            if (string.IsNullOrEmpty(path)) return true;
            int dot = path.IndexOf('.');
            string root = dot >= 0 ? path.Substring(0, dot) : path;
            return IgnoredPaths.Contains(root);
        }

        private bool TryReadSerializedProperty(SerializedProperty sp, out PropertyValueDto dto)
        {
            dto = null;
            switch (sp.propertyType)
            {
                case SerializedPropertyType.Float:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Float", floatVal = sp.floatValue };
                    return true;
                case SerializedPropertyType.Integer:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Int", intVal = sp.intValue };
                    return true;
                case SerializedPropertyType.LayerMask:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "LayerMask", intVal = sp.intValue };
                    return true;
                case SerializedPropertyType.Boolean:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Bool", boolVal = sp.boolValue };
                    return true;
                case SerializedPropertyType.String:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "String", strVal = sp.stringValue ?? "" };
                    return true;
                case SerializedPropertyType.Enum:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Enum", intVal = sp.enumValueIndex };
                    return true;
                case SerializedPropertyType.ArraySize:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "ArraySize", intVal = sp.intValue };
                    return true;
                case SerializedPropertyType.Color:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Color", vecVal = ProtoMath.ToArray(sp.colorValue) };
                    return true;
                case SerializedPropertyType.Vector2:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Vector2", vecVal = new[] { sp.vector2Value.x, sp.vector2Value.y, 0f, 0f } };
                    return true;
                case SerializedPropertyType.Vector3:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Vector3", vecVal = new[] { sp.vector3Value.x, sp.vector3Value.y, sp.vector3Value.z, 0f } };
                    return true;
                case SerializedPropertyType.Vector4:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Vector4", vecVal = ProtoMath.ToArray(sp.vector4Value) };
                    return true;
                case SerializedPropertyType.Quaternion:
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Quaternion", vecVal = ProtoMath.ToArray(sp.quaternionValue) };
                    return true;
                case SerializedPropertyType.Rect:
                    var r = sp.rectValue;
                    dto = new PropertyValueDto { path = sp.propertyPath, valueType = "Rect", vecVal = new[] { r.x, r.y, r.width, r.height } };
                    return true;
                case SerializedPropertyType.Bounds:
                    var b = sp.boundsValue;
                    dto = new PropertyValueDto
                    {
                        path = sp.propertyPath,
                        valueType = "Bounds",
                        vecVal = new[] { b.center.x, b.center.y, b.center.z, 0f },
                        vecVal2 = new[] { b.extents.x, b.extents.y, b.extents.z, 0f }
                    };
                    return true;
                case SerializedPropertyType.ObjectReference:
                    dto = new PropertyValueDto
                    {
                        path = sp.propertyPath,
                        valueType = "ObjectRef",
                        refVal = _refResolver.ToDto(sp.objectReferenceValue)
                    };
                    return true;
                default:
                    return false;
            }
        }

        private bool WriteSerializedProperty(SerializedProperty sp, PropertyValueDto dto)
        {
            switch (dto.valueType)
            {
                case "Float":
                    if (sp.propertyType != SerializedPropertyType.Float) return false;
                    sp.floatValue = dto.floatVal;
                    return true;
                case "Int":
                    if (sp.propertyType != SerializedPropertyType.Integer) return false;
                    if (sp.numericType == SerializedPropertyNumericType.UInt32)
                        sp.uintValue = unchecked((uint)dto.intVal);
                    else
                        sp.intValue = dto.intVal;
                    return true;
                case "LayerMask":
                    if (sp.propertyType != SerializedPropertyType.LayerMask) return false;
                    sp.intValue = dto.intVal;
                    return true;
                case "Bool":
                    if (sp.propertyType != SerializedPropertyType.Boolean) return false;
                    sp.boolValue = dto.boolVal;
                    return true;
                case "String":
                    if (sp.propertyType != SerializedPropertyType.String) return false;
                    sp.stringValue = dto.strVal ?? "";
                    return true;
                case "Enum":
                    if (sp.propertyType != SerializedPropertyType.Enum) return false;
                    sp.enumValueIndex = dto.intVal;
                    return true;
                case "Color":
                    if (sp.propertyType != SerializedPropertyType.Color) return false;
                    sp.colorValue = ProtoMath.ToColor(dto.vecVal);
                    return true;
                case "Vector2":
                    if (sp.propertyType != SerializedPropertyType.Vector2) return false;
                    sp.vector2Value = ProtoMath.ToVector2(dto.vecVal);
                    return true;
                case "Vector3":
                    if (sp.propertyType != SerializedPropertyType.Vector3) return false;
                    sp.vector3Value = ProtoMath.ToVector3(dto.vecVal);
                    return true;
                case "Vector4":
                    if (sp.propertyType != SerializedPropertyType.Vector4) return false;
                    sp.vector4Value = ProtoMath.ToVector4(dto.vecVal);
                    return true;
                case "Quaternion":
                    if (sp.propertyType != SerializedPropertyType.Quaternion) return false;
                    sp.quaternionValue = ProtoMath.ToQuaternion(dto.vecVal);
                    return true;
                case "Rect":
                    if (sp.propertyType != SerializedPropertyType.Rect || dto.vecVal == null || dto.vecVal.Length < 4) return false;
                    sp.rectValue = new Rect(dto.vecVal[0], dto.vecVal[1], dto.vecVal[2], dto.vecVal[3]);
                    return true;
                case "Bounds":
                    if (sp.propertyType != SerializedPropertyType.Bounds) return false;
                    sp.boundsValue = new Bounds(ProtoMath.ToVector3(dto.vecVal), ProtoMath.ToVector3(dto.vecVal2) * 2f);
                    return true;
                case "ObjectRef":
                    if (sp.propertyType != SerializedPropertyType.ObjectReference) return false;
                    sp.objectReferenceValue = _refResolver.Resolve(dto.refVal);
                    return true;
                default:
                    return false;
            }
        }
    }
}
