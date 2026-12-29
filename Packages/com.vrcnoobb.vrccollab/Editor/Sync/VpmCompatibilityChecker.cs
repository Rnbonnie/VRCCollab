using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using UnityEngine;
using VRCCollab.Editor.Core;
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
        public string PackageId;
        public string LocalVersion;
        public string RemoteVersion;
        public bool IsVersionDiff;
        public bool IsRemoteNewer;
        public bool IsSelfPlugin;
    }

    public sealed class PeerMissingSummary
    {
        public string PeerLabel;
        public int MissingPackageCount;
        public int MissingShaderCount;
        public string PreviewNames;
    }

    public sealed class VpmInstallTarget
    {
        public string PackageId;
        public string DesiredVersion;
        public string LocalVersion;
        public string Reason;
        public bool AllowOverwrite;
    }

    /// <summary>
    /// Reads local VPM (Packages/vpm-manifest.json) + detected VRChat shaders (lilToon, Poiyomi)
    /// and compares against remote collaborators' manifests to surface missing SDKs/shaders immediately
    /// and provide exact install/update targets for VpmAutoInstaller.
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

        private readonly Dictionary<string, VpmManifestPayload> _remoteManifests = new Dictionary<string, VpmManifestPayload>();
        private readonly Dictionary<string, string> _peerLabels = new Dictionary<string, string>();
        private readonly List<VpmCompatibilityIssue> _issues = new List<VpmCompatibilityIssue>();
        private readonly List<PeerMissingSummary> _peerMissingSummaries = new List<PeerMissingSummary>();
        private readonly List<VpmInstallTarget> _missingInstallTargets = new List<VpmInstallTarget>();
        private readonly List<VpmInstallTarget> _versionDiffTargets = new List<VpmInstallTarget>();
        private readonly List<string> _remoteRepoUrls = new List<string>();

        public VpmManifestPayload LocalManifest { get; private set; }
        public IReadOnlyList<VpmCompatibilityIssue> Issues => _issues;
        public IReadOnlyList<PeerMissingSummary> PeerMissingSummaries => _peerMissingSummaries;
        public IReadOnlyList<VpmInstallTarget> MissingInstallTargets => _missingInstallTargets;
        public IReadOnlyList<VpmInstallTarget> VersionDiffTargets => _versionDiffTargets;
        public IReadOnlyList<string> RemoteRepoUrls => _remoteRepoUrls;
        public bool HasCheckedRemote => _remoteManifests.Count > 0;

        public void Clear()
        {
            _remoteManifests.Clear();
            _peerLabels.Clear();
            _issues.Clear();
            _peerMissingSummaries.Clear();
            _missingInstallTargets.Clear();
            _versionDiffTargets.Clear();
            _remoteRepoUrls.Clear();
        }

        public void RemovePeer(string peerId)
        {
            if (string.IsNullOrEmpty(peerId)) return;
            _peerLabels.Remove(peerId);
            if (_remoteManifests.Remove(peerId))
            {
                RecomputeIssues();
            }
        }

        public string GetMissingInstallSignature()
        {
            if (_missingInstallTargets.Count == 0) return "";
            var parts = new List<string>(_missingInstallTargets.Count);
            for (int i = 0; i < _missingInstallTargets.Count; i++)
            {
                var t = _missingInstallTargets[i];
                parts.Add($"{t.PackageId}@{t.DesiredVersion}");
            }
            parts.Sort(StringComparer.OrdinalIgnoreCase);
            return string.Join("|", parts);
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

            // 2b. Always record our own VRCCollab plugin version (works for UPM git/file/VPM installs)
            try
            {
                var selfPkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(VpmCompatibilityChecker).Assembly);
                if (selfPkg != null && !string.IsNullOrEmpty(selfPkg.name) && !string.IsNullOrEmpty(selfPkg.version))
                {
                    packages[selfPkg.name] = selfPkg.version;
                }
            }
            catch { }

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

            // 4. Share safe HTTPS VPM repo URLs configured in local VCC / ALCOM settings.json
            CollectLocalVccRepoUrls(manifest.vpmRepoUrls);

            LocalManifest = manifest;
            if (_remoteManifests.Count > 0)
            {
                RecomputeIssues();
            }
            return manifest;
        }

        public static void CollectLocalVccRepoUrls(List<string> target)
        {
            if (target == null) return;
            var seen = new HashSet<string>(target, StringComparer.OrdinalIgnoreCase);

            var candidates = new List<string>();
            try
            {
                string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
                if (!string.IsNullOrEmpty(localAppData))
                    candidates.Add(Path.Combine(localAppData, "VRChatCreatorCompanion", "settings.json"));
            }
            catch { }

            try
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                if (!string.IsNullOrEmpty(home))
                {
                    candidates.Add(Path.Combine(home, ".local", "share", "VRChatCreatorCompanion", "settings.json"));
                    candidates.Add(Path.Combine(home, "Library", "Application Support", "VRChatCreatorCompanion", "settings.json"));
                }
            }
            catch { }

            for (int i = 0; i < candidates.Count; i++)
            {
                string path = candidates[i];
                try
                {
                    if (string.IsNullOrEmpty(path) || !File.Exists(path)) continue;
                    string text = File.ReadAllText(path);
                    var root = MiniJson.DeserializeObject(text);
                    if (root == null) continue;
                    if (!root.TryGetValue("userRepos", out object reposObj) || !(reposObj is List<object> reposList))
                        continue;

                    for (int r = 0; r < reposList.Count && target.Count < 64; r++)
                    {
                        if (!(reposList[r] is Dictionary<string, object> repoDict)) continue;
                        if (!repoDict.TryGetValue("url", out object urlObj) || !(urlObj is string rawUrl)) continue;
                        string url = rawUrl.Trim();
                        if (!IsSafeHttpsUrl(url)) continue;
                        if (seen.Add(url))
                            target.Add(url);
                    }
                }
                catch { }
            }

            // Also include custom VPM repo URLs added inside VRCCollab UI
            try
            {
                string custom = CollabSettings.CustomVpmRepoUrls ?? "";
                if (!string.IsNullOrWhiteSpace(custom))
                {
                    string[] lines = custom.Split(new[] { '\r', '\n', ';' }, StringSplitOptions.RemoveEmptyEntries);
                    for (int i = 0; i < lines.Length && target.Count < 80; i++)
                    {
                        string url = lines[i].Trim();
                        if (IsSafeHttpsUrl(url) && seen.Add(url))
                            target.Add(url);
                    }
                }
            }
            catch { }
        }

        public static bool IsSafeHttpsUrl(string url)
        {
            if (string.IsNullOrWhiteSpace(url)) return false;
            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri)) return false;
            return string.Equals(uri.Scheme, "https", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(uri.Host);
        }

        public static bool IsIgnoredInternalPackage(string pkgName)
        {
            if (string.IsNullOrWhiteSpace(pkgName)) return true;
            if (pkgName.StartsWith("com.unity.", StringComparison.OrdinalIgnoreCase)) return true;
            if (string.Equals(pkgName, "com.vrcfury.temp", StringComparison.OrdinalIgnoreCase)) return true;
            if (pkgName.EndsWith(".temp", StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        public void OnRemoteManifest(VpmManifestPayload remote, string fallbackPeerId, string peerName, bool isRemoteHost)
        {
            if (remote == null) return;
            string pid = !string.IsNullOrEmpty(remote.peerId) ? remote.peerId : fallbackPeerId;
            if (string.IsNullOrEmpty(pid)) return;

            remote.peerId = pid;
            _remoteManifests[pid] = remote;
            _peerLabels[pid] = string.IsNullOrEmpty(peerName) ? pid : peerName;
            RecomputeIssues();
        }

        private void RecomputeIssues()
        {
            _issues.Clear();
            _peerMissingSummaries.Clear();
            _missingInstallTargets.Clear();
            _versionDiffTargets.Clear();
            _remoteRepoUrls.Clear();
            if (LocalManifest == null || _remoteManifests.Count == 0) return;

            var localPkgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (LocalManifest.packages != null)
            {
                foreach (var p in LocalManifest.packages)
                    localPkgs[p.name] = p.version ?? "";
            }
            var localShaders = new HashSet<string>(LocalManifest.detectedShaders ?? new List<string>(), StringComparer.Ordinal);
            var installTargetMap = new Dictionary<string, VpmInstallTarget>(StringComparer.OrdinalIgnoreCase);
            var versionDiffMap = new Dictionary<string, VpmInstallTarget>(StringComparer.OrdinalIgnoreCase);
            var remoteRepoSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (var kv in _remoteManifests)
            {
                var remote = kv.Value;
                string who = _peerLabels.TryGetValue(kv.Key, out var lbl) ? lbl : kv.Key;

                if (remote.vpmRepoUrls != null)
                {
                    for (int u = 0; u < remote.vpmRepoUrls.Count; u++)
                    {
                        string url = (remote.vpmRepoUrls[u] ?? "").Trim();
                        if (IsSafeHttpsUrl(url) && remoteRepoSet.Add(url))
                            _remoteRepoUrls.Add(url);
                    }
                }

                var remotePkgs = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                if (remote.packages != null)
                {
                    foreach (var rp in remote.packages)
                        remotePkgs[rp.name] = rp.version ?? "";
                }
                var remoteShaders = new HashSet<string>(remote.detectedShaders ?? new List<string>(), StringComparer.Ordinal);

                if (!string.IsNullOrEmpty(remote.unityVersion) && remote.unityVersion != LocalManifest.unityVersion)
                {
                    _issues.Add(new VpmCompatibilityIssue
                    {
                        Severity = VpmIssueSeverity.Warning,
                        Title = "Unity version mismatch",
                        Detail = $"Local: {LocalManifest.unityVersion}, {who}: {remote.unityVersion}"
                    });
                }

                // 1. Check packages remote has that local is missing or has a different version of
                foreach (var rp in remotePkgs)
                {
                    if (string.Equals(rp.Key, "com.vrcnoobb.vrccollab", StringComparison.OrdinalIgnoreCase))
                    {
                        if (localPkgs.TryGetValue(rp.Key, out string localCollabVer) &&
                            !string.IsNullOrEmpty(rp.Value) &&
                            !string.IsNullOrEmpty(localCollabVer) &&
                            localCollabVer != rp.Value)
                        {
                            bool remoteNewer = VpmAutoInstaller.CompareSemVer(rp.Value, localCollabVer) > 0;
                            _issues.Add(new VpmCompatibilityIssue
                            {
                                Severity = VpmIssueSeverity.Error,
                                Title = "VRCCollab plugin version mismatch",
                                Detail = $"Local: v{localCollabVer} vs {who}: v{rp.Value}. Update VRCCollab on both editors to prevent sync issues!",
                                PackageId = rp.Key,
                                LocalVersion = localCollabVer,
                                RemoteVersion = rp.Value,
                                IsVersionDiff = true,
                                IsRemoteNewer = remoteNewer,
                                IsSelfPlugin = true
                            });
                        }
                        continue;
                    }

                    if (IsIgnoredInternalPackage(rp.Key))
                        continue;

                    if (!localPkgs.TryGetValue(rp.Key, out string localVer))
                    {
                        bool critical = IsCriticalVrcPackage(rp.Key);
                        _issues.Add(new VpmCompatibilityIssue
                        {
                            Severity = critical ? VpmIssueSeverity.Error : VpmIssueSeverity.Warning,
                            Title = $"Missing VPM package: {rp.Key}",
                            Detail = $"{who} has v{rp.Value}. Click Install to fetch from VPM repos.",
                            PackageId = rp.Key,
                            LocalVersion = "",
                            RemoteVersion = rp.Value ?? "",
                            IsVersionDiff = false,
                            IsRemoteNewer = true
                        });

                        if (!installTargetMap.ContainsKey(rp.Key))
                        {
                            installTargetMap[rp.Key] = new VpmInstallTarget
                            {
                                PackageId = rp.Key,
                                DesiredVersion = rp.Value ?? "",
                                LocalVersion = "",
                                Reason = $"{who} has v{rp.Value}",
                                AllowOverwrite = false
                            };
                        }
                    }
                    else if (!string.IsNullOrEmpty(rp.Value) && !string.IsNullOrEmpty(localVer) && localVer != rp.Value)
                    {
                        bool remoteNewer = VpmAutoInstaller.CompareSemVer(rp.Value, localVer) > 0;
                        if (IsCriticalVrcPackage(rp.Key) || remoteNewer)
                        {
                            _issues.Add(new VpmCompatibilityIssue
                            {
                                Severity = VpmIssueSeverity.Warning,
                                Title = $"Version diff: {rp.Key}",
                                Detail = $"Local: v{localVer} vs {who}: v{rp.Value}",
                                PackageId = rp.Key,
                                LocalVersion = localVer,
                                RemoteVersion = rp.Value,
                                IsVersionDiff = true,
                                IsRemoteNewer = remoteNewer
                            });
                        }

                        if (!versionDiffMap.ContainsKey(rp.Key))
                        {
                            versionDiffMap[rp.Key] = new VpmInstallTarget
                            {
                                PackageId = rp.Key,
                                DesiredVersion = rp.Value,
                                LocalVersion = localVer,
                                Reason = $"Local v{localVer} -> {who} v{rp.Value}",
                                AllowOverwrite = true
                            };
                        }
                    }
                }

                // 2. Check critical shaders remote has that local is missing
                foreach (var s in remoteShaders)
                {
                    if (s == "Standard") continue;
                    if (!localShaders.Contains(s))
                    {
                        string mappedPkg = MapShaderToVpmPackage(s);
                        _issues.Add(new VpmCompatibilityIssue
                        {
                            Severity = VpmIssueSeverity.Error,
                            Title = $"Missing shader: {s}",
                            Detail = "Materials using this shader will appear pink until installed.",
                            PackageId = mappedPkg,
                            LocalVersion = "",
                            RemoteVersion = "",
                            IsVersionDiff = false,
                            IsRemoteNewer = true
                        });

                        if (!string.IsNullOrEmpty(mappedPkg) &&
                            !localPkgs.ContainsKey(mappedPkg) &&
                            !installTargetMap.ContainsKey(mappedPkg))
                        {
                            installTargetMap[mappedPkg] = new VpmInstallTarget
                            {
                                PackageId = mappedPkg,
                                DesiredVersion = "",
                                LocalVersion = "",
                                Reason = $"Required for missing shader '{s}'",
                                AllowOverwrite = false
                            };
                        }
                    }
                }

                // 3. Reverse check: inform Host/peers if THIS remote peer is missing our critical packages/shaders
                int peerMissingPkgs = 0;
                int peerMissingShaders = 0;
                var preview = new List<string>(4);

                foreach (var lp in localPkgs)
                {
                    if (string.Equals(lp.Key, "com.vrcnoobb.vrccollab", StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (IsIgnoredInternalPackage(lp.Key))
                        continue;
                    if (!remotePkgs.ContainsKey(lp.Key))
                    {
                        peerMissingPkgs++;
                        if (preview.Count < 4 && IsCriticalVrcPackage(lp.Key))
                            preview.Add(lp.Key);
                    }
                }
                foreach (var ls in localShaders)
                {
                    if (ls == "Standard") continue;
                    if (!remoteShaders.Contains(ls))
                    {
                        peerMissingShaders++;
                        if (preview.Count < 4)
                            preview.Add(ls);
                    }
                }

                if (peerMissingPkgs > 0 || peerMissingShaders > 0)
                {
                    _peerMissingSummaries.Add(new PeerMissingSummary
                    {
                        PeerLabel = who,
                        MissingPackageCount = peerMissingPkgs,
                        MissingShaderCount = peerMissingShaders,
                        PreviewNames = string.Join(", ", preview)
                    });
                }
            }

            foreach (var t in installTargetMap.Values)
                _missingInstallTargets.Add(t);
            _missingInstallTargets.Sort((a, b) => string.Compare(a.PackageId, b.PackageId, StringComparison.OrdinalIgnoreCase));

            foreach (var t in versionDiffMap.Values)
                _versionDiffTargets.Add(t);
            _versionDiffTargets.Sort((a, b) => string.Compare(a.PackageId, b.PackageId, StringComparison.OrdinalIgnoreCase));
        }

        private static string MapShaderToVpmPackage(string shaderName)
        {
            if (string.IsNullOrEmpty(shaderName)) return "";
            if (shaderName.IndexOf("lilToon", StringComparison.OrdinalIgnoreCase) >= 0)
                return "jp.lilxyzw.liltoon";
            if (shaderName.IndexOf("Poiyomi Toon", StringComparison.OrdinalIgnoreCase) >= 0)
                return "com.poiyomi.toon";
            return "";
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
                || pkgName.IndexOf("avatar-optimizer", StringComparison.OrdinalIgnoreCase) >= 0
                || pkgName.IndexOf("questtools", StringComparison.OrdinalIgnoreCase) >= 0
                || pkgName.IndexOf("gogoloco", StringComparison.OrdinalIgnoreCase) >= 0;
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
