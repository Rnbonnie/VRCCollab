using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace VRCCollab.Editor.Network
{
    /// <summary>
    /// Zero-dependency HTTP client for the relay server's Content-Addressed Blob Store
    /// (HEAD / PUT / GET /rooms/{roomId}/blobs/{sha256}).
    /// Streams directly to/from disk and verifies SHA-256 on download.
    /// </summary>
    public sealed class CollabBlobClient : IDisposable
    {
        private readonly HttpClient _http;
        private bool _disposed;

        public CollabBlobClient()
        {
            _http = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
        }

        public static string DeriveHttpBaseUrl(string wsUrl)
        {
            if (string.IsNullOrWhiteSpace(wsUrl)) return "http://127.0.0.1:8765";
            if (!Uri.TryCreate(wsUrl.Trim(), UriKind.Absolute, out var uri))
                return "http://127.0.0.1:8765";

            string scheme = string.Equals(uri.Scheme, "wss", StringComparison.OrdinalIgnoreCase) ? "https" : "http";
            int port = uri.IsDefaultPort ? -1 : uri.Port;
            var builder = new UriBuilder(scheme, uri.Host, port);
            return builder.Uri.GetLeftPart(UriPartial.Authority).TrimEnd('/');
        }

        private static string BuildBlobUrl(string httpBaseUrl, string roomId, string sha256)
        {
            return $"{httpBaseUrl.TrimEnd('/')}/rooms/{Uri.EscapeDataString(roomId)}/blobs/{Uri.EscapeDataString(sha256)}";
        }

        private static void AttachAuth(HttpRequestMessage req, string peerId, string resumeToken)
        {
            req.Headers.TryAddWithoutValidation("X-Peer-Id", peerId ?? "");
            req.Headers.TryAddWithoutValidation("X-Resume-Token", resumeToken ?? "");
        }

        public async Task<bool> BlobExistsAsync(string httpBaseUrl, string roomId, string peerId, string resumeToken, string sha256, CancellationToken ct)
        {
            using (var req = new HttpRequestMessage(HttpMethod.Head, BuildBlobUrl(httpBaseUrl, roomId, sha256)))
            {
                AttachAuth(req, peerId, resumeToken);
                using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                {
                    return resp.StatusCode == HttpStatusCode.OK;
                }
            }
        }

        private const int MaxTransferAttempts = 3;

        public async Task<(bool ok, long size, string error)> UploadFileAsync(
            string httpBaseUrl,
            string roomId,
            string peerId,
            string resumeToken,
            string sha256,
            string localFilePath,
            CancellationToken ct)
        {
            if (!File.Exists(localFilePath))
                return (false, 0, $"File not found: {localFilePath}");

            string lastError = "";
            for (int attempt = 1; attempt <= MaxTransferAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    // Deduplicate against room store before uploading
                    if (await BlobExistsAsync(httpBaseUrl, roomId, peerId, resumeToken, sha256, ct).ConfigureAwait(false))
                    {
                        return (true, new FileInfo(localFilePath).Length, "");
                    }

                    using (var fs = new FileStream(localFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024, useAsync: true))
                    using (var req = new HttpRequestMessage(HttpMethod.Put, BuildBlobUrl(httpBaseUrl, roomId, sha256)))
                    {
                        AttachAuth(req, peerId, resumeToken);
                        req.Content = new StreamContent(fs, 64 * 1024);
                        req.Content.Headers.ContentLength = fs.Length;

                        using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                        {
                            if (resp.IsSuccessStatusCode)
                                return (true, fs.Length, "");

                            string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                            lastError = $"HTTP {(int)resp.StatusCode}: {body}";
                            // Don't retry client errors (4xx except 408/429)
                            int code = (int)resp.StatusCode;
                            if (code >= 400 && code < 500 && code != 408 && code != 429)
                                return (false, 0, lastError);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    lastError = ex.Message;
                }

                if (attempt < MaxTransferAttempts)
                    await Task.Delay(350 * attempt, ct).ConfigureAwait(false);
            }

            return (false, 0, lastError);
        }

        public async Task<(bool ok, long size, string error)> DownloadFileAsync(
            string httpBaseUrl,
            string roomId,
            string peerId,
            string resumeToken,
            string expectedSha256,
            string destFilePath,
            CancellationToken ct)
        {
            string dir = Path.GetDirectoryName(destFilePath);
            if (!string.IsNullOrEmpty(dir) && !Directory.Exists(dir))
                Directory.CreateDirectory(dir);

            string lastError = "";
            for (int attempt = 1; attempt <= MaxTransferAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();
                string tempPath = destFilePath + ".vrccollab." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                try
                {
                    using (var req = new HttpRequestMessage(HttpMethod.Get, BuildBlobUrl(httpBaseUrl, roomId, expectedSha256)))
                    {
                        AttachAuth(req, peerId, resumeToken);
                        using (var resp = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
                        {
                            if (!resp.IsSuccessStatusCode)
                            {
                                string body = await resp.Content.ReadAsStringAsync().ConfigureAwait(false);
                                lastError = $"HTTP {(int)resp.StatusCode}: {body}";
                                int code = (int)resp.StatusCode;
                                if (code >= 400 && code < 500 && code != 408 && code != 429)
                                    return (false, 0, lastError);
                                goto Retry;
                            }

                            long totalBytes = 0;
                            string computedHash;
                            using (var sha = SHA256.Create())
                            using (var netStream = await resp.Content.ReadAsStreamAsync().ConfigureAwait(false))
                            using (var outStream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 64 * 1024, useAsync: true))
                            {
                                byte[] buf = new byte[64 * 1024];
                                int read;
                                while ((read = await netStream.ReadAsync(buf, 0, buf.Length, ct).ConfigureAwait(false)) > 0)
                                {
                                    await outStream.WriteAsync(buf, 0, read, ct).ConfigureAwait(false);
                                    sha.TransformBlock(buf, 0, read, null, 0);
                                    totalBytes += read;
                                }
                                sha.TransformFinalBlock(Array.Empty<byte>(), 0, 0);
                                computedHash = BytesToHex(sha.Hash);
                            }

                            if (!string.Equals(computedHash, expectedSha256, StringComparison.OrdinalIgnoreCase))
                            {
                                TryDeleteQuiet(tempPath);
                                lastError = $"SHA-256 mismatch (expected {expectedSha256}, got {computedHash})";
                                goto Retry;
                            }

                            // Atomic replace
                            if (File.Exists(destFilePath))
                                File.Delete(destFilePath);
                            File.Move(tempPath, destFilePath);

                            return (true, totalBytes, "");
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    TryDeleteQuiet(tempPath);
                    throw;
                }
                catch (Exception ex)
                {
                    TryDeleteQuiet(tempPath);
                    lastError = ex.Message;
                }

            Retry:
                if (attempt < MaxTransferAttempts)
                    await Task.Delay(350 * attempt, ct).ConfigureAwait(false);
            }

            return (false, 0, lastError);
        }

        public static string ComputeFileSha256(string filePath)
        {
            using (var sha = SHA256.Create())
            using (var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 64 * 1024))
            {
                byte[] hash = sha.ComputeHash(fs);
                return BytesToHex(hash);
            }
        }

        private static string BytesToHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2"));
            return sb.ToString();
        }

        private static void TryDeleteQuiet(string path)
        {
            try
            {
                if (File.Exists(path)) File.Delete(path);
            }
            catch { }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            try { _http.Dispose(); } catch { }
        }
    }
}
