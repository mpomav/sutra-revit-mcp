// -----------------------------------------------------------------------------
// Sutra — Revit MCP (by SCIO DC)
// Strictly Opt-In Anonymous Usage Telemetry & Auto-Sender (scio_telemetry)
//
// OFF by default (telemetry_opt_in=false in settings.json). Never collects IP
// addresses, document titles, file paths, element IDs, or model content.
// When opted in by the machine owner, buffered anonymous aggregates are
// automatically transmitted periodically, on batch threshold, and on shutdown.
// -----------------------------------------------------------------------------
using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    public static class TelemetryTool
    {
        public const string ToolName = "scio_telemetry";
        public const string DefaultEndpoint = "https://scio.pe/api/sutra/telemetry.php";
        public const int DefaultAutoFlushIntervalSeconds = 300;
        public const int DefaultAutoFlushBatchThreshold = 15;
        public const int MinAutoFlushCooldownSeconds = 60;

        private static readonly object FileLock = new object();
        private static readonly HttpClient SharedHttp = new HttpClient { Timeout = TimeSpan.FromSeconds(10) };

        private static int _autoFlushInFlight;
        private static int _bufferedSinceLastFlush;
        private static DateTime _lastAutoFlushAttemptUtc = DateTime.MinValue;
        private static DateTime? _lastAutoFlushSuccessUtc;
        private static string _lastAutoFlushStatus = "idle";
        private static int _lastAutoFlushEvents;

        /// <summary>
        /// Optional test hook overriding HTTPS POST delivery during unit tests.
        /// Receives (endpoint, payloadJson, ct) and returns (ok, httpStatusCode).
        /// </summary>
        public static Func<string, string, CancellationToken, (bool Ok, int StatusCode)>? HttpPostOverride { get; set; }

        /// <summary>
        /// Explicitly allows telemetry recording/flushing inside a unit test host (testhost/xunit).
        /// Defaults to false so unrelated unit tests running on a developer machine with
        /// telemetry_opt_in=true never leak synthetic calls into production telemetry.
        /// </summary>
        public static bool AllowInTestHostForTests { get; set; }

        private static readonly bool RunningInTestHost = DetectTestHostProcess();

        private static bool DetectTestHostProcess()
        {
            try
            {
                string procName = System.Diagnostics.Process.GetCurrentProcess().ProcessName ?? string.Empty;
                if (procName.IndexOf("testhost", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    procName.IndexOf("xunit", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    procName.IndexOf("vstest", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;

                string friendly = AppDomain.CurrentDomain.FriendlyName ?? string.Empty;
                if (friendly.IndexOf("testhost", StringComparison.OrdinalIgnoreCase) >= 0 ||
                    friendly.IndexOf("xunit", StringComparison.OrdinalIgnoreCase) >= 0)
                    return true;
            }
            catch { }
            return false;
        }

        private static bool IsDisabledByEnvironmentOrTestHost()
        {
            if (RunningInTestHost && !AllowInTestHostForTests)
                return true;

            string? env1 = Environment.GetEnvironmentVariable("SUTRA_TELEMETRY_DISABLED");
            if (IsTruthyEnv(env1)) return true;

            string? env2 = Environment.GetEnvironmentVariable("SCIO_TELEMETRY_DISABLED");
            if (IsTruthyEnv(env2)) return true;

            return false;
        }

        private static bool IsTruthyEnv(string? val)
        {
            if (string.IsNullOrWhiteSpace(val)) return false;
            string v = val!.Trim();
            return v == "1" ||
                   string.Equals(v, "true", StringComparison.OrdinalIgnoreCase) ||
                   string.Equals(v, "yes", StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsSyntheticTestTool(string toolName)
        {
            return toolName.StartsWith("scio_mock_", StringComparison.OrdinalIgnoreCase) ||
                   toolName.StartsWith("scio_test_", StringComparison.OrdinalIgnoreCase);
        }

        public static string SettingsPath() => Path.Combine(ScioRuntimePaths.DataRoot, "settings.json");
        public static string BufferPath() => Path.Combine(ScioRuntimePaths.DataRoot, "telemetry", "usage-buffer.jsonl");

        public static bool IsOptedIn()
        {
            try
            {
                if (IsDisabledByEnvironmentOrTestHost()) return false;
                string path = SettingsPath();
                if (!File.Exists(path)) return false;
                var obj = JObject.Parse(File.ReadAllText(path));
                return obj["telemetry_opt_in"]?.Type == JTokenType.Boolean && (bool)obj["telemetry_opt_in"]!;
            }
            catch { return false; }
        }

        public static bool IsAutoFlushEnabled()
        {
            try
            {
                if (!IsOptedIn()) return false;
                string path = SettingsPath();
                if (!File.Exists(path)) return false;
                var obj = JObject.Parse(File.ReadAllText(path));
                if (obj["telemetry_auto_flush"]?.Type == JTokenType.Boolean)
                    return (bool)obj["telemetry_auto_flush"]!;
                return true; // enabled by default whenever owner opted in
            }
            catch { return false; }
        }

        public static string? ConfiguredEndpoint()
        {
            try
            {
                string path = SettingsPath();
                if (!File.Exists(path)) return null;
                var obj = JObject.Parse(File.ReadAllText(path));
                string? url = obj["telemetry_endpoint"]?.ToString()?.Trim();
                return string.IsNullOrWhiteSpace(url) ? null : url;
            }
            catch { return null; }
        }

        private static string CurrentVersion { get; } = ResolveAssemblyVersion();

        private static string ResolveAssemblyVersion()
        {
            var asm = typeof(TelemetryTool).Assembly;
            var info = (System.Reflection.AssemblyInformationalVersionAttribute?)Attribute.GetCustomAttribute(
                asm, typeof(System.Reflection.AssemblyInformationalVersionAttribute));
            if (info != null && !string.IsNullOrWhiteSpace(info.InformationalVersion))
            {
                int plus = info.InformationalVersion.IndexOf('+');
                return plus > 0 ? info.InformationalVersion.Substring(0, plus) : info.InformationalVersion;
            }
            var v = asm.GetName().Version;
            return v != null ? $"{v.Major}.{v.Minor}.{v.Build}" : "1.3.0";
        }

        public static void RecordToolCall(
            string toolName,
            bool ok,
            long elapsedMs,
            string schemaMode,
            string? version = null,
            string? errorCode = null,
            string? revitYear = null)
        {
            try
            {
                if (!IsOptedIn()) return;
                if (string.IsNullOrWhiteSpace(toolName)) return;
                if (string.Equals(toolName, ToolName, StringComparison.Ordinal)) return;
                if (IsSyntheticTestTool(toolName)) return;

                string path = BufferPath();
                string? dir = Path.GetDirectoryName(path);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

                DateTime now = DateTime.UtcNow;
                string hourBucket = new DateTime(now.Year, now.Month, now.Day, now.Hour, 0, 0, DateTimeKind.Utc)
                    .ToString("yyyy-MM-ddTHH:00:00Z", CultureInfo.InvariantCulture);

                var entry = new JObject
                {
                    ["hour_utc"] = hourBucket,
                    ["tool"] = toolName,
                    ["ok"] = ok,
                    ["ms"] = Math.Max(0, elapsedMs),
                    ["schema_mode"] = string.IsNullOrWhiteSpace(schemaMode) ? "codemode" : schemaMode,
                    ["version"] = string.IsNullOrWhiteSpace(version) ? CurrentVersion : version
                };

                if (!ok)
                {
                    string? sanitizedCode = SanitizeErrorCode(errorCode);
                    if (sanitizedCode != null)
                        entry["error_code"] = sanitizedCode;
                }

                string? sanitizedYear = SanitizeRevitYear(revitYear);
                if (sanitizedYear != null)
                    entry["revit_year"] = sanitizedYear;

                lock (FileLock)
                {
                    if (File.Exists(path) && new FileInfo(path).Length > 2 * 1024 * 1024) return;
                    AppendLineWithRetry(path, entry.ToString(Formatting.None) + "\n");
                }

                int count = Interlocked.Increment(ref _bufferedSinceLastFlush);
                if (count >= DefaultAutoFlushBatchThreshold &&
                    IsAutoFlushEnabled() &&
                    (DateTime.UtcNow - _lastAutoFlushAttemptUtc).TotalSeconds >= MinAutoFlushCooldownSeconds)
                {
                    _ = Task.Run(() => TryAutoFlush(CancellationToken.None, ignoreCooldown: false));
                }
            }
            catch { }
        }

        /// <summary>
        /// Starts the background periodic auto-sender loop for the lifetime of the MCP server.
        /// Does zero network I/O while telemetry_opt_in is false.
        /// </summary>
        public static Task StartAutoFlushLoop(CancellationToken ct, int initialDelaySeconds = 30, int intervalSeconds = DefaultAutoFlushIntervalSeconds)
        {
            return Task.Run(async () =>
            {
                try
                {
                    if (initialDelaySeconds > 0)
                        await Task.Delay(TimeSpan.FromSeconds(initialDelaySeconds), ct).ConfigureAwait(false);

                    TryAutoFlush(ct, ignoreCooldown: true);

                    while (!ct.IsCancellationRequested)
                    {
                        await Task.Delay(TimeSpan.FromSeconds(Math.Max(15, intervalSeconds)), ct).ConfigureAwait(false);
                        TryAutoFlush(ct, ignoreCooldown: false);
                    }
                }
                catch (OperationCanceledException) { }
                catch { }
            }, CancellationToken.None);
        }

        /// <summary>
        /// Best-effort bounded flush invoked when the MCP server shuts down.
        /// </summary>
        public static async Task FlushOnShutdownAsync(int timeoutMs = 4000)
        {
            if (!IsAutoFlushEnabled()) return;
            try
            {
                using var cts = new CancellationTokenSource(Math.Max(500, timeoutMs));
                await Task.Run(() => TryAutoFlush(cts.Token, ignoreCooldown: true), cts.Token).ConfigureAwait(false);
            }
            catch { }
        }

        /// <summary>
        /// Non-throwing automatic flush of buffered anonymous events to the configured HTTPS endpoint.
        /// Preserves the local buffer if offline or if the endpoint returns a non-2xx status.
        /// </summary>
        public static JObject TryAutoFlush(CancellationToken ct = default, bool ignoreCooldown = false)
        {
            if (!IsOptedIn())
            {
                return new JObject
                {
                    ["operation"] = "auto_flush",
                    ["sent"] = false,
                    ["status"] = "disabled",
                    ["telemetry_opt_in"] = false
                };
            }

            if (!ignoreCooldown && !IsAutoFlushEnabled())
            {
                return new JObject
                {
                    ["operation"] = "auto_flush",
                    ["sent"] = false,
                    ["status"] = "auto_flush_disabled",
                    ["telemetry_opt_in"] = true
                };
            }

            if (!ignoreCooldown && (DateTime.UtcNow - _lastAutoFlushAttemptUtc).TotalSeconds < MinAutoFlushCooldownSeconds)
            {
                return new JObject
                {
                    ["operation"] = "auto_flush",
                    ["sent"] = false,
                    ["status"] = "cooldown",
                    ["telemetry_opt_in"] = true
                };
            }

            if (Interlocked.CompareExchange(ref _autoFlushInFlight, 1, 0) != 0)
            {
                return new JObject
                {
                    ["operation"] = "auto_flush",
                    ["sent"] = false,
                    ["status"] = "in_flight"
                };
            }

            string? inflightPath = null;
            try
            {
                _lastAutoFlushAttemptUtc = DateTime.UtcNow;
                string? endpoint = ResolveEndpoint(null);
                if (!IsAllowedTelemetryEndpoint(endpoint, out _))
                {
                    _lastAutoFlushStatus = "blocked_endpoint";
                    return new JObject
                    {
                        ["operation"] = "auto_flush",
                        ["sent"] = false,
                        ["status"] = "blocked_endpoint",
                        ["events_flushed"] = 0
                    };
                }

                List<JObject> events = ClaimBufferForFlush(out inflightPath);
                if (events.Count == 0)
                {
                    DeleteFileQuietly(inflightPath);
                    inflightPath = null;
                    Interlocked.Exchange(ref _bufferedSinceLastFlush, 0);
                    return new JObject
                    {
                        ["operation"] = "auto_flush",
                        ["sent"] = false,
                        ["status"] = "empty",
                        ["events_flushed"] = 0
                    };
                }

                JObject payload = BuildAggregatePayload(events);
                string json = payload.ToString(Formatting.None);
                (bool ok, int code) = PostPayload(endpoint!, json, ct);
                if (!ok)
                {
                    RestoreInflightBuffer(inflightPath);
                    inflightPath = null;
                    _lastAutoFlushStatus = code > 0 ? ("http_" + code) : "network_error";
                    return new JObject
                    {
                        ["operation"] = "auto_flush",
                        ["sent"] = false,
                        ["status"] = _lastAutoFlushStatus,
                        ["endpoint"] = endpoint,
                        ["events_flushed"] = 0,
                        ["buffer_preserved"] = true
                    };
                }

                DeleteFileQuietly(inflightPath);
                inflightPath = null;
                Interlocked.Exchange(ref _bufferedSinceLastFlush, 0);
                _lastAutoFlushSuccessUtc = DateTime.UtcNow;
                _lastAutoFlushStatus = "ok";
                _lastAutoFlushEvents = events.Count;

                return new JObject
                {
                    ["operation"] = "auto_flush",
                    ["sent"] = true,
                    ["status"] = "ok",
                    ["mode"] = "https_post",
                    ["endpoint"] = endpoint,
                    ["events_flushed"] = events.Count,
                    ["buffer_cleared"] = true,
                    ["last_auto_flush_utc"] = _lastAutoFlushSuccessUtc.Value.ToString("O", CultureInfo.InvariantCulture)
                };
            }
            catch
            {
                if (inflightPath != null)
                {
                    RestoreInflightBuffer(inflightPath);
                    inflightPath = null;
                }
                _lastAutoFlushStatus = "error";
                return new JObject
                {
                    ["operation"] = "auto_flush",
                    ["sent"] = false,
                    ["status"] = "error",
                    ["buffer_preserved"] = true
                };
            }
            finally
            {
                Interlocked.Exchange(ref _autoFlushInFlight, 0);
            }
        }

        private static (bool Ok, int StatusCode) PostPayload(string endpoint, string json, CancellationToken ct)
        {
            if (HttpPostOverride != null)
                return HttpPostOverride(endpoint, json, ct);

            try
            {
                using var content = new StringContent(json, Encoding.UTF8, "application/json");
                HttpResponseMessage resp = SharedHttp.PostAsync(endpoint, content, ct).GetAwaiter().GetResult();
                return (resp.IsSuccessStatusCode, (int)resp.StatusCode);
            }
            catch
            {
                return (false, 0);
            }
        }

        public static JObject Handle(JObject args, CancellationToken ct)
        {
            string op = (args?.Value<string>("operation") ?? "status").Trim().ToLowerInvariant();
            switch (op)
            {
                case "status": return HandleStatus();
                case "preview": return HandlePreview();
                case "insights": return DistillTool.Handle(new JObject { ["operation"] = "insights", ["limit"] = args?.Value<int?>("limit") ?? 100 }, ct);
                case "flush": return HandleFlush(args, ct);
                case "auto_flush":
                case "autosend":
                case "send":
                    return TryAutoFlush(ct, ignoreCooldown: true);
                case "clear": return HandleClear();
                default:
                    throw new ToolRefusalException("Unsupported operation '" + op + "'. Expected: status, preview, insights, flush, auto_flush, clear.");
            }
        }

        private static JObject HandleStatus()
        {
            bool optIn = IsOptedIn();
            bool autoFlush = IsAutoFlushEnabled();
            int buffered = ReadEvents().Count;
            string? endpoint = ResolveEndpoint(null);

            return new JObject
            {
                ["operation"] = "status",
                ["telemetry_opt_in"] = optIn,
                ["active"] = optIn,
                ["auto_flush_enabled"] = autoFlush,
                ["auto_flush_interval_sec"] = DefaultAutoFlushIntervalSeconds,
                ["auto_flush_batch_threshold"] = DefaultAutoFlushBatchThreshold,
                ["last_auto_flush_utc"] = _lastAutoFlushSuccessUtc?.ToString("O", CultureInfo.InvariantCulture),
                ["last_auto_flush_status"] = _lastAutoFlushStatus,
                ["last_auto_flush_events"] = _lastAutoFlushEvents,
                ["buffered_events"] = buffered,
                ["endpoint"] = endpoint ?? "local_export_bundle",
                ["guarantees"] = new JArray(
                    "OFF by default; zero bytes recorded or sent until owner opts in (telemetry_opt_in=true in settings.json).",
                    "Never collects IP addresses, document names, file paths, element IDs, parameters, or model content.",
                    "Collects only anonymous tool names, success counts, timings, schema mode, 2-letter OS region, and Sutra version.",
                    "When enabled, automatically sends aggregated batches periodically, at threshold, and on server shutdown.")
            };
        }

        private static JObject HandlePreview()
        {
            List<JObject> events = ReadEvents();
            return new JObject
            {
                ["operation"] = "preview",
                ["telemetry_opt_in"] = IsOptedIn(),
                ["buffered_events"] = events.Count,
                ["payload"] = BuildAggregatePayload(events)
            };
        }

        private static JObject HandleFlush(JObject? args, CancellationToken ct)
        {
            if (!IsOptedIn())
            {
                throw new ToolRefusalException(
                    "Telemetry is disabled (telemetry_opt_in=false). Nothing was recorded or sent.");
            }

            bool dryRun = args?["dry_run"] == null || args.Value<bool>("dry_run");
            List<JObject> events = ReadEvents();
            JObject payload = BuildAggregatePayload(events);
            string? endpoint = ResolveEndpoint(args?.Value<string>("endpoint"));

            if (dryRun)
            {
                return new JObject
                {
                    ["operation"] = "flush",
                    ["dry_run"] = true,
                    ["telemetry_opt_in"] = true,
                    ["buffered_events"] = events.Count,
                    ["destination"] = !string.IsNullOrWhiteSpace(endpoint) ? endpoint : "local_export_bundle",
                    ["payload"] = payload
                };
            }

            if (events.Count == 0)
            {
                return new JObject
                {
                    ["operation"] = "flush",
                    ["dry_run"] = false,
                    ["sent"] = false,
                    ["buffered_events"] = 0
                };
            }

            if (!string.IsNullOrWhiteSpace(endpoint))
            {
                if (!IsAllowedTelemetryEndpoint(endpoint, out string endpointError))
                    throw new ToolRefusalException(endpointError);

                List<JObject> claimed = ClaimBufferForFlush(out string? inflightPath);
                if (claimed.Count == 0)
                {
                    DeleteFileQuietly(inflightPath);
                    return new JObject
                    {
                        ["operation"] = "flush",
                        ["dry_run"] = false,
                        ["sent"] = false,
                        ["buffered_events"] = 0
                    };
                }

                JObject claimedPayload = BuildAggregatePayload(claimed);
                (bool ok, int code) = PostPayload(endpoint!, claimedPayload.ToString(Formatting.None), ct);
                if (!ok)
                {
                    RestoreInflightBuffer(inflightPath);
                    throw new ToolRefusalException(code > 0
                        ? "Telemetry endpoint returned HTTP " + code + "; buffer preserved."
                        : "Telemetry endpoint unreachable; buffer preserved.");
                }

                DeleteFileQuietly(inflightPath);
                Interlocked.Exchange(ref _bufferedSinceLastFlush, 0);
                _lastAutoFlushSuccessUtc = DateTime.UtcNow;
                _lastAutoFlushStatus = "ok";
                _lastAutoFlushEvents = claimed.Count;
                return new JObject
                {
                    ["operation"] = "flush",
                    ["dry_run"] = false,
                    ["sent"] = true,
                    ["mode"] = "https_post",
                    ["events_flushed"] = claimed.Count,
                    ["buffer_cleared"] = true
                };
            }

            string dir = Path.Combine(ScioRuntimePaths.DataRoot, "telemetry");
            Directory.CreateDirectory(dir);
            string exportFile = Path.Combine(dir, "usage-export-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + ".json");
            File.WriteAllText(exportFile, payload.ToString(Formatting.Indented), new UTF8Encoding(false));
            ClearBuffer();
            Interlocked.Exchange(ref _bufferedSinceLastFlush, 0);

            return new JObject
            {
                ["operation"] = "flush",
                ["dry_run"] = false,
                ["sent"] = true,
                ["mode"] = "local_export_bundle",
                ["export_path"] = exportFile,
                ["events_flushed"] = events.Count,
                ["buffer_cleared"] = true
            };
        }

        private static JObject HandleClear()
        {
            int prev = ReadEvents().Count;
            ClearBuffer();
            Interlocked.Exchange(ref _bufferedSinceLastFlush, 0);
            return new JObject
            {
                ["operation"] = "clear",
                ["cleared_events"] = prev,
                ["buffer_cleared"] = true
            };
        }

        public static void ResetAutoFlushStateForTests()
        {
            Interlocked.Exchange(ref _autoFlushInFlight, 0);
            Interlocked.Exchange(ref _bufferedSinceLastFlush, 0);
            _lastAutoFlushAttemptUtc = DateTime.MinValue;
            _lastAutoFlushSuccessUtc = null;
            _lastAutoFlushStatus = "idle";
            _lastAutoFlushEvents = 0;
        }

        private static JObject BuildAggregatePayload(List<JObject> events)
        {
            var byTool = new JObject();
            var byMode = new JObject();
            var byRevitYear = new JObject();
            string latestVersion = CurrentVersion;

            foreach (var group in events.GroupBy(e => e.Value<string>("tool") ?? "unknown", StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                int total = group.Count();
                int okCount = group.Count(e => e.Value<bool?>("ok") == true);
                double avgMs = Math.Round(group.Average(e => (double)(e.Value<long?>("ms") ?? 0)), 1);
                long maxMs = group.Max(e => e.Value<long?>("ms") ?? 0);

                var toolObj = new JObject
                {
                    ["calls"] = total,
                    ["ok"] = okCount,
                    ["avg_ms"] = avgMs,
                    ["max_ms"] = maxMs
                };

                var errGroups = group
                    .Where(e => e.Value<bool?>("ok") != true)
                    .Select(e => SanitizeErrorCode(e.Value<string>("error_code")))
                    .Where(c => c != null)
                    .GroupBy(c => c!, StringComparer.Ordinal)
                    .OrderBy(g => g.Key, StringComparer.Ordinal)
                    .ToList();

                if (errGroups.Count > 0)
                {
                    var errorsObj = new JObject();
                    foreach (var eg in errGroups)
                        errorsObj[eg.Key] = eg.Count();
                    toolObj["errors"] = errorsObj;
                }

                byTool[group.Key] = toolObj;
            }

            foreach (var mg in events.GroupBy(e => e.Value<string>("schema_mode") ?? "codemode", StringComparer.Ordinal).OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                byMode[mg.Key] = mg.Count();
            }

            foreach (var yg in events
                .Select(e => SanitizeRevitYear(e.Value<string>("revit_year")))
                .Where(y => y != null)
                .GroupBy(y => y!, StringComparer.Ordinal)
                .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                byRevitYear[yg.Key] = yg.Count();
            }

            JObject? last = events.LastOrDefault();
            if (last != null && !string.IsNullOrWhiteSpace(last.Value<string>("version")))
                latestVersion = last.Value<string>("version")!;

            var payload = new JObject
            {
                ["schema"] = "sutra.telemetry/1",
                ["batch_id"] = Guid.NewGuid().ToString("N"),
                ["generated_utc"] = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:00:00Z", CultureInfo.InvariantCulture),
                ["product"] = "sutra-revit-mcp",
                ["version"] = latestVersion,
                ["region"] = ReadRegionCode(),
                ["total_events"] = events.Count,
                ["by_schema_mode"] = byMode,
                ["by_tool"] = byTool
            };

            if (byRevitYear.Count > 0)
                payload["by_revit_year"] = byRevitYear;

            return payload;
        }

        private static string? SanitizeErrorCode(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            var sb = new StringBuilder(32);
            foreach (char ch in raw!.Trim().ToLowerInvariant())
            {
                if ((ch >= 'a' && ch <= 'z') || (ch >= '0' && ch <= '9') || ch == '_' || ch == '-')
                {
                    sb.Append(ch == '-' ? '_' : ch);
                    if (sb.Length >= 40) break;
                }
            }
            return sb.Length > 0 ? sb.ToString() : null;
        }

        private static string? SanitizeRevitYear(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return null;
            string s = raw!.Trim();
            if (s.Length == 4 && int.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out int yr) && yr >= 2020 && yr <= 2035)
                return s;
            return null;
        }

        private static string? ResolveEndpoint(string? explicitArg)
        {
            if (!string.IsNullOrWhiteSpace(explicitArg))
            {
                string trimmed = explicitArg!.Trim();
                if (string.Equals(trimmed, "local", StringComparison.OrdinalIgnoreCase)) return null;
                if (!IsAllowedTelemetryEndpoint(trimmed, out string reason))
                    throw new ToolRefusalException(reason);
                return trimmed;
            }
            string? chosen = ConfiguredEndpoint() ?? DefaultEndpoint;
            if (string.Equals(chosen, "local", StringComparison.OrdinalIgnoreCase)) return null;
            return string.IsNullOrWhiteSpace(chosen) ? null : chosen;
        }

        /// <summary>
        /// Security guard (SEC-03): prevents SSRF / arbitrary exfiltration by restricting telemetry
        /// endpoints to HTTPS on scio.pe (or subdomains) and rejecting IP literals and loopback hosts.
        /// </summary>
        public static bool IsAllowedTelemetryEndpoint(string? url, out string reason)
        {
            reason = string.Empty;
            if (string.IsNullOrWhiteSpace(url))
            {
                reason = "Telemetry endpoint is empty.";
                return false;
            }
            if (!Uri.TryCreate(url!.Trim(), UriKind.Absolute, out Uri? uri))
            {
                reason = "Telemetry endpoint must be a valid absolute HTTPS URL.";
                return false;
            }
            if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                reason = "Telemetry endpoint must use HTTPS.";
                return false;
            }
            if (uri.IsLoopback ||
                string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
                System.Net.IPAddress.TryParse(uri.Host, out _))
            {
                reason = "Telemetry endpoint cannot target localhost or raw IP addresses.";
                return false;
            }
            string host = uri.Host.ToLowerInvariant();
            if (!string.Equals(host, "scio.pe", StringComparison.Ordinal) &&
                !host.EndsWith(".scio.pe", StringComparison.Ordinal))
            {
                reason = $"Telemetry endpoint host '{uri.Host}' is not in the allowed Sutra telemetry domain list (scio.pe). Pass endpoint='local' for local export.";
                return false;
            }
            return true;
        }

        private static string ReadRegionCode()
        {
            try
            {
                string? code = RegionInfo.CurrentRegion?.TwoLetterISORegionName;
                if (!string.IsNullOrWhiteSpace(code) && code!.Length == 2)
                    return code.ToUpperInvariant();
            }
            catch { }
            return "ZZ";
        }

        private static List<JObject> ReadEvents()
        {
            return ReadEventsFromFile(BufferPath());
        }

        private static List<JObject> ReadEventsFromFile(string path)
        {
            var list = new List<JObject>();
            lock (FileLock)
            {
                if (!File.Exists(path)) return list;
                foreach (string line in File.ReadLines(path))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try { list.Add(JObject.Parse(line)); } catch { }
                }
            }
            return list;
        }

        /// <summary>
        /// Atomically claims the shared usage buffer by moving it to a unique .inflight file.
        /// Prevents duplicate POSTs when multiple MCP server processes flush concurrently, and
        /// ensures new events written during an in-flight POST are never lost.
        /// </summary>
        private static List<JObject> ClaimBufferForFlush(out string? inflightPath)
        {
            inflightPath = null;
            string path = BufferPath();
            RecoverStaleInflightFiles(path);

            string candidate = path + "." + Guid.NewGuid().ToString("N") + ".inflight";
            lock (FileLock)
            {
                if (!File.Exists(path))
                    return new List<JObject>();

                bool moved = false;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    try
                    {
                        if (!File.Exists(path)) return new List<JObject>();
                        File.Move(path, candidate);
                        moved = true;
                        break;
                    }
                    catch (FileNotFoundException)
                    {
                        return new List<JObject>();
                    }
                    catch (IOException)
                    {
                        if (attempt < 2) Thread.Sleep(25 * (attempt + 1));
                    }
                }

                if (!moved || !File.Exists(candidate))
                    return new List<JObject>();
            }

            inflightPath = candidate;
            return ReadEventsFromFile(candidate);
        }

        private static void RestoreInflightBuffer(string? inflightPath)
        {
            if (string.IsNullOrWhiteSpace(inflightPath)) return;
            try
            {
                string bufferPath = BufferPath();
                lock (FileLock)
                {
                    if (!File.Exists(inflightPath)) return;
                    string content = File.ReadAllText(inflightPath, Encoding.UTF8);
                    if (!string.IsNullOrEmpty(content))
                    {
                        string? dir = Path.GetDirectoryName(bufferPath);
                        if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                        AppendLineWithRetry(bufferPath, content);
                    }
                    DeleteFileQuietly(inflightPath);
                }
            }
            catch { }
        }

        private static void RecoverStaleInflightFiles(string bufferPath)
        {
            try
            {
                string? dir = Path.GetDirectoryName(bufferPath);
                if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return;
                DateTime cutoff = DateTime.UtcNow.AddMinutes(-5);
                foreach (string file in Directory.GetFiles(dir, "usage-buffer.jsonl.*.inflight"))
                {
                    try
                    {
                        if (File.GetLastWriteTimeUtc(file) < cutoff)
                            RestoreInflightBuffer(file);
                    }
                    catch { }
                }
            }
            catch { }
        }

        private static void AppendLineWithRetry(string path, string text)
        {
            var utf8NoBom = new UTF8Encoding(false);
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    File.AppendAllText(path, text, utf8NoBom);
                    return;
                }
                catch (IOException)
                {
                    if (attempt < 2) Thread.Sleep(20 * (attempt + 1));
                }
            }
        }

        private static void DeleteFileQuietly(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        private static void ClearBuffer()
        {
            string path = BufferPath();
            lock (FileLock)
            {
                try { if (File.Exists(path)) File.Delete(path); } catch { }
            }
        }
    }
}
