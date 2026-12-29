using System;
using System.Collections.Generic;
using System.IO;
using UnityEngine;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Strict security allowlist for VRChat avatar asset synchronization.
    /// Prevents RCE via Unity auto-compilation by strictly blocking .cs, .dll, .exe, .asmdef, and path traversal.
    /// </summary>
    public static class AssetSecurityPolicy
    {
        private static readonly HashSet<string> AllowedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            // Materials & GPU Shaders (safe non-C# shader/graph assets; .cs/.dll/.exe remain strictly blocked)
            ".mat", ".physicmaterial", ".physicsmaterial2d", ".guiskin", ".flare",
            ".shader", ".cginc", ".hlsl", ".glslinc", ".shadergraph", ".shadersubgraph", ".compute", ".raytrace",
            // Textures & Images
            ".png", ".jpg", ".jpeg", ".tga", ".psd", ".psb", ".tif", ".tiff", ".exr", ".hdr", ".bmp", ".gif", ".webp",
            ".cubemap", ".rendertexture", ".ies", ".dds", ".ktx", ".ktx2",
            // 3D Models & Meshes (including VRCQuestTools .vqtmesh)
            ".fbx", ".obj", ".dae", ".mesh", ".vqtmesh", ".prefab", ".glb", ".gltf", ".blend", ".3ds", ".dxf", ".vrm",
            // Animations, Controllers, VRChat ScriptableObject & Data Assets
            ".anim", ".controller", ".overridecontroller", ".mask", ".asset", ".playable", ".signal", ".lighting",
            ".json", ".txt", ".bytes", ".yaml", ".yml", ".xml", ".csv",
            // Audio
            ".wav", ".ogg", ".mp3", ".aif", ".aiff", ".flac",
            // Fonts
            ".ttf", ".otf", ".fontsettings"
        };

        private static readonly HashSet<string> BlockedExtensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ".cs", ".dll", ".exe", ".so", ".dylib", ".bundle", ".pdb", ".mdb",
            ".asmdef", ".asmref", ".rsp", ".props", ".targets", ".csproj", ".sln",
            ".sh", ".bash", ".zsh", ".bat", ".cmd", ".ps1", ".vbs", ".js", ".ts", ".py", ".rb", ".pl",
            ".unitypackage", ".jar", ".aar", ".framework", ".plugin"
        };

        public static string NormalizeAssetPath(string assetPath)
        {
            if (string.IsNullOrWhiteSpace(assetPath)) return "";
            string normalized = assetPath.Replace('\\', '/').Trim();
            while (normalized.StartsWith("./", StringComparison.Ordinal))
                normalized = normalized.Substring(2);
            return normalized;
        }

        public static bool IsAllowedAssetPath(string assetPath, out string reason)
        {
            reason = "";
            string p = NormalizeAssetPath(assetPath);
            if (string.IsNullOrEmpty(p))
            {
                reason = "Empty path";
                return false;
            }

            if (!p.StartsWith("Assets/", StringComparison.Ordinal))
            {
                reason = "Only paths inside Assets/ are allowed";
                return false;
            }

            if (p.Contains("..") || p.Contains(":") || p.StartsWith("/", StringComparison.Ordinal) || p.IndexOf('\0') >= 0)
            {
                reason = "Invalid path traversal or control characters";
                return false;
            }

            // Never sync editor-only folders or hidden dotfiles
            string[] segments = p.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                string seg = segments[i];
                if (string.IsNullOrEmpty(seg) || seg == "." || seg == "..")
                {
                    reason = "Invalid path segment";
                    return false;
                }
                if (seg.StartsWith(".", StringComparison.Ordinal))
                {
                    reason = "Hidden files/folders are blocked";
                    return false;
                }
                if (string.Equals(seg, "Editor", StringComparison.OrdinalIgnoreCase))
                {
                    reason = "Editor/ folders are blocked for security";
                    return false;
                }
            }

            string ext = Path.GetExtension(p);
            if (string.IsNullOrEmpty(ext))
            {
                reason = "No file extension";
                return false;
            }

            if (BlockedExtensions.Contains(ext))
            {
                reason = $"Blocked executable/script extension '{ext}'";
                return false;
            }

            if (!AllowedExtensions.Contains(ext))
            {
                reason = $"Extension '{ext}' is not in the safe avatar asset allowlist";
                return false;
            }

            return true;
        }

        /// <summary>
        /// Safely converts a validated "Assets/..." relative path to an absolute filesystem path
        /// guaranteed to stay strictly inside Application.dataPath.
        /// </summary>
        public static bool TryResolveAbsolutePath(string assetPath, out string fullPath)
        {
            fullPath = "";
            if (!IsAllowedAssetPath(assetPath, out _)) return false;

            try
            {
                string normalized = NormalizeAssetPath(assetPath);
                string subPath = normalized.Substring("Assets/".Length);
                string assetsRoot = Path.GetFullPath(Application.dataPath);
                string candidate = Path.GetFullPath(Path.Combine(assetsRoot, subPath));

                string rootWithSep = assetsRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                    ? assetsRoot
                    : assetsRoot + Path.DirectorySeparatorChar;

                var comparison = Application.platform == RuntimePlatform.WindowsEditor
                    ? StringComparison.OrdinalIgnoreCase
                    : StringComparison.Ordinal;

                if (!candidate.StartsWith(rootWithSep, comparison))
                    return false;

                fullPath = candidate;
                return true;
            }
            catch
            {
                fullPath = "";
                return false;
            }
        }

        public static bool IsValidSha256(string sha)
        {
            if (string.IsNullOrEmpty(sha) || sha.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = sha[i];
                bool ok = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f');
                if (!ok) return false;
            }
            return true;
        }
    }
}
