using System;
using System.Collections.Generic;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Core
{
    /// <summary>
    /// Converts UnityEngine.Object references (Scene GameObjects, Scene Components, Assets & Sub-Assets)
    /// into portable ObjectRefDto instances and resolves them back on remote machines.
    /// </summary>
    public sealed class ObjectRefResolver
    {
        private readonly NetIdRegistry _registry;
        private static readonly Dictionary<string, Type> TypeCache = new Dictionary<string, Type>(128);

        public ObjectRefResolver(NetIdRegistry registry)
        {
            _registry = registry;
        }

        public ObjectRefDto ToDto(UnityEngine.Object obj)
        {
            if (obj == null)
            {
                return new ObjectRefDto { kind = "none" };
            }

            if (EditorUtility.IsPersistent(obj))
            {
                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(obj, out string guid, out long localId))
                {
                    return new ObjectRefDto
                    {
                        kind = "asset",
                        assetGuid = guid ?? "",
                        localFileId = localId
                    };
                }
            }

            if (obj is GameObject go)
            {
                if (NetIdRegistry.ShouldIgnore(go))
                    return new ObjectRefDto { kind = "none" };
                return new ObjectRefDto
                {
                    kind = "scene_go",
                    netId = _registry.GetOrCreateNetId(go)
                };
            }

            if (obj is Component comp)
            {
                if (NetIdRegistry.ShouldIgnoreComponent(comp))
                    return new ObjectRefDto { kind = "none" };
                return new ObjectRefDto
                {
                    kind = "scene_comp",
                    netId = _registry.GetOrCreateNetId(comp)
                };
            }

            return new ObjectRefDto { kind = "none" };
        }

        public UnityEngine.Object Resolve(ObjectRefDto dto)
        {
            if (dto == null || string.IsNullOrEmpty(dto.kind) || dto.kind == "none")
                return null;

            switch (dto.kind)
            {
                case "scene_go":
                    return _registry.GetGameObject(dto.netId);

                case "scene_comp":
                    return _registry.GetComponent(dto.netId);

                case "asset":
                    return ResolveAsset(dto.assetGuid, dto.localFileId);

                default:
                    return null;
            }
        }

        public static UnityEngine.Object ResolveAsset(string assetGuid, long localFileId)
        {
            if (string.IsNullOrEmpty(assetGuid)) return null;

            string path = AssetDatabase.GUIDToAssetPath(assetGuid);
            if (string.IsNullOrEmpty(path)) return null;

            var main = AssetDatabase.LoadMainAssetAtPath(path);
            if (localFileId == 0)
                return main;

            if (main != null && AssetDatabase.TryGetGUIDAndLocalFileIdentifier(main, out _, out long mainLocalId) && mainLocalId == localFileId)
                return main;

            // Sub-asset lookup (e.g., Mesh/AnimationClip inside FBX, Sprite inside PNG)
            var all = AssetDatabase.LoadAllAssetsAtPath(path);
            for (int i = 0; i < all.Length; i++)
            {
                var sub = all[i];
                if (sub == null) continue;
                if (AssetDatabase.TryGetGUIDAndLocalFileIdentifier(sub, out _, out long subId) && subId == localFileId)
                    return sub;
            }

            return main;
        }

        public static string GetPortableTypeName(Type type)
        {
            if (type == null) return "";
            var asmName = type.Assembly.GetName().Name;
            return $"{type.FullName}, {asmName}";
        }

        public static Type ResolveComponentType(string typeName)
        {
            if (string.IsNullOrEmpty(typeName)) return null;
            if (TypeCache.TryGetValue(typeName, out var cached)) return cached;

            var type = Type.GetType(typeName, false);
            if (type == null)
            {
                // Fallback: search by FullName across all loaded assemblies (handles minor VRC SDK / MA assembly renames)
                string fullNameOnly = typeName;
                int commaIdx = typeName.IndexOf(',');
                if (commaIdx > 0)
                    fullNameOnly = typeName.Substring(0, commaIdx).Trim();

                var assemblies = AppDomain.CurrentDomain.GetAssemblies();
                for (int i = 0; i < assemblies.Length; i++)
                {
                    type = assemblies[i].GetType(fullNameOnly, false);
                    if (type != null) break;
                }
            }

            if (type != null)
                TypeCache[typeName] = type;

            return type;
        }
    }
}
