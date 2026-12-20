#nullable disable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    public sealed class ToolRefusalException : Exception
    {
        public JToken Details { get; }

        public ToolRefusalException(string message, JToken details = null) : base(message)
        {
            Details = details;
        }
    }

    /// <summary>
    /// SCIO Revit MCP v4 — Local Code Mode Tool (scio_code_mode).
    /// Orchestrates multiple typed SCIO tools in one turn via CodeModeEngine while
    /// enforcing ServerToolRegistry permissions, tool packs, and read_only gates.
    /// </summary>
    public static class CodeModeTool
    {
        public const string ToolName = "scio_code_mode";
        private const int DefaultMaxToolCalls = 25;
        private const int HardMaxToolCalls = 100;
        private const int DefaultMaxSteps = 150_000;
        private const int HardMaxSteps = 500_000;
        private const int DefaultTimeoutMs = 30_000;
        private const int HardTimeoutMs = 120_000;
        private const int DefaultMaxOutputBytes = 32 * 1024;
        private const int HardMaxOutputBytes = 128 * 1024;

        public static ToolDescriptor CreateDescriptor() => new ToolDescriptor
        {
            Name = ToolName,
            Pack = "core",
            Description =
                "Sutra (SCIO Revit MCP): Execute a short sandboxed JS script locally inside Scio.Server to orchestrate multiple Sutra/SCIO tools " +
                "in one turn (loops, filtering, aggregation, branching) and return only the compact final result. " +
                "Inside the script, use `scio.call(name, args)` (or `call(name, args)` or `scio.<tool>(args)`), " +
                "`scio.tryCall(name, args)` (returns `{ok, data, error}` without aborting on tool failure), " +
                "`scio.search(query)` and `scio.describe(name)`. Note: `scio.call(...)` returns the tool's `data` payload " +
                "directly (no `{ok}` wrapper) and throws on error; use `scio.tryCall(...)` when you want an `{ok, data, error}` envelope. " +
                "All SCIO permission, toolset, dry_run and " +
                "verification gates still apply; `scio_execute_python` and `scio_promote_script` (list/show/invocation) " +
                "are permitted only when python_authorized=true and read_only=false (with external scripts restricted to " +
                "allowed_script_roots); `scio_cad_run_lisp` is permitted only when lisp_authorized=true and read_only=false " +
                "(with lisp_path under allowed_lisp_roots); recursion and `scio_execute_csharp` are blocked. Set `read_only: true` " +
                "to guarantee zero writes.",
            ReadOnly = false,
            Destructive = true,
            OpenWorld = true,
            ServerSide = true,
            InputSchema = JObject.Parse(@"{""type"":""object"",""properties"":{
""code"":{""type"":""string"",""description"":""JS-subset script to run. Use `return ...;` for the final payload.""},
""inputs"":{""type"":""object"",""description"":""Optional JSON object exposed inside the script as `inputs`.""},
""read_only"":{""type"":""boolean"",""default"":true,""description"":""When true (default), refuses any mutating, destructive, or uncontracted tool call (fail-closed). Set false explicitly to permit writes.""},
""max_tool_calls"":{""type"":""integer"",""minimum"":1,""maximum"":100,""default"":25,""description"":""Maximum SCIO tool calls allowed in this script run.""},
""max_steps"":{""type"":""integer"",""minimum"":100,""maximum"":500000,""default"":150000,""description"":""Maximum AST evaluation steps.""},
""timeout_ms"":{""type"":""integer"",""minimum"":100,""maximum"":120000,""default"":30000,""description"":""Wall-clock timeout in milliseconds.""},
""max_output_bytes"":{""type"":""integer"",""minimum"":512,""maximum"":131072,""default"":32768,""description"":""Maximum UTF-8 byte size for `result`.""},
""trace_mode"":{""type"":""string"",""enum"":[""full"",""errors"",""none""],""default"":""full"",""description"":""Controls per-step trace verbosity on success: 'full' (default), 'errors' (only failed/blocked steps), or 'none' (omit trace array to save tokens on batch runs).""}
},""required"":[""code""],""additionalProperties"":false}")
        };

        public static async Task<ToolResponse> ExecuteAsync(
            ServerToolRegistry registry,
            ToolRequest request,
            CancellationToken ct)
        {
            try
            {
                await registry.HydrateRemoteCatalogAsync(ct).ConfigureAwait(false);
                JObject result = ExecuteCore(registry, request.Arguments ?? new JObject(), ct);
                return ToolResponse.Success(
                    request.RequestId,
                    result,
                    $"Code Mode completed ({result["stats"]?["tool_calls"]} tool call(s)).",
                    VerificationStatus.SelfReportedVerified,
                    hostVerified: false);
            }
            catch (ToolRefusalException tre)
            {
                return ToolResponse.Refusal(request.RequestId, "code_mode_refused", tre.Message, details: tre.Details);
            }
            catch (Exception ex)
            {
                return ToolResponse.Failure(request.RequestId, "code_mode_error", ex.Message);
            }
        }

        private static JObject ExecuteCore(ServerToolRegistry registry, JObject args, CancellationToken ct)
        {
            string code = args.Value<string>("code");
            if (string.IsNullOrWhiteSpace(code))
                throw new ToolRefusalException("'code' must be a non-empty string.");

            JObject inputs = args["inputs"] as JObject;
            bool readOnly = args.Value<bool?>("read_only") ?? true;
            int maxToolCalls = Clamp(args.Value<int?>("max_tool_calls") ?? DefaultMaxToolCalls, 1, HardMaxToolCalls);
            int maxSteps = Clamp(args.Value<int?>("max_steps") ?? DefaultMaxSteps, 100, HardMaxSteps);
            int timeoutMs = Clamp(args.Value<int?>("timeout_ms") ?? DefaultTimeoutMs, 100, HardTimeoutMs);
            int maxOutputBytes = Clamp(args.Value<int?>("max_output_bytes") ?? DefaultMaxOutputBytes, 512, HardMaxOutputBytes);
            string traceMode = (args.Value<string>("trace_mode") ?? "full").Trim().ToLowerInvariant();
            if (traceMode != "full" && traceMode != "errors" && traceMode != "none") traceMode = "full";

            var trace = new JArray();
            var partialResults = new JArray();
            int callCount = 0;
            bool capturedViewSucceeded = false;
            var sw = Stopwatch.StartNew();

            void RecordPartialResult(int step, string tool, bool ok, JToken data)
            {
                int b = data == null || data.Type == JTokenType.Null
                    ? 0
                    : Encoding.UTF8.GetByteCount(data.ToString(Formatting.None));
                partialResults.Add(new JObject
                {
                    ["step"] = step,
                    ["tool"] = tool,
                    ["ok"] = ok,
                    ["bytes"] = b
                });
            }

            object InvokeScioTool(string rawName, JObject callArgs)
            {
                if (string.IsNullOrWhiteSpace(rawName))
                    throw new CodeModeException("tool_error", "Tool name must be a non-empty string.");

                string toolName = ResolveToolName(registry, rawName);
                if (toolName == ToolName)
                    throw new CodeModeException("tool_error", "Recursive call to '" + ToolName + "' is not allowed.");
                if (toolName == "scio_execute_csharp")
                    throw new CodeModeException("tool_error", "'" + toolName + "' is blocked inside " + ToolName + ".");
                if (toolName == "scio_call_tool")
                    throw new CodeModeException("tool_error", "'scio_call_tool' is blocked inside " + ToolName + "; call the target tool directly.");

                if (toolName == "scio_execute_python")
                {
                    if (readOnly)
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "read_only" });
                        throw new CodeModeException("tool_error", "'scio_execute_python' is blocked inside " + ToolName + " because read_only=true.");
                    }
                    if (!AuditAccessTool.IsPythonAuthorized(registry))
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "python_not_authorized" });
                        throw new CodeModeException("tool_error", "'scio_execute_python' is blocked inside " + ToolName + ": python_authorized=false. Authorize Python in Sutra ribbon or settings.json.");
                    }

                    string scriptPath = callArgs?.Value<string>("code_path") ?? callArgs?.Value<string>("script_path");
                    if (!string.IsNullOrWhiteSpace(scriptPath))
                    {
                        if (!SutraSettings.ValidateAllowedScriptPath(scriptPath, out _, out string pathErr))
                        {
                            trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "script_path_not_allowed" });
                            throw new CodeModeException("tool_error", "'scio_execute_python' blocked: " + pathErr);
                        }
                    }
                }
                else if (toolName == "scio_promote_script")
                {
                    if (readOnly || !AuditAccessTool.IsPythonAuthorized(registry))
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = readOnly ? "read_only" : "python_not_authorized" });
                        throw new CodeModeException("tool_error", "'" + toolName + "' is blocked inside " + ToolName + " (requires python_authorized=true and read_only=false).");
                    }
                    string op = (callArgs?.Value<string>("operation") ?? callArgs?.Value<string>("action") ?? "list").Trim().ToLowerInvariant();
                    if (op != "list" && op != "show" && op != "invocation")
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "promote_op_blocked" });
                        throw new CodeModeException("tool_error", $"'scio_promote_script' operation '{op}' is blocked inside {ToolName}. Only list, show, and invocation are permitted.");
                    }
                }
                else if (toolName == "scio_cad_run_lisp")
                {
                    if (readOnly)
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "read_only" });
                        throw new CodeModeException("tool_error", "'scio_cad_run_lisp' is blocked inside " + ToolName + " because read_only=true.");
                    }
                    if (!SutraSettings.IsLispAuthorized())
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "lisp_not_authorized" });
                        throw new CodeModeException("tool_error", "'scio_cad_run_lisp' is blocked inside " + ToolName + ": lisp_authorized=false. Authorize LISP in Sutra settings.json.");
                    }
                    string lispPath = callArgs?.Value<string>("lisp_path");
                    if (!SutraSettings.ValidateAllowedLispPath(lispPath, out _, out string lispPathErr))
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "lisp_path_not_allowed" });
                        throw new CodeModeException("tool_error", "'scio_cad_run_lisp' blocked: " + lispPathErr);
                    }
                    string lispFn = callArgs?.Value<string>("function");
                    if (!SutraSettings.ValidateLispFunctionName(lispFn, out _, out string lispFnErr))
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "lisp_function_not_allowed" });
                        throw new CodeModeException("tool_error", "'scio_cad_run_lisp' blocked: " + lispFnErr);
                    }
                    if (!SutraSettings.ValidateLispArgs(callArgs?["args"] as JArray, out string lispArgsErr))
                    {
                        trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = "invalid_lisp_args" });
                        throw new CodeModeException("tool_error", "'scio_cad_run_lisp' blocked: " + lispArgsErr);
                    }
                }

                if (callCount >= maxToolCalls)
                    throw new CodeModeException("tool_call_limit", $"Exceeded max_tool_calls ({maxToolCalls}).");

                if (toolName == "scio_list_tools")
                {
                    callCount++;
                    string q = callArgs?.Value<string>("query") ?? string.Empty;
                    string pack = callArgs?.Value<string>("pack");
                    var scoped = registry.ListVisibleTools()
                        .Where(t => string.IsNullOrWhiteSpace(pack) || string.Equals(t.Pack, pack, StringComparison.OrdinalIgnoreCase));
                    var filtered = string.IsNullOrWhiteSpace(q)
                        ? scoped
                        : (BimSearchIndex.Tokenize(q).Length > 0
                            ? BimSearchIndex.SearchTools(scoped, q, null, limit: 50)
                            : scoped.Where(t =>
                                t.Name.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.Description.IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0));
                    var matches = filtered
                        .Select(t => new JObject { ["name"] = t.Name, ["pack"] = t.Pack, ["read_only"] = t.ReadOnly, ["description"] = t.Description });
                    var listObj = new JObject { ["tools"] = new JArray(matches) };
                    trace.Add(new JObject { ["step"] = callCount, ["tool"] = toolName, ["ok"] = true });
                    return CodeModeEngine.FromJToken(listObj);
                }

                if (toolName == "scio_describe_tool")
                {
                    callCount++;
                    string targetName = callArgs?.Value<string>("tool") ?? callArgs?.Value<string>("name") ?? string.Empty;
                    var desc = registry.FindDescriptor(targetName);
                    if (desc == null)
                        throw new CodeModeException("tool_error", $"Unknown tool '{targetName}'.");
                    trace.Add(new JObject { ["step"] = callCount, ["tool"] = toolName, ["ok"] = true });
                    return CodeModeEngine.FromJToken(JObject.FromObject(desc));
                }

                var descriptor = registry.FindDescriptor(toolName);
                if (readOnly && (descriptor == null || (!descriptor.ReadOnly && !IsReadOnlyActionCall(toolName, callArgs))))
                {
                    string reason = descriptor == null ? "missing_contract" : "read_only";
                    trace.Add(new JObject { ["step"] = callCount + 1, ["tool"] = toolName, ["ok"] = false, ["blocked"] = reason });
                    throw new CodeModeException("tool_error",
                        descriptor == null
                            ? $"Tool '{toolName}' has no registered contract descriptor and is blocked when read_only=true."
                            : $"Tool '{toolName}' is blocked because read_only=true.");
                }

                int remainingMs = timeoutMs - (int)sw.ElapsedMilliseconds;
                if (remainingMs <= 0)
                    throw new CodeModeException("timeout", $"Code Mode exceeded timeout_ms ({timeoutMs} ms).");

                // R3.4: Before calling a desktop host tool, probe scio_health off-UI-thread; abort with host_busy if busy.
                if (!registry.MockMode &&
                    registry.RevitDispatchOverride == null &&
                    descriptor != null &&
                    !descriptor.ServerSide &&
                    !string.Equals(toolName, "scio_health", StringComparison.Ordinal) &&
                    !string.Equals(toolName, "scio_cancel", StringComparison.Ordinal))
                {
                    string probeHost = string.IsNullOrWhiteSpace(descriptor.TargetHost) ? "revit" : descriptor.TargetHost;
                    var healthProbe = registry.DispatchAsync(
                        new ToolRequest
                        {
                            Tool = "scio_health",
                            Arguments = new JObject { ["host"] = probeHost },
                            TimeoutMs = 1500
                        },
                        ct).GetAwaiter().GetResult();

                    if (healthProbe.Ok && healthProbe.Data is JObject hData && hData.Value<bool?>("busy") == true)
                    {
                        string curOp = hData["current"]?.Value<string>("tool")
                            ?? hData.Value<string>("current_operation")
                            ?? "unknown";
                        long curElapsed = hData["current"]?.Value<long?>("elapsed_ms")
                            ?? hData.Value<long?>("current_elapsed_ms")
                            ?? 0;
                        trace.Add(new JObject
                        {
                            ["step"] = callCount + 1,
                            ["tool"] = toolName,
                            ["ok"] = false,
                            ["blocked"] = "host_busy",
                            ["host"] = probeHost,
                            ["current_operation"] = curOp,
                            ["current_elapsed_ms"] = curElapsed
                        });
                        throw new CodeModeException(
                            "host_busy",
                            $"Host '{probeHost}' is busy executing '{curOp}' ({curElapsed} ms elapsed). Aborting '{toolName}' without sending.");
                    }
                }

                callCount++;
                var callSw = Stopwatch.StartNew();
                var innerArgs = callArgs ?? new JObject();
                var innerReq = new ToolRequest
                {
                    Tool = toolName,
                    Arguments = innerArgs,
                    TargetDocument = innerArgs.Value<string>("document") ?? innerArgs.Value<string>("target_document")
                };

                bool autoPromote = args.Value<bool?>("auto_promote_job") ?? true;
                string targetHost = registry.FindDescriptor(toolName)?.TargetHost ?? "revit";
                if (autoPromote)
                {
                    innerReq.TimeoutMs = Math.Max(remainingMs, AsyncJobManager.GetDefaultTimeoutSec(toolName) * 1000);
                }

                ToolResponse reply;
                if (autoPromote)
                {
                    Task<ToolResponse> dispatchTask = registry.DispatchAsync(innerReq, ct);
                    Task delayTask = Task.Delay(remainingMs, ct);
                    Task winner = Task.WhenAny(dispatchTask, delayTask).GetAwaiter().GetResult();
                    if (winner != dispatchTask && !ct.IsCancellationRequested)
                    {
                        string promotedJobId = registry.Jobs.PromoteInFlight(registry, toolName, targetHost, innerArgs, dispatchTask, callSw);
                        trace.Add(new JObject
                        {
                            ["step"] = callCount,
                            ["tool"] = toolName,
                            ["ms"] = callSw.ElapsedMilliseconds,
                            ["ok"] = true,
                            ["promoted_to_job"] = true,
                            ["job_id"] = promotedJobId
                        });
                        throw new CodeModeJobPromotedException(promotedJobId, toolName, targetHost, callSw.ElapsedMilliseconds);
                    }
                    reply = dispatchTask.GetAwaiter().GetResult();
                }
                else
                {
                    using (var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct))
                    {
                        linkedCts.CancelAfter(remainingMs);
                        reply = registry.DispatchAsync(innerReq, linkedCts.Token).GetAwaiter().GetResult();
                    }
                }
                callSw.Stop();

                trace.Add(new JObject
                {
                    ["step"] = callCount,
                    ["tool"] = toolName,
                    ["ms"] = callSw.ElapsedMilliseconds,
                    ["ok"] = reply.Ok,
                    ["verification"] = reply.Verification.ToString(),
                    ["host_verified"] = reply.HostVerified
                });

                if (!reply.Ok)
                {
                    RecordPartialResult(callCount, toolName, false, reply.Data);
                    string errMsg = reply.Error?.Message ?? reply.Summary ?? "Unknown tool error.";
                    throw new CodeModeException("tool_error", $"Tool '{toolName}' failed: {errMsg}");
                }

                if (reply.Ok && string.Equals(toolName, "scio_capture_view", StringComparison.Ordinal))
                    capturedViewSucceeded = true;

                RecordPartialResult(callCount, toolName, true, reply.Data);
                return CodeModeEngine.FromJToken(reply.Data ?? JValue.CreateNull());
            }

            CodeModeEngine.HostCallable callFn = fnArgs =>
            {
                if (fnArgs.Count == 0)
                    throw new CodeModeException("tool_error", "scio.call(name, args) requires a tool name.");
                string name = CodeModeEngine.FormatValue(fnArgs[0]);
                JObject callArgs = fnArgs.Count >= 2 ? CodeModeEngine.ToJToken(fnArgs[1]) as JObject : new JObject();
                return InvokeScioTool(name, callArgs);
            };

            CodeModeEngine.HostCallable tryCallFn = fnArgs =>
            {
                if (fnArgs.Count == 0)
                {
                    return new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["ok"] = false,
                        ["data"] = null,
                        ["error"] = "scio.tryCall(name, args) requires a tool name."
                    };
                }
                string name = CodeModeEngine.FormatValue(fnArgs[0]);
                JObject callArgs = fnArgs.Count >= 2 ? CodeModeEngine.ToJToken(fnArgs[1]) as JObject : new JObject();
                try
                {
                    object data = InvokeScioTool(name, callArgs);
                    return new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["ok"] = true,
                        ["data"] = data,
                        ["error"] = null
                    };
                }
                catch (CodeModeException cme) when (cme.Code == "tool_error")
                {
                    return new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["ok"] = false,
                        ["data"] = null,
                        ["error"] = cme.Message
                    };
                }
                catch (Exception ex) when (!(ex is CodeModeException) && !(ex is OperationCanceledException))
                {
                    return new Dictionary<string, object>(StringComparer.Ordinal)
                    {
                        ["ok"] = false,
                        ["data"] = null,
                        ["error"] = ex.Message
                    };
                }
            };

            CodeModeEngine.HostCallable searchFn = fnArgs =>
            {
                var qArgs = new JObject();
                if (fnArgs.Count > 0 && fnArgs[0] is string qs) qArgs["query"] = qs;
                else if (fnArgs.Count > 0 && CodeModeEngine.ToJToken(fnArgs[0]) is JObject jo) qArgs = jo;
                return InvokeScioTool("scio_list_tools", qArgs);
            };

            CodeModeEngine.HostCallable describeFn = fnArgs =>
            {
                if (fnArgs.Count == 0)
                    throw new CodeModeException("tool_error", "scio.describe(name) requires a tool name.");
                var dArgs = new JObject();
                if (fnArgs[0] is string s) dArgs["tool"] = s;
                else if (CodeModeEngine.ToJToken(fnArgs[0]) is JObject jo) dArgs = jo;
                return InvokeScioTool("scio_describe_tool", dArgs);
            };

            var scioObj = new CodeModeEngine.DynamicHostObject(prop =>
                (CodeModeEngine.HostCallable)(fnArgs =>
                {
                    JObject callArgs = fnArgs.Count >= 1 ? CodeModeEngine.ToJToken(fnArgs[0]) as JObject : new JObject();
                    return InvokeScioTool(prop, callArgs);
                }));
            scioObj["call"] = callFn;
            scioObj["tryCall"] = tryCallFn;
            scioObj["search"] = searchFn;
            scioObj["describe"] = describeFn;
            scioObj["now"] = (CodeModeEngine.HostCallable)(_ => (double)DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

            var geoObj = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["pairParallel"] = (CodeModeEngine.HostCallable)(fnArgs =>
                {
                    if (fnArgs.Count < 3)
                        throw new CodeModeException("tool_error", "geo.pairParallel(segs, minD, maxD, minOverlapRatio?) requires at least 3 arguments.");
                    var segToken = CodeModeEngine.ToJToken(fnArgs[0]) as JArray;
                    if (segToken == null) return new List<object>();
                    double minD = Convert.ToDouble(fnArgs[1]);
                    double maxD = Convert.ToDouble(fnArgs[2]);
                    double minOverlapRatio = fnArgs.Count >= 4 && fnArgs[3] != null ? Convert.ToDouble(fnArgs[3]) : 0.5;
                    return PairParallel2D(segToken, minD, maxD, minOverlapRatio);
                })
            };

            var globals = new Dictionary<string, object>(StringComparer.Ordinal)
            {
                ["scio"] = scioObj,
                ["geo"] = geoObj,
                ["call"] = callFn,
                ["tryCall"] = tryCallFn,
                ["search"] = searchFn,
                ["describe"] = describeFn,
                ["inputs"] = inputs != null ? CodeModeEngine.FromJToken(inputs) : new Dictionary<string, object>(StringComparer.Ordinal)
            };

            try
            {
                CodeModeRunOutput run = CodeModeEngine.Execute(code, globals, new CodeModeLimits { MaxSteps = maxSteps, TimeoutMs = timeoutMs }, ct);
                sw.Stop();

                JToken finalResult = run.Result ?? JValue.CreateNull();
                string serialized = finalResult.ToString(Formatting.None);
                int outputBytes = Encoding.UTF8.GetByteCount(serialized);
                bool truncated = false;
                if (outputBytes > maxOutputBytes)
                {
                    truncated = true;
                    byte[] bytes = Encoding.UTF8.GetBytes(serialized);
                    int len = Math.Max(256, maxOutputBytes - 256);
                    while (len > 0 && (bytes[len] & 0xC0) == 0x80) len--;
                    finalResult = new JObject
                    {
                        ["truncated"] = true,
                        ["original_bytes"] = outputBytes,
                        ["preview"] = Encoding.UTF8.GetString(bytes, 0, len) + "..."
                    };
                }

                var statsObj = new JObject
                {
                    ["tool_calls"] = callCount,
                    ["ast_steps"] = run.StepsExecuted,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                    ["read_only"] = readOnly,
                    ["output_bytes"] = outputBytes,
                    ["output_truncated"] = truncated,
                    ["trace_mode"] = traceMode
                };
                if (capturedViewSucceeded) statsObj["captured_view"] = true;

                var payload = new JObject
                {
                    ["ok"] = true,
                    ["result"] = finalResult,
                    ["stats"] = statsObj
                };
                if (traceMode == "full")
                {
                    payload["trace"] = trace;
                }
                else if (traceMode == "errors")
                {
                    var errTrace = new JArray(trace.Where(t => t is JObject o && o.Value<bool?>("ok") != true));
                    payload["trace"] = errTrace;
                }
                if (run.Logs.Count > 0) payload["logs"] = new JArray(run.Logs);
                return payload;
            }
            catch (CodeModeJobPromotedException promo)
            {
                sw.Stop();
                bool cancellable = AsyncJobManager.IsCancellableTool(promo.Tool, promo.Host);
                var payload = new JObject
                {
                    ["ok"] = true,
                    ["promoted_to_job"] = true,
                    ["job_id"] = promo.JobId,
                    ["tool"] = promo.Tool,
                    ["host"] = promo.Host,
                    ["status"] = "running",
                    ["cancellable"] = cancellable,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                    ["note"] = $"Call '{promo.Tool}' exceeded scio_code_mode timeout ({timeoutMs} ms) and was promoted to background job '{promo.JobId}'. Poll scio_job_status(job_id: '{promo.JobId}') for final result and output file size.",
                    ["trace"] = trace
                };
                if (partialResults.Count > 0)
                    payload["partial_results"] = partialResults;
                return payload;
            }
            catch (CodeModeException cme)
            {
                sw.Stop();
                var errDetails = new JObject
                {
                    ["error_code"] = cme.Code,
                    ["failed_step"] = callCount,
                    ["trace"] = trace
                };
                if (partialResults.Count > 0)
                    errDetails["partial_results"] = partialResults;
                throw new ToolRefusalException($"[{cme.Code}] {cme.Message}", errDetails);
            }
        }

        private sealed class CodeModeJobPromotedException : Exception
        {
            public string JobId { get; }
            public string Tool { get; }
            public string Host { get; }
            public long CallElapsedMs { get; }

            public CodeModeJobPromotedException(string jobId, string tool, string host, long callElapsedMs)
                : base($"Promoted '{tool}' to background job '{jobId}'.")
            {
                JobId = jobId;
                Tool = tool;
                Host = host;
                CallElapsedMs = callElapsedMs;
            }
        }

        internal static bool IsReadOnlyActionCall(string toolName, JObject callArgs)
            => ToolPackResolver.IsReadOnlyActionCall(toolName, callArgs);

        private static string ResolveToolName(ServerToolRegistry registry, string raw)
        {
            string trimmed = raw.Trim();
            if (trimmed == "scio_list_tools" || trimmed == "scio_describe_tool" || trimmed == ToolName)
                return trimmed;
            if (registry.FindDescriptor(trimmed) != null) return trimmed;
            if (!trimmed.StartsWith("scio_", StringComparison.Ordinal))
            {
                string prefixed = "scio_" + trimmed;
                if (registry.FindDescriptor(prefixed) != null) return prefixed;
            }
            return trimmed;
        }

        private static object PairParallel2D(JArray segs, double minD, double maxD, double minOverlapRatio)
        {
            var pts = new List<(double X0, double Y0, double X1, double Y1, double Dx, double Dy, double Len)>();
            foreach (var item in segs)
            {
                double x0, y0, x1, y1;
                if (item is JArray a && a.Count >= 4)
                {
                    x0 = a[0].Value<double>(); y0 = a[1].Value<double>();
                    x1 = a[2].Value<double>(); y1 = a[3].Value<double>();
                }
                else if (item is JObject o && o["start_mm"] is JArray s && o["end_mm"] is JArray e && s.Count >= 2 && e.Count >= 2)
                {
                    x0 = s[0].Value<double>(); y0 = s[1].Value<double>();
                    x1 = e[0].Value<double>(); y1 = e[1].Value<double>();
                }
                else continue;

                double dx = x1 - x0, dy = y1 - y0;
                double len = Math.Sqrt(dx * dx + dy * dy);
                if (len < 1e-3) continue;
                pts.Add((x0, y0, x1, y1, dx / len, dy / len, len));
            }

            double cosTol = Math.Cos(2.0 * Math.PI / 180.0);
            var cands = new List<(int I, int J, double Dist, double Ov, double Cx0, double Cy0, double Cx1, double Cy1)>();
            int n = pts.Count;
            for (int i = 0; i < n; i++)
            {
                var a = pts[i];
                double nx = -a.Dy, ny = a.Dx;
                double sA0 = a.X0 * a.Dx + a.Y0 * a.Dy;
                double sA1 = a.X1 * a.Dx + a.Y1 * a.Dy;
                if (sA0 > sA1) { double t = sA0; sA0 = sA1; sA1 = t; }
                double tA = a.X0 * nx + a.Y0 * ny;

                for (int j = i + 1; j < n; j++)
                {
                    var b = pts[j];
                    if (Math.Abs(a.Dx * b.Dx + a.Dy * b.Dy) < cosTol) continue;
                    double tB = 0.5 * ((b.X0 * nx + b.Y0 * ny) + (b.X1 * nx + b.Y1 * ny));
                    double dist = Math.Abs(tB - tA);
                    if (dist < minD || dist > maxD) continue;

                    double sB0 = b.X0 * a.Dx + b.Y0 * a.Dy;
                    double sB1 = b.X1 * a.Dx + b.Y1 * a.Dy;
                    if (sB0 > sB1) { double t = sB0; sB0 = sB1; sB1 = t; }

                    double ov0 = Math.Max(sA0, sB0);
                    double ov1 = Math.Min(sA1, sB1);
                    double ov = ov1 - ov0;
                    if (ov <= dist || ov < minOverlapRatio * Math.Min(a.Len, b.Len)) continue;

                    double tMid = 0.5 * (tA + tB);
                    cands.Add((i, j, dist, ov, a.Dx * ov0 + nx * tMid, a.Dy * ov0 + ny * tMid, a.Dx * ov1 + nx * tMid, a.Dy * ov1 + ny * tMid));
                }
            }

            cands.Sort((u, v) =>
            {
                int cmp = u.Dist.CompareTo(v.Dist);
                return cmp != 0 ? cmp : v.Ov.CompareTo(u.Ov);
            });

            var used = new bool[n];
            var outArr = new JArray();
            foreach (var c in cands)
            {
                if (used[c.I] || used[c.J]) continue;
                used[c.I] = true;
                used[c.J] = true;
                outArr.Add(new JObject
                {
                    ["start_mm"] = new JArray(Math.Round(c.Cx0, 1), Math.Round(c.Cy0, 1)),
                    ["end_mm"] = new JArray(Math.Round(c.Cx1, 1), Math.Round(c.Cy1, 1)),
                    ["thickness_mm"] = Math.Round(c.Dist, 1),
                    ["length_mm"] = Math.Round(c.Ov, 1)
                });
            }
            return CodeModeEngine.FromJToken(outArr);
        }

        private static int Clamp(int v, int min, int max) => v < min ? min : (v > max ? max : v);
    }
}
