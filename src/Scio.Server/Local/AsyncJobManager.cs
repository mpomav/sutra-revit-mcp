using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Ipc;

namespace Scio.Server
{
    /// <summary>
    /// Bounded asynchronous job queue for long-running MCP tool calls (scio_submit_job / scio_job_status).
    /// Supports per-tool default timeouts (F7: scio_ifc_batch = 5400s) and keeps non-cancellable Revit API
    /// jobs in status='running' while Revit is still actively executing past the transport deadline.
    /// </summary>
    public sealed class AsyncJobManager
    {
        public const int MaxJobQueuePerHost = 5;
        public const int DefaultJobTimeoutSec = 1800;
        public const int MaxJobTimeoutSec = 10800;

        /// <summary>
        /// F7: Per-tool default job_timeout_sec overrides (in seconds).
        /// </summary>
        public static readonly IReadOnlyDictionary<string, int> PerToolDefaultTimeoutSec =
            new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
            {
                ["scio_ifc_batch"] = 5400,
                ["scio_export_ifc"] = 3600,
                ["scio_export_nwc"] = 3600,
                ["scio_export_nwc_view"] = 3600,
                ["scio_nwc_batch_export"] = 3600,
                ["scio_batch_queue"] = 5400
            };

        /// <summary>
        /// F7: Revit API tools whose underlying native call cannot be cancelled mid-flight.
        /// If the IPC transport deadline elapses while Revit's control health still reports busy,
        /// the job remains in 'running' until Revit completes instead of prematurely marking 'failed/timeout'.
        /// </summary>
        public static readonly HashSet<string> NonCancellableRevitTools =
            new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            {
                "scio_ifc_batch",
                "scio_export_ifc",
                "scio_export_nwc",
                "scio_export_nwc_view",
                "scio_nwc_batch_export",
                "scio_export_dwg",
                "scio_export_pdf",
                "scio_open_document",
                "scio_sync_central"
            };

        /// <summary>Poll interval (ms) when tracking a non-cancellable Revit job past its deadline. Configurable for tests.</summary>
        public int OvertimePollIntervalMs { get; set; } = 10_000;

        /// <summary>Optional test hook overriding the Revit control-channel health probe.</summary>
        public Func<string, CancellationToken, Task<ToolResponse?>>? ControlHealthProbeOverride { get; set; }

        public static int GetDefaultTimeoutSec(string tool)
            => !string.IsNullOrWhiteSpace(tool) && PerToolDefaultTimeoutSec.TryGetValue(tool.Trim(), out int sec)
                ? sec
                : DefaultJobTimeoutSec;

        private sealed class JobEntry
        {
            public string JobId { get; set; } = string.Empty;
            public string Tool { get; set; } = string.Empty;
            public string Host { get; set; } = "revit";
            public string Status { get; set; } = "queued";
            public int TimeoutSec { get; set; } = DefaultJobTimeoutSec;
            public bool Cancellable { get; set; } = true;
            public bool CancelRequested { get; set; }
            public bool PromotedFromCodeMode { get; set; }
            public bool Overtime { get; set; }
            public bool CompletedAfterTimeout { get; set; }
            public string? Note { get; set; }
            public DateTime CreatedUtc { get; set; } = DateTime.UtcNow;
            public DateTime? CompletedUtc { get; set; }
            public long ElapsedMs { get; set; }
            public JObject? ToolArgs { get; set; }
            public CancellationTokenSource? Cts { get; set; }
            public ToolResponse? Result { get; set; }
            public string? Error { get; set; }
        }

        public static bool IsCancellableTool(string tool, string host)
            => !(string.Equals(host, "revit", StringComparison.OrdinalIgnoreCase) &&
                 NonCancellableRevitTools.Contains(tool));

        private readonly ConcurrentDictionary<string, JobEntry> _jobs = new ConcurrentDictionary<string, JobEntry>(StringComparer.Ordinal);
        private readonly SemaphoreSlim _gate = new SemaphoreSlim(1, 1);

