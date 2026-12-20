using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Autodesk.Revit.UI;
using Autodesk.Revit.UI.Events;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Ipc;
using Scio.Revit.Sdk;
using Scio.Revit.Ui;

namespace Scio.Revit.Host
{
    /// <summary>
    /// Bounded FIFO ExternalEvent dispatcher executing IRevitCommands safely on Revit's UI thread.
    /// </summary>
    public sealed class RevitCommandDispatcher : IExternalEventHandler
    {
        public const int MaxQueueDepth = 16;

        private sealed class PendingWork
        {
            public ToolRequest Request { get; }
            public TaskCompletionSource<ToolResponse> Completion { get; }
            public Stopwatch EnqueuedAt { get; } = Stopwatch.StartNew();
            public CancellationTokenRegistration CancelRegistration { get; set; }

            public PendingWork(ToolRequest request)
            {
                Request = request;
                Completion = new TaskCompletionSource<ToolResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
        }

        private readonly Dictionary<string, IRevitCommand> _commands = new Dictionary<string, IRevitCommand>(StringComparer.Ordinal);
        private readonly ConcurrentQueue<PendingWork> _queue = new ConcurrentQueue<PendingWork>();
        private readonly RequestCancellationRegistry _cancelRegistry = new RequestCancellationRegistry();
        private readonly HostBusyTracker _busyTracker = new HostBusyTracker();
        private readonly int _revitYear;
        private ExternalEvent? _externalEvent;
        private int _queuedCount;
        private volatile JObject? _cachedActiveDocument;

        public PermissionProfile PermissionProfile { get; set; } = PermissionProfile.SafeWrite;
        public bool IsPaused { get; set; }
        public List<string> LoadedModules { get; } = new List<string>();
        public List<string> ModuleLoadErrors { get; } = new List<string>();

        public RevitCommandDispatcher(int revitYear)
        {
            _revitYear = revitYear;
            Register(new HealthCommand(this));
        }

        public void LoadModules(string? baseDirectory = null)
        {
            var report = RevitModuleLoader.DiscoverAndLoad(baseDirectory);
            LoadedModules.Clear();
            LoadedModules.AddRange(report.LoadedModules);
            ModuleLoadErrors.Clear();
            ModuleLoadErrors.AddRange(report.Errors);
            foreach (var cmd in report.Commands)
            {
                Register(cmd);
            }
        }

        public void AttachExternalEvent(ExternalEvent externalEvent)
        {
            _externalEvent = externalEvent ?? throw new ArgumentNullException(nameof(externalEvent));
        }

        public void Register(IRevitCommand command)
        {
            if (command == null) throw new ArgumentNullException(nameof(command));
            _commands[command.Descriptor.Name] = command;
        }

        public IReadOnlyList<ToolDescriptor> ListDescriptors() =>
            _commands.Values.Select(c => c.Descriptor).OrderBy(d => d.Name, StringComparer.Ordinal).ToList();

        public string ContractHash => JsonSchemaBuilder.ComputeContractHash(ListDescriptors());

        public Task<ToolResponse> HandleControlRequestAsync(ToolRequest request, CancellationToken ct)
        {
            if (string.Equals(request.Tool, "_scio_cancel", StringComparison.Ordinal) ||
                string.Equals(request.Tool, "cancel", StringComparison.OrdinalIgnoreCase))
            {
                string? targetId = request.Arguments?.Value<string>("request_id");
                bool cancelAll = request.Arguments?.Value<bool?>("all") == true || string.IsNullOrWhiteSpace(targetId);
                int cancelledCount = cancelAll ? _cancelRegistry.CancelAll() : (_cancelRegistry.Cancel(targetId) ? 1 : 0);
                return Task.FromResult(ToolResponse.Success(
                    request.RequestId,
                    new JObject
                    {
                        ["cancelled"] = true,
                        ["out_of_band"] = true,
                        ["request_id"] = targetId,
                        ["cancelled_count"] = cancelledCount
                    },
                    $"Dispatched cancellation signal ({cancelledCount} active match(es))."));
            }

            if (string.Equals(request.Tool, "scio_health", StringComparison.Ordinal))
            {
                return Task.FromResult(BuildOffThreadHealthResponse(request.RequestId));
            }

            return Task.FromResult(ToolResponse.Refusal(
                request.RequestId,
                "unknown_control_command",
                $"Control channel does not support '{request.Tool}'."));
        }

