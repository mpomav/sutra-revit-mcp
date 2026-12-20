using System;
using System.IO.Pipes;
using System.Threading;
using System.Threading.Tasks;
using Scio.Abstractions;

namespace Scio.Ipc
{
    /// <summary>
    /// Async Named Pipe server hosted inside Revit to receive ToolRequests from Scio.Server.
    /// </summary>
    public sealed class ScioPipeServer : IDisposable
    {
        public const int MaxConcurrentClients = 32;

        private readonly string _pipeName;
        private readonly Func<ToolRequest, CancellationToken, Task<ToolResponse>> _handler;
        private readonly CancellationTokenSource _cts = new CancellationTokenSource();
        private readonly SemaphoreSlim _clientSlots = new SemaphoreSlim(MaxConcurrentClients, MaxConcurrentClients);
        private Task? _listenTask;

        public ScioPipeServer(string pipeName, Func<ToolRequest, CancellationToken, Task<ToolResponse>> handler)
        {
            _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
            _handler = handler ?? throw new ArgumentNullException(nameof(handler));
        }

        public void Start()
        {
            if (_listenTask != null) return;
            _listenTask = Task.Run(() => ListenLoopAsync(_cts.Token));
        }

        private async Task ListenLoopAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                NamedPipeServerStream? server = null;
                try
                {
                    server = PipeSecurityFactory.CreateServer(_pipeName);

                    await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    var accepted = server;
                    server = null;

                    if (!_clientSlots.Wait(0))
                    {
                        accepted.Dispose();
                        continue;
                    }

                    _ = Task.Run(async () =>
                    {
                        try { await HandleClientAsync(accepted, ct).ConfigureAwait(false); }
                        finally { _clientSlots.Release(); }
                    }, ct);
                }
                catch (OperationCanceledException)
                {
                    server?.Dispose();
                    break;
                }
                catch
                {
                    server?.Dispose();
                    try { await Task.Delay(100, ct).ConfigureAwait(false); } catch { break; }
                }
            }
        }

        private async Task HandleClientAsync(NamedPipeServerStream stream, CancellationToken ct)
        {
            using (stream)
            {
                while (stream.IsConnected && !ct.IsCancellationRequested)
                {
                    ToolRequest? request;
                    try
                    {
                        request = await PipeFraming.ReadMessageAsync<ToolRequest>(stream, ct).ConfigureAwait(false);
                        if (request == null) break;
                    }
                    catch
                    {
                        break;
                    }

                    ToolResponse response;
                    try
                    {
                        response = await _handler(request, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        response = ToolResponse.Failure(request.RequestId, "unhandled_exception", ex.Message);
                    }

                    try
                    {
                        await PipeFraming.WriteMessageAsync(stream, response, ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        break;
                    }
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listenTask?.Wait(500); } catch { }
            _cts.Dispose();
            _clientSlots.Dispose();
        }
    }

    /// <summary>
    /// Async Named Pipe client used by Scio.Server to invoke tools inside a live Revit session.
    /// </summary>
    public sealed class ScioPipeClient
    {
        public const string ControlPipeSuffix = "-ctl";

        private readonly string _pipeName;

        public ScioPipeClient(string pipeName)
        {
            _pipeName = pipeName ?? throw new ArgumentNullException(nameof(pipeName));
        }

        public static string GetControlPipeName(string pipeName) => (pipeName ?? string.Empty) + ControlPipeSuffix;

        public async Task<ToolResponse> SendAsync(ToolRequest request, int connectTimeoutMs = 5000, CancellationToken ct = default)
        {
            int effectiveTimeoutMs = Math.Max(request.TimeoutMs, connectTimeoutMs);
            if (!request.DeadlineUtc.HasValue)
            {
                request.DeadlineUtc = DateTime.UtcNow.AddMilliseconds(effectiveTimeoutMs);
            }

            using (var client = CreateSecuredClientStream(_pipeName))
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(effectiveTimeoutMs);

                try
                {
                    await client.ConnectAsync(connectTimeoutMs, timeoutCts.Token).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                    return ToolResponse.Failure(
                        request.RequestId,
                        "revit_unreachable",
                        $"Timed out connecting to Revit IPC pipe '{_pipeName}'. Ensure Autodesk Revit is open with SCIO Revit MCP v4 loaded.");
                }
                catch (Exception ex)
                {
                    return ToolResponse.Failure(
                        request.RequestId,
                        "ipc_connect_failed",
                        $"Failed to connect to Revit IPC pipe '{_pipeName}': {ex.Message}");
                }

                try
                {
                    await PipeFraming.WriteMessageAsync(client, request, timeoutCts.Token).ConfigureAwait(false);
                    var response = await PipeFraming.ReadMessageAsync<ToolResponse>(client, timeoutCts.Token).ConfigureAwait(false);
                    return response ?? ToolResponse.Failure(request.RequestId, "empty_response", "Revit closed the IPC connection without a reply.");
                }
                catch (OperationCanceledException)
                {
                    bool cancelSent = await TrySendCancelAsync(_pipeName, request.RequestId).ConfigureAwait(false);
                    string code = ct.IsCancellationRequested ? "cancelled" : "timeout";
                    string msg = ct.IsCancellationRequested
                        ? $"Revit request '{request.Tool}' ({request.RequestId}) was cancelled."
                        : $"Revit request '{request.Tool}' ({request.RequestId}) timed out after {effectiveTimeoutMs} ms.";
                    return ToolResponse.Failure(
                        request.RequestId,
                        code,
                        msg,
                        details: new Newtonsoft.Json.Linq.JObject
                        {
                            ["request_id"] = request.RequestId,
                            ["timeout_ms"] = effectiveTimeoutMs,
                            ["cancel_sent"] = cancelSent
                        });
                }
            }
        }

        public static async Task<ToolResponse?> TrySendControlAsync(
            string mainPipeName,
            ToolRequest request,
            int timeoutMs = 2500,
            CancellationToken ct = default)
        {
            string ctrlPipe = GetControlPipeName(mainPipeName);
            using (var client = CreateSecuredClientStream(ctrlPipe))
            using (var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeoutCts.CancelAfter(Math.Max(500, timeoutMs));
                try
                {
                    await client.ConnectAsync(Math.Min(1500, timeoutMs), timeoutCts.Token).ConfigureAwait(false);
                    await PipeFraming.WriteMessageAsync(client, request, timeoutCts.Token).ConfigureAwait(false);
                    return await PipeFraming.ReadMessageAsync<ToolResponse>(client, timeoutCts.Token).ConfigureAwait(false);
                }
                catch
                {
                    return null;
                }
            }
        }

        public static async Task<bool> TrySendCancelAsync(string mainPipeName, string? requestId, bool cancelAll = false, int timeoutMs = 1500)
        {
            if (string.IsNullOrWhiteSpace(mainPipeName))
                return false;
            if (!cancelAll && string.IsNullOrWhiteSpace(requestId))
                return false;

            var args = new Newtonsoft.Json.Linq.JObject { ["all"] = cancelAll };
            if (!string.IsNullOrWhiteSpace(requestId)) args["request_id"] = requestId;

            var cancelReq = new ToolRequest
            {
                Tool = "_scio_cancel",
                TimeoutMs = timeoutMs,
                Arguments = args
            };
            var reply = await TrySendControlAsync(mainPipeName, cancelReq, timeoutMs, CancellationToken.None).ConfigureAwait(false);
            return reply != null && reply.Ok;
        }

        private static NamedPipeClientStream CreateSecuredClientStream(string pipeName)
        {
#if NET8_0_OR_GREATER
            return new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#else
            return new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
#endif
        }
    }

    internal static class PipeSecurityFactory
    {
        public static NamedPipeServerStream CreateServer(string pipeName)
        {
#if NET8_0_OR_GREATER
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
#else
            var security = new PipeSecurity();
            var user = System.Security.Principal.WindowsIdentity.GetCurrent().User;
            if (user != null)
            {
                security.AddAccessRule(new PipeAccessRule(
                    user,
                    PipeAccessRights.FullControl,
                    System.Security.AccessControl.AccessControlType.Allow));
            }
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                4096,
                4096,
                security);
#endif
        }
    }
}
