using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;

namespace VRCCollab.Editor.Network
{
    public sealed class NetworkEndpointInfo
    {
        public string Label;
        public string IpAddress;
        public string WsUrl;
    }

    /// <summary>
    /// Launches and monitors a local vrccollab-relay Go sidecar process directly from Unity Editor UI.
    /// Survives Unity Domain Reloads / Play Mode (PID persisted in SessionState) and cleans up on Editor quit.
    /// </summary>
    public sealed class LocalRelayServerManager : IDisposable
    {
        private const string GitHubReleasesBase = "https://github.com/Rnbonnie/VRCCollab/releases/latest/download/";

        private readonly Action<string> _log;
        private readonly Action _onStateChanged;
        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();
        private readonly List<string> _serverLogs = new List<string>(64);
        private readonly HttpClient _http = new HttpClient { Timeout = TimeSpan.FromSeconds(2) };

        private Process _process;
        private bool _disposed;

        public bool IsRunning { get; private set; }
        public bool IsStarting { get; private set; }
        public bool IsDownloadingBinary { get; private set; }
        public int RunningPort { get; private set; }
        public bool RunningBindAll { get; private set; }
        public string LastError { get; private set; } = "";
        public string ResolvedBinaryPath { get; private set; } = "";
        public IReadOnlyList<string> ServerLogs => _serverLogs;

        public LocalRelayServerManager(Action<string> log, Action onStateChanged)
        {
            _log = log;
            _onStateChanged = onStateChanged;

            try { RefreshBinaryPath(); } catch { ResolvedBinaryPath = ""; }
            try { TryReattachAfterDomainReload(); } catch { }
        }

        public void PumpMainThread()
        {
            while (_mainThreadQueue.TryDequeue(out var a))
            {
                try { a?.Invoke(); }
                catch (Exception ex) { UnityEngine.Debug.LogException(ex); }
            }
        }

        public string RefreshBinaryPath()
        {
            try
            {
                ResolvedBinaryPath = FindRelayBinaryPath();
            }
            catch
            {
                ResolvedBinaryPath = "";
            }
            return ResolvedBinaryPath;
        }

        public static string GetExpectedBinaryFileName()
        {
            if (Application.platform == RuntimePlatform.WindowsEditor)
                return "vrccollab-relay-windows-amd64.exe";
            if (Application.platform == RuntimePlatform.OSXEditor)
                return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                    ? "vrccollab-relay-darwin-arm64"
                    : "vrccollab-relay-darwin-amd64";
            return RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "vrccollab-relay-linux-arm64"
                : "vrccollab-relay-linux-amd64";
        }

        public static string GetUserBinaryCacheDir()
        {
            string baseDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(baseDir))
                baseDir = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            return Path.Combine(baseDir, "VRCCollab", "bin");
        }

        private static bool SafeFileExists(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return false;
            try { return File.Exists(path); }
            catch { return false; }
        }

