using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    public enum VpmIssueSeverity
    {
        Warning,
        Error
    }

    public sealed class VpmCompatibilityIssue
    {
        public VpmIssueSeverity Severity;
        public string Title;
        public string Detail;
    }

    /// <summary>
    /// Reads local VPM (Packages/vpm-manifest.json) + detected VRChat shaders (lilToon, Poiyomi)
    /// and compares against remote collaborators' manifests to surface missing SDKs/shaders immediately.
    /// </summary>
    public sealed class VpmCompatibilityChecker
    {
        private static readonly string[] KeyShadersToProbe =
        {
            "lilToon",
            "Hidden/lilToonTransparent",
            "Hidden/lilToonOutline",
            ".poiyomi/Poiyomi Toon",
            ".poiyomi/Poiyomi Pro",
            "Standard"
        };

        private static readonly Regex LockedEntryRegex = new Regex(
            "\"([a-zA-Z0-9_.\\-]+)\"\\s*:\\s*\\{\\s*\"version\"\\s*:\\s*\"([^\"]+)\"",
            RegexOptions.Compiled | RegexOptions.Singleline);

        private static readonly Regex UpmEntryRegex = new Regex(
            "\"([a-zA-Z0-9_.\\-]+)\"\\s*:\\s*\"([^\"]+)\"",
            RegexOptions.Compiled);

        private readonly Dictionary<string, VpmManifestPayload> _remoteManifests = new Dictionary<string, VpmManifestPayload>();
        private readonly List<VpmCompatibilityIssue> _issues = new List<VpmCompatibilityIssue>();

        public VpmManifestPayload LocalManifest { get; private set; }
        public IReadOnlyList<VpmCompatibilityIssue> Issues => _issues;
        public bool HasCheckedRemote => _remoteManifests.Count > 0;

        public void Clear()
        {
            _remoteManifests.Clear();
            _issues.Clear();
        }

        public void RemovePeer(string peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return;
            if (_remoteManifests.Remove(peerId))
            {
                RecomputeIssues();
            }
        }

        public VpmManifestPayload CollectLocalManifest(string peerId)
        {
            var manifest = new VpmManifestPayload
            {
                peerId = peerId ?? "",
                unityVersion = Application.unityVersion
            };

            var packages = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));

            // 1. Parse Packages/vpm-manifest.json (VCC / ALCOM packages: VRCSDK, lilToon, Poiyomi, Modular Avatar, VRCFury, NDMF, etc.)
            string vpmPath = Path.Combine(projectRoot, "Packages", "vpm-manifest.json");
            if (File.Exists(vpmPath))
            {
                try
                {
                    string json = File.ReadAllText(vpmPath);
                    ParseVpmManifestPackages(json, packages);
                }
                catch { }
            }

            // 2. Also scan installed package.json folders directly under Packages/ as fallback (covers manually installed VPM/UPM folders)
            string packagesDir = Path.Combine(projectRoot, "Packages");
            if (Directory.Exists(packagesDir))
            {
                try
                {
                    foreach (var dir in Directory.GetDirectories(packagesDir))
                    {
                        string pkgJson = Path.Combine(dir, "package.json");
                        if (!File.Exists(pkgJson)) continue;
                        try
                        {
                            string text = File.ReadAllText(pkgJson);
                            var info = JsonUtility.FromJson<VpmPackageDto>(text);
                            if (info != null && !string.IsNullOrEmpty(info.name) && !packages.ContainsKey(info.name))
                            {
                                packages[info.name] = info.version ?? "";
                            }
                        }
                        catch { }
                    }
                }
                catch { }
            }

            foreach (var kv in packages)
            {
                manifest.packages.Add(new VpmPackageDto { name = kv.Key, version = kv.Value });
            }
            manifest.packages.Sort((a, b) => string.Compare(a.name, b.name, StringComparison.OrdinalIgnoreCase));

            // 3. Probe installed shaders directly (catches Poiyomi/lilToon installed in Assets/ instead of Packages/)
            for (int i = 0; i < KeyShadersToProbe.Length; i++)
            {
                string shaderName = KeyShadersToProbe[i];
                if (Shader.Find(shaderName) != null)
                {
                    manifest.detectedShaders.Add(shaderName);
                }
            }

            LocalManifest = manifest;
            return manifest;
        }

        public void OnRemoteManifest(VpmManifestPayload remote, string fallbackPeerId, string peerName, bool isRemoteHost)
        {
            if (remote == null) return;
            string pid = !string.IsNullOrEmpty(remote.peerId) ? remote.peerId : fallbackPeerId;
            if (string.IsNullOrEmpty(pid)) return;

            remote.peerId = pid;
            _remoteManifests[pid] = remote;
            RecomputeIssues(isRemoteHost ? pid : null, peerName);
        }

        private void RecomputeIssues(string preferredHostPeerId = null, string peerLabel = null)
        {
            _issues.Clear();
            if (LocalManifest == null || _remoteManifests.Count == 0) return;

            var localPkgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (LocalManifest.packages != null)
            {
                foreach (var p in LocalManifest.packages)
                    localPkgs[p.name] = p.version ?? "";
            }
            var localShaders = new HashSet<string>(LocalManifest.detectedShaders ?? new List<string>(), StringComparer.Ordinal);

            foreach (var kv in _remoteManifests)
            {
                var remote = kv.Value;
                string who = !string.IsNullOrEmpty(peerLabel) && kv.Key == preferredHostPeerId ? peerLabel : kv.Key;

                if (!string.IsNullOrEmpty(remote.unityVersion) && remote.unityVersion != LocalManifest.unityVersion)
                {
                    _issues.Add(new VpmCompatibilityIssue
                    {
                        Severity = VpmIssueSeverity.Warning,
                        Title = "Unity version mismatch",
                        Detail = $"Local: {LocalManifest.unityVersion}, {who}: {remote.unityVersion}"
                    });
                }

                // Check packages remote has that local is missing or has different major/minor
                if (remote.packages != null)
                {
                    foreach (var rp in remote.packages)
                    {
                        if (string.Equals(rp.name, "com.vrcnoobb.vrccollab", StringComparison.OrdinalIgnoreCase))
                            continue;

                        if (!localPkgs.TryGetValue(rp.name, out string localVer))
                        {
                            bool critical = IsCriticalVrcPackage(rp.name);
                            _issues.Add(new VpmCompatibilityIssue
                            {
                                Severity = critical ? VpmIssueSeverity.Error : VpmIssueSeverity.Warning,
                                Title = $"Missing VPM package: {rp.name}",
                                Detail = $"Remote has v{rp.version}. Install via VCC/ALCOM to avoid missing scripts or pink materials."
                            });
                        }
                        else if (!string.IsNullOrEmpty(rp.version) && !string.IsNullOrEmpty(localVer) && localVer != rp.version)
                        {
                            if (IsCriticalVrcPackage(rp.name))
                            {
                                _issues.Add(new VpmCompatibilityIssue
                                {
                                    Severity = VpmIssueSeverity.Warning,
                                    Title = $"Version diff: {rp.name}",
                                    Detail = $"Local: v{localVer} vs Remote: v{rp.version}"
                                });
                            }
                        }
                    }
                }

                // Check critical shaders (lilToon / Poiyomi)
                if (remote.detectedShaders != null)
                {
                    foreach (var s in remote.detectedShaders)
                    {
                        if (s == "Standard") continue;
                        if (!localShaders.Contains(s))
                        {
                            _issues.Add(new VpmCompatibilityIssue
                            {
                                Severity = VpmIssueSeverity.Error,
                                Title = $"Missing shader: {s}",
                                Detail = "Materials using this shader will appear pink until installed."
                            });
                        }
                    }
                }
            }
        }

        private static bool IsCriticalVrcPackage(string pkgName)
        {
            if (string.IsNullOrEmpty(pkgName)) return false;
            return pkgName.IndexOf("vrchat", StringComparison.OrdinalIgnoreCase) >= 0
                || pkgName.IndexOf("liltoon", StringComparison.OrdinalIgnoreCase) >= 0
                || pkgName.IndexOf("poiyomi", StringComparison.OrdinalIgnoreCase) >= 0
                || pkgName.IndexOf("modular-avatar", StringComparison.OrdinalIgnoreCase) >= 0
                || pkgName.IndexOf("vrcfury", StringComparison.OrdinalIgnoreCase) >= 0
                || pkgName.IndexOf("ndmf", StringComparison.OrdinalIgnoreCase) >= 0
                || pkgName.IndexOf("avatar-optimizer", StringComparison.OrdinalIgnoreCase) >= 0;
        }

        private static void ParseVpmManifestPackages(string json, Dictionary<string, string> target)
        {
            if (string.IsNullOrEmpty(json)) return;

            // Prefer "locked" section (resolved exact versions), then fall back to "dependencies"
            int lockedIdx = json.IndexOf("\"locked\"", StringComparison.Ordinal);
            if (lockedIdx >= 0)
            {
                string lockedSlice = json.Substring(lockedIdx);
                var matches = LockedEntryRegex.Matches(lockedSlice);
                for (int i = 0; i < matches.Count; i++)
                {
                    string name = matches[i].Groups[1].Value;
                    string ver = matches[i].Groups[2].Value;
                    if (!string.IsNullOrEmpty(name) && name != "dependencies" && name != "locked")
                        target[name] = ver;
                }
            }

            int depsIdx = json.IndexOf("\"dependencies\"", StringComparison.Ordinal);
            if (depsIdx >= 0)
            {
                int end = lockedIdx > depsIdx ? lockedIdx : json.Length;
                string depsSlice = json.Substring(depsIdx, end - depsIdx);
                var matches = LockedEntryRegex.Matches(depsSlice);
                for (int i = 0; i < matches.Count; i++)
                {
                    string name = matches[i].Groups[1].Value;
                    string ver = matches[i].Groups[2].Value;
                    if (!string.IsNullOrEmpty(name) && !target.ContainsKey(name))
                        target[name] = ver;
                }
            }
        }
    }
}
