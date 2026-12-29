using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;
using VRCCollab.Editor.Protocol;

namespace VRCCollab.Editor.Sync
{
    /// <summary>
    /// Automatically resolves, downloads, verifies (SHA-256), and installs missing VRChat VPM packages & shaders
    /// directly into Packages/<pkgId>/ + Packages/vpm-manifest.json from official & Host-shared HTTPS VPM repos,
    /// then triggers Unity PackageManager.Client.Resolve() and post-Domain-Reload scene/material resync.
    /// </summary>
    public sealed class VpmAutoInstaller : IDisposable
    {
        private static readonly string[] BuiltInVpmRepos =
        {
            "https://vrchat.github.io/packages/index.json",
            "https://vrchat-community.github.io/vpm-listing-curated/index.json",
            "https://poiyomi.github.io/vpm/index.json",
            "https://lilxyzw.github.io/vpm-repos/vpm.json",
            "https://vpm.nadena.dev/vpm.json",
            "https://vpm.anatawa12.com/vpm.json",
            "https://vcc.vrcfury.com/",
            "https://spokeek.github.io/goloco/index.json",
            "https://kurotu.github.io/vpm-repos/vpm.json",
            "https://hai-vr.github.io/vpm-listing/index.json",
            "https://wholesomevr.github.io/SPS-Configurator/index.json"
        };

        private sealed class RepoPackageVersion
        {
            public string PackageId;
            public string Version;
            public string DownloadUrl;
            public string ZipSha256;
            public Dictionary<string, string> VpmDependencies = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private readonly Action<string> _log;
        private readonly Action _onStateChanged;
        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();
        private readonly HttpClient _http;
        private readonly Dictionary<string, Dictionary<string, List<RepoPackageVersion>>> _repoIndexCache =
            new Dictionary<string, Dictionary<string, List<RepoPackageVersion>>>(StringComparer.OrdinalIgnoreCase);

        private CancellationTokenSource _cts;
        private bool _disposed;

        public bool IsInstalling { get; private set; }
        public float Progress { get; private set; }
        public string StatusText { get; private set; } = "";
        public string LastSummary { get; private set; } = "";
        public List<string> UnresolvedPackages { get; } = new List<string>();

        public VpmAutoInstaller(Action<string> log, Action onStateChanged)
        {
            _log = log;
            _onStateChanged = onStateChanged;
            _http = new HttpClient { Timeout = TimeSpan.FromSeconds(120) };
            try { _http.DefaultRequestHeaders.UserAgent.ParseAdd("VRCCollab/0.2.0"); } catch { }
        }

