using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Ipc;

namespace Scio.Server
{
    public delegate Task<ToolResponse> ServerToolDelegate(ToolRequest request, CancellationToken ct);

    public sealed class ServerToolRegistry
    {
        private readonly Dictionary<string, ToolDescriptor> _descriptors = new Dictionary<string, ToolDescriptor>(StringComparer.Ordinal);
        private readonly Dictionary<string, ServerToolDelegate> _serverHandlers = new Dictionary<string, ServerToolDelegate>(StringComparer.Ordinal);
        private string? _lastHydratedPipe;
        private string? _lastHydratedHash;
        private string? _lastFailedPipe;
        private DateTime _lastFailedHydrationUtc = DateTime.MinValue;
        private static readonly TimeSpan FailedHydrationCooldown = TimeSpan.FromSeconds(3);

        public string? PinnedPipeName { get; set; }
        public int? PinnedRevitPid { get; set; }
        public int? PreferredRevitYear { get; set; }
        public string? PinnedHost { get; set; }
        public string? PinnedCadHost { get; set; }
        public int? PinnedCadPid { get; set; }
        public int? PinnedNavisPid { get; set; }

        /// <summary>Dynamic per-session allowed_years overrides by normalized host ('revit'|'navisworks'|'cad').</summary>
        public Dictionary<string, List<int>> SessionAllowedYears { get; } = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        /// <summary>Dynamic per-session deny_pids overrides by normalized host ('revit'|'navisworks'|'cad').</summary>
        public Dictionary<string, HashSet<int>> SessionDeniedPids { get; } = new Dictionary<string, HashSet<int>>(StringComparer.OrdinalIgnoreCase);

        public List<int> GetEffectiveAllowedYears(string host)
        {
            string key = NormalizeHostKey(host);
            if (SessionAllowedYears.TryGetValue(key, out var ov))
                return ov;
            return SutraSettings.ReadAllowedYearsForHost(key);
        }

        public HashSet<int> GetEffectiveDeniedPids(string host)
        {
            string key = NormalizeHostKey(host);
            var set = SutraSettings.ReadDeniedPidsForHost(key);
            if (SessionDeniedPids.TryGetValue(key, out var ov))
            {
                foreach (int p in ov) set.Add(p);
            }
            return set;
        }

        public static string NormalizeHostKey(string? host)
        {
            string h = (host ?? "revit").Trim().ToLowerInvariant();
            if (h == "navis" || h == "navisworks") return "navisworks";
            if (h == "autocad" || h == "civil3d" || h == "cad") return "cad";
            return "revit";
        }
        public PermissionProfile PermissionProfile { get; set; } = PermissionProfile.SafeWrite;
        public HashSet<string> ActivePacks { get; set; } = ToolPackResolver.ResolveActivePacks(null);

        public PermissionProfile GetEffectivePermissionProfile()
        {
            if (PermissionProfile == PermissionProfile.UnsafeCode)
                return PermissionProfile.UnsafeCode;
            if (PermissionProfile == PermissionProfile.SafeWrite && SutraSettings.IsPythonAuthorized())
                return PermissionProfile.UnsafeCode;
            return PermissionProfile;
        }

        public HashSet<string> GetEffectiveActivePacks()
        {
            var effectiveProfile = GetEffectivePermissionProfile();
            if (effectiveProfile == PermissionProfile.UnsafeCode && !ActivePacks.Contains("unsafe_code"))
            {
                var expanded = new HashSet<string>(ActivePacks, StringComparer.OrdinalIgnoreCase) { "unsafe_code" };
                return expanded;
            }
            return ActivePacks;
        }
        public string SchemaMode { get; set; } = "codemode";
        public bool MockMode { get; set; }
        public string? ActiveProcedureRunId { get; set; }
        public SessionTraceRecorder TraceRecorder { get; } = new SessionTraceRecorder();
        public AsyncJobManager Jobs { get; } = new AsyncJobManager();

        /// <summary>Optional test hook overriding IPC _scio_catalog fetch.</summary>
        public Func<string, CancellationToken, Task<ToolResponse>>? RemoteCatalogFetcher { get; set; }