        private static string SafeCombine(string dir, string file)
        {
            if (string.IsNullOrWhiteSpace(dir) || string.IsNullOrWhiteSpace(file)) return "";
            try
            {
                string cleanDir = dir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(cleanDir)) return "";
                return Path.Combine(cleanDir, file);
            }
            catch
            {
                return "";
            }
        }

        public static string FindRelayBinaryPath()
        {
            // 1. Explicit user-configured path
            string custom = (CollabSettings.LocalRelayBinaryPath ?? "").Trim().Trim('"');
            if (SafeFileExists(custom))
                return custom;

            string osName = GetExpectedBinaryFileName();
            string genericName = Application.platform == RuntimePlatform.WindowsEditor
                ? "vrccollab-relay.exe"
                : "vrccollab-relay";

            var candidates = new List<string>();

            // 2. Package-bundled binaries (Editor/Binaries/) & sibling repo server/bin/
            try
            {
                var pkg = UnityEditor.PackageManager.PackageInfo.FindForAssembly(typeof(LocalRelayServerManager).Assembly);
                if (pkg != null && !string.IsNullOrEmpty(pkg.resolvedPath))
                {
                    candidates.Add(Path.Combine(pkg.resolvedPath, "Editor", "Binaries", osName));
                    candidates.Add(Path.Combine(pkg.resolvedPath, "Editor", "Binaries", genericName));

                    // Local repo dev checkout: <repo>/Packages/com.vrcnoobb.vrccollab -> <repo>/server/bin/
                    string repoRoot = Path.GetFullPath(Path.Combine(pkg.resolvedPath, "..", ".."));
                    candidates.Add(Path.Combine(repoRoot, "server", "bin", osName));
                    candidates.Add(Path.Combine(repoRoot, "server", "bin", genericName));
                }
            }
            catch { }

            // 3. User cache directory (populated by 1-click GitHub download)
            try
            {
                string cacheDir = GetUserBinaryCacheDir();
                candidates.Add(SafeCombine(cacheDir, osName));
                candidates.Add(SafeCombine(cacheDir, genericName));
            }
            catch { }

            for (int i = 0; i < candidates.Count; i++)
            {
                if (SafeFileExists(candidates[i]))
                    return candidates[i];
            }

            // 4. Search system PATH (strip quotes & ignore malformed Windows PATH entries)
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] pathDirs = pathEnv.Split(Path.PathSeparator);
            for (int i = 0; i < pathDirs.Length; i++)
            {
                string p1 = SafeCombine(pathDirs[i], genericName);
                if (SafeFileExists(p1)) return p1;
                string p2 = SafeCombine(pathDirs[i], osName);
                if (SafeFileExists(p2)) return p2;
            }

            return "";
        }

        public void StartServer(int port, bool bindAll, Action<bool, string> onComplete = null)
        {
            if (IsStarting) return;
            LastError = "";

            if (IsRunning && RunningPort == port && RunningBindAll == bindAll)
            {
                onComplete?.Invoke(true, "");
                return;
            }

            if (IsRunning)
            {
                StopServer();
            }

            string binPath = RefreshBinaryPath();
            if (string.IsNullOrEmpty(binPath))
            {
                LastError = "Relay binary not found. Build server/bin/vrccollab-relay, download it from GitHub Releases, or pick the binary path.";
                _log?.Invoke($"[LocalServer] {LastError}");
                _onStateChanged?.Invoke();
                onComplete?.Invoke(false, LastError);
                return;
            }

            EnsureExecutablePermission(binPath);

            IsStarting = true;
            _onStateChanged?.Invoke();

            string bindHost = bindAll ? "0.0.0.0" : "127.0.0.1";
            string addrArg = $"{bindHost}:{port}";

            Task.Run(async () =>
            {
                // If a healthy relay is already listening on this port, reuse it cleanly.
                if (await CheckHealthAsync(port).ConfigureAwait(false))
                {
                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsStarting = false;
                        IsRunning = true;
                        RunningPort = port;
                        RunningBindAll = bindAll;
                        CollabSettings.LocalRelayRunningPort = port;
                        CollabSettings.LocalRelayRunningBindAll = bindAll;
                        _log?.Invoke($"[LocalServer] Attached to already-running relay on port {port}.");
                        _onStateChanged?.Invoke();
                        onComplete?.Invoke(true, "");
                    });
                    return;
                }

                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = binPath,
                        Arguments = $"-addr {addrArg}",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(binPath) ?? ""
                    };

                    var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    proc.OutputDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) AppendServerLog(e.Data); };
                    proc.ErrorDataReceived += (_, e) => { if (!string.IsNullOrEmpty(e.Data)) AppendServerLog(e.Data); };
                    proc.Exited += (_, __) =>
                    {
                        _mainThreadQueue.Enqueue(() =>
                        {
                            if (_process == proc)
                            {
                                _process = null;
                                IsRunning = false;
                                IsStarting = false;
                                CollabSettings.LocalRelayPid = -1;
                                CollabSettings.LocalRelayRunningPort = 0;
                                _log?.Invoke("[LocalServer] Process exited.");
                                _onStateChanged?.Invoke();
                            }
                        });
                    };

                    if (!proc.Start())
                    {
                        throw new InvalidOperationException("Failed to start relay process.");
                    }

                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    int pid = proc.Id;
                    _process = proc;

                    // Wait up to 5 seconds for /healthz
                    bool healthy = false;
                    for (int attempt = 0; attempt < 50; attempt++)
                    {
                        if (proc.HasExited) break;
                        if (await CheckHealthAsync(port).ConfigureAwait(false))
                        {
                            healthy = true;
                            break;
                        }
                        await Task.Delay(100).ConfigureAwait(false);
                    }

                    if (!healthy)
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                        string err = proc.HasExited
                            ? $"Relay exited immediately (code {proc.ExitCode}). Port {port} may already be in use."
                            : $"Relay did not respond on http://127.0.0.1:{port}/healthz within 5s.";
                        _mainThreadQueue.Enqueue(() =>
                        {
                            _process = null;
                            IsStarting = false;
                            IsRunning = false;
                            LastError = err;
                            _log?.Invoke($"[LocalServer] {err}");
                            _onStateChanged?.Invoke();
                            onComplete?.Invoke(false, err);
                        });
                        return;
                    }

                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsStarting = false;
                        IsRunning = true;
                        RunningPort = port;
                        RunningBindAll = bindAll;
                        CollabSettings.LocalRelayPid = pid;
                        CollabSettings.LocalRelayRunningPort = port;
                        CollabSettings.LocalRelayRunningBindAll = bindAll;
                        _log?.Invoke($"[LocalServer] Started vrccollab-relay (PID {pid}) on {addrArg}.");
                        _onStateChanged?.Invoke();
                        onComplete?.Invoke(true, "");
                    });
                }
                catch (Exception ex)
                {
                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsStarting = false;
                        IsRunning = false;
                        LastError = ex.Message;
                        _log?.Invoke($"[LocalServer] Start error: {ex.Message}");
                        _onStateChanged?.Invoke();
                        onComplete?.Invoke(false, ex.Message);
                    });
                }
            });
        }

        public void StopServer()
        {
            int savedPid = CollabSettings.LocalRelayPid;
            var proc = _process;
            _process = null;

            IsRunning = false;
            IsStarting = false;
            RunningPort = 0;
            CollabSettings.LocalRelayPid = -1;
            CollabSettings.LocalRelayRunningPort = 0;

            try
            {
                if (proc != null && !proc.HasExited)
                {
                    proc.Kill();
                    proc.WaitForExit(1500);
                    proc.Dispose();
                }
                else if (savedPid > 0)
                {
                    try
                    {
                        var existing = Process.GetProcessById(savedPid);
                        if (!existing.HasExited && existing.ProcessName.IndexOf("vrccollab", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            existing.Kill();
                        }
                    }
                    catch { }
                }
            }
            catch { }

            _log?.Invoke("[LocalServer] Stopped local relay server.");
            _onStateChanged?.Invoke();
        }

        public void DownloadBinaryFromGitHub()
        {
            if (IsDownloadingBinary) return;
            IsDownloadingBinary = true;
            LastError = "";
            _onStateChanged?.Invoke();

            string fileName = GetExpectedBinaryFileName();
            string url = GitHubReleasesBase + fileName;
            string destDir = GetUserBinaryCacheDir();
            string destPath = Path.Combine(destDir, fileName);

            _log?.Invoke($"[LocalServer] Downloading {fileName} from GitHub Releases...");

            Task.Run(async () =>
            {
                try
                {
                    if (!Directory.Exists(destDir))
                        Directory.CreateDirectory(destDir);

                    string tmpPath = destPath + ".tmp";
                    using (var dlClient = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
                    using (var resp = await dlClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                        {
                            throw new InvalidOperationException($"GitHub Release binary not available yet (HTTP {(int)resp.StatusCode}). Build locally with scripts/build-relay-binaries.sh or pick an existing binary.");
                        }

                        using (var net = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            await net.CopyToAsync(fs).ConfigureAwait(false);
                        }
                    }

                    if (File.Exists(destPath)) File.Delete(destPath);
                    File.Move(tmpPath, destPath);
                    EnsureExecutablePermission(destPath);

                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsDownloadingBinary = false;
                        RefreshBinaryPath();
                        _log?.Invoke($"[LocalServer] Downloaded relay binary -> {destPath}");
                        _onStateChanged?.Invoke();
                    });
                }
                catch (Exception ex)
                {
                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsDownloadingBinary = false;
                        LastError = ex.Message;
                        _log?.Invoke($"[LocalServer] Download failed: {ex.Message}");
                        _onStateChanged?.Invoke();
                    });
                }
            });
        }

        public List<NetworkEndpointInfo> GetShareableEndpoints()
        {
            int port = RunningPort > 0 ? RunningPort : CollabSettings.LocalRelayPort;
            var list = new List<NetworkEndpointInfo>();

            if (!RunningBindAll && IsRunning)
            {
                list.Add(new NetworkEndpointInfo
                {
                    Label = "Localhost only",
                    IpAddress = "127.0.0.1",
                    WsUrl = $"ws://127.0.0.1:{port}/ws"
                });
                return list;
            }

            try
            {
                var ifaces = NetworkInterface.GetAllNetworkInterfaces();
                for (int i = 0; i < ifaces.Length; i++)
                {
                    var nic = ifaces[i];
                    if (nic.OperationalStatus != OperationalStatus.Up) continue;
                    if (nic.NetworkInterfaceType == NetworkInterfaceType.Loopback) continue;

                    var props = nic.GetIPProperties();
                    foreach (var ua in props.UnicastAddresses)
                    {
                        if (ua.Address.AddressFamily != AddressFamily.InterNetwork) continue;
                        if (IPAddress.IsLoopback(ua.Address)) continue;

                        string ip = ua.Address.ToString();
                        if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue; // link-local

                        string label = ClassifyAddress(nic.Name, ip);
                        list.Add(new NetworkEndpointInfo
                        {
                            Label = label,
                            IpAddress = ip,
                            WsUrl = $"ws://{ip}:{port}/ws"
                        });
                    }
                }
            }
            catch { }

            // Sort VPN (Tailscale / Radmin / ZeroTier) and LAN addresses first
            list.Sort((a, b) => PriorityOf(a.Label).CompareTo(PriorityOf(b.Label)));

            list.Add(new NetworkEndpointInfo
            {
                Label = "Localhost (same PC)",
                IpAddress = "127.0.0.1",
                WsUrl = $"ws://127.0.0.1:{port}/ws"
            });

            return list;
        }

        public static string BuildInviteString(string wsUrl, string roomId)
        {
            if (!Uri.TryCreate(wsUrl, UriKind.Absolute, out var uri))
                return roomId;
            string scheme = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase) ? "vrccollabs" : "vrccollab";
            int port = uri.IsDefaultPort ? -1 : uri.Port;
            string hostPort = port > 0 ? $"{uri.Host}:{port}" : uri.Host;
            return $"{scheme}://{hostPort}/{roomId}";
        }

        /// <summary>
        /// Parses either a plain room code ("VRC-PA7D-XQ") OR a full invite link
        /// ("vrccollab://192.168.1.10:8765/VRC-PA7D-XQ" / "vrccollabs://relay.example.com/VRC-PA7D-XQ").
        /// </summary>
        public static bool TryParseInviteOrCode(string rawInput, out string wsUrlOverride, out string roomCode)
        {
            wsUrlOverride = "";
            roomCode = "";
            string trimmed = (rawInput ?? "").Trim();
            if (string.IsNullOrEmpty(trimmed)) return false;

            if (trimmed.StartsWith("vrccollab://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("vrccollabs://", StringComparison.OrdinalIgnoreCase) ||
                trimmed.StartsWith("vrccollab+wss://", StringComparison.OrdinalIgnoreCase))
            {
                bool tls = trimmed.StartsWith("vrccollabs://", StringComparison.OrdinalIgnoreCase) ||
                           trimmed.StartsWith("vrccollab+wss://", StringComparison.OrdinalIgnoreCase);
                int schemeEnd = trimmed.IndexOf("://", StringComparison.Ordinal) + 3;
                string rest = trimmed.Substring(schemeEnd);
                int slash = rest.LastIndexOf('/');
                if (slash <= 0 || slash >= rest.Length - 1) return false;

                string hostPort = rest.Substring(0, slash).Trim();
                roomCode = rest.Substring(slash + 1).Trim().ToUpperInvariant();
                wsUrlOverride = $"{(tls ? "wss" : "ws")}://{hostPort}/ws";
                return !string.IsNullOrEmpty(roomCode);
            }

            // Plain room code
            roomCode = trimmed.ToUpperInvariant();
            return true;
        }

        private void TryReattachAfterDomainReload()
        {
            int pid = CollabSettings.LocalRelayPid;
            int port = CollabSettings.LocalRelayRunningPort;
            if (pid <= 0 || port <= 0) return;

            bool alive = false;
            try
            {
                var p = Process.GetProcessById(pid);
                alive = !p.HasExited && p.ProcessName.IndexOf("vrccollab", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { }

            if (alive)
            {
                IsRunning = true;
                RunningPort = port;
                RunningBindAll = CollabSettings.LocalRelayRunningBindAll;
            }
            else
            {
                CollabSettings.LocalRelayPid = -1;
                CollabSettings.LocalRelayRunningPort = 0;
            }
        }

        private async Task<bool> CheckHealthAsync(int port)
        {
            try
            {
                using (var resp = await _http.GetAsync($"http://127.0.0.1:{port}/healthz").ConfigureAwait(false))
                {
                    return resp.IsSuccessStatusCode;
                }
            }
            catch
            {
                return false;
            }
        }

        private void AppendServerLog(string line)
        {
            _mainThreadQueue.Enqueue(() =>
            {
                _serverLogs.Add(line);
                if (_serverLogs.Count > 60)
                    _serverLogs.RemoveAt(0);
                _onStateChanged?.Invoke();
            });
        }

        private static void EnsureExecutablePermission(string binPath)
        {
            if (Application.platform == RuntimePlatform.WindowsEditor) return;
            try
            {
                var psi = new ProcessStartInfo("chmod", $"+x \"{binPath}\"")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                using (var p = Process.Start(psi))
                {
                    p?.WaitForExit(1500);
                }
            }
            catch { }
        }

        private static string ClassifyAddress(string nicName, string ip)
        {
            string lower = (nicName ?? "").ToLowerInvariant();
            if (lower.Contains("tailscale") || IsCgnatTailscale(ip))
                return "Tailscale VPN";
            if (lower.Contains("radmin") || ip.StartsWith("26.", StringComparison.Ordinal))
                return "Radmin VPN";
            if (lower.Contains("zt") || lower.Contains("zerotier"))
                return "ZeroTier VPN";
            if (lower.Contains("docker") || lower.Contains("br-") || lower.Contains("veth") || lower.Contains("virbr"))
                return $"Virtual ({nicName})";
            return $"LAN ({nicName})";
        }

        private static bool IsCgnatTailscale(string ip)
        {
            if (!ip.StartsWith("100.", StringComparison.Ordinal)) return false;
            string[] parts = ip.Split('.');
            return parts.Length == 4 && int.TryParse(parts[1], out int second) && second >= 64 && second <= 127;
        }

        private static int PriorityOf(string label)
        {
            if (label.StartsWith("Tailscale", StringComparison.Ordinal)) return 0;
            if (label.StartsWith("Radmin", StringComparison.Ordinal)) return 1;
            if (label.StartsWith("ZeroTier", StringComparison.Ordinal)) return 2;
            if (label.StartsWith("LAN", StringComparison.Ordinal)) return 3;
            return 4;
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _http.Dispose(); } catch { }
            // Do NOT kill process here — Dispose is called on Domain Reload too.
            // StopServer() is called explicitly by the user or on EditorApplication.quitting.
        }
    }
}