        public ToolResponse BuildOffThreadHealthResponse(string requestId)
        {
            var snap = _busyTracker.GetSnapshot(Math.Max(0, Volatile.Read(ref _queuedCount)));
            var data = new JObject
            {
                ["status"] = "healthy",
                ["host"] = "revit",
                ["product"] = "Sutra — Revit MCP",
                ["version"] = RevitBridgeApp.CurrentVersion,
                ["year"] = _revitYear,
                ["revit_year"] = _revitYear,
                ["pid"] = Process.GetCurrentProcess().Id,
                ["permission_profile"] = PermissionProfile.ToString(),
                ["paused"] = IsPaused,
                ["contract_hash"] = ContractHash,
                ["registered_tools"] = _commands.Count,
                ["loaded_modules"] = new JArray(LoadedModules),
                ["module_load_errors"] = new JArray(ModuleLoadErrors),
                ["active_document"] = _cachedActiveDocument?.DeepClone(),
                ["out_of_band"] = true,
                ["busy"] = snap.Busy,
                ["current"] = snap.CurrentObject,
                ["queue_length"] = snap.QueuedRequests,
                ["modal_dialog"] = snap.ModalDialog,
                ["current_operation"] = snap.CurrentOperation,
                ["current_request_id"] = snap.CurrentRequestId,
                ["current_started_utc"] = snap.CurrentStartedUtc?.ToString("O"),
                ["current_elapsed_ms"] = snap.CurrentElapsedMs,
                ["queued_requests"] = snap.QueuedRequests
            };
            if (snap.Progress != null)
            {
                data["progress"] = snap.Progress.ToJson();
            }
            var cachedUpdate = SutraUpdateChecker.TryGetCachedUpdate(RevitBridgeApp.CurrentVersion);
            if (cachedUpdate != null && cachedUpdate.UpdateAvailable)
            {
                data["update_available"] = new JObject
                {
                    ["latest_version"] = cachedUpdate.LatestVersion,
                    ["download_url"] = cachedUpdate.DownloadUrl,
                    ["release_url"] = cachedUpdate.ReleaseUrl
                };
            }
            string summary = snap.Busy
                ? $"Busy on Revit {_revitYear} running '{snap.CurrentOperation}' ({snap.CurrentElapsedMs} ms, queued={snap.QueuedRequests})."
                : $"Healthy on Revit {_revitYear} ({_commands.Count} tools, idle).";
            return ToolResponse.Success(requestId, data, summary);
        }

        public Task<ToolResponse> EnqueueAsync(ToolRequest request, CancellationToken ct)
        {
            // Out-of-band control commands never touch Revit's UI thread.
            if (string.Equals(request.Tool, "_scio_cancel", StringComparison.Ordinal) ||
                string.Equals(request.Tool, "scio_health", StringComparison.Ordinal))
            {
                return HandleControlRequestAsync(request, ct);
            }

            if (string.Equals(request.Tool, "_scio_catalog", StringComparison.Ordinal))
            {
                var catalog = new JObject
                {
                    ["revit_year"] = _revitYear,
                    ["contract_hash"] = ContractHash,
                    ["permission_profile"] = PermissionProfile.ToString(),
                    ["loaded_modules"] = new JArray(LoadedModules),
                    ["tools"] = JArray.FromObject(ListDescriptors())
                };
                return Task.FromResult(ToolResponse.Success(request.RequestId, catalog, $"Catalog with {_commands.Count} tools."));
            }

            if (_externalEvent == null)
                return Task.FromResult(ToolResponse.Failure(request.RequestId, "host_not_ready", "Revit ExternalEvent dispatcher is not attached."));

            if (request.IsExpired())
            {
                return Task.FromResult(ToolResponse.Failure(
                    request.RequestId,
                    "expired_in_queue",
                    $"Request '{request.Tool}' expired before enqueue (deadline_utc {request.DeadlineUtc:O} passed)."));
            }

            // R3.3 Single-flight rule: non-job requests fail fast with "busy"; jobs may queue up to MaxJobQueue (5).
            int currentQueued = Volatile.Read(ref _queuedCount);
            if (!request.IsJob && (_busyTracker.IsBusy || currentQueued > 0))
            {
                var snap = _busyTracker.GetSnapshot(Math.Max(0, currentQueued));
                snap.Busy = true;
                return Task.FromResult(ToolResponse.Refusal(
                    request.RequestId,
                    "busy",
                    $"Revit host is busy executing '{snap.CurrentOperation ?? "pending_request"}' ({snap.CurrentElapsedMs} ms elapsed). Poll scio_health and retry when idle.",
                    details: snap.ToJson()));
            }
            if (request.IsJob && currentQueued >= HostBusySnapshot.MaxJobQueue)
            {
                return Task.FromResult(ToolResponse.Refusal(
                    request.RequestId,
                    "job_queue_full",
                    $"Revit job queue is full (max {HostBusySnapshot.MaxJobQueue})."));
            }

            if (Interlocked.Increment(ref _queuedCount) > MaxQueueDepth)
            {
                Interlocked.Decrement(ref _queuedCount);
                return Task.FromResult(ToolResponse.Refusal(request.RequestId, "queue_full", $"Revit bridge queue is full (max {MaxQueueDepth})."));
            }

            var work = new PendingWork(request);
            if (ct.CanBeCanceled)
            {
                work.CancelRegistration = ct.Register(() => work.Completion.TrySetCanceled(ct));
            }
            _queue.Enqueue(work);
            _externalEvent.Raise();

            return work.Completion.Task;
        }