        public async Task<int> HydrateRemoteCatalogAsync(CancellationToken ct, bool force = false)
        {
            if (MockMode && RemoteCatalogFetcher == null) return 0;

            string? pipeName = ResolveTargetPipe();
            if (string.IsNullOrWhiteSpace(pipeName)) return 0;

            if (!force && string.Equals(pipeName, _lastHydratedPipe, StringComparison.Ordinal) && !string.IsNullOrEmpty(_lastHydratedHash))
                return 0;

            if (!force &&
                string.Equals(pipeName, _lastFailedPipe, StringComparison.Ordinal) &&
                (DateTime.UtcNow - _lastFailedHydrationUtc) < FailedHydrationCooldown)
                return 0;

            try
            {
                ToolResponse reply;
                if (RemoteCatalogFetcher != null)
                {
                    reply = await RemoteCatalogFetcher(pipeName!, ct).ConfigureAwait(false);
                }
                else
                {
                    var client = new ScioPipeClient(pipeName!);
                    reply = await client.SendAsync(new ToolRequest { Tool = "_scio_catalog", TimeoutMs = 5000 }, connectTimeoutMs: 3000, ct: ct).ConfigureAwait(false);
                }

                if (!reply.Ok || reply.Data is not JObject data)
                {
                    _lastFailedPipe = pipeName;
                    _lastFailedHydrationUtc = DateTime.UtcNow;
                    return 0;
                }

                string? hash = data.Value<string>("contract_hash");
                if (data["tools"] is not JArray arr)
                {
                    _lastFailedPipe = pipeName;
                    _lastFailedHydrationUtc = DateTime.UtcNow;
                    return 0;
                }

                // Clear stale remote Revit descriptors only when switching from a previous live Revit pipe to a different one
                if (!string.IsNullOrEmpty(_lastHydratedPipe) &&
                    !string.Equals(pipeName, _lastHydratedPipe, StringComparison.Ordinal))
                {
                    var staleRemote = _descriptors.Values
                        .Where(d => !d.ServerSide &&
                                    !string.Equals(d.TargetHost, "cad", StringComparison.OrdinalIgnoreCase) &&
                                    !string.Equals(d.TargetHost, "navisworks", StringComparison.OrdinalIgnoreCase) &&
                                    !string.Equals(d.Name, "scio_health", StringComparison.Ordinal))
                        .Select(d => d.Name)
                        .ToList();
                    foreach (string name in staleRemote)
                        _descriptors.Remove(name);
                }

                int registered = 0;
                foreach (var item in arr)
                {
                    var desc = item.ToObject<ToolDescriptor>();
                    if (desc != null && !string.IsNullOrWhiteSpace(desc.Name) && !_serverHandlers.ContainsKey(desc.Name))
                    {
                        RegisterRemoteTool(desc);
                        registered++;
                    }
                }

                _lastHydratedPipe = pipeName;
                _lastHydratedHash = !string.IsNullOrEmpty(hash) ? hash : "hydrated";
                _lastFailedPipe = null;
                _lastFailedHydrationUtc = DateTime.MinValue;
                return registered;
            }
            catch
            {
                _lastFailedPipe = pipeName;
                _lastFailedHydrationUtc = DateTime.UtcNow;
                return 0;
            }
        }

        public void RegisterServerTool(ToolDescriptor descriptor, ServerToolDelegate handler)
        {
            descriptor.ServerSide = true;
            _descriptors[descriptor.Name] = descriptor;
            _serverHandlers[descriptor.Name] = handler;
        }

        public void RegisterRemoteTool(ToolDescriptor descriptor)
        {
            descriptor.ServerSide = false;
            _descriptors[descriptor.Name] = descriptor;
        }

        public IReadOnlyList<ToolDescriptor> ListVisibleTools()
        {
            var effectiveProfile = GetEffectivePermissionProfile();
            var effectivePacks = GetEffectiveActivePacks();
            return _descriptors.Values
                .Where(d => ToolPackResolver.IsToolVisible(d, effectivePacks, effectiveProfile))
                .OrderBy(d => d.Name, StringComparer.Ordinal)
                .ToList();
        }

        public ToolDescriptor? FindDescriptor(string name)
        {
            return _descriptors.TryGetValue(name, out var desc) ? desc : null;
        }

        public async Task<ToolResponse> DispatchAsync(ToolRequest request, CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(request.Tool))
                return ToolResponse.Refusal(request.RequestId, "missing_tool", "Tool name is required.");

            await HydrateRemoteCatalogAsync(ct).ConfigureAwait(false);

            var sw = System.Diagnostics.Stopwatch.StartNew();
            ToolResponse response;

            if (_descriptors.TryGetValue(request.Tool, out var knownDesc))
            {
                var validation = ArgumentValidator.Validate(knownDesc, request.Arguments);
                if (!validation.Ok)
                {
                    response = ToolResponse.Refusal(
                        request.RequestId,
                        "invalid_argument",
                        ArgumentValidator.BuildErrorMessage(request.Tool, validation),
                        details: ArgumentValidator.BuildErrorDetails(validation));
                    sw.Stop();
                    TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                    RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds);
                    return response;
                }
            }

