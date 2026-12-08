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

        public JObject Execute(string id, string command, JObject args, int timeoutMs)
        {
            CadCommandHandler syncHandler = null;
            CadAsyncCommandHandler asyncHandler = null;
            bool hasSync = _handlers.TryGetValue(command ?? "", out syncHandler);
            bool hasAsync = !hasSync && _asyncHandlers.TryGetValue(command ?? "", out asyncHandler);

            if (!hasSync && !hasAsync)
            {
                return Envelope(id, false, null, "Unknown CAD command '" + command + "'.");
            }

            if (!_executionGate.Wait(timeoutMs))
            {
                return Envelope(id, false, null, "Timed out waiting for AutoCAD's command queue (" + timeoutMs + " ms).");
            }

            try
            {
                JObject data = null;
                Exception error = null;

                using (var done = new ManualResetEventSlim(false))
                {
                    _uiDispatcher.BeginInvoke(new Action(() =>
                    {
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

                if (error != null)
                {
                    CadLog.Error("Command '" + command + "' failed", error);
                    return Envelope(id, false, null, error.Message);
                }

                return Envelope(id, true, data ?? new JObject(), null);
            }
            finally
            {
                _executionGate.Release();
            }
        }

        private static JObject Envelope(string id, bool success, JObject data, string error)
        {
            return new JObject
            {
                ["id"] = id,
                ["success"] = success,
                ["data"] = data,
                ["error"] = error
            };
        }
    }
}
