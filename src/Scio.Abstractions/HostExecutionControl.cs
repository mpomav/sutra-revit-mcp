using System;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading;
using Newtonsoft.Json.Linq;

namespace Scio.Abstractions
{
    /// <summary>
    /// Tracks active request CancellationTokenSources by request_id so an out-of-band
    /// control channel can cancel in-flight or not-yet-started operations immediately.
    /// </summary>
    public sealed class RequestCancellationRegistry
    {
        private const int MaxPreCancelledEntries = 256;

        private readonly ConcurrentDictionary<string, CancellationTokenSource> _active =
            new ConcurrentDictionary<string, CancellationTokenSource>(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<string, DateTime> _preCancelled =
            new ConcurrentDictionary<string, DateTime>(StringComparer.Ordinal);

        public CancellationTokenSource Register(string? requestId, DateTime? deadlineUtc)
        {
            var cts = new CancellationTokenSource();

            if (deadlineUtc.HasValue)
            {
                var deadline = deadlineUtc.Value.Kind == DateTimeKind.Utc
                    ? deadlineUtc.Value
                    : deadlineUtc.Value.ToUniversalTime();
                var remaining = deadline - DateTime.UtcNow;
                if (remaining <= TimeSpan.Zero)
                {
                    cts.Cancel();
                }
                else if (remaining.TotalMilliseconds < int.MaxValue)
                {
                    cts.CancelAfter(remaining);
                }
            }

            if (!string.IsNullOrWhiteSpace(requestId))
            {
                string id = requestId!;
                if (_preCancelled.TryRemove(id, out _))
                {
                    cts.Cancel();
                }
                _active[id] = cts;
                // Re-check in case Cancel() raced between TryRemove and _active[id] = cts
                if (_preCancelled.TryRemove(id, out _))
                {
                    cts.Cancel();
                }
            }

            return cts;
        }

        public void Unregister(string? requestId, CancellationTokenSource? expected = null)
        {
            if (string.IsNullOrWhiteSpace(requestId)) return;
            string id = requestId!;
            if (_active.TryGetValue(id, out var existing) && (expected == null || ReferenceEquals(existing, expected)))
            {
                _active.TryRemove(id, out _);
            }
            _preCancelled.TryRemove(id, out _);
        }

        public bool Cancel(string? requestId)
        {
            if (string.IsNullOrWhiteSpace(requestId)) return false;
            string id = requestId!;

            if (_active.TryGetValue(id, out var cts))
            {
                try { cts.Cancel(); } catch (ObjectDisposedException) { }
                return true;
            }

            if (_preCancelled.Count >= MaxPreCancelledEntries)
            {
                PrunePreCancelled();
            }
            _preCancelled[id] = DateTime.UtcNow;

            // Re-check in case Register() raced with _preCancelled insert
            if (_active.TryGetValue(id, out var racedCts))
            {
                _preCancelled.TryRemove(id, out _);
                try { racedCts.Cancel(); } catch (ObjectDisposedException) { }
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

        private void PrunePreCancelled()
        {
            var cutoff = DateTime.UtcNow.AddMinutes(-5);
            foreach (var kvp in _preCancelled)
            {
                if (kvp.Value < cutoff)
                {
                    _preCancelled.TryRemove(kvp.Key, out _);
                }
            }
        }
    }

    /// <summary>
    /// Immutable point-in-time snapshot of a desktop host's execution state, safe to read
    /// from any background thread (never touches Revit/Navisworks/AutoCAD UI thread).
    /// </summary>
    /// <summary>
    /// F12: Live progress metadata reported by long-running operations (IFC/NWC exports, batch jobs)
    /// and probed off-thread by scio_health without touching the host UI thread.
    /// </summary>
    public sealed class HostProgressInfo
    {
        public string? Phase { get; set; }
        public string? CurrentFile { get; set; }
        public string? OutputPath { get; set; }
        public string? TempPath { get; set; }
        public int? ElementsProcessed { get; set; }
        public int? ItemsCompleted { get; set; }
        public int? ItemsTotal { get; set; }
        public long? BytesWritten { get; set; }
        public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;

        public HostProgressInfo CloneWithLiveFileStats()
        {
            long? bytes = BytesWritten;
            string? activeFile = null;
            try
            {
                if (!string.IsNullOrWhiteSpace(OutputPath) && System.IO.File.Exists(OutputPath))
                {
                    var fi = new System.IO.FileInfo(OutputPath);
                    bytes = fi.Length;
                    activeFile = OutputPath;
                }
                else if (!string.IsNullOrWhiteSpace(TempPath) && System.IO.File.Exists(TempPath))
                {
                    var fi = new System.IO.FileInfo(TempPath);
                    bytes = fi.Length;
                    activeFile = TempPath;
                }
                else if (!string.IsNullOrWhiteSpace(OutputPath))
                {
                    string? dir = System.IO.Path.GetDirectoryName(OutputPath);
                    string stem = System.IO.Path.GetFileNameWithoutExtension(OutputPath);
                    if (!string.IsNullOrEmpty(dir) && System.IO.Directory.Exists(dir) && !string.IsNullOrEmpty(stem))
                    {
                        foreach (string candidate in System.IO.Directory.EnumerateFiles(dir, stem + "*"))
                        {
                            var fi = new System.IO.FileInfo(candidate);
                            if (bytes == null || fi.Length > bytes.Value)
                            {
                                bytes = fi.Length;
                                activeFile = candidate;
                            }
                        }
                    }
                }
            }
            catch { }

            return new HostProgressInfo
            {
                Phase = Phase,
                CurrentFile = CurrentFile,
                OutputPath = OutputPath,
                TempPath = activeFile ?? TempPath,
                ElementsProcessed = ElementsProcessed,
                ItemsCompleted = ItemsCompleted,
                ItemsTotal = ItemsTotal,
                BytesWritten = bytes,
                UpdatedUtc = UpdatedUtc
            };
        }

        public JObject ToJson()
        {
            var o = new JObject
            {
                ["phase"] = Phase,
                ["current_file"] = CurrentFile,
                ["output_path"] = OutputPath,
                ["updated_utc"] = UpdatedUtc.ToString("O")
            };
            if (!string.IsNullOrWhiteSpace(TempPath)) o["temp_file"] = TempPath;
            if (BytesWritten.HasValue)
            {
                o["bytes_written"] = BytesWritten.Value;
                o["size_mb"] = Math.Round(BytesWritten.Value / (1024.0 * 1024.0), 2);
            }
            if (ElementsProcessed.HasValue) o["elements_processed"] = ElementsProcessed.Value;
            if (ItemsCompleted.HasValue) o["items_completed"] = ItemsCompleted.Value;
            if (ItemsTotal.HasValue) o["items_total"] = ItemsTotal.Value;
            return o;
        }
    }

    public sealed class HostBusySnapshot
    {
        public const int MaxJobQueue = 5;

        public bool Busy { get; set; }
        public string? CurrentOperation { get; set; }
        public string? CurrentRequestId { get; set; }
        public DateTime? CurrentStartedUtc { get; set; }
        public long CurrentElapsedMs { get; set; }
        public int QueuedRequests { get; set; }
        public string? ModalDialog { get; set; }
        public HostProgressInfo? Progress { get; set; }

        public JObject? CurrentObject => Busy
            ? new JObject
            {
                ["request_id"] = CurrentRequestId,
                ["tool"] = CurrentOperation,
                ["elapsed_ms"] = CurrentElapsedMs
            }
            : null;

        public JObject ToJson()
        {
            var o = new JObject
            {
                ["busy"] = Busy,
                ["current"] = CurrentObject,
                ["queue_length"] = QueuedRequests,
                ["modal_dialog"] = ModalDialog,
                ["current_operation"] = CurrentOperation,
                ["current_request_id"] = CurrentRequestId,
                ["current_started_utc"] = CurrentStartedUtc?.ToString("O"),
                ["current_elapsed_ms"] = CurrentElapsedMs,
                ["queued_requests"] = QueuedRequests
            };
            if (Progress != null) o["progress"] = Progress.ToJson();
            return o;
        }
    }

    /// <summary>
    /// Thread-safe single-flight and busy-state tracker for desktop hosts.
    /// </summary>
    public sealed class HostBusyTracker
    {
        private readonly object _sync = new object();
        private bool _busy;
        private string? _operation;
        private string? _requestId;
        private DateTime? _startedUtc;
        private Stopwatch? _sw;
        private string? _modalDialog;
        private HostProgressInfo? _progress;

        public void SetModalDialog(string? dialogText)
        {
            lock (_sync) { _modalDialog = string.IsNullOrWhiteSpace(dialogText) ? null : dialogText; }
        }

        public void SetProgress(HostProgressInfo? progress)
        {
            lock (_sync)
            {
                if (progress != null) progress.UpdatedUtc = DateTime.UtcNow;
                _progress = progress;
            }
        }

        public string? GetModalDialog()
        {
            lock (_sync) { return _modalDialog; }
        }

        public bool IsBusy
        {
            get { lock (_sync) return _busy; }
        }

        public bool TryBegin(string? requestId, string? operation, out HostBusySnapshot currentSnapshot, int queuedRequests = 0)
        {
            lock (_sync)
            {
                if (_busy)
                {
                    currentSnapshot = BuildSnapshotLocked(queuedRequests);
                    return false;
                }

                _busy = true;
                _requestId = requestId;
                _operation = operation;
                _startedUtc = DateTime.UtcNow;
                _sw = Stopwatch.StartNew();
                currentSnapshot = BuildSnapshotLocked(queuedRequests);
                return true;
            }
        }

        public void End(string? requestId)
        {
            lock (_sync)
            {
                if (!_busy) return;
                if (!string.IsNullOrEmpty(requestId) &&
                    !string.IsNullOrEmpty(_requestId) &&
                    !string.Equals(_requestId, requestId, StringComparison.Ordinal))
                {
                    return;
                }

                _busy = false;
                _operation = null;
                _requestId = null;
                _startedUtc = null;
                _modalDialog = null;
                _progress = null;
                _sw?.Stop();
                _sw = null;
            }
        }

        public HostBusySnapshot GetSnapshot(int queuedRequests = 0)
        {
            lock (_sync)
            {
                return BuildSnapshotLocked(queuedRequests);
            }
        }

        private HostBusySnapshot BuildSnapshotLocked(int queuedRequests)
        {
            return new HostBusySnapshot
            {
                Busy = _busy,
                CurrentOperation = _operation,
                CurrentRequestId = _requestId,
                CurrentStartedUtc = _startedUtc,
                CurrentElapsedMs = _busy && _sw != null ? _sw.ElapsedMilliseconds : 0,
                QueuedRequests = queuedRequests,
                ModalDialog = _modalDialog,
                Progress = _progress?.CloneWithLiveFileStats()
            };
        }
    }
}