            if (_serverHandlers.TryGetValue(request.Tool, out var localHandler))
            {
                response = await localHandler(request, ct).ConfigureAwait(false);
                sw.Stop();
                TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds);
                AuditLogTool.RecordFromDispatch(this, request, response, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
                return response;
            }

            var effectiveProfile = GetEffectivePermissionProfile();
            var effectivePacks = GetEffectiveActivePacks();
            if (_descriptors.TryGetValue(request.Tool, out var desc) &&
                !ToolPackResolver.IsCallPermitted(desc, request.Arguments, effectivePacks, effectiveProfile))
            {
                response = ToolResponse.Refusal(
                    request.RequestId,
                    "tool_not_permitted",
                    $"Tool '{request.Tool}' is not enabled under the active packs or permission profile ({effectiveProfile}).");
                sw.Stop();
                TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds);
                AuditLogTool.RecordFromDispatch(this, request, response, desc, sw.ElapsedMilliseconds);
                return response;
            }

            if (string.Equals(request.Tool, "scio_cad_run_lisp", StringComparison.OrdinalIgnoreCase))
            {
                ToolResponse? lispRefusal = ValidateCadRunLispRequest(request);
                if (lispRefusal != null)
                {
                    sw.Stop();
                    TraceRecorder.Record(request, lispRefusal, sw.ElapsedMilliseconds);
                    RecordTelemetry(request.Tool, lispRefusal, sw.ElapsedMilliseconds);
                    AuditLogTool.RecordFromDispatch(this, request, lispRefusal, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
                    return lispRefusal;
                }

                int timeoutSec = request.Arguments?.Value<int?>("timeout_s") ?? 60;
                if (timeoutSec < 1) timeoutSec = 1;
                if (timeoutSec > 300) timeoutSec = 300;
                request.TimeoutMs = Math.Max(request.TimeoutMs, timeoutSec * 1000 + 5000);
            }

            if (string.Equals(request.Tool, "scio_open_document", StringComparison.Ordinal))
            {
                int openTimeoutSec = request.Arguments?.Value<int?>("timeout_sec")
                    ?? request.Arguments?.Value<int?>("timeout_s")
                    ?? 300;
                if (openTimeoutSec < 30) openTimeoutSec = 30;
                if (openTimeoutSec > 900) openTimeoutSec = 900;
                request.TimeoutMs = Math.Max(request.TimeoutMs, openTimeoutSec * 1000);
            }

            if (MockMode)
            {
                response = ToolResponse.Success(
                    request.RequestId,
                    new JObject
                    {
                        ["mock"] = true,
                        ["tool"] = request.Tool,
                        ["arguments"] = request.Arguments ?? new JObject()
                    },
                    $"[MOCK] Simulated '{request.Tool}' (no live Revit session required).",
                    VerificationStatus.ReadOnly,
                    hostVerified: false);
                sw.Stop();
                TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                return response;
            }

            string? healthHostArg = string.Equals(request.Tool, "scio_health", StringComparison.Ordinal)
                ? request.Arguments?.Value<string>("host")?.Trim().ToLowerInvariant()
                : null;

            bool routeToNavis =
                (_descriptors.TryGetValue(request.Tool, out var navisDesc) &&
                 string.Equals(navisDesc.TargetHost, "navisworks", StringComparison.OrdinalIgnoreCase)) ||
                (string.Equals(request.Tool, "scio_health", StringComparison.Ordinal) &&
                 (IsNavisHostFilter(healthHostArg) ||
                  (string.IsNullOrWhiteSpace(healthHostArg) && IsNavisHostFilter(PinnedHost))));

            if (routeToNavis)
            {
                var navisBeacon = ResolveNavisTarget(out string? navisRefusal, out string? navisCode);
                if (navisRefusal != null)
                {
                    response = ToolResponse.Refusal(request.RequestId, navisCode ?? "ambiguous_navis_session", navisRefusal);
                    sw.Stop();
                    TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                    AuditLogTool.RecordFromDispatch(this, request, response, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
                    return response;
                }
                if (navisBeacon == null)
                {
                    response = ToolResponse.Failure(
                        request.RequestId,
                        "no_navis_session",
                        "No running Autodesk Navisworks Manage session with Sutra Navisworks loaded was found. Open Navisworks Manage first.");
                    sw.Stop();
                    TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                    return response;
                }

                string wireCmd = _descriptors.TryGetValue(request.Tool, out var nd) && !string.IsNullOrWhiteSpace(nd.RemoteCommand)
                    ? nd.RemoteCommand!
                    : request.Tool;
                var navisClient = new CadPipeClient(navisBeacon);
                response = await navisClient.SendAsync(wireCmd, request, connectTimeoutMs: 5000, ct: ct).ConfigureAwait(false);
                TryAutoIngest(request.Tool, response);
                sw.Stop();
                TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                AuditLogTool.RecordFromDispatch(this, request, response, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
                return response;
            }

            bool routeToCad =
                (_descriptors.TryGetValue(request.Tool, out var targetDesc) &&
                 string.Equals(targetDesc.TargetHost, "cad", StringComparison.OrdinalIgnoreCase)) ||
                (string.Equals(request.Tool, "scio_health", StringComparison.Ordinal) &&
                 (IsCadHostFilter(healthHostArg) ||
                  (string.IsNullOrWhiteSpace(healthHostArg) && IsCadHostFilter(PinnedHost))));

            if (routeToCad)
            {
                int? reqCadPid = request.Arguments?.Value<int?>("session_pid");
                string? reqCadHost = request.Arguments?.Value<string>("session_host");
                var cadBeacon = ResolveCadTarget(out string? cadRefusal, out string? cadCode, explicitHostFilter: reqCadHost, explicitPid: reqCadPid);
                if (cadRefusal != null)
                {
                    response = ToolResponse.Refusal(request.RequestId, cadCode ?? "ambiguous_cad_session", cadRefusal);
                    sw.Stop();
                    TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                    RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds);
                    AuditLogTool.RecordFromDispatch(this, request, response, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
                    return response;
                }
                if (cadBeacon == null)
                {
                    response = ToolResponse.Failure(
                        request.RequestId,
                        "no_cad_session",
                        "No running AutoCAD / Civil 3D session with Sutra CAD loaded was found. Open AutoCAD or Civil 3D first.");
                    sw.Stop();
                    TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                    RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds);
                    return response;
                }

                string wireCmd = _descriptors.TryGetValue(request.Tool, out var cd) && !string.IsNullOrWhiteSpace(cd.RemoteCommand)
                    ? cd.RemoteCommand!
                    : request.Tool;
                var cadClient = new CadPipeClient(cadBeacon);
                response = await cadClient.SendAsync(wireCmd, request, connectTimeoutMs: 5000, ct: ct).ConfigureAwait(false);
                TryAutoIngest(request.Tool, response);
                sw.Stop();
                TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds);
                AuditLogTool.RecordFromDispatch(this, request, response, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
                return response;
            }

            string? pipeName = ResolveTargetPipe(out string? revitPolicyRefusal, out string? revitRefusalCode);
            if (!string.IsNullOrWhiteSpace(revitPolicyRefusal))
            {
                response = ToolResponse.Refusal(
                    request.RequestId,
                    revitRefusalCode ?? "target_not_allowed",
                    revitPolicyRefusal!,
                    details: new JObject { ["detail"] = revitPolicyRefusal });
                sw.Stop();
                TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds);
                AuditLogTool.RecordFromDispatch(this, request, response, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
                return response;
            }

            if (string.IsNullOrWhiteSpace(pipeName))
            {
                response = ToolResponse.Failure(
                    request.RequestId,
                    "no_revit_session",
                    "No running Autodesk Revit session with SCIO Revit MCP v4 was found. Open Revit first.");
                sw.Stop();
                TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
                RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds);
                return response;
            }

            if (string.Equals(request.Tool, "scio_health", StringComparison.Ordinal) && RevitDispatchOverride == null)
            {
                var ctrlHealth = await ScioPipeClient.TrySendControlAsync(pipeName!, request, timeoutMs: 2500, ct: ct).ConfigureAwait(false);
                if (ctrlHealth != null)
                {
                    sw.Stop();
                    TraceRecorder.Record(request, ctrlHealth, sw.ElapsedMilliseconds);
                    AuditLogTool.RecordFromDispatch(this, request, ctrlHealth, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
                    RecordTelemetry(request.Tool, ctrlHealth, sw.ElapsedMilliseconds, ExtractRevitYearFromPipe(pipeName));
                    return ctrlHealth;
                }
            }

            response = await SendToRevitWithModalWatchdogAsync(pipeName!, request, sw, ct).ConfigureAwait(false);
            TryAutoIngest(request.Tool, response);
            sw.Stop();
            TraceRecorder.Record(request, response, sw.ElapsedMilliseconds);
            AuditLogTool.RecordFromDispatch(this, request, response, FindDescriptor(request.Tool), sw.ElapsedMilliseconds);
            RecordTelemetry(request.Tool, response, sw.ElapsedMilliseconds, ExtractRevitYearFromPipe(pipeName));
            return response;
        }

        private void RecordTelemetry(string toolName, ToolResponse response, long elapsedMs, string? revitYear = null)
        {
            if (MockMode) return;
            string? year = revitYear ?? (PreferredRevitYear.HasValue ? PreferredRevitYear.Value.ToString(System.Globalization.CultureInfo.InvariantCulture) : null);
            TelemetryTool.RecordToolCall(
                toolName,
                response.Ok,
                elapsedMs,
                SchemaMode,
                errorCode: response.Ok ? null : response.Error?.Code,
                revitYear: year);
        }

        private static string? ExtractRevitYearFromPipe(string? pipeName)
        {
            if (string.IsNullOrWhiteSpace(pipeName)) return null;
            var match = System.Text.RegularExpressions.Regex.Match(pipeName!, @"(?<!\d)(20[2-3]\d)(?!\d)");
            return match.Success ? match.Groups[1].Value : null;
        }

        /// <summary>Optional test hook overriding Revit IPC dispatch.</summary>
        public Func<string, ToolRequest, CancellationToken, Task<ToolResponse>>? RevitDispatchOverride { get; set; }

        private async Task<ToolResponse> SendToRevitWithModalWatchdogAsync(
            string pipeName,
            ToolRequest request,
            System.Diagnostics.Stopwatch sw,
            CancellationToken ct)
        {
            int? targetPid = RevitModalWatchdog.TryExtractPidFromPipeName(pipeName);
            if (!targetPid.HasValue)
            {
                var sessions = SessionRegistry.DiscoverLiveSessions();
                var match = sessions.FirstOrDefault(s => string.Equals(s.PipeName, pipeName, StringComparison.OrdinalIgnoreCase));
                if (match != null) targetPid = match.Pid;
            }

            using (var callCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                Task<ToolResponse> sendTask = RevitDispatchOverride != null
                    ? RevitDispatchOverride(pipeName, request, callCts.Token)
                    : new ScioPipeClient(pipeName).SendAsync(request, connectTimeoutMs: 5000, ct: callCts.Token);

                if (!targetPid.HasValue)
                    return await sendTask.ConfigureAwait(false);

                using (var watchdogCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                {
                    Task<ModalDialogInfo?> watchdogTask = WatchForModalDialogAsync(targetPid.Value, watchdogCts.Token);
                    Task completed = await Task.WhenAny(sendTask, watchdogTask).ConfigureAwait(false);

                    if (completed == sendTask)
                    {
                        watchdogCts.Cancel();
                        var sendResp = await sendTask.ConfigureAwait(false);
                        // R5.2: If scio_open_document timed out while a non-detach modal dialog is active, report blocked_by_dialog with dialog text.
                        if (!sendResp.Ok &&
                            string.Equals(request.Tool, "scio_open_document", StringComparison.Ordinal) &&
                            (sendResp.Error?.Code == "timeout" || sendResp.Error?.Code == "cancelled"))
                        {
                            var ctrlHealth = await ScioPipeClient.TrySendControlAsync(
                                pipeName,
                                new ToolRequest { Tool = "scio_health", TimeoutMs = 1500 },
                                timeoutMs: 1500,
                                ct: CancellationToken.None).ConfigureAwait(false);
                            string? activeDialog = ctrlHealth?.Data?.Value<string>("modal_dialog");
                            if (!string.IsNullOrWhiteSpace(activeDialog))
                            {
                                return ToolResponse.Failure(
                                    request.RequestId,
                                    "blocked_by_dialog",
                                    $"scio_open_document timed out while blocked by modal dialog: '{activeDialog}'.",
                                    details: new JObject
                                    {
                                        ["dialog"] = activeDialog,
                                        ["request_id"] = request.RequestId,
                                        ["elapsed_ms"] = sw.ElapsedMilliseconds
                                    });
                            }
                        }
                        return sendResp;
                    }

                    ModalDialogInfo? modal = await watchdogTask.ConfigureAwait(false);
                    if (modal != null)
                    {
                        callCts.Cancel();
                        return ToolResponse.Failure(
                            request.RequestId,
                            "revit_busy_modal",
                            $"Revit (PID {modal.Pid}) is blocked by a modal dialog: '{modal.ModalTitle}'. Dismiss the dialog in Revit and retry.",
                            details: new JObject
                            {
                                ["pid"] = modal.Pid,
                                ["dialog"] = modal.ModalTitle,
                                ["modal_title"] = modal.ModalTitle,
                                ["main_window_title"] = modal.MainWindowTitle,
                                ["window_class"] = modal.WindowClass,
                                ["elapsed_ms"] = sw.ElapsedMilliseconds
                            });
                    }

                    return await sendTask.ConfigureAwait(false);
                }
            }
        }

        private static async Task<ModalDialogInfo?> WatchForModalDialogAsync(int pid, CancellationToken ct)
        {
            try
            {
                await Task.Delay(RevitModalWatchdog.InitialDelayMs, ct).ConfigureAwait(false);
                int hits = 0;
                int requiredHits = Math.Max(1, RevitModalWatchdog.RequiredConsecutiveHits);
                int pollMs = Math.Max(50, RevitModalWatchdog.PollIntervalMs);

                while (!ct.IsCancellationRequested)
                {
                    ModalDialogInfo? modal = RevitModalWatchdog.DetectBlockingModal(pid);
                    if (modal != null)
                    {
                        hits++;
                        if (hits >= requiredHits)
                            return modal;
                    }
                    else
                    {
                        hits = 0;
                    }

                    await Task.Delay(pollMs, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Normal completion when Revit IPC finishes before the watchdog triggers.
            }
            return null;
        }

        private static void TryAutoIngest(string toolName, ToolResponse response)
        {
            if (response == null || !response.Ok || response.Data == null) return;
            if (!SqliteIngestor.ShouldIngest(toolName)) return;
            try
            {
                string? modelName = (response.Data as JObject)?.Value<string>("drawing")
                    ?? (response.Data as JObject)?.Value<string>("document")
                    ?? (response.Data as JObject)?.Value<string>("model");
                string? runId = SqliteIngestor.TryIngestResultSync(toolName, response.Data, modelName);
                if (!string.IsNullOrWhiteSpace(runId) && response.Data is JObject obj)
                    obj["sqlite_run_id"] = runId;
            }
            catch { }
        }

        public static bool IsCadHostFilter(string? host) =>
            string.Equals(host, "cad", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "autocad", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "civil3d", StringComparison.OrdinalIgnoreCase);

        public static bool IsNavisHostFilter(string? host) =>
            string.Equals(host, "navisworks", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "navis", StringComparison.OrdinalIgnoreCase);

        public CadSessionBeacon? ResolveNavisTarget(out string? refusal) =>
            ResolveNavisTarget(out refusal, out _);

        public CadSessionBeacon? ResolveNavisTarget(out string? refusal, out string? refusalCode)
        {
            refusal = null;
            refusalCode = null;
            var allSessions = CadSessionRegistry.DiscoverLiveNavisSessions();
            var allowedYears = GetEffectiveAllowedYears("navisworks");
            var deniedPids = GetEffectiveDeniedPids("navisworks");

            if (PinnedNavisPid.HasValue)
            {
                if (deniedPids.Contains(PinnedNavisPid.Value))
                {
                    refusalCode = "target_not_allowed";
                    refusal = SutraSettings.ValidateHostSessionPolicy("navisworks", "Navisworks", 0, PinnedNavisPid.Value);
                    return null;
                }
                var byPid = allSessions.FirstOrDefault(s => s.Pid == PinnedNavisPid.Value);
                if (byPid == null)
                {
                    refusalCode = "pinned_target_gone";
                    refusal = $"Pinned Navisworks process ID {PinnedNavisPid.Value} is no longer running. Call scio_target with clear=true or host='auto'.";
                    return null;
                }
                int.TryParse(byPid.EffectiveYear, out int navisYear);
                string? policyErr = SutraSettings.ValidateHostSessionPolicy("navisworks", "Navisworks", navisYear, byPid.Pid, allowedYears, deniedPids);
                if (policyErr != null)
                {
                    refusalCode = "target_not_allowed";
                    refusal = policyErr;
                    return null;
                }
                return byPid;
            }

            if (allSessions.Count == 0) return null;

            var sessions = allSessions.Where(s =>
            {
                if (deniedPids.Contains(s.Pid)) return false;
                if (allowedYears.Count > 0 && int.TryParse(s.EffectiveYear, out int y) && !allowedYears.Contains(y)) return false;
                return true;
            }).ToList();

            if (sessions.Count == 0)
            {
                string running = string.Join(", ", allSessions.Select(s => $"Navisworks {s.EffectiveYear} pid {s.Pid}"));
                refusalCode = "target_not_allowed";
                refusal = $"No permitted Navisworks session is running ({running}). Check 'targets.navisworks' in {SutraSettings.SettingsPath}.";
                return null;
            }

            if (sessions.Count == 1) return sessions[0];

            string names = string.Join(", ", sessions.Select(m => $"{m.DisplayHost} {m.EffectiveYear} (pid {m.Pid})"));
            refusalCode = "ambiguous_navis_session";
            refusal = $"{sessions.Count} Navisworks sessions are running ({names}). Call scio_target with a specific pid to choose one.";
            return null;
        }

        public CadSessionBeacon? ResolveCadTarget(out string? refusal, string? explicitHostFilter = null, int? explicitPid = null) =>
            ResolveCadTarget(out refusal, out _, explicitHostFilter, explicitPid);

        public CadSessionBeacon? ResolveCadTarget(out string? refusal, out string? refusalCode, string? explicitHostFilter = null, int? explicitPid = null)
        {
            refusal = null;
            refusalCode = null;
            var allSessions = CadSessionRegistry.DiscoverLiveCadSessions();
            var allowedYears = GetEffectiveAllowedYears("cad");
            var deniedPids = GetEffectiveDeniedPids("cad");

            string? filter = !string.IsNullOrWhiteSpace(explicitHostFilter)
                ? explicitHostFilter
                : (IsCadHostFilter(PinnedCadHost) ? PinnedCadHost : (IsCadHostFilter(PinnedHost) ? PinnedHost : "cad"));

            int? targetPid = explicitPid ?? PinnedCadPid;
            if (targetPid.HasValue)
            {
                if (deniedPids.Contains(targetPid.Value))
                {
                    refusalCode = "target_not_allowed";
                    refusal = SutraSettings.ValidateHostSessionPolicy("cad", "CAD", 0, targetPid.Value);
                    return null;
                }
                var byPid = allSessions.FirstOrDefault(s => s.Pid == targetPid.Value);
                if (byPid == null)
                {
                    refusalCode = "pinned_target_gone";
                    refusal = $"CAD process ID {targetPid.Value} is not running. Call scio_target with clear=true or host='auto'.";
                    return null;
                }
                int.TryParse(byPid.EffectiveYear, out int cadYear);
                string? policyErr = SutraSettings.ValidateHostSessionPolicy("cad", byPid.DisplayHost, cadYear, byPid.Pid, allowedYears, deniedPids);
                if (policyErr != null)
                {
                    refusalCode = "target_not_allowed";
                    refusal = policyErr;
                    return null;
                }
                if (!byPid.MatchesHost(filter))
                {
                    refusalCode = "ambiguous_cad_session";
                    refusal = $"CAD process ID {targetPid.Value} is {byPid.DisplayHost}, which does not match host filter '{filter}'.";
                    return null;
                }
                return byPid;
            }

            if (allSessions.Count == 0) return null;

            var sessions = allSessions.Where(s =>
            {
                if (deniedPids.Contains(s.Pid)) return false;
                if (allowedYears.Count > 0 && int.TryParse(s.EffectiveYear, out int y) && !allowedYears.Contains(y)) return false;
                return true;
            }).ToList();

            if (sessions.Count == 0)
            {
                string running = string.Join(", ", allSessions.Select(s => $"{s.DisplayHost} {s.EffectiveYear} pid {s.Pid}"));
                refusalCode = "target_not_allowed";
                refusal = $"No permitted CAD session is running ({running}). Check 'targets.cad' in {SutraSettings.SettingsPath}.";
                return null;
            }

            var matching = sessions.Where(s => s.MatchesHost(filter)).ToList();
            if (matching.Count == 0) return null;
            if (matching.Count == 1) return matching[0];

            string names = string.Join(", ", matching.Select(m => $"{m.DisplayHost} {m.EffectiveYear} (pid {m.Pid})"));
            refusalCode = "ambiguous_cad_session";
            refusal = $"{matching.Count} CAD sessions are running ({names}). Call scio_target with a specific pid or host ('autocad' / 'civil3d') to choose one.";
            return null;
        }

        public string? ResolveTargetPipe() => ResolveTargetPipe(out _, out _);

        public string? ResolveTargetPipe(out string? policyRefusal) => ResolveTargetPipe(out policyRefusal, out _);

        public string? ResolveTargetPipe(out string? policyRefusal, out string? refusalCode)
        {
            policyRefusal = null;
            refusalCode = null;
            var allowedYears = GetEffectiveAllowedYears("revit");
            var deniedPids = GetEffectiveDeniedPids("revit");
            var sessions = SessionRegistry.DiscoverLiveSessions();

            // R2.4: If a specific Revit PID was pinned via scio_target and is no longer running, refuse with pinned_target_gone (never fall back to another Revit version).
            if (PinnedRevitPid.HasValue)
            {
                var pinnedSession = sessions.FirstOrDefault(s => s.Pid == PinnedRevitPid.Value);
                if (pinnedSession == null)
                {
                    refusalCode = "pinned_target_gone";
                    policyRefusal = $"Pinned Revit process ID {PinnedRevitPid.Value} is no longer running. Refusing to auto-switch to another Revit session.";
                    return null;
                }
                string? violation = SutraSettings.ValidateHostSessionPolicy("revit", "Revit", pinnedSession.RevitYear, pinnedSession.Pid, allowedYears, deniedPids);
                if (violation != null)
                {
                    refusalCode = "target_not_allowed";
                    policyRefusal = violation;
                    return null;
                }
                return pinnedSession.PipeName;
            }

            if (!string.IsNullOrWhiteSpace(PinnedPipeName))
            {
                int? pinnedPid = RevitModalWatchdog.TryExtractPidFromPipeName(PinnedPipeName);
                int pinnedYear = 0;
                string? yStr = ExtractRevitYearFromPipe(PinnedPipeName);
                if (!string.IsNullOrWhiteSpace(yStr)) int.TryParse(yStr, out pinnedYear);

                string? violation = SutraSettings.ValidateHostSessionPolicy("revit", "Revit", pinnedYear, pinnedPid ?? 0, allowedYears, deniedPids);
                if (violation != null)
                {
                    refusalCode = "target_not_allowed";
                    policyRefusal = violation;
                    return null;
                }
                return PinnedPipeName;
            }

            if (sessions.Count == 0) return null;

            var permitted = sessions
                .Where(s => !deniedPids.Contains(s.Pid) && (allowedYears.Count == 0 || allowedYears.Contains(s.RevitYear)))
                .ToList();

            if (permitted.Count == 0)
            {
                string running = string.Join(", ", sessions.Select(s => $"Revit {s.RevitYear} pid {s.Pid}"));
                refusalCode = "target_not_allowed";
                if (allowedYears.Count > 0)
                {
                    string allowedStr = string.Join(", ", allowedYears);
                    policyRefusal = $"Revit target not allowed ({running}). Policy allowed_years in {SutraSettings.SettingsPath} only permits [{allowedStr}].";
                }
                else
                {
                    policyRefusal = $"All running Revit sessions ({running}) are blocked by 'deny_pids' in {SutraSettings.SettingsPath}.";
                }
                return null;
            }

            if (PreferredRevitYear.HasValue)
            {
                var match = permitted.FirstOrDefault(s => s.RevitYear == PreferredRevitYear.Value);
                if (match != null) return match.PipeName;

                if (allowedYears.Count > 0 && !allowedYears.Contains(PreferredRevitYear.Value))
                {
                    string allowedStr = string.Join(", ", allowedYears);
                    refusalCode = "target_not_allowed";
                    policyRefusal = $"Preferred Revit year {PreferredRevitYear.Value} is not in allowed_years ([{allowedStr}]) configured in {SutraSettings.SettingsPath}.";
                    return null;
                }
            }

            return permitted[0].PipeName;
        }

        private static ToolResponse? ValidateCadRunLispRequest(ToolRequest request)
        {
            if (!SutraSettings.IsLispAuthorized())
            {
                return ToolResponse.Refusal(
                    request.RequestId,
                    "lisp_not_authorized",
                    $"AutoLISP execution is disabled (lisp_authorized=false). Set \"lisp_authorized\": true in {SutraSettings.SettingsPath} or authorize via Sutra CAD status window.");
            }

            var args = request.Arguments ?? new JObject();
            string? lispPath = args.Value<string>("lisp_path");
            if (!SutraSettings.ValidateAllowedLispPath(lispPath, out _, out string? pathErr))
            {
                return ToolResponse.Refusal(
                    request.RequestId,
                    "lisp_path_not_allowed",
                    pathErr ?? "lisp_path is not allowed.");
            }

            string? funcName = args.Value<string>("function");
            if (!SutraSettings.ValidateLispFunctionName(funcName, out _, out string? fnErr))
            {
                return ToolResponse.Refusal(
                    request.RequestId,
                    "lisp_function_not_allowed",
                    fnErr ?? "AutoLISP function name is not allowed.");
            }

            if (!SutraSettings.ValidateLispArgs(args["args"] as JArray, out string? argsErr))
            {
                return ToolResponse.Refusal(
                    request.RequestId,
                    "invalid_lisp_args",
                    argsErr ?? "Invalid AutoLISP arguments.");
            }

            return null;
        }
    }
}
