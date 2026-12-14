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
        private string _discoveryFile;
        private Thread _thread;
        private volatile bool _running;

        public string PipeName => _pipeName;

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
        }

        public void Start()
        {
            _running = true;
            PublishDiscovery();
            _thread = new Thread(AcceptLoop) { IsBackground = true, Name = "ScioNavis.PipeServer" };
            _thread.Start();
        }

        public void Stop()
        {
            _running = false;
            try
            {
                using (var c = new NamedPipeClientStream(".", _pipeName, PipeDirection.InOut))
                    c.Connect(200);
            }
            catch { }

            DeleteDiscovery();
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

        private NamedPipeServerStream CreateServerStream()
        {
            var ps = new PipeSecurity();
            var userSid = WindowsIdentity.GetCurrent().User;
            if (userSid != null)
                ps.AddAccessRule(new PipeAccessRule(userSid, PipeAccessRights.FullControl, AccessControlType.Allow));

            return new NamedPipeServerStream(
                _pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                4096,
                4096,
                ps);
        }

        private void AcceptLoop()
        {
            while (_running)
            {
                NamedPipeServerStream server = null;
                try
                {
                    server = CreateServerStream();
                    server.WaitForConnection();
                    if (!_running)
                    {
                        SafeClose(server);
                        return;
                    }

                    NamedPipeServerStream conn = server;
                    server = null;
                    if (!_clientSlots.Wait(0))
                    {
                        SafeClose(conn);
                        continue;
                    }
                    new Thread(() =>
                    {
                        try { HandleConnection(conn); }
                        finally { _clientSlots.Release(); }
                    })
                    {
                        IsBackground = true,
                        Name = "ScioNavis.PipeWorker"
                    }.Start();
                }
                catch
                {
                    SafeClose(server);
                    if (_running) Thread.Sleep(200);
                }
            }
        }

        private void HandleConnection(NamedPipeServerStream pipe)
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
                string command = (string)req["command"];
                var parameters = req["params"] as JObject ?? new JObject();

                if (!FixedTimeEquals(token, _token))
                {
                    WriteReply(pipe, MakeError(id, "Unauthorized: invalid auth token."));
                    return;
                }

                if (string.IsNullOrWhiteSpace(command) || !_handlers.TryGetValue(command.Trim(), out var handler))
                {
                    WriteReply(pipe, MakeError(id, "Unknown Navisworks command: " + command));
                    return;
                }

                // Out-of-band search cancellation: runs immediately on the pipe worker thread
                // without waiting for a potentially busy Navisworks UI Dispatcher.
                if (string.Equals(command.Trim(), "navis_search", StringComparison.OrdinalIgnoreCase) &&
                    parameters.Value<bool?>("cancel") == true)
                {
                    NavisCommands.RequestCancelSearch();
                    WriteReply(pipe, new JObject
                    {
                        ["id"] = id,
                        ["success"] = true,
                        ["data"] = new JObject
                        {
                            ["cancelled"] = true,
                            ["out_of_band"] = true,
                            ["message"] = "Cancellation signal dispatched immediately to active Navisworks search."
                        },
                        ["error"] = null
                    });
                    return;
                }

                JObject data;
                try
                {
                    if (_uiDispatcher != null && !_uiDispatcher.CheckAccess())
                        data = _uiDispatcher.Invoke(() => handler(parameters));
                    else
                        data = handler(parameters);
                }
                catch (Exception ex)
                {
                    WriteReply(pipe, MakeError(id, ex.Message));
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
            catch { }
            finally
            {
                SafeClose(pipe);
            }
        }

        private static JObject MakeError(string id, string error) => new JObject
        {
            ["id"] = id,
            ["success"] = false,
            ["data"] = null,
            ["error"] = error
        };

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
