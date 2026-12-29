using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using UnityEditor;
using UnityEngine;
using VRCCollab.Editor.Core;

namespace VRCCollab.Editor.Network
{
    /// <summary>
    /// Stage 4: Built-in 1-click Internet Tunnel via Cloudflare Quick Tunnel (cloudflared).
    /// Exposes the local vrccollab-relay over automatic HTTPS/WSS without router port forwarding
    /// or VPS setup, generating vrccollabs://<id>.trycloudflare.com/<roomId> invite links.
    /// Survives Unity Domain Reloads via SessionState and cleans up on Editor quit.
    /// </summary>
    public sealed class TunnelManager : IDisposable
    {
        private const string CloudflareReleasesBase = "https://github.com/cloudflare/cloudflared/releases/latest/download/";
        private static readonly Regex QuickTunnelUrlRegex = new Regex(
            @"https://[a-zA-Z0-9-]+\.trycloudflare\.com",
            RegexOptions.Compiled | RegexOptions.IgnoreCase);

        private readonly Action<string> _log;
        private readonly Action _onStateChanged;
        private readonly ConcurrentQueue<Action> _mainThreadQueue = new ConcurrentQueue<Action>();

        private Process _process;
        private bool _disposed;

        public bool IsRunning { get; private set; }
        public bool IsStarting { get; private set; }
        public bool IsDownloading { get; private set; }
        public string PublicHttpsUrl { get; private set; } = "";
        public int TargetPort { get; private set; }
        public string ResolvedBinaryPath { get; private set; } = "";
        public string LastError { get; private set; } = "";

        public string PublicHost
        {
            get
            {
                if (string.IsNullOrEmpty(PublicHttpsUrl)) return "";
                return Uri.TryCreate(PublicHttpsUrl, UriKind.Absolute, out var u) ? u.Host : "";
            }
        }

        public string PublicWsUrl
        {
            get
            {
                string host = PublicHost;
                return string.IsNullOrEmpty(host) ? "" : $"wss://{host}/ws";
            }
        }

        public TunnelManager(Action<string> log, Action onStateChanged)
        {
            _log = log;
            _onStateChanged = onStateChanged;

            try { RefreshBinaryPath(); } catch { ResolvedBinaryPath = ""; }
            try { TryReattachAfterDomainReload(); } catch { }
        }

        public void PumpMainThread()
        {
            while (_mainThreadQueue.TryDequeue(out var action))
            {
                try { action?.Invoke(); }
                catch (Exception ex) { UnityEngine.Debug.LogException(ex); }
            }
        }

        public string RefreshBinaryPath()
        {
            try
            {
                ResolvedBinaryPath = FindCloudflaredBinary();
            }
            catch
            {
                ResolvedBinaryPath = "";
            }
            return ResolvedBinaryPath;
        }

        public static string GetExpectedBinaryFileName()
        {
            return Application.platform == RuntimePlatform.WindowsEditor
                ? "cloudflared.exe"
                : "cloudflared";
        }

        public static string FindCloudflaredBinary()
        {
            string custom = (CollabSettings.CloudflaredBinaryPath ?? "").Trim().Trim('"');
            if (SafeFileExists(custom))
                return custom;

            string binName = GetExpectedBinaryFileName();

            // 1. User cache dir (~/.local/share/VRCCollab/bin or %LOCALAPPDATA%\VRCCollab\bin)
            string cachePath = SafeCombine(LocalRelayServerManager.GetUserBinaryCacheDir(), binName);
            if (SafeFileExists(cachePath))
                return cachePath;

            // 2. System PATH
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            string[] dirs = pathEnv.Split(Path.PathSeparator);
            for (int i = 0; i < dirs.Length; i++)
            {
                string candidate = SafeCombine(dirs[i], binName);
                if (SafeFileExists(candidate))
                    return candidate;
            }

            // 3. Common macOS Homebrew locations (Unity GUI on macOS often misses /opt/homebrew/bin in PATH)
            if (Application.platform == RuntimePlatform.OSXEditor)
            {
                if (SafeFileExists("/opt/homebrew/bin/cloudflared")) return "/opt/homebrew/bin/cloudflared";
                if (SafeFileExists("/usr/local/bin/cloudflared")) return "/usr/local/bin/cloudflared";
            }

            return "";
        }

