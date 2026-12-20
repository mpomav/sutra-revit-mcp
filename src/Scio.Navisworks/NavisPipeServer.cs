using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Windows.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Scio.Navisworks
{
    /// <summary>
    /// Hardened per-user Named Pipe transport for Autodesk Navisworks Manage.
    /// Speaks the exact Sutra newline-JSON wire protocol expected by Scio.Ipc.CadPipeClient
    /// and publishes %USERPROFILE%\.scio\discovery\navis-&lt;year&gt;-&lt;pid&gt;.json.
    /// </summary>
    internal sealed class NavisPipeServer : IDisposable
    {
        private const int MaxRequestBytes = 10 * 1024 * 1024;
        private const int MaxConcurrentClients = 16;

        private readonly SemaphoreSlim _clientSlots = new SemaphoreSlim(MaxConcurrentClients, MaxConcurrentClients);
        private readonly Dictionary<string, Func<JObject, JObject>> _handlers;
        private readonly Dispatcher _uiDispatcher;
        private readonly string _navisYear;
        private readonly string _addinVersion;
        private readonly string _token;
        private readonly string _startedUtc;
        private readonly string _pipeName;
        private readonly string _controlPipeName;
        private readonly NavisRequestRegistry _cancelRegistry = new NavisRequestRegistry();
        private readonly NavisBusyTracker _busyTracker = new NavisBusyTracker();
        private string _discoveryFile;
        private Thread _thread;
        private Thread _controlThread;
        private volatile bool _running;
        private int _queuedRequests;

        public string PipeName => _pipeName;
        public string ControlPipeName => _controlPipeName;

        public NavisPipeServer(
            Dictionary<string, Func<JObject, JObject>> handlers,
            Dispatcher uiDispatcher,
            string navisYear,
            string addinVersion)
        {
            _handlers = handlers ?? new Dictionary<string, Func<JObject, JObject>>(StringComparer.OrdinalIgnoreCase);
            _uiDispatcher = uiDispatcher;
            _navisYear = string.IsNullOrWhiteSpace(navisYear) ? "unknown" : navisYear;
            _addinVersion = addinVersion ?? "1.5.2";
            _token = GenerateToken();
            _startedUtc = DateTime.UtcNow.ToString("o");
            _pipeName = "ScioNavis-" + Process.GetCurrentProcess().Id;
            _controlPipeName = _pipeName + "-ctl";
        }

        public void Start()
        {
            _running = true;
            PublishDiscovery();
            _thread = new Thread(() => AcceptLoop(_pipeName, isControlPipe: false)) { IsBackground = true, Name = "ScioNavis.PipeServer" };
            _thread.Start();
            _controlThread = new Thread(() => AcceptLoop(_controlPipeName, isControlPipe: true)) { IsBackground = true, Name = "ScioNavis.ControlPipeServer" };
            _controlThread.Start();
        }

        public void Stop()
        {
            _running = false;
            WakePipe(_pipeName);
            WakePipe(_controlPipeName);
            DeleteDiscovery();
        }

        private static void WakePipe(string pipeName)
        {
            try
            {
                using (var c = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut))
                    c.Connect(200);
            }
            catch { }
        }

        public void Dispose()
        {
            Stop();
        }

        private void PublishDiscovery()
        {
            try
            {
                string dataRoot = Environment.GetEnvironmentVariable("SCIO_DATA_ROOT");
                if (string.IsNullOrWhiteSpace(dataRoot))
                    dataRoot = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio");

                string dir = Path.Combine(dataRoot, "discovery");
                Directory.CreateDirectory(dir);
                int pid = Process.GetCurrentProcess().Id;
                _discoveryFile = Path.Combine(dir, "navis-" + _navisYear + "-" + pid + ".json");

                var payload = new JObject
                {
                    ["schema"] = 3,
                    ["host"] = "navisworks",
                    ["year"] = _navisYear,
                    ["cad_year"] = _navisYear,
                    ["pipe_name"] = _pipeName,
                    ["control_pipe_name"] = _controlPipeName,
                    ["auth_token"] = _token,
                    ["pid"] = pid,
                    ["addin_version"] = _addinVersion,
                    ["commands"] = new JArray(_handlers.Keys),
                    ["started_utc"] = _startedUtc
                };

                string tmp = _discoveryFile + ".tmp";
                File.WriteAllText(tmp, payload.ToString(Formatting.Indented), new UTF8Encoding(false));
                try
                {
                    if (File.Exists(_discoveryFile))
                        File.Delete(_discoveryFile);
                    File.Move(tmp, _discoveryFile);
                }
                catch (IOException ioEx)
                {
                    NavisPluginLogger.Warn("PublishDiscovery File.Move hit IOException (" + ioEx.Message + "); falling back to overwrite copy.");
                    File.Copy(tmp, _discoveryFile, overwrite: true);
                    try { File.Delete(tmp); } catch { }
                }

                NavisPluginLogger.Info("Published discovery file: " + _discoveryFile);
            }
            catch (IOException ioEx)
            {
                NavisPluginLogger.Error("PublishDiscovery IOException.", ioEx);
            }
            catch (Exception ex)
            {
                NavisPluginLogger.Error("PublishDiscovery failed.", ex);
            }
        }

        private void DeleteDiscovery()
        {
            try
            {
                if (!string.IsNullOrEmpty(_discoveryFile) && File.Exists(_discoveryFile))
                    File.Delete(_discoveryFile);
            }
            catch { }
        }

        private static NamedPipeServerStream CreateServerStream(string pipeName)
        {
            var ps = new PipeSecurity();
            var userSid = WindowsIdentity.GetCurrent().User;
            if (userSid != null)
                ps.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));

            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                4096,
                4096,
                ps);
        }

        private void AcceptLoop(string pipeName, bool isControlPipe)
        {
            while (_running)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = CreateServerStream(pipeName);
                    server.WaitForConnection();
                    if (!_running)
                    {
                        SafeClose(server);
                        return;
                    }

                    NamedPipeServerStream conn = server;
                    server = null;
                    if (!isControlPipe && !_clientSlots.Wait(0))
                    {
                        SafeClose(conn);
                        continue;
                    }
                    new Thread(() =>
                    {
                        try { HandleConnection(conn, isControlPipe); }
                        finally
                        {
                            if (!isControlPipe) _clientSlots.Release();
                        }
                    })
                    {
                        IsBackground = true,
                        Name = isControlPipe ? "ScioNavis.ControlWorker" : "ScioNavis.PipeWorker"
                    }.Start();
                }
                catch
                {
                    SafeClose(server);
                    if (_running) Thread.Sleep(200);
                }
            }
        }

        private void HandleConnection(NamedPipeServerStream pipe, bool isControlPipe)
        {
            try
            {
                string line = ReadBoundedLine(pipe, MaxRequestBytes);
                if (line == null)
                {
                    WriteReply(pipe, MakeError(null, "Request was empty or exceeded maximum size."));
                    return;
                }

                JObject req;
                try { req = JObject.Parse(line); }
                catch (Exception ex)
                {
                    WriteReply(pipe, MakeError(null, "Malformed JSON request: " + ex.Message));
                    return;
                }

                string id = (string)req["id"];
                string token = (string)req["token"];
                string command = ((string)req["command"] ?? string.Empty).Trim();
                var parameters = req["params"] as JObject ?? new JObject();
                DateTime? deadlineUtc = TryParseDeadlineUtc(req["deadline_utc"]);

                if (!FixedTimeEquals(token, _token))
                {
                    WriteReply(pipe, MakeError(id, "Unauthorized: invalid auth token.", "unauthorized"));
                    return;
                }

                // Out-of-band health: NEVER touches Navisworks UI thread.
                if (string.Equals(command, "scio_health", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(command, "health", StringComparison.OrdinalIgnoreCase))
                {
                    WriteReply(pipe, new JObject
                    {
                        ["id"] = id,
                        ["success"] = true,
                        ["data"] = BuildOffThreadHealth(),
                        ["error"] = null
                    });
                    return;
                }

                // Out-of-band cancellation for any request_id (or all active requests):
                // runs immediately on the pipe/control worker thread without waiting for UI Dispatcher.
                if (string.Equals(command, "cancel", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(command, "_scio_cancel", StringComparison.OrdinalIgnoreCase) ||
                    (string.Equals(command, "navis_search", StringComparison.OrdinalIgnoreCase) &&
                     parameters.Value<bool?>("cancel") == true))
                {
                    string targetReqId = parameters.Value<string>("request_id");
                    bool cancelAll = parameters.Value<bool?>("all") == true || string.IsNullOrWhiteSpace(targetReqId);
                    bool found = false;
                    int cancelledCount = 0;

                    if (cancelAll)
                    {
                        cancelledCount = _cancelRegistry.CancelAll();
                        found = cancelledCount > 0;
                    }
                    else
                    {
                        found = _cancelRegistry.Cancel(targetReqId);
                        cancelledCount = found ? 1 : 0;
                    }
                    NavisCommands.RequestCancelSearch();

                    WriteReply(pipe, new JObject
                    {
                        ["id"] = id,
                        ["success"] = true,
                        ["data"] = new JObject
                        {
                            ["cancelled"] = true,
                            ["out_of_band"] = true,
                            ["request_id"] = targetReqId,
                            ["matched_active"] = found,
                            ["cancelled_count"] = cancelledCount,
                            ["message"] = "Cancellation signal dispatched immediately to Navisworks."
                        },
                        ["error"] = null
                    });
                    return;
                }

                if (isControlPipe)
                {
                    WriteReply(pipe, MakeError(id, "Unsupported control command: " + command, "unknown_control_command"));
                    return;
                }

                if (string.IsNullOrWhiteSpace(command) || !_handlers.TryGetValue(command, out var handler))
                {
                    WriteReply(pipe, MakeError(id, "Unknown Navisworks command: " + command, "unknown_tool"));
                    return;
                }

                // Discard expired requests before touching the UI thread.
                if (deadlineUtc.HasValue && DateTime.UtcNow > deadlineUtc.Value)
                {
                    NavisPluginLogger.Warn($"expired_in_queue {id} {command}");
                    WriteReply(pipe, MakeError(id, "Request expired in queue before execution (deadline_utc passed).", "expired_in_queue"));
                    return;
                }

                // Single-flight gate: if Navisworks is already busy, fail fast with "busy" instead of queuing.
                int queuedSnapshot = Volatile.Read(ref _queuedRequests);
                if (!_busyTracker.TryBegin(id, command, out var busySnap, queuedSnapshot))
                {
                    var busyData = busySnap.ToJson();
                    busyData["queue_length"] = queuedSnapshot;
                    WriteReply(pipe, MakeError(
                        id,
                        $"Navisworks host is busy executing '{busySnap.CurrentOperation}' ({busySnap.CurrentElapsedMs} ms elapsed). Poll scio_health and retry when idle.",
                        "busy",
                        busyData));
                    return;
                }

                Interlocked.Increment(ref _queuedRequests);
                bool dequeuedOnUi = false;
                using (var cts = _cancelRegistry.Register(id, deadlineUtc))
                {
                    try
                    {
                        if (deadlineUtc.HasValue && DateTime.UtcNow > deadlineUtc.Value)
                        {
                            WriteReply(pipe, MakeError(id, "Request expired in queue before execution (deadline_utc passed).", "expired_in_queue"));
                            return;
                        }
                        if (cts.IsCancellationRequested)
                        {
                            WriteReply(pipe, MakeError(id, "Request was cancelled before execution.", "cancelled"));
                            return;
                        }

                        JObject data = null;
                        string earlyErrorCode = null;
                        string earlyErrorMsg = null;

                        Action runOnUi = () =>
                        {
                            dequeuedOnUi = true;
                            Interlocked.Decrement(ref _queuedRequests);
                            if (deadlineUtc.HasValue && DateTime.UtcNow > deadlineUtc.Value)
                            {
                                earlyErrorCode = "expired_in_queue";
                                earlyErrorMsg = "Request expired in queue before UI execution (deadline_utc passed).";
                                return;
                            }
                            if (cts.IsCancellationRequested)
                            {
                                earlyErrorCode = "cancelled";
                                earlyErrorMsg = "Request was cancelled before UI execution.";
                                return;
                            }

                            using (NavisCancellation.Enter(cts.Token))
                            {
                                data = handler(parameters);
                            }
                        };

                        try
                        {
                            if (_uiDispatcher != null && !_uiDispatcher.CheckAccess())
                                _uiDispatcher.Invoke(runOnUi);
                            else
                                runOnUi();
                        }
                        catch (OperationCanceledException)
                        {
                            WriteReply(pipe, MakeError(id, $"Navisworks command '{command}' was cancelled.", "cancelled"));
                            return;
                        }
                        catch (Exception ex)
                        {
                            if (ex.InnerException is OperationCanceledException)
                            {
                                WriteReply(pipe, MakeError(id, $"Navisworks command '{command}' was cancelled.", "cancelled"));
                                return;
                            }
                            WriteReply(pipe, MakeError(id, ex.Message, "navis_command_exception"));
                            return;
                        }

                        if (earlyErrorCode != null)
                        {
                            WriteReply(pipe, MakeError(id, earlyErrorMsg, earlyErrorCode));
                            return;
                        }

                        WriteReply(pipe, new JObject
                        {
                            ["id"] = id,
                            ["success"] = true,
                            ["data"] = data,
                            ["error"] = null
                        });
                    }
                    finally
                    {
                        if (!dequeuedOnUi) Interlocked.Decrement(ref _queuedRequests);
                        _cancelRegistry.Unregister(id, cts);
                        _busyTracker.End(id);
                    }
                }
            }
            catch { }
            finally
            {
                SafeClose(pipe);
            }
        }

        private JObject BuildOffThreadHealth()
        {
            var snap = _busyTracker.GetSnapshot(Math.Max(0, Volatile.Read(ref _queuedRequests)));
            int.TryParse(_navisYear, out int yearNum);
            JObject currentObj = snap.Busy
                ? new JObject
                {
                    ["request_id"] = snap.CurrentRequestId,
                    ["tool"] = snap.CurrentOperation,
                    ["elapsed_ms"] = snap.CurrentElapsedMs
                }
                : null;
            var obj = new JObject
            {
                ["status"] = "ok",
                ["host"] = "navisworks",
                ["pid"] = Process.GetCurrentProcess().Id,
                ["year"] = yearNum > 0 ? (JToken)yearNum : _navisYear,
                ["navisworks_year"] = _navisYear,
                ["addin_version"] = _addinVersion,
                ["pipe_name"] = _pipeName,
                ["control_pipe_name"] = _controlPipeName,
                ["out_of_band"] = true,
                ["busy"] = snap.Busy,
                ["current"] = currentObj,
                ["queue_length"] = snap.QueuedRequests,
                ["modal_dialog"] = null,
                ["current_operation"] = snap.CurrentOperation,
                ["current_request_id"] = snap.CurrentRequestId,
                ["current_started_utc"] = snap.CurrentStartedUtc?.ToString("O"),
                ["current_elapsed_ms"] = snap.CurrentElapsedMs,
                ["queued_requests"] = snap.QueuedRequests
            };
            return obj;
        }

        private static DateTime? TryParseDeadlineUtc(JToken token)
        {
            if (token == null || token.Type == JTokenType.Null) return null;
            if (token.Type == JTokenType.Date)
            {
                var dt = token.Value<DateTime>();
                return dt.Kind == DateTimeKind.Utc ? dt : dt.ToUniversalTime();
            }
            string raw = token.ToString();
            if (DateTime.TryParse(
                raw,
                System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal,
                out var parsed))
            {
                return parsed;
            }
            return null;
        }

        private static JObject MakeError(string id, string error, string errorCode = null, JToken data = null)
        {
            var obj = new JObject
            {
                ["id"] = id,
                ["success"] = false,
                ["data"] = data,
                ["error"] = error
            };
            if (!string.IsNullOrWhiteSpace(errorCode))
                obj["error_code"] = errorCode;
            return obj;
        }

        private static string ReadBoundedLine(Stream stream, int maxBytes)
        {
            using (var ms = new MemoryStream())
            {
                int b;
                while ((b = stream.ReadByte()) != -1)
                {
                    if (b == '\n') break;
                    if (b == '\r') continue;
                    if (ms.Length >= maxBytes) return null;
                    ms.WriteByte((byte)b);
                }
                if (ms.Length == 0) return null;
                return Encoding.UTF8.GetString(ms.ToArray());
            }
        }

        private static void WriteReply(Stream pipe, JObject reply)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(reply.ToString(Formatting.None) + "\n");
            pipe.Write(bytes, 0, bytes.Length);
            pipe.Flush();
        }

        private static string GenerateToken()
        {
            byte[] bytes = new byte[24];
            using (var rng = RandomNumberGenerator.Create())
                rng.GetBytes(bytes);
            return Convert.ToBase64String(bytes);
        }

        private static bool FixedTimeEquals(string a, string b)
        {
            if (a == null || b == null || a.Length != b.Length) return false;
            int diff = 0;
            for (int i = 0; i < a.Length; i++) diff |= a[i] ^ b[i];
            return diff == 0;
        }

        private static void SafeClose(NamedPipeServerStream pipe)
        {
            if (pipe == null) return;
            try { pipe.Dispose(); } catch { }
        }
    }
}