        public JObject Submit(ServerToolRegistry registry, JObject args)
        {
            string tool = (args?.Value<string>("tool") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(tool))
                throw new ToolRefusalException("'tool' is required for scio_submit_job.");
            if (string.Equals(tool, "scio_submit_job", StringComparison.Ordinal))
                throw new ToolRefusalException("Recursive scio_submit_job is not permitted.");

            var toolArgs = args?["arguments"] as JObject ?? args?["args"] as JObject ?? new JObject();
            string targetHost = registry.FindDescriptor(tool)?.TargetHost ?? "revit";
            int queuedForHost = _jobs.Values.Count(j =>
                string.Equals(j.Host, targetHost, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(j.Status, "queued", StringComparison.Ordinal));
            if (queuedForHost >= MaxJobQueuePerHost)
                throw new ToolRefusalException($"Job queue for host '{targetHost}' is full (max {MaxJobQueuePerHost} queued jobs).");

            // F7: Per-tool default job_timeout_sec (e.g. scio_ifc_batch = 5400s), bounded to [30, 10800].
            int timeoutSec = args?.Value<int?>("job_timeout_sec")
                ?? args?.Value<int?>("timeout_sec")
                ?? args?.Value<int?>("timeout_seconds")
                ?? args?.Value<int?>("timeout_s")
                ?? toolArgs.Value<int?>("job_timeout_sec")
                ?? toolArgs.Value<int?>("timeout_sec")
                ?? toolArgs.Value<int?>("timeout_seconds")
                ?? toolArgs.Value<int?>("timeout_s")
                ?? GetDefaultTimeoutSec(tool);
            timeoutSec = Math.Min(MaxJobTimeoutSec, Math.Max(30, timeoutSec));

            bool cancellable = IsCancellableTool(tool, targetHost);
            string jobId = "job-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            var cts = new CancellationTokenSource();
            var entry = new JobEntry
            {
                JobId = jobId,
                Tool = tool,
                Host = targetHost,
                Status = "queued",
                TimeoutSec = timeoutSec,
                Cancellable = cancellable,
                ToolArgs = toolArgs.DeepClone() as JObject,
                Cts = cts,
                CreatedUtc = DateTime.UtcNow
            };
            _jobs[jobId] = entry;

            _ = Task.Run(async () =>
            {
                await _gate.WaitAsync().ConfigureAwait(false);
                if (entry.CancelRequested || cts.IsCancellationRequested)
                {
                    entry.Status = "cancelled";
                    entry.CompletedUtc = DateTime.UtcNow;
                    entry.Note = "Cancelled while queued before execution started.";
                    _gate.Release();
                    return;
                }
                var sw = System.Diagnostics.Stopwatch.StartNew();
                try
                {
                    entry.Status = "running";
                    int timeoutMs = timeoutSec * 1000;
                    var req = new ToolRequest
                    {
                        RequestId = jobId,
                        Tool = tool,
                        Arguments = toolArgs,
                        TargetDocument = toolArgs.Value<string>("target_document"),
                        DryRun = toolArgs.Value<bool?>("dry_run"),
                        IsJob = true,
                        TimeoutMs = timeoutMs,
                        DeadlineUtc = DateTime.UtcNow.AddMilliseconds(timeoutMs)
                    };
                    var resp = await registry.DispatchAsync(req, cts.Token).ConfigureAwait(false);

                    // F7: If a non-cancellable Revit API job hit transport timeout while Revit is still busy,
                    // keep status='running' and poll Revit's out-of-band control health until Revit finishes.
                    if (!resp.Ok &&
                        string.Equals(targetHost, "revit", StringComparison.OrdinalIgnoreCase) &&
                        NonCancellableRevitTools.Contains(tool) &&
                        (string.Equals(resp.Error?.Code, "timeout", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(resp.Error?.Code, "cancelled", StringComparison.OrdinalIgnoreCase)))
                    {
                        bool finishedInOvertime = await WaitWhileNonCancellableRevitJobRunningAsync(registry, entry, sw).ConfigureAwait(false);
                        if (finishedInOvertime)
                        {
                            sw.Stop();
                            entry.ElapsedMs = sw.ElapsedMilliseconds;
                            entry.CompletedAfterTimeout = true;
                            entry.Status = "completed";
                            entry.CompletedUtc = DateTime.UtcNow;
                            entry.Result = ToolResponse.Success(
                                jobId,
                                new JObject
                                {
                                    ["tool"] = tool,
                                    ["completed_after_timeout"] = true,
                                    ["elapsed_ms"] = entry.ElapsedMs,
                                    ["note"] = "Non-cancellable Revit operation finished after exceeding initial job_timeout_sec; verify output artifacts on disk."
                                },
                                $"Job '{tool}' completed in Revit after overtime ({entry.ElapsedMs / 1000}s elapsed).");
                            return;
                        }
                    }

                    sw.Stop();
                    entry.ElapsedMs = sw.ElapsedMilliseconds;
                    entry.Result = resp;
                    // T53: Mark batched jobs that hit max_seconds_per_batch or still have remaining items as "partial"
                    bool isPartial = resp.Ok && resp.Data is JObject rd &&
                        ((rd.Value<bool?>("timed_out") == true) ||
                         (rd["completed"] != null && rd.Value<bool?>("completed") == false));
                    entry.Status = !resp.Ok ? "failed" : (isPartial ? "partial" : "completed");
                    entry.CompletedUtc = DateTime.UtcNow;
                }
                catch (OperationCanceledException)
                {
                    sw.Stop();
                    entry.ElapsedMs = sw.ElapsedMilliseconds;
                    entry.Status = "cancelled";
                    entry.Note = "Job cancelled via scio_job_cancel.";
                    entry.CompletedUtc = DateTime.UtcNow;
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    entry.ElapsedMs = sw.ElapsedMilliseconds;
                    entry.Error = ex.Message;
                    entry.Status = entry.CancelRequested ? "cancelled" : "failed";
                    entry.CompletedUtc = DateTime.UtcNow;
                }
                finally
                {
                    try { cts.Dispose(); } catch { }
                    entry.Cts = null;
                    _gate.Release();
                }
            });

            var respObj = new JObject
            {
                ["job_id"] = jobId,
                ["tool"] = tool,
                ["status"] = entry.Status,
                ["cancellable"] = cancellable,
                ["job_timeout_sec"] = timeoutSec,
                ["created_utc"] = entry.CreatedUtc.ToString("O", CultureInfo.InvariantCulture)
            };
            if (!cancellable)
            {
                respObj["warning"] = $"Revit API operation '{tool}' cannot be cancelled once started. Run scio_ifc_estimate beforehand for duration guidance and monitor progress via scio_health or scio_job_status.";
            }
            return respObj;
        }

        /// <summary>
        /// F10: Promotes an in-flight tool call that exceeded scio_code_mode's wall-clock timeout
        /// into a tracked background job so the host work and final result are never lost.
        /// </summary>
        public string PromoteInFlight(
            ServerToolRegistry registry,
            string tool,
            string host,
            JObject toolArgs,
            Task<ToolResponse> inFlightTask,
            System.Diagnostics.Stopwatch sw)
        {
            string jobId = "job-" + Guid.NewGuid().ToString("N").Substring(0, 10);
            int timeoutSec = GetDefaultTimeoutSec(tool);
            bool cancellable = IsCancellableTool(tool, host);
            var entry = new JobEntry
            {
                JobId = jobId,
                Tool = tool,
                Host = host,
                Status = "running",
                TimeoutSec = timeoutSec,
                Cancellable = cancellable,
                PromotedFromCodeMode = true,
                ToolArgs = toolArgs?.DeepClone() as JObject,
                CreatedUtc = DateTime.UtcNow.AddMilliseconds(-sw.ElapsedMilliseconds),
                ElapsedMs = sw.ElapsedMilliseconds,
                Note = $"Promoted from scio_code_mode after {sw.ElapsedMilliseconds} ms; host is still executing."
            };
            _jobs[jobId] = entry;

            _ = Task.Run(async () =>
            {
                try
                {
                    var resp = await inFlightTask.ConfigureAwait(false);
                    if (!resp.Ok &&
                        string.Equals(host, "revit", StringComparison.OrdinalIgnoreCase) &&
                        NonCancellableRevitTools.Contains(tool) &&
                        (string.Equals(resp.Error?.Code, "timeout", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(resp.Error?.Code, "cancelled", StringComparison.OrdinalIgnoreCase)))
                    {
                        bool finishedInOvertime = await WaitWhileNonCancellableRevitJobRunningAsync(registry, entry, sw).ConfigureAwait(false);
                        if (finishedInOvertime)
                        {
                            sw.Stop();
                            entry.ElapsedMs = sw.ElapsedMilliseconds;
                            entry.CompletedAfterTimeout = true;
                            entry.Status = "completed";
                            entry.CompletedUtc = DateTime.UtcNow;
                            entry.Result = ToolResponse.Success(
                                jobId,
                                new JObject
                                {
                                    ["tool"] = tool,
                                    ["completed_after_timeout"] = true,
                                    ["elapsed_ms"] = entry.ElapsedMs
                                },
                                $"Promoted job '{tool}' completed in Revit after overtime.");
                            return;
                        }
                    }

                    sw.Stop();
                    entry.ElapsedMs = sw.ElapsedMilliseconds;
                    entry.Result = resp;
                    entry.Status = resp.Ok ? "completed" : "failed";
                    entry.CompletedUtc = DateTime.UtcNow;
                }
                catch (Exception ex)
                {
                    sw.Stop();
                    entry.ElapsedMs = sw.ElapsedMilliseconds;
                    entry.Error = ex.Message;
                    entry.Status = "failed";
                    entry.CompletedUtc = DateTime.UtcNow;
                }
            });

            return jobId;
        }

        /// <summary>
        /// F11: Cancels a queued or cancellable running job. For non-cancellable Revit API operations,
        /// reports cancellable=false with guidance instead of pretending the export stopped.
        /// </summary>
        public async Task<JObject> CancelAsync(ServerToolRegistry registry, JObject args, CancellationToken ct)
        {
            string jobId = (args?.Value<string>("job_id") ?? string.Empty).Trim();
            if (string.IsNullOrWhiteSpace(jobId))
                throw new ToolRefusalException("'job_id' is required for scio_job_cancel.");

            if (!_jobs.TryGetValue(jobId, out var entry))
                throw new ToolRefusalException($"Job '{jobId}' not found.");

            if (entry.Status == "completed" || entry.Status == "failed" || entry.Status == "cancelled" || entry.Status == "partial")
            {
                return new JObject
                {
                    ["job_id"] = entry.JobId,
                    ["tool"] = entry.Tool,
                    ["status"] = entry.Status,
                    ["cancelled"] = false,
                    ["note"] = $"Job is already in terminal state '{entry.Status}'."
                };
            }

            if (entry.Status == "queued")
            {
                entry.CancelRequested = true;
                entry.Status = "cancelled";
                entry.CompletedUtc = DateTime.UtcNow;
                entry.Note = "Cancelled while queued before execution started.";
                try { entry.Cts?.Cancel(); } catch { }
                return new JObject
                {
                    ["job_id"] = entry.JobId,
                    ["tool"] = entry.Tool,
                    ["status"] = "cancelled",
                    ["cancelled"] = true,
                    ["cancellable"] = true
                };
            }

            if (!entry.Cancellable)
            {
                return new JObject
                {
                    ["job_id"] = entry.JobId,
                    ["tool"] = entry.Tool,
                    ["status"] = entry.Status,
                    ["cancelled"] = false,
                    ["cancellable"] = false,
                    ["elapsed_ms"] = entry.ElapsedMs,
                    ["warning"] = $"Cannot cancel '{entry.Tool}' mid-flight: the native Revit API does not support aborting an active export/open call. Monitor progress via scio_health and final status via scio_job_status('{entry.JobId}')."
                };
            }

            entry.CancelRequested = true;
            try { entry.Cts?.Cancel(); } catch { }

            bool controlSent = false;
            try
            {
                var ctlResp = await registry.DispatchAsync(
                    new ToolRequest
                    {
                        Tool = "scio_cancel",
                        Arguments = new JObject
                        {
                            ["request_id"] = entry.JobId,
                            ["host"] = entry.Host
                        },
                        TimeoutMs = 2000
                    },
                    ct).ConfigureAwait(false);
                controlSent = ctlResp != null && ctlResp.Ok;
            }
            catch { }

            return new JObject
            {
                ["job_id"] = entry.JobId,
                ["tool"] = entry.Tool,
                ["status"] = "cancelling",
                ["cancelled"] = true,
                ["cancellable"] = true,
                ["control_signal_sent"] = controlSent
            };
        }

        private async Task<bool> WaitWhileNonCancellableRevitJobRunningAsync(
            ServerToolRegistry registry,
            JobEntry entry,
            System.Diagnostics.Stopwatch sw)
        {
            string? pipeName = ControlHealthProbeOverride != null ? "mock-pipe" : registry.ResolveTargetPipe();
            if (string.IsNullOrWhiteSpace(pipeName))
                return false;

            bool observedStillBusy = false;
            int maxOvertimeMs = MaxJobTimeoutSec * 1000;
            int pollDelay = Math.Max(20, OvertimePollIntervalMs);

            while (sw.ElapsedMilliseconds < maxOvertimeMs)
            {
                ToolResponse? health = ControlHealthProbeOverride != null
                    ? await ControlHealthProbeOverride(pipeName!, CancellationToken.None).ConfigureAwait(false)
                    : await ScioPipeClient.TrySendControlAsync(
                        pipeName!,
                        new ToolRequest { Tool = "scio_health", TimeoutMs = 2000 },
                        timeoutMs: 2000,
                        ct: CancellationToken.None).ConfigureAwait(false);

                if (health == null || !health.Ok || !(health.Data is JObject hData))
                    return observedStillBusy;

                bool busy = hData.Value<bool?>("busy") == true;
                string? activeReqId = hData.Value<string>("current_request_id");
                string? activeOp = hData.Value<string>("current_operation");

                bool sameJobRunning = busy &&
                    (string.Equals(activeReqId, entry.JobId, StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(activeOp, entry.Tool, StringComparison.OrdinalIgnoreCase));

                entry.ElapsedMs = sw.ElapsedMilliseconds;

                if (sameJobRunning)
                {
                    observedStillBusy = true;
                    entry.Overtime = true;
                    entry.Status = "running";
                    entry.Note = $"Revit API operation '{entry.Tool}' cannot be cancelled and is still running ({entry.ElapsedMs / 1000}s elapsed).";
                    await Task.Delay(pollDelay).ConfigureAwait(false);
                    continue;
                }

                // Revit is now idle (or moved past this job).
                return observedStillBusy;
            }

            return false;
        }

        public JObject Status(JObject args)
        {
            string? jobId = args?.Value<string>("job_id")?.Trim();
            if (string.IsNullOrWhiteSpace(jobId))
            {
                var recent = _jobs.Values
                    .OrderByDescending(j => j.CreatedUtc)
                    .Take(25)
                    .Select(j => new JObject
                    {
                        ["job_id"] = j.JobId,
                        ["tool"] = j.Tool,
                        ["status"] = j.Status,
                        ["job_timeout_sec"] = j.TimeoutSec,
                        ["overtime"] = j.Overtime,
                        ["elapsed_ms"] = j.ElapsedMs
                    });
                return new JObject { ["count"] = _jobs.Count, ["jobs"] = new JArray(recent) };
            }

            if (!_jobs.TryGetValue(jobId!, out var entry))
                throw new ToolRefusalException($"Job '{jobId}' not found.");

            long liveElapsed = entry.CompletedUtc.HasValue
                ? entry.ElapsedMs
                : Math.Max(entry.ElapsedMs, (long)(DateTime.UtcNow - entry.CreatedUtc).TotalMilliseconds);

            var obj = new JObject
            {
                ["job_id"] = entry.JobId,
                ["tool"] = entry.Tool,
                ["status"] = entry.Status,
                ["cancellable"] = entry.Cancellable,
                ["promoted_from_code_mode"] = entry.PromotedFromCodeMode,
                ["job_timeout_sec"] = entry.TimeoutSec,
                ["overtime"] = entry.Overtime,
                ["completed_after_timeout"] = entry.CompletedAfterTimeout,
                ["created_utc"] = entry.CreatedUtc.ToString("O", CultureInfo.InvariantCulture),
                ["completed_utc"] = entry.CompletedUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["elapsed_ms"] = liveElapsed
            };
            if (!string.IsNullOrEmpty(entry.Note)) obj["note"] = entry.Note;
            if (entry.Result != null) obj["result"] = JObject.FromObject(entry.Result);
            if (!string.IsNullOrEmpty(entry.Error)) obj["error"] = entry.Error;

            var outputFiles = ProbeOutputFiles(entry);
            if (outputFiles.Count > 0)
            {
                obj["output_files"] = outputFiles;
                obj["total_output_bytes"] = outputFiles.Sum(f => f.Value<long?>("size_bytes") ?? 0L);
            }
            return obj;
        }

        private static JArray ProbeOutputFiles(JobEntry entry)
        {
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void CollectFromObject(JObject? o)
            {
                if (o == null) return;
                foreach (string key in new[] { "output_path", "ifc_path", "nwc_path", "nwd_path", "nwf_path", "file_path", "path" })
                {
                    string? v = o.Value<string>(key);
                    if (!string.IsNullOrWhiteSpace(v) && (v!.EndsWith(".ifc", StringComparison.OrdinalIgnoreCase) ||
                        v.EndsWith(".nwc", StringComparison.OrdinalIgnoreCase) ||
                        v.EndsWith(".nwd", StringComparison.OrdinalIgnoreCase) ||
                        v.EndsWith(".nwf", StringComparison.OrdinalIgnoreCase) ||
                        v.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase) ||
                        v.EndsWith(".dwg", StringComparison.OrdinalIgnoreCase)))
                    {
                        paths.Add(v);
                    }
                }
                if (o["results"] is JArray arr)
                {
                    foreach (var item in arr.OfType<JObject>())
                        CollectFromObject(item);
                }
            }

            CollectFromObject(entry.ToolArgs);
            if (entry.Result?.Data is JObject dataObj) CollectFromObject(dataObj);

            var outArr = new JArray();
            foreach (string p in paths.Take(50))
            {
                try
                {
                    if (File.Exists(p))
                    {
                        var fi = new FileInfo(p);
                        outArr.Add(new JObject
                        {
                            ["path"] = fi.FullName,
                            ["exists"] = true,
                            ["size_bytes"] = fi.Length,
                            ["size_mb"] = Math.Round(fi.Length / (1024.0 * 1024.0), 2),
                            ["last_write_utc"] = fi.LastWriteTimeUtc.ToString("O", CultureInfo.InvariantCulture)
                        });
                    }
                }
                catch { }
            }
            return outArr;
        }
    }
}