        public void PumpMainThread()
        {
            while (_mainThreadQueue.TryDequeue(out var action))
            {
                try { action?.Invoke(); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
        }

        public void Cancel()
        {
            try { _cts?.Cancel(); } catch { }
        }

        public void InstallMissingPackages(
            IReadOnlyList<VpmInstallTarget> targets,
            IReadOnlyList<string> extraRepoUrls,
            Action<int, int> onFinishedOnMainThread = null)
        {
            if (IsInstalling || targets == null || targets.Count == 0) return;

            string projectRoot = Path.GetFullPath(Path.Combine(Application.dataPath, ".."));
            string packagesDir = Path.Combine(projectRoot, "Packages");
            string stagingRoot = Path.Combine(projectRoot, "Temp", "VRCCollabVpmStaging");

            // Snapshot already-installed packages on main thread
            var installedLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            try
            {
                if (Directory.Exists(packagesDir))
                {
                    foreach (var dir in Directory.GetDirectories(packagesDir))
                    {
                        string pj = Path.Combine(dir, "package.json");
                        if (!File.Exists(pj)) continue;
                        var dto = JsonUtility.FromJson<VpmPackageDto>(File.ReadAllText(pj));
                        if (dto != null && !string.IsNullOrEmpty(dto.name))
                            installedLocal.Add(dto.name);
                    }
                }
            }
            catch { }

            // Collect deduplicated HTTPS repo URLs (built-in + local VCC/ALCOM + Host-shared)
            var repoUrls = new List<string>();
            var repoSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void AddRepo(string u)
            {
                string trimmed = (u ?? "").Trim();
                if (VpmCompatibilityChecker.IsSafeHttpsUrl(trimmed) && repoSet.Add(trimmed))
                    repoUrls.Add(trimmed);
            }

            for (int i = 0; i < BuiltInVpmRepos.Length; i++) AddRepo(BuiltInVpmRepos[i]);
            var localVccRepos = new List<string>();
            VpmCompatibilityChecker.CollectLocalVccRepoUrls(localVccRepos);
            for (int i = 0; i < localVccRepos.Count; i++) AddRepo(localVccRepos[i]);
            if (extraRepoUrls != null)
            {
                for (int i = 0; i < extraRepoUrls.Count; i++) AddRepo(extraRepoUrls[i]);
            }

            // Snapshot requested targets
            var requested = new List<VpmInstallTarget>(targets.Count);
            for (int i = 0; i < targets.Count; i++)
            {
                var t = targets[i];
                if (t == null || string.IsNullOrWhiteSpace(t.PackageId)) continue;
                if (string.Equals(t.PackageId, "com.vrcnoobb.vrccollab", StringComparison.OrdinalIgnoreCase)) continue;
                if (t.PackageId.StartsWith("com.unity.", StringComparison.OrdinalIgnoreCase)) continue;
                requested.Add(new VpmInstallTarget
                {
                    PackageId = t.PackageId.Trim(),
                    DesiredVersion = (t.DesiredVersion ?? "").Trim(),
                    Reason = t.Reason ?? ""
                });
            }

            if (requested.Count == 0) return;

            IsInstalling = true;
            Progress = 0.02f;
            StatusText = $"Fetching VPM repositories ({repoUrls.Count})...";
            LastSummary = "";
            UnresolvedPackages.Clear();
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _onStateChanged?.Invoke();

            _log?.Invoke($"[VPM Auto-Install] Resolving {requested.Count} missing package(s) from {repoUrls.Count} VPM repo(s)...");

            Task.Run(async () =>
            {
                int installedCount = 0;
                var failedList = new List<string>();
                var installedRecords = new Dictionary<string, RepoPackageVersion>(StringComparer.OrdinalIgnoreCase);

                try
                {
                    // 1. Fetch all VPM repository indexes concurrently
                    var catalog = await FetchCatalogAsync(repoUrls, ct).ConfigureAwait(false);
                    ct.ThrowIfCancellationRequested();

                    // 2. Resolve requested packages + transitive vpmDependencies (BFS)
                    var plan = new Dictionary<string, RepoPackageVersion>(StringComparer.OrdinalIgnoreCase);
                    var queue = new Queue<(string pkgId, string desiredVer)>();
                    for (int i = 0; i < requested.Count; i++)
                        queue.Enqueue((requested[i].PackageId, requested[i].DesiredVersion));

                    var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    while (queue.Count > 0 && plan.Count < 64)
                    {
                        var item = queue.Dequeue();
                        if (string.IsNullOrWhiteSpace(item.pkgId)) continue;
                        if (string.Equals(item.pkgId, "com.vrcnoobb.vrccollab", StringComparison.OrdinalIgnoreCase)) continue;
                        if (item.pkgId.StartsWith("com.unity.", StringComparison.OrdinalIgnoreCase)) continue;
                        if (installedLocal.Contains(item.pkgId)) continue;
                        if (!visited.Add(item.pkgId)) continue;

                        var resolved = ResolveBestVersion(catalog, item.pkgId, item.desiredVer);
                        if (resolved == null)
                        {
                            failedList.Add(item.pkgId);
                            continue;
                        }

                        plan[resolved.PackageId] = resolved;

                        foreach (var dep in resolved.VpmDependencies)
                        {
                            if (!installedLocal.Contains(dep.Key) && !visited.Contains(dep.Key))
                                queue.Enqueue((dep.Key, dep.Value));
                        }
                    }

                    if (plan.Count == 0)
                    {
                        string msg = failedList.Count > 0
                            ? $"Could not locate {failedList.Count} package(s) in public/Host VPM repos: {string.Join(", ", failedList)}"
                            : "All requested VPM packages are already installed.";
                        FinishOnMainThread(0, failedList, msg, onFinishedOnMainThread);
                        return;
                    }

                    // Install base SDK packages first so dependencies are ordered nicely
                    var ordered = new List<RepoPackageVersion>(plan.Values);
                    ordered.Sort((a, b) => GetInstallPriority(a.PackageId).CompareTo(GetInstallPriority(b.PackageId)));

                    Directory.CreateDirectory(packagesDir);
                    Directory.CreateDirectory(stagingRoot);

                    for (int i = 0; i < ordered.Count; i++)
                    {
                        ct.ThrowIfCancellationRequested();
                        var pkg = ordered[i];
                        float baseProg = 0.15f + (0.80f * i / ordered.Count);
                        PostStatus(baseProg, $"Installing {pkg.PackageId} v{pkg.Version} ({i + 1}/{ordered.Count})...");

                        try
                        {
                            await DownloadAndExtractPackageAsync(pkg, packagesDir, stagingRoot, ct).ConfigureAwait(false);
                            installedRecords[pkg.PackageId] = pkg;
                            installedCount++;
                            PostLog($"[VPM Auto-Install] Installed {pkg.PackageId} v{pkg.Version}");
                        }
                        catch (OperationCanceledException)
                        {
                            throw;
                        }
                        catch (Exception ex)
                        {
                            failedList.Add($"{pkg.PackageId} ({ex.Message})");
                            PostLog($"[VPM Auto-Install] Failed {pkg.PackageId} v{pkg.Version}: {ex.Message}");
                        }
                    }

                    if (installedRecords.Count > 0)
                    {
                        PostStatus(0.96f, "Updating Packages/vpm-manifest.json...");
                        UpdateVpmManifest(packagesDir, installedRecords);
                    }

                    try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true); } catch { }

                    string summary = installedCount > 0
                        ? $"Installed {installedCount} VPM package(s)" + (failedList.Count > 0 ? $" ({failedList.Count} skipped/unresolved)" : "") + ". Resolving Unity packages..."
                        : $"No packages installed ({failedList.Count} unresolved).";

                    FinishOnMainThread(installedCount, failedList, summary, onFinishedOnMainThread);
                }
                catch (OperationCanceledException)
                {
                    try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true); } catch { }
                    FinishOnMainThread(installedCount, failedList, "VPM installation canceled.", onFinishedOnMainThread);
                }
                catch (Exception ex)
                {
                    try { if (Directory.Exists(stagingRoot)) Directory.Delete(stagingRoot, true); } catch { }
                    FinishOnMainThread(installedCount, failedList, $"VPM install error: {ex.Message}", onFinishedOnMainThread);
                }
            }, ct);
        }