        public void Execute(UIApplication app)
        {
            while (_queue.TryDequeue(out var work))
            {
                Interlocked.Decrement(ref _queuedCount);
                work.CancelRegistration.Dispose();
                if (work.Completion.Task.IsCanceled) continue;

                long queuedMs = work.EnqueuedAt.ElapsedMilliseconds;

                // Discard requests whose deadline_utc already passed while waiting in queue.
                if (work.Request.IsExpired())
                {
                    var expiredReply = ToolResponse.Failure(
                        work.Request.RequestId,
                        "expired_in_queue",
                        $"Request '{work.Request.Tool}' expired in queue (deadline_utc {work.Request.DeadlineUtc:O} passed before execution).");
                    expiredReply.QueuedMs = queuedMs;
                    expiredReply.ElapsedMs = 0;
                    work.Completion.TrySetResult(expiredReply);
                    continue;
                }

                var execSw = Stopwatch.StartNew();
                ToolResponse reply;
                _busyTracker.TryBegin(work.Request.RequestId, work.Request.Tool, out _, Math.Max(0, Volatile.Read(ref _queuedCount)));

                using (var cts = _cancelRegistry.Register(work.Request.RequestId, work.Request.DeadlineUtc))
                {
                try
                {
                    if (cts.IsCancellationRequested)
                    {
                        reply = ToolResponse.Failure(work.Request.RequestId, "cancelled", $"Request '{work.Request.Tool}' was cancelled before execution.");
                    }
                    else
                    if (string.Equals(work.Request.Tool, "_scio_catalog", StringComparison.Ordinal))
                    {
                        var catalog = new JObject
                        {
                            ["revit_year"] = _revitYear,
                            ["contract_hash"] = ContractHash,
                            ["permission_profile"] = PermissionProfile.ToString(),
                            ["loaded_modules"] = new JArray(LoadedModules),
                            ["tools"] = JArray.FromObject(ListDescriptors())
                        };
                        reply = ToolResponse.Success(work.Request.RequestId, catalog, $"Catalog with {_commands.Count} tools.");
                    }
                    else if (IsPaused && !string.Equals(work.Request.Tool, "scio_health", StringComparison.Ordinal))
                    {
                        reply = ToolResponse.Refusal(work.Request.RequestId, "bridge_paused", "SCIO Revit MCP bridge is currently paused by the user in Revit.");
                    }
                    else if (!_commands.TryGetValue(work.Request.Tool, out var command))
                    {
                        reply = ToolResponse.Refusal(work.Request.RequestId, "unknown_tool", $"Tool '{work.Request.Tool}' is not registered in Revit Host.");
                    }
                    else if (PermissionProfile == PermissionProfile.ReadOnly &&
                             !command.Descriptor.ReadOnly &&
                             !ToolPackResolver.IsReadOnlyActionCall(work.Request.Tool, work.Request.Arguments))
                    {
                        reply = ToolResponse.Refusal(work.Request.RequestId, "write_not_authorized", $"Tool '{work.Request.Tool}' requires SafeWrite or UnsafeCode permission.");
                    }
                    else
                    {
                        if (string.IsNullOrWhiteSpace(work.Request.TargetDocument) && work.Request.Arguments != null)
                        {
                            work.Request.TargetDocument =
                                work.Request.Arguments.Value<string>("document") ??
                                work.Request.Arguments.Value<string>("target_document");
                        }

                        var activeDoc = app.ActiveUIDocument?.Document;
                        _cachedActiveDocument = activeDoc == null ? null : new JObject
                        {
                            ["title"] = activeDoc.Title,
                            ["path"] = activeDoc.PathName,
                            ["is_workshared"] = activeDoc.IsWorkshared,
                            ["is_family_document"] = activeDoc.IsFamilyDocument
                        };

                        var ctx = new RevitContext(app, PermissionProfile, _revitYear, cts.Token)
                        {
                            ReportModalDialog = msg => _busyTracker.SetModalDialog(msg),
                            ReportProgress = p => _busyTracker.SetProgress(p)
                        };
                        EventHandler<DialogBoxShowingEventArgs> onDialog = (_, e) => HandleModalDialog(e, ctx);
                        app.DialogBoxShowing += onDialog;
                        try
                        {
                            reply = command.Execute(ctx, work.Request);
                        }
                        finally
                        {
                            app.DialogBoxShowing -= onDialog;
                        }

                        if (ctx.SuppressedDialogs.Count > 0)
                        {
                            if (reply.Data is JObject dataObj && dataObj["suppressed_dialogs"] == null)
                                dataObj["suppressed_dialogs"] = new JArray(ctx.SuppressedDialogs);
                            if (!string.IsNullOrWhiteSpace(reply.Summary))
                                reply.Summary = $"{reply.Summary} ({ctx.SuppressedDialogs.Count} modal dialog(s) auto-dismissed)";
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    reply = ToolResponse.Failure(work.Request.RequestId, "cancelled", $"Request '{work.Request.Tool}' was cancelled.");
                }
                catch (Exception ex)
                {
                    reply = ToolResponse.Failure(work.Request.RequestId, "revit_command_exception", ex.Message);
                }
                finally
                {
                    _cancelRegistry.Unregister(work.Request.RequestId, cts);
                    _busyTracker.End(work.Request.RequestId);
                }

                reply.QueuedMs = queuedMs;
                reply.ElapsedMs = execSw.ElapsedMilliseconds;
                work.Completion.TrySetResult(reply);
                }
            }
        }

        public string GetName() => "SCIO Revit MCP v4 Dispatcher";

        private static void HandleModalDialog(DialogBoxShowingEventArgs e, RevitContext ctx)
        {
            if (ctx.CustomDialogHandlerActive) return;
            string dialogId = e.DialogId ?? string.Empty;
            string message = string.Empty;
            string kind = e.GetType().Name;
            bool overridden = false;
            int chosenResult = 0;

            try
            {
                if (e is TaskDialogShowingEventArgs td)
                {
                    message = td.Message ?? string.Empty;
                    int[] candidates =
                    {
                        (int)TaskDialogResult.Close,
                        (int)TaskDialogResult.Ok,
                        (int)TaskDialogResult.Cancel,
                        (int)TaskDialogResult.No,
                        (int)TaskDialogResult.CommandLink1
                    };
                    foreach (int code in candidates)
                    {
                        if (e.OverrideResult(code))
                        {
                            overridden = true;
                            chosenResult = code;
                            break;
                        }
                    }
                }
                else if (e is MessageBoxShowingEventArgs mb)
                {
                    message = mb.Message ?? string.Empty;
                    int[] candidates = { 1, 2, 7 }; // IDOK, IDCANCEL, IDNO
                    foreach (int code in candidates)
                    {
                        if (e.OverrideResult(code))
                        {
                            overridden = true;
                            chosenResult = code;
                            break;
                        }
                    }
                }
                else
                {
                    int[] candidates = { 1, 2 };
                    foreach (int code in candidates)
                    {
                        if (e.OverrideResult(code))
                        {
                            overridden = true;
                            chosenResult = code;
                            break;
                        }
                    }
                }
            }
            catch
            {
                // Never throw from a Revit DialogBoxShowing handler.
            }

            ctx.SuppressedDialogs.Add(new JObject
            {
                ["dialog_id"] = dialogId,
                ["kind"] = kind,
                ["message"] = message,
                ["overridden"] = overridden,
                ["override_result"] = chosenResult,
                ["timestamp_utc"] = DateTime.UtcNow.ToString("O")
            });
        }

        [ScioTool("scio_health", "core", "Check SCIO Revit MCP v4 bridge health, active document, loaded modules, and contract hash.", ReadOnly = true)]
        private sealed class HealthCommand : IRevitCommand
        {
            private readonly RevitCommandDispatcher _owner;

            public HealthCommand(RevitCommandDispatcher owner) => _owner = owner;

            public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(HealthCommand));

            public ToolResponse Execute(RevitContext context, ToolRequest request)
            {
                var doc = context.ActiveDocument;
                var data = new JObject
                {
                    ["status"] = "healthy",
                    ["product"] = "Sutra — Revit MCP",
                    ["version"] = RevitBridgeApp.CurrentVersion,
                    ["revit_year"] = context.RevitYear,
                    ["permission_profile"] = context.PermissionProfile.ToString(),
                    ["paused"] = _owner.IsPaused,
                    ["contract_hash"] = _owner.ContractHash,
                    ["registered_tools"] = _owner._commands.Count,
                    ["loaded_modules"] = new JArray(_owner.LoadedModules),
                    ["module_load_errors"] = new JArray(_owner.ModuleLoadErrors),
                    ["active_document"] = doc == null ? null : new JObject
                    {
                        ["title"] = doc.Title,
                        ["path"] = doc.PathName,
                        ["is_workshared"] = doc.IsWorkshared,
                        ["is_family_document"] = doc.IsFamilyDocument
                    }
                };
                var cachedUpdate = SutraUpdateChecker.TryGetCachedUpdate(RevitBridgeApp.CurrentVersion);
                if (cachedUpdate != null && cachedUpdate.UpdateAvailable)
                {
                    data["update_available"] = new JObject
                    {
                        ["latest_version"] = cachedUpdate.LatestVersion,
                        ["download_url"] = cachedUpdate.DownloadUrl,
                        ["release_url"] = cachedUpdate.ReleaseUrl
                    };
                }
                return ToolResponse.Success(request.RequestId, data, $"Healthy on Revit {context.RevitYear} ({_owner._commands.Count} tools).");
            }
        }
    }

