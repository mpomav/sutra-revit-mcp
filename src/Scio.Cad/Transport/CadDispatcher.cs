using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Threading;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Transport
{
    internal delegate JObject CadCommandHandler(JObject args);
    internal delegate Task<JObject> CadAsyncCommandHandler(JObject args);

    /// <summary>
    /// Marshals incoming named-pipe commands onto AutoCAD's main UI thread,
    /// serialized one at a time in FIFO order (matching Scio.Revit's Dispatcher).
    /// </summary>
    internal sealed class CadDispatcher
    {
        private readonly Dispatcher _uiDispatcher;
        private readonly Dictionary<string, CadCommandHandler> _handlers =
            new Dictionary<string, CadCommandHandler>(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, CadAsyncCommandHandler> _asyncHandlers =
            new Dictionary<string, CadAsyncCommandHandler>(StringComparer.OrdinalIgnoreCase);
        private readonly SemaphoreSlim _executionGate = new SemaphoreSlim(1, 1);
        private readonly object _busySync = new object();
        private bool _busy;
        private string _currentOp;
        private string _currentReqId;
        private DateTime? _currentStartedUtc;
        private System.Diagnostics.Stopwatch _currentSw;

        public JObject GetBusySnapshot()
        {
            lock (_busySync)
            {
                long elapsed = _busy && _currentSw != null ? _currentSw.ElapsedMilliseconds : 0;
                JObject currentObj = _busy
                    ? new JObject
                    {
                        ["request_id"] = _currentReqId,
                        ["tool"] = _currentOp,
                        ["elapsed_ms"] = elapsed
                    }
                    : null;
                return new JObject
                {
                    ["busy"] = _busy,
                    ["current"] = currentObj,
                    ["queue_length"] = 0,
                    ["modal_dialog"] = null,
                    ["current_operation"] = _currentOp,
                    ["current_request_id"] = _currentReqId,
                    ["current_started_utc"] = _currentStartedUtc?.ToString("O"),
                    ["current_elapsed_ms"] = elapsed,
                    ["queued_requests"] = 0
                };
            }
        }

        public CadDispatcher(Dispatcher uiDispatcher)
        {
            _uiDispatcher = uiDispatcher ?? throw new ArgumentNullException(nameof(uiDispatcher));
        }

        public void Register(string command, CadCommandHandler handler)
        {
            _handlers[command] = handler;
        }

        public void RegisterAsync(string command, CadAsyncCommandHandler handler)
        {
            _asyncHandlers[command] = handler;
        }

        public List<string> CommandNames()
        {
            var set = new HashSet<string>(_handlers.Keys, StringComparer.OrdinalIgnoreCase);
            foreach (string k in _asyncHandlers.Keys) set.Add(k);
            var list = new List<string>(set);
            list.Sort(StringComparer.Ordinal);
            return list;
        }

        public JObject Execute(string id, string command, JObject args, int timeoutMs, DateTime? deadlineUtc = null)
        {
            CadCommandHandler syncHandler = null;
            CadAsyncCommandHandler asyncHandler = null;
            bool hasSync = _handlers.TryGetValue(command ?? "", out syncHandler);
            bool hasAsync = !hasSync && _asyncHandlers.TryGetValue(command ?? "", out asyncHandler);

            if (!hasSync && !hasAsync)
            {
                return Envelope(id, false, null, "Unknown CAD command '" + command + "'.", "unknown_tool");
            }

            if (deadlineUtc.HasValue && DateTime.UtcNow > deadlineUtc.Value)
            {
                CadLog.Warn("expired_in_queue " + id + " " + command);
                return Envelope(id, false, null, "Request expired in queue (deadline_utc passed).", "expired_in_queue");
            }

            // Single-flight: fail fast with "busy" instead of queuing behind a long operation.
            if (!_executionGate.Wait(0))
            {
                var snap = GetBusySnapshot();
                return Envelope(
                    id,
                    false,
                    snap,
                    "AutoCAD / Civil 3D host is busy executing '" + (snap.Value<string>("current_operation") ?? "unknown") + "' (" + snap.Value<long>("current_elapsed_ms") + " ms elapsed).",
                    "busy");
            }

            lock (_busySync)
            {
                _busy = true;
                _currentOp = command;
                _currentReqId = id;
                _currentStartedUtc = DateTime.UtcNow;
                _currentSw = System.Diagnostics.Stopwatch.StartNew();
            }

            try
            {
                if (deadlineUtc.HasValue && DateTime.UtcNow > deadlineUtc.Value)
                {
                    return Envelope(id, false, null, "Request expired in queue (deadline_utc passed).", "expired_in_queue");
                }

                JObject data = null;
                Exception error = null;
                bool expiredOnUi = false;

                using (var done = new ManualResetEventSlim(false))
                {
                    _uiDispatcher.BeginInvoke(new Action(() =>
                    {
                        if (deadlineUtc.HasValue && DateTime.UtcNow > deadlineUtc.Value)
                        {
                            expiredOnUi = true;
                            done.Set();
                            return;
                        }
                        if (hasSync)
                        {
                            try
                            {
                                data = syncHandler(args ?? new JObject());
                            }
                            catch (Exception ex)
                            {
                                error = ex;
                            }
                            finally
                            {
                                done.Set();
                            }
                        }
                        else
                        {
                            try
                            {
                                Task<JObject> task = asyncHandler(args ?? new JObject());
                                task.ContinueWith(t =>
                                {
                                    if (t.IsFaulted)
                                        error = t.Exception?.InnerException ?? t.Exception;
                                    else if (t.IsCanceled)
                                        error = new OperationCanceledException("AutoCAD command '" + command + "' was canceled.");
                                    else
                                        data = t.Result;
                                    try { done.Set(); } catch (ObjectDisposedException) { }
                                }, TaskScheduler.Default);
                            }
                            catch (Exception ex)
                            {
                                error = ex;
                                try { done.Set(); } catch (ObjectDisposedException) { }
                            }
                        }
                    }), DispatcherPriority.Normal);

                    if (!done.Wait(timeoutMs))
                    {
                        CadLog.Warn("Command '" + command + "' timed out on AutoCAD UI thread after " + timeoutMs + " ms.");
                        return Envelope(id, false, null, "AutoCAD did not finish '" + command + "' within " + timeoutMs + " ms (a modal dialog may be open or execution exceeded timeout).");
                    }
                }

                if (expiredOnUi)
                {
                    return Envelope(id, false, null, "Request expired in queue before UI execution (deadline_utc passed).", "expired_in_queue");
                }

                if (error != null)
                {
                    CadLog.Error("Command '" + command + "' failed", error);
                    return Envelope(id, false, null, error.Message);
                }

                return Envelope(id, true, data ?? new JObject(), null);
            }
            finally
            {
                lock (_busySync)
                {
                    _busy = false;
                    _currentOp = null;
                    _currentReqId = null;
                    _currentStartedUtc = null;
                    _currentSw?.Stop();
                    _currentSw = null;
                }
                _executionGate.Release();
            }
        }

        private static JObject Envelope(string id, bool success, JObject data, string error, string errorCode = null)
        {
            var obj = new JObject
            {
                ["id"] = id,
                ["success"] = success,
                ["data"] = data,
                ["error"] = error
            };
            if (!string.IsNullOrWhiteSpace(errorCode))
                obj["error_code"] = errorCode;
            return obj;
        }
    }
}