        private void FinishOnMainThread(int installedCount, List<string> failedList, string summary, Action<int, int> onFinished)
        {
            _mainThreadQueue.Enqueue(() =>
            {
                IsInstalling = false;
                Progress = installedCount > 0 ? 1f : 0f;
                StatusText = "";
                LastSummary = summary;
                UnresolvedPackages.Clear();
                if (failedList != null) UnresolvedPackages.AddRange(failedList);

                _log?.Invoke($"[VPM Auto-Install] {summary}");
                if (failedList != null && failedList.Count > 0)
                {
                    _log?.Invoke($"[VPM Auto-Install] Unresolved (install manually if paid/private): {string.Join(", ", failedList)}");
                }

                _onStateChanged?.Invoke();
                onFinished?.Invoke(installedCount, failedList != null ? failedList.Count : 0);

                if (installedCount > 0)
                {
                    CollabSettings.PendingResyncAfterVpmInstall = true;
                    try { UnityEditor.PackageManager.Client.Resolve(); } catch { }
                    try { AssetDatabase.Refresh(); } catch { }
                }
            });
        }

        private void PostStatus(float progress, string text)
        {
            _mainThreadQueue.Enqueue(() =>
            {
                Progress = Mathf.Clamp01(progress);
                StatusText = text;
                _onStateChanged?.Invoke();
            });
        }

        private void PostLog(string msg)
        {
            _mainThreadQueue.Enqueue(() => _log?.Invoke(msg));
        }