    /*
     *   ____  _   _ _____ ____      _        ____   ____ ___ ___    ____   ____
     *  / ___|| | | |_   _|  _ \    / \      / ___| / ___|_ _/ _ \  |  _ \ / ___|
     *  \___ \| | | | | | | |_) |  / _ \     \___ \| |    | | | | | | | | | |
     *   ___) | |_| | | | |  _ <  / ___ \     ___) | |___ | | |_| | | |_| | |___
     *  |____/ \___/  |_| |_| \_\/_/   \_\   |____/ \____|___\___/  |____/ \____|
     *
     *  "Hecho en obra real, no en laboratorio." — Marco Poma / SCIO DC
     *  "Cada script que se repite dos veces se convierte en herramienta."
     */
    /// <summary>
    /// Clean-room Revit ExternalApplication entry point for SCIO Revit MCP v4.
    /// </summary>
    public sealed class RevitBridgeApp : IExternalApplication
    {
        internal static string CurrentVersion { get; } = ResolveAssemblyVersion();

        private static string ResolveAssemblyVersion()
        {
            var asm = typeof(RevitBridgeApp).Assembly;
            var info = (System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
                asm, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
            if (info != null && !string.IsNullOrWhiteSpace(info.InformationalVersion))
            {
                int plus = info.InformationalVersion.IndexOf('+');
                return plus > 0 ? info.InformationalVersion.Substring(0, plus) : info.InformationalVersion;
            }
            var v = asm.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.5.0";
        }

        private ScioPipeServer? _pipeServer;
        private ScioPipeServer? _controlPipeServer;
        private RevitCommandDispatcher? _dispatcher;
        private int _revitYear;
        private int _pid;

        public Result OnStartup(UIControlledApplication application)
        {
            _pid = Process.GetCurrentProcess().Id;
            int.TryParse(application.ControlledApplication.VersionNumber, out _revitYear);
            if (_revitYear == 0) _revitYear = 2026;

            _dispatcher = new RevitCommandDispatcher(_revitYear);
            _dispatcher.PermissionProfile = SutraSettings.ReadPersistedPermissionProfile() ?? PermissionProfile.SafeWrite;
            _dispatcher.LoadModules();
            var externalEvent = ExternalEvent.Create(_dispatcher);
            _dispatcher.AttachExternalEvent(externalEvent);

            string pipeName = SessionRegistry.BuildPipeName(_revitYear, _pid);
            _pipeServer = new ScioPipeServer(pipeName, _dispatcher.EnqueueAsync);
            _pipeServer.Start();
            _controlPipeServer = new ScioPipeServer(ScioPipeClient.GetControlPipeName(pipeName), _dispatcher.HandleControlRequestAsync);
            _controlPipeServer.Start();

            SessionRegistry.WriteBeacon(new RevitSessionBeacon
            {
                PipeName = pipeName,
                Pid = _pid,
                RevitYear = _revitYear,
                Version = CurrentVersion,
                ContractHash = _dispatcher.ContractHash
            });

            ScioBridgeUiHooks.GetStatus = () => new ScioBridgeStatusSnapshot
            {
                Version = CurrentVersion,
                RevitYear = _revitYear,
                PipeName = pipeName,
                ContractHash = _dispatcher.ContractHash,
                RegisteredTools = _dispatcher.ListDescriptors().Count,
                PermissionProfile = _dispatcher.PermissionProfile,
                IsPaused = _dispatcher.IsPaused,
                LoadedModules = new List<string>(_dispatcher.LoadedModules),
                ModuleLoadErrors = new List<string>(_dispatcher.ModuleLoadErrors)
            };
            ScioBridgeUiHooks.TogglePause = () =>
            {
                _dispatcher.IsPaused = !_dispatcher.IsPaused;
                return _dispatcher.IsPaused;
            };
            ScioBridgeUiHooks.TogglePythonAccess = () =>
            {
                _dispatcher.PermissionProfile = _dispatcher.PermissionProfile == PermissionProfile.UnsafeCode
                    ? PermissionProfile.SafeWrite
                    : PermissionProfile.UnsafeCode;
                try { SutraSettings.PersistPermissionProfile(_dispatcher.PermissionProfile); } catch { }
                return _dispatcher.PermissionProfile;
            };
            ScioBridgeUiHooks.SetPermissionProfile = profile =>
            {
                _dispatcher.PermissionProfile = profile;
                try { SutraSettings.PersistPermissionProfile(_dispatcher.PermissionProfile); } catch { }
                return _dispatcher.PermissionProfile;
            };
            ScioRibbon.Build(application);

            // First-run welcome dialog for strictly opt-in anonymous telemetry,
            // plus a silent 24h-cached background check for newer Sutra releases.
            // Deferred to ApplicationInitialized so Revit's main window is ready
            // and never blocks startup.
            int startupChecked = 0;
            application.ControlledApplication.ApplicationInitialized += (sender, args) =>
            {
                if (Interlocked.Exchange(ref startupChecked, 1) != 0) return;
                try
                {
                    IntPtr owner = IntPtr.Zero;
                    try { owner = Process.GetCurrentProcess().MainWindowHandle; } catch { }

                    bool showedWelcome = false;
                    if (!TelemetryPreferences.HasAnsweredWelcomePrompt())
                    {
                        WelcomeTelemetryDialog.ShowIfFirstRun(owner, CurrentVersion);
                        showedWelcome = true;
                    }

                    // Skip update modal on the very first run to avoid stacking two dialogs,
                    // but still refresh the background cache for subsequent startups / scio_health.
                    UpdateAvailableDialog.CheckInBackground(owner, CurrentVersion, showModal: !showedWelcome);
                }
                catch { /* never fail Revit startup */ }
            };

            return Result.Succeeded;
        }

        public Result OnShutdown(UIControlledApplication application)
        {
            SessionRegistry.RemoveBeacon(_revitYear, _pid);
            _controlPipeServer?.Dispose();
            _controlPipeServer = null;
            _pipeServer?.Dispose();
            _pipeServer = null;
            return Result.Succeeded;
        }
    }
}
