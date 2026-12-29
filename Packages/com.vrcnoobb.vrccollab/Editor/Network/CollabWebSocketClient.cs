using System;
using System.Collections.Concurrent;
using System.IO;
using System.Net.WebSockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using UnityEngine;

namespace VRCCollab.Editor.Network
{
    public enum ConnectionState
    {
        Disconnected,
        Connecting,
        Connected
    }

    /// <summary>
    /// Zero-dependency .NET Standard 2.1 WebSocket client safe for Unity Editor main-thread dispatch
    /// and clean teardown on Domain Reload.
    /// </summary>
    public sealed class CollabWebSocketClient : IDisposable
    {
        private const int ReceiveBufferSize = 64 * 1024;
        private const int MaxIncomingBytes = 8 * 1024 * 1024; // 8 MB for snapshot chunks

        private ClientWebSocket _ws;
        private CancellationTokenSource _cts;
        private readonly ConcurrentQueue<string> _incoming = new ConcurrentQueue<string>();
        private readonly ConcurrentQueue<string> _outgoing = new ConcurrentQueue<string>();
        private readonly SemaphoreSlim _sendSignal = new SemaphoreSlim(0);

        private volatile int _state = (int)ConnectionState.Disconnected;
        private volatile bool _disposed;

        private readonly ConcurrentQueue<Action> _lifecycleCallbacks = new ConcurrentQueue<Action>();

        public ConnectionState State => (ConnectionState)_state;
        public string LastError { get; private set; } = "";

        public event Action OnConnected;
        public event Action<string> OnDisconnected;
        public event Action<string> OnMessageReceived;

        public void Connect(string url)
        {
            if (_disposed) return;
            DisconnectInternal(notify: false, reason: "");

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                (uri.Scheme != "ws" && uri.Scheme != "wss"))
            {
                LastError = $"Invalid WebSocket URL: {url}";
                _lifecycleCallbacks.Enqueue(() => OnDisconnected?.Invoke(LastError));
                return;
            }

            _state = (int)ConnectionState.Connecting;
            LastError = "";

            // Drain stale queued messages
            while (_incoming.TryDequeue(out _)) { }
            while (_outgoing.TryDequeue(out _)) { }

            var cts = new CancellationTokenSource();
            var ws = new ClientWebSocket();
            ws.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

            _cts = cts;
            _ws = ws;

            Task.Run(() => RunConnectionAsync(ws, uri, cts.Token));
        }

        public void SendText(string json)
        {
            if (_disposed || string.IsNullOrEmpty(json)) return;
            if (State != ConnectionState.Connected) return;
            _outgoing.Enqueue(json);
            try { _sendSignal.Release(); } catch (ObjectDisposedException) { }
        }

        public void Disconnect(string reason = "Disconnected")
        {
            DisconnectInternal(notify: true, reason: reason);
        }

        /// <summary>
        /// Must be called from Unity's EditorApplication.update on the main thread.
        /// </summary>
        public void PumpMainThread(int maxMessagesPerTick = 64)
        {
            while (_lifecycleCallbacks.TryDequeue(out var cb))
            {
                try { cb?.Invoke(); }
                catch (Exception ex) { Debug.LogException(ex); }
            }

            int processed = 0;
            while (processed < maxMessagesPerTick && _incoming.TryDequeue(out var msg))
            {
                processed++;
                try { OnMessageReceived?.Invoke(msg); }
                catch (Exception ex) { Debug.LogException(ex); }
            }
        }

        private async Task RunConnectionAsync(ClientWebSocket ws, Uri uri, CancellationToken token)
        {
            string disconnectReason = "Connection closed";
            try
            {
                await ws.ConnectAsync(uri, token).ConfigureAwait(false);
                if (token.IsCancellationRequested) return;

                _state = (int)ConnectionState.Connected;
                _lifecycleCallbacks.Enqueue(() => OnConnected?.Invoke());

                var sendTask = SendLoopAsync(ws, token);
                var recvTask = ReceiveLoopAsync(ws, token);

                var completed = await Task.WhenAny(sendTask, recvTask).ConfigureAwait(false);
                if (completed.IsFaulted && completed.Exception != null)
                {
                    disconnectReason = completed.Exception.GetBaseException().Message;
                }
            }
            catch (OperationCanceledException)
            {
                disconnectReason = "Cancelled";
            }
            catch (Exception ex)
            {
                disconnectReason = ex.Message;
                LastError = ex.Message;
            }
            finally
            {
                bool wasActive = Interlocked.Exchange(ref _state, (int)ConnectionState.Disconnected) != (int)ConnectionState.Disconnected;
                try { ws.Abort(); } catch { }
                try { ws.Dispose(); } catch { }

                if (wasActive && !_disposed && !token.IsCancellationRequested)
                {
                    string reasonCopy = disconnectReason;
                    _lifecycleCallbacks.Enqueue(() => OnDisconnected?.Invoke(reasonCopy));
                }
            }
        }

        private async Task SendLoopAsync(ClientWebSocket ws, CancellationToken token)
        {
            while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                await _sendSignal.WaitAsync(token).ConfigureAwait(false);
                while (_outgoing.TryDequeue(out string text))
                {
                    if (token.IsCancellationRequested || ws.State != WebSocketState.Open)
                        return;

                    byte[] bytes = Encoding.UTF8.GetBytes(text);
                    await ws.SendAsync(new ArraySegment<byte>(bytes), WebSocketMessageType.Text, true, token)
                        .ConfigureAwait(false);
                }
            }
        }

        private async Task ReceiveLoopAsync(ClientWebSocket ws, CancellationToken token)
        {
            byte[] buffer = new byte[ReceiveBufferSize];
            using (var ms = new MemoryStream(ReceiveBufferSize))
            {
                while (!token.IsCancellationRequested && ws.State == WebSocketState.Open)
                {
                    ms.SetLength(0);
                    WebSocketReceiveResult result;
                    do
                    {
                        result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), token).ConfigureAwait(false);
                        if (result.MessageType == WebSocketMessageType.Close)
                        {
                            try
                            {
                                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ack", CancellationToken.None)
                                    .ConfigureAwait(false);
                            }
                            catch { }
                            return;
                        }

                        if (ms.Length + result.Count > MaxIncomingBytes)
                        {
                            throw new InvalidOperationException("Incoming WebSocket message exceeded max size.");
                        }

                        ms.Write(buffer, 0, result.Count);
                    }
                    while (!result.EndOfMessage);

                    if (result.MessageType == WebSocketMessageType.Text && ms.Length > 0)
                    {
                        string text = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
                        _incoming.Enqueue(text);
                    }
                }
            }
        }

        private void DisconnectInternal(bool notify, string reason)
        {
            bool wasActive = Interlocked.Exchange(ref _state, (int)ConnectionState.Disconnected) != (int)ConnectionState.Disconnected;

            var cts = Interlocked.Exchange(ref _cts, null);
            if (cts != null)
            {
                try { cts.Cancel(); } catch { }
                try { cts.Dispose(); } catch { }
            }

            var ws = Interlocked.Exchange(ref _ws, null);
            if (ws != null)
            {
                try { ws.Abort(); } catch { }
                try { ws.Dispose(); } catch { }
            }

            if (notify && wasActive && !_disposed)
            {
                _lifecycleCallbacks.Enqueue(() => OnDisconnected?.Invoke(reason));
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            DisconnectInternal(notify: false, reason: "");
            try { _sendSignal.Dispose(); } catch { }
        }
    }
}