        private async Task<Dictionary<string, List<RepoPackageVersion>>> FetchCatalogAsync(List<string> repoUrls, CancellationToken ct)
        {
            var merged = new Dictionary<string, List<RepoPackageVersion>>(StringComparer.OrdinalIgnoreCase);
            var tasks = new List<Task<Dictionary<string, List<RepoPackageVersion>>>>(repoUrls.Count);

            for (int i = 0; i < repoUrls.Count; i++)
            {
                string url = repoUrls[i];
                tasks.Add(FetchSingleRepoAsync(url, ct));
            }

            var results = await Task.WhenAll(tasks).ConfigureAwait(false);
            for (int i = 0; i < results.Length; i++)
            {
                var repoMap = results[i];
                if (repoMap == null) continue;
                foreach (var kv in repoMap)
                {
                    if (!merged.TryGetValue(kv.Key, out var list))
                    {
                        list = new List<RepoPackageVersion>();
                        merged[kv.Key] = list;
                    }
                    list.AddRange(kv.Value);
                }
            }

            return merged;
        }

        private async Task<Dictionary<string, List<RepoPackageVersion>>> FetchSingleRepoAsync(string url, CancellationToken ct)
        {
            lock (_repoIndexCache)
            {
                if (_repoIndexCache.TryGetValue(url, out var cached))
                    return cached;
            }

            try
            {
                using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    timeoutCts.CancelAfter(TimeSpan.FromSeconds(15));
                    using (var resp = await _http.GetAsync(url, timeoutCts.Token).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode) return null;
                        string json = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                        var parsed = ParseVpmRepoIndex(json);
                        if (parsed != null && parsed.Count > 0)
                        {
                            lock (_repoIndexCache)
                            {
                                _repoIndexCache[url] = parsed;
                            }
                        }
                        return parsed;
                    }
                }
            }
            catch
            {
                return null;
            }
        }

        private static Dictionary<string, List<RepoPackageVersion>> ParseVpmRepoIndex(string json)
        {
            var result = new Dictionary<string, List<RepoPackageVersion>>(StringComparer.OrdinalIgnoreCase);
            var root = MiniJson.DeserializeObject(json);
            if (root == null) return result;

            // Some cached/wrapper formats nest under "repo"
            if (root.TryGetValue("repo", out object innerRepo) && innerRepo is Dictionary<string, object> repoDict)
                root = repoDict;

            if (!root.TryGetValue("packages", out object pkgsObj) || !(pkgsObj is Dictionary<string, object> pkgsDict))
                return result;

            foreach (var pkgKv in pkgsDict)
            {
                string pkgId = pkgKv.Key;
                if (string.IsNullOrWhiteSpace(pkgId)) continue;
                if (!(pkgKv.Value is Dictionary<string, object> pkgEntry)) continue;
                if (!pkgEntry.TryGetValue("versions", out object versObj) || !(versObj is Dictionary<string, object> versDict))
                    continue;

                var list = new List<RepoPackageVersion>();
                foreach (var verKv in versDict)
                {
                    if (!(verKv.Value is Dictionary<string, object> verDict)) continue;
                    string dlUrl = verDict.TryGetValue("url", out object urlObj) ? (urlObj as string ?? "").Trim() : "";
                    if (!VpmCompatibilityChecker.IsSafeHttpsUrl(dlUrl)) continue;

                    string ver = verDict.TryGetValue("version", out object vObj) && vObj is string vs && !string.IsNullOrWhiteSpace(vs)
                        ? vs.Trim()
                        : verKv.Key.Trim();

                    string sha = verDict.TryGetValue("zipSHA256", out object shaObj) ? (shaObj as string ?? "").Trim().ToLowerInvariant() : "";

                    var entry = new RepoPackageVersion
                    {
                        PackageId = pkgId,
                        Version = ver,
                        DownloadUrl = dlUrl,
                        ZipSha256 = sha
                    };

                    if (verDict.TryGetValue("vpmDependencies", out object depsObj) && depsObj is Dictionary<string, object> depsDict)
                    {
                        foreach (var depKv in depsDict)
                        {
                            string depVer = depKv.Value as string ?? "";
                            if (!string.IsNullOrWhiteSpace(depKv.Key))
                                entry.VpmDependencies[depKv.Key.Trim()] = depVer.Trim();
                        }
                    }

                    list.Add(entry);
                }

                if (list.Count > 0)
                    result[pkgId] = list;
            }

            return result;
        }

        private static RepoPackageVersion ResolveBestVersion(
            Dictionary<string, List<RepoPackageVersion>> catalog,
            string pkgId,
            string desiredConstraint)
        {
            if (!catalog.TryGetValue(pkgId, out var versions) || versions == null || versions.Count == 0)
                return null;

            string cleanDesired = CleanVersionConstraint(desiredConstraint);

            // 1. Exact version match first
            if (!string.IsNullOrEmpty(cleanDesired))
            {
                for (int i = 0; i < versions.Count; i++)
                {
                    if (string.Equals(versions[i].Version, cleanDesired, StringComparison.OrdinalIgnoreCase))
                        return versions[i];
                }
            }

            bool hasMin = TryParseSemVer(cleanDesired, out int minMaj, out int minMin, out int minPat, out bool minPre);

            // 2. Highest matching non-prerelease version (preferring same major if constraint given)
            RepoPackageVersion bestSameMajor = null;
            RepoPackageVersion bestStable = null;
            RepoPackageVersion bestAny = null;

            for (int i = 0; i < versions.Count; i++)
            {
                var cand = versions[i];
                if (bestAny == null || CompareSemVer(cand.Version, bestAny.Version) > 0)
                    bestAny = cand;

                bool ok = TryParseSemVer(cand.Version, out int maj, out int min, out int pat, out bool isPre);
                if (!ok) continue;

                if (!isPre)
                {
                    if (bestStable == null || CompareSemVer(cand.Version, bestStable.Version) > 0)
                        bestStable = cand;

                    if (hasMin && maj == minMaj && CompareSemVer(cand.Version, cleanDesired) >= 0)
                    {
                        if (bestSameMajor == null || CompareSemVer(cand.Version, bestSameMajor.Version) > 0)
                            bestSameMajor = cand;
                    }
                }
            }

            if (bestSameMajor != null) return bestSameMajor;
            if (bestStable != null) return bestStable;
            return bestAny;
        }

        private static string CleanVersionConstraint(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return "";
            string s = raw.Trim();
            while (s.Length > 0 && (s[0] == '^' || s[0] == '~' || s[0] == '>' || s[0] == '<' || s[0] == '=' || s[0] == ' '))
                s = s.Substring(1);
            int space = s.IndexOf(' ');
            if (space > 0) s = s.Substring(0, space);
            return s.Replace(".x", ".0").Replace(".*", ".0");
        }

        private static bool TryParseSemVer(string v, out int major, out int minor, out int patch, out bool isPrerelease)
        {
            major = minor = patch = 0;
            isPrerelease = false;
            if (string.IsNullOrWhiteSpace(v)) return false;

            string s = v.Trim();
            if (s.StartsWith("v", StringComparison.OrdinalIgnoreCase)) s = s.Substring(1);

            int plus = s.IndexOf('+');
            if (plus >= 0) s = s.Substring(0, plus);

            int dash = s.IndexOf('-');
            if (dash >= 0)
            {
                isPrerelease = true;
                s = s.Substring(0, dash);
            }

            string[] parts = s.Split('.');
            if (parts.Length < 1 || !int.TryParse(parts[0], out major)) return false;
            if (parts.Length >= 2) int.TryParse(parts[1], out minor);
            if (parts.Length >= 3) int.TryParse(parts[2], out patch);
            return true;
        }

        private static int CompareSemVer(string a, string b)
        {
            bool okA = TryParseSemVer(a, out int aMaj, out int aMin, out int aPat, out bool aPre);
            bool okB = TryParseSemVer(b, out int bMaj, out int bMin, out int bPat, out bool bPre);
            if (!okA && !okB) return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
            if (!okA) return -1;
            if (!okB) return 1;

            if (aMaj != bMaj) return aMaj.CompareTo(bMaj);
            if (aMin != bMin) return aMin.CompareTo(bMin);
            if (aPat != bPat) return aPat.CompareTo(bPat);
            if (aPre != bPre) return aPre ? -1 : 1; // stable > prerelease
            return string.Compare(a, b, StringComparison.OrdinalIgnoreCase);
        }

        private static int GetInstallPriority(string pkgId)
        {
            if (string.Equals(pkgId, "com.vrchat.base", StringComparison.OrdinalIgnoreCase)) return 0;
            if (string.Equals(pkgId, "com.vrchat.avatars", StringComparison.OrdinalIgnoreCase)) return 1;
            if (string.Equals(pkgId, "nadena.dev.ndmf", StringComparison.OrdinalIgnoreCase)) return 2;
            if (string.Equals(pkgId, "com.poiyomi.thryeditor", StringComparison.OrdinalIgnoreCase)) return 3;
            return 10;
        }

        private async Task DownloadAndExtractPackageAsync(
            RepoPackageVersion pkg,
            string packagesDir,
            string stagingRoot,
            CancellationToken ct)
        {
            string safeFolderName = SanitizePackageFolderName(pkg.PackageId);
            string zipPath = Path.Combine(stagingRoot, safeFolderName + ".zip");
            string extractDir = Path.Combine(stagingRoot, safeFolderName + "_extract");
            string targetDir = Path.Combine(packagesDir, safeFolderName);

            if (Directory.Exists(extractDir)) Directory.Delete(extractDir, true);
            if (File.Exists(zipPath)) File.Delete(zipPath);

            // 1. Download .zip and compute SHA-256 on the fly
            string actualSha;
            using (var resp = await _http.GetAsync(pkg.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                resp.EnsureSuccessStatusCode();
                using (var src = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                using (var dst = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
                using (var sha = SHA256.Create())
                {
                    byte[] buffer = new byte[81920];
                    int read;
                    while ((read = await src.ReadAsync(buffer, 0, buffer.Length, ct).ConfigureAwait(false)) > 0)
                    {
                        await dst.WriteAsync(buffer, 0, read, ct).ConfigureAwait(false);
                        sha.TransformBlock(buffer, 0, read, null, 0);
                    }
                    sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                    actualSha = BitConverter.ToString(sha.Hash).Replace("-", "").ToLowerInvariant();
                }
            }

            if (!string.IsNullOrEmpty(pkg.ZipSha256) &&
                pkg.ZipSha256.Length == 64 &&
                !string.Equals(actualSha, pkg.ZipSha256, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"SHA-256 mismatch (expected {pkg.ZipSha256.Substring(0, 12)}, got {actualSha.Substring(0, 12)})");
            }

            // 2. Safely extract zip with Zip-Slip protection
            Directory.CreateDirectory(extractDir);
            string fullExtractRoot = Path.GetFullPath(extractDir);
            string rootWithSep = fullExtractRoot.EndsWith(Path.DirectorySeparatorChar.ToString(), StringComparison.Ordinal)
                ? fullExtractRoot
                : fullExtractRoot + Path.DirectorySeparatorChar;

            using (var archive = ZipFile.OpenRead(zipPath))
            {
                // Detect optional single top-level wrapper folder containing package.json
                string stripPrefix = DetectSingleWrapperPrefix(archive);

                foreach (var entry in archive.Entries)
                {
                    ct.ThrowIfCancellationRequested();
                    string entryName = entry.FullName.Replace('\\', '/').TrimStart('/');
                    if (string.IsNullOrEmpty(entryName)) continue;

                    if (!string.IsNullOrEmpty(stripPrefix))
                    {
                        if (!entryName.StartsWith(stripPrefix, StringComparison.Ordinal))
                            continue;
                        entryName = entryName.Substring(stripPrefix.Length);
                        if (string.IsNullOrEmpty(entryName)) continue;
                    }

                    // Directory entry
                    if (entryName.EndsWith("/", StringComparison.Ordinal))
                    {
                        string dirPath = Path.GetFullPath(Path.Combine(fullExtractRoot, entryName));
                        if (!dirPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("Zip entry escapes target directory.");
                        Directory.CreateDirectory(dirPath);
                        continue;
                    }

                    string outPath = Path.GetFullPath(Path.Combine(fullExtractRoot, entryName));
                    if (!outPath.StartsWith(rootWithSep, StringComparison.OrdinalIgnoreCase))
                        throw new InvalidDataException("Zip entry escapes target directory.");

                    string parent = Path.GetDirectoryName(outPath);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);

                    using (var es = entry.Open())
                    using (var fs = new FileStream(outPath, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await es.CopyToAsync(fs, 81920, ct).ConfigureAwait(false);
                    }
                }
            }

            if (!File.Exists(Path.Combine(extractDir, "package.json")))
                throw new InvalidDataException("Extracted VPM zip does not contain package.json.");

            // 3. Swap into Packages/<pkgId>/
            ReplaceDirectory(extractDir, targetDir);

            try { File.Delete(zipPath); } catch { }
        }

        private static string DetectSingleWrapperPrefix(ZipArchive archive)
        {
            // If package.json already sits at root, no wrapper prefix
            foreach (var e in archive.Entries)
            {
                string n = e.FullName.Replace('\\', '/').TrimStart('/');
                if (string.Equals(n, "package.json", StringComparison.OrdinalIgnoreCase))
                    return "";
            }

            string foundPrefix = "";
            foreach (var e in archive.Entries)
            {
                string n = e.FullName.Replace('\\', '/').TrimStart('/');
                int slash = n.IndexOf('/');
                if (slash > 0 && string.Equals(n.Substring(slash + 1), "package.json", StringComparison.OrdinalIgnoreCase))
                {
                    foundPrefix = n.Substring(0, slash + 1);
                    break;
                }
            }
            return foundPrefix;
        }

        private static void ReplaceDirectory(string srcDir, string dstDir)
        {
            if (Directory.Exists(dstDir))
            {
                Directory.Delete(dstDir, true);
            }

            try
            {
                Directory.Move(srcDir, dstDir);
            }
            catch
            {
                // Fallback across volumes/locks: recursive copy then delete source
                CopyDirectoryRecursive(srcDir, dstDir);
                try { Directory.Delete(srcDir, true); } catch { }
            }
        }

        private static void CopyDirectoryRecursive(string srcDir, string dstDir)
        {
            Directory.CreateDirectory(dstDir);
            foreach (var file in Directory.GetFiles(srcDir))
            {
                File.Copy(file, Path.Combine(dstDir, Path.GetFileName(file)), true);
            }
            foreach (var sub in Directory.GetDirectories(srcDir))
            {
                CopyDirectoryRecursive(sub, Path.Combine(dstDir, Path.GetFileName(sub)));
            }
        }

        private static string SanitizePackageFolderName(string pkgId)
        {
            if (string.IsNullOrWhiteSpace(pkgId))
                throw new ArgumentException("Invalid package id");
            foreach (char c in pkgId)
            {
                bool ok = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                          (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_';
                if (!ok)
                    throw new ArgumentException($"Unsafe package id '{pkgId}'");
            }
            if (pkgId.Contains(".."))
                throw new ArgumentException($"Unsafe package id '{pkgId}'");
            return pkgId;
        }

        private static void UpdateVpmManifest(string packagesDir, Dictionary<string, RepoPackageVersion> installed)
        {
            string manifestPath = Path.Combine(packagesDir, "vpm-manifest.json");
            Dictionary<string, object> root = null;

            if (File.Exists(manifestPath))
            {
                try { root = MiniJson.DeserializeObject(File.ReadAllText(manifestPath)); }
                catch { root = null; }
            }

            if (root == null)
                root = new Dictionary<string, object>(StringComparer.Ordinal);

            if (!root.TryGetValue("dependencies", out object depsObj) || !(depsObj is Dictionary<string, object> depsDict))
            {
                depsDict = new Dictionary<string, object>(StringComparer.Ordinal);
                root["dependencies"] = depsDict;
            }

            if (!root.TryGetValue("locked", out object lockedObj) || !(lockedObj is Dictionary<string, object> lockedDict))
            {
                lockedDict = new Dictionary<string, object>(StringComparer.Ordinal);
                root["locked"] = lockedDict;
            }

            foreach (var kv in installed)
            {
                var pkg = kv.Value;
                depsDict[pkg.PackageId] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["version"] = pkg.Version
                };

                var vpmDeps = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var d in pkg.VpmDependencies)
                {
                    vpmDeps[d.Key] = d.Value;
                }

                lockedDict[pkg.PackageId] = new Dictionary<string, object>(StringComparer.Ordinal)
                {
                    ["version"] = pkg.Version,
                    ["dependencies"] = vpmDeps
                };
            }

            string tmpPath = manifestPath + ".tmp";
            File.WriteAllText(tmpPath, MiniJson.Serialize(root, pretty: true));
            if (File.Exists(manifestPath)) File.Delete(manifestPath);
            File.Move(tmpPath, manifestPath);
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _cts?.Cancel(); } catch { }
            try { _cts?.Dispose(); } catch { }
            try { _http?.Dispose(); } catch { }
        }
    }
}
