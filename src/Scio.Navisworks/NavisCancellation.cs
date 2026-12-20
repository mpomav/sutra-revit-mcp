using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /// <summary>
    /// Thread-scoped ambient CancellationToken for Navisworks UI-thread command execution.
    /// Long-running loops in Navisworks commands call NavisCancellation.ThrowIfCancelled()
    /// or check NavisCancellation.IsCancellationRequested.
    /// </summary>
    internal static class NavisCancellation
    {
        [ThreadStatic]
        private static CancellationToken _current;

        public static CancellationToken Current => _current;

        public static bool IsCancellationRequested => _current.IsCancellationRequested;

        public static void ThrowIfCancelled()
        {
            if (_current.IsCancellationRequested)
                _current.ThrowIfCancellationRequested();
        }

        public static IDisposable Enter(CancellationToken token)
        {
            CancellationToken previous = _current;
            _current = token;
            return new Scope(previous);
        }

        private sealed class Scope : IDisposable
        {
            private readonly CancellationToken _previous;
            private bool _disposed;

            public Scope(CancellationToken previous) => _previous = previous;

            public void Dispose()
            {
                if (_disposed) return;
                _disposed = true;
                _current = _previous;
            }
        }
    }

    internal sealed class NavisRequestRegistry
    {
        private const int MaxPreCancelled = 256;

        private readonly ConcurrentDictionary<string, CancellationTokenSource> _active =
            new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTime> _preCancelled =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        public CancellationTokenSource Register(string requestId, DateTime? deadlineUtc)
        {
            var cts = new CancellationTokenSource();

            if (deadlineUtc.HasValue)
            {
                var deadline = deadlineUtc.Value.Kind == DateTimeKind.Utc
                    ? deadlineUtc.Value
                    : deadlineUtc.Value.ToUniversalTime();
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                    cts.Cancel();
                else if (remaining.TotalMilliseconds < int.MaxValue)
                    cts.CancelAfter(remaining);
            }

            if (!string.IsNullOrWhiteSpace(requestId))
            {
                if (_preCancelled.TryRemove(requestId, out _))
                    cts.Cancel();
                _active[requestId] = cts;
                if (_preCancelled.TryRemove(requestId, out _))
                    cts.Cancel();
            }

            return cts;
        }

        public void Unregister(string requestId, CancellationTokenSource expected = null)
        {
            if (string.IsNullOrWhiteSpace(requestId)) return;
            if (_active.TryGetValue(requestId, out var existing) && (expected == null || ReferenceEquals(existing, expected)))
                _active.TryRemove(requestId, out _);
            _preCancelled.TryRemove(requestId, out _);
        }

        public bool Cancel(string requestId)
        {
            if (string.IsNullOrWhiteSpace(requestId)) return false;

            if (_active.TryGetValue(requestId, out var cts))
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                return true;
            }

            if (_preCancelled.Count >= MaxPreCancelled)
            {
                var cutoff = DateTime.UtcNow.AddMinutes(-5);
                foreach (var kvp in _preCancelled)
                {
                    if (kvp.Value < cutoff)
                        _preCancelled.TryRemove(kvp.Key, out _);
                }
            }
            _preCancelled[requestId] = DateTime.UtcNow;

            if (_active.TryGetValue(requestId, out var raced))
            {
                _preCancelled.TryRemove(requestId, out _);
                try { raced.Cancel(); } catch (ObjectDisposedException) { }
                return true;
            }

            return false;
        }

        public int CancelAll()
        {
            int count = 0;
            foreach (var kvp in _active)
            {
                try
                {
                    kvp.Value.Cancel();
                    count++;
                }
                catch (ObjectDisposedException) { }
            }
            return count;
        }
    }

    internal sealed class NavisBusySnapshot
    {
        public bool Busy;
        public string CurrentOperation;
        public string CurrentRequestId;
        public DateTime? CurrentStartedUtc;
        public long CurrentElapsedMs;
        public int QueuedRequests;

        public JObject ToJson() => new JObject
        {
            ["busy"] = Busy,
            ["current_operation"] = CurrentOperation,
            ["current_request_id"] = CurrentRequestId,
            ["current_started_utc"] = CurrentStartedUtc?.ToString("O"),
            ["current_elapsed_ms"] = CurrentElapsedMs,
            ["queued_requests"] = QueuedRequests
        };
    }

    internal sealed class NavisBusyTracker
    {
        private readonly object _sync = new object();
        private bool _busy;
        private string _operation;
        private string _requestId;
        private DateTime? _startedUtc;
        private Stopwatch _sw;

        public bool TryBegin(string requestId, string operation, out NavisBusySnapshot snapshot, int queuedRequests)
        {
            lock (_sync)
            {
                if (_busy)
                {
                    snapshot = BuildLocked(queuedRequests);
                    return false;
                }

                _busy = true;
                _requestId = requestId;
                _operation = operation;
                _startedUtc = DateTime.UtcNow;
                _sw = Stopwatch.StartNew();
                snapshot = BuildLocked(queuedRequests);
                return true;
            }
        }

        public void End(string requestId)
        {
            lock (_sync)
            {
                if (!_busy) return;
                if (!string.IsNullOrEmpty(requestId) &&
                    !string.IsNullOrEmpty(_requestId) &&
                    !string.Equals(_requestId, requestId, StringComparison.Ordinal))
                    return;

                _busy = false;
                _operation = null;
                _requestId = null;
                _startedUtc = null;
                _sw?.Stop();
                _sw = null;
            }
        }

        public NavisBusySnapshot GetSnapshot(int queuedRequests)
        {
            lock (_sync)
            {
                return BuildLocked(queuedRequests);
            }
        }

        private NavisBusySnapshot BuildLocked(int queuedRequests) => new NavisBusySnapshot
        {
            Busy = _busy,
            CurrentOperation = _operation,
            CurrentRequestId = _requestId,
            CurrentStartedUtc = _startedUtc,
            CurrentElapsedMs = _busy && _sw != null ? _sw.ElapsedMilliseconds : 0,
            QueuedRequests = queuedRequests
        };
    }
}
