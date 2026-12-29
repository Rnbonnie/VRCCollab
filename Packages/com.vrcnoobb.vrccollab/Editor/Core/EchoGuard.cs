using System;

namespace VRCCollab.Editor.Core
{
    /// <summary>
    /// Re-entrant guard preventing remotely applied Unity changes from echoing back out over the network.
    /// </summary>
    public static class EchoGuard
    {
        private static int _depth;

        public static bool IsApplyingRemote => _depth > 0;

        public static IDisposable BeginRemoteApply()
        {
            _depth++;
            return new Scope();
        }

        private sealed class Scope : IDisposable
        {
            private bool _disposed;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                if (_depth > 0) _depth--;
            }
        }
    }
}