        public void StartTunnel(int localPort, Action<bool, string> onComplete = null)
        {
            if (IsStarting) return;
            LastError = "";

            if (IsRunning && TargetPort == localPort && !string.IsNullOrEmpty(PublicHttpsUrl))
            {
                onComplete?.Invoke(true, PublicHttpsUrl);
                return;
            }

            if (IsRunning)
            {
                StopTunnel();
            }

            string binPath = RefreshBinaryPath();
            if (string.IsNullOrEmpty(binPath))
            {
                LastError = "cloudflared binary not found. Click 'Download cloudflared' or install it in PATH.";
                _log?.Invoke($"[Tunnel] {LastError}");
                _onStateChanged?.Invoke();
                onComplete?.Invoke(false, LastError);
                return;
            }

            EnsureExecutablePermission(binPath);

            IsStarting = true;
            PublicHttpsUrl = "";
            TargetPort = localPort;
            _onStateChanged?.Invoke();

            _log?.Invoke($"[Tunnel] Starting Cloudflare Quick Tunnel for http://127.0.0.1:{localPort}...");

            Task.Run(async () =>
            {
                try
                {
                    var psi = new ProcessStartInfo
                    {
                        FileName = binPath,
                        Arguments = $"tunnel --url http://127.0.0.1:{localPort} --no-autoupdate",
                        UseShellExecute = false,
                        CreateNoWindow = true,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        WorkingDirectory = Path.GetDirectoryName(binPath) ?? ""
                    };

                    var proc = new Process { StartInfo = psi, EnableRaisingEvents = true };
                    var urlTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

                    void HandleLine(string line)
                    {
                        if (string.IsNullOrEmpty(line)) return;
                        var m = QuickTunnelUrlRegex.Match(line);
                        if (m.Success)
                        {
                            urlTcs.TrySetResult(m.Value);
                        }
                    }

                    proc.OutputDataReceived += (_, e) => HandleLine(e.Data);
                    proc.ErrorDataReceived += (_, e) => HandleLine(e.Data);
                    proc.Exited += (_, __) =>
                    {
                        urlTcs.TrySetResult("");
                        _mainThreadQueue.Enqueue(() =>
                        {
                            if (_process == proc)
                            {
                                _process = null;
                                IsRunning = false;
                                IsStarting = false;
                                PublicHttpsUrl = "";
                                TargetPort = 0;
                                CollabSettings.TunnelPid = -1;
                                CollabSettings.TunnelPublicUrl = "";
                                CollabSettings.TunnelTargetPort = 0;
                                _log?.Invoke("[Tunnel] Cloudflare tunnel exited.");
                                _onStateChanged?.Invoke();
                            }
                        });
                    };

                    if (!proc.Start())
                        throw new InvalidOperationException("Failed to start cloudflared process.");

                    proc.BeginOutputReadLine();
                    proc.BeginErrorReadLine();

                    int pid = proc.Id;
                    _process = proc;

                    var timeoutTask = Task.Delay(TimeSpan.FromSeconds(20));
                    var finished = await Task.WhenAny(urlTcs.Task, timeoutTask).ConfigureAwait(false);
                    string publicUrl = finished == urlTcs.Task ? urlTcs.Task.Result : "";

                    if (string.IsNullOrEmpty(publicUrl))
                    {
                        try { if (!proc.HasExited) proc.Kill(); } catch { }
                        string err = proc.HasExited
                            ? $"cloudflared exited early (code {proc.ExitCode}). Check internet connection."
                            : "Timed out waiting for trycloudflare.com URL (20s).";
                        _mainThreadQueue.Enqueue(() =>
                        {
                            _process = null;
                            IsStarting = false;
                            IsRunning = false;
                            PublicHttpsUrl = "";
                            TargetPort = 0;
                            LastError = err;
                            _log?.Invoke($"[Tunnel] {err}");
                            _onStateChanged?.Invoke();
                            onComplete?.Invoke(false, err);
                        });
                        return;
                    }

                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsStarting = false;
                        IsRunning = true;
                        PublicHttpsUrl = publicUrl;
                        TargetPort = localPort;
                        CollabSettings.TunnelPid = pid;
                        CollabSettings.TunnelPublicUrl = publicUrl;
                        CollabSettings.TunnelTargetPort = localPort;
                        _log?.Invoke($"[Tunnel] Public Internet tunnel ready: {publicUrl} (WSS enabled!)");
                        _onStateChanged?.Invoke();
                        onComplete?.Invoke(true, publicUrl);
                    });
                }
                catch (Exception ex)
                {
                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsStarting = false;
                        IsRunning = false;
                        PublicHttpsUrl = "";
                        TargetPort = 0;
                        LastError = ex.Message;
                        _log?.Invoke($"[Tunnel] Start failed: {ex.Message}");
                        _onStateChanged?.Invoke();
                        onComplete?.Invoke(false, ex.Message);
                    });
                }
            });
        }

        public void StopTunnel()
        {
            int savedPid = CollabSettings.TunnelPid;
            var proc = _process;
            _process = null;

            IsRunning = false;
            IsStarting = false;
            PublicHttpsUrl = "";
            TargetPort = 0;
            CollabSettings.TunnelPid = -1;
            CollabSettings.TunnelPublicUrl = "";
            CollabSettings.TunnelTargetPort = 0;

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
                        if (!existing.HasExited && existing.ProcessName.IndexOf("cloudflared", StringComparison.OrdinalIgnoreCase) >= 0)
                        {
                            existing.Kill();
                        }
                    }
                    catch { }
                }
            }
            catch { }

            _log?.Invoke("[Tunnel] Stopped public internet tunnel.");
            _onStateChanged?.Invoke();
        }

        public void DownloadCloudflared()
        {
            if (IsDownloading) return;
            IsDownloading = true;
            LastError = "";
            _onStateChanged?.Invoke();

            string assetName;
            bool isTgz = false;
            if (Application.platform == RuntimePlatform.WindowsEditor)
            {
                assetName = "cloudflared-windows-amd64.exe";
            }
            else if (Application.platform == RuntimePlatform.OSXEditor)
            {
                assetName = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                    ? "cloudflared-darwin-arm64.tgz"
                    : "cloudflared-darwin-amd64.tgz";
                isTgz = true;
            }
            else
            {
                assetName = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                    ? "cloudflared-linux-arm64"
                    : "cloudflared-linux-amd64";
            }

            string url = CloudflareReleasesBase + assetName;
            string destDir = LocalRelayServerManager.GetUserBinaryCacheDir();
            string destBin = Path.Combine(destDir, GetExpectedBinaryFileName());

            _log?.Invoke($"[Tunnel] Downloading {assetName} from Cloudflare GitHub Releases...");

            Task.Run(async () =>
            {
                try
                {
                    if (!Directory.Exists(destDir))
                        Directory.CreateDirectory(destDir);

                    string tmpPath = Path.Combine(destDir, assetName + ".tmp");
                    using (var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) })
                    using (var resp = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead).ConfigureAwait(false))
                    {
                        if (!resp.IsSuccessStatusCode)
                            throw new InvalidOperationException($"Download failed (HTTP {(int)resp.StatusCode}) from {url}");

                        using (var net = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                        using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None))
                        {
                            await net.CopyToAsync(fs).ConfigureAwait(false);
                        }
                    }

                    if (isTgz)
                    {
                        var psi = new ProcessStartInfo("tar", $"-xzf \"{tmpPath}\" -C \"{destDir}\"")
                        {
                            UseShellExecute = false,
                            CreateNoWindow = true
                        };
                        using (var p = Process.Start(psi))
                        {
                            p?.WaitForExit(15000);
                        }
                        try { File.Delete(tmpPath); } catch { }
                        if (!File.Exists(destBin))
                            throw new InvalidOperationException("Failed to extract cloudflared archive. Try: brew install cloudflared");
                    }
                    else
                    {
                        if (File.Exists(destBin)) File.Delete(destBin);
                        File.Move(tmpPath, destBin);
                    }

                    EnsureExecutablePermission(destBin);

                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsDownloading = false;
                        RefreshBinaryPath();
                        _log?.Invoke($"[Tunnel] Installed cloudflared -> {destBin}");
                        _onStateChanged?.Invoke();
                    });
                }
                catch (Exception ex)
                {
                    _mainThreadQueue.Enqueue(() =>
                    {
                        IsDownloading = false;
                        LastError = ex.Message;
                        _log?.Invoke($"[Tunnel] Download failed: {ex.Message}");
                        _onStateChanged?.Invoke();
                    });
                }
            });
        }

        private void TryReattachAfterDomainReload()
        {
            int pid = CollabSettings.TunnelPid;
            string savedUrl = CollabSettings.TunnelPublicUrl;
            int savedPort = CollabSettings.TunnelTargetPort;
            if (pid <= 0 || string.IsNullOrEmpty(savedUrl)) return;

            bool alive = false;
            try
            {
                var p = Process.GetProcessById(pid);
                alive = !p.HasExited && p.ProcessName.IndexOf("cloudflared", StringComparison.OrdinalIgnoreCase) >= 0;
            }
            catch { }

            if (alive)
            {
                IsRunning = true;
                PublicHttpsUrl = savedUrl;
                TargetPort = savedPort;
            }
            else
            {
                CollabSettings.TunnelPid = -1;
                CollabSettings.TunnelPublicUrl = "";
                CollabSettings.TunnelTargetPort = 0;
            }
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
                string clean = dir.Trim().Trim('"');
                return string.IsNullOrWhiteSpace(clean) ? "" : Path.Combine(clean, file);
            }
            catch
            {
                return "";
            }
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

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            // Do NOT kill process here — Dispose runs on Domain Reload too.
            // StopTunnel() is called explicitly by the user or on EditorApplication.quitting.
        }
    }
}
