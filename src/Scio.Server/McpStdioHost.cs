using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Ipc;

namespace Scio.Server
{
    /// <summary>
    /// Clean MCP stdio JSON-RPC 2.0 host supporting full, facade, and codemode discovery.
    /// </summary>
    public sealed class McpStdioHost
    {
        private const string ProtocolVersion = "2025-03-26";

        private static string CurrentVersion { get; } = ResolveAssemblyVersion();

        private static string ResolveAssemblyVersion()
        {
            var asm = typeof(McpStdioHost).Assembly;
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
        private readonly ServerToolRegistry _registry;
        private readonly string _schemaMode;

        public McpStdioHost(ServerToolRegistry registry, string? schemaMode = null)
        {
            _registry = registry ?? throw new ArgumentNullException(nameof(registry));
            _schemaMode = ResolveSchemaMode(schemaMode);

            RegisterBuiltInCoreTools();
        }

        private static string ResolveSchemaMode(string? explicitMode)
        {
            string? raw = explicitMode ?? Environment.GetEnvironmentVariable("SCIO_SCHEMA_MODE");
            if (string.IsNullOrWhiteSpace(raw))
            {
                raw = ReadSettingString("schema_mode");
            }
            string norm = (raw ?? "codemode").Trim().ToLowerInvariant();
            if (norm == "code_mode" || norm == "code-mode") norm = "codemode";
            return (norm == "full" || norm == "facade" || norm == "codemode") ? norm : "codemode";
        }

        private static string? ReadSettingString(string key)
        {
            try
            {
                string path = Path.Combine(ScioRuntimePaths.DataRoot, "settings.json");
                if (!File.Exists(path)) return null;
                var obj = JObject.Parse(File.ReadAllText(path));
                return obj[key]?.ToString();
            }
            catch { return null; }
        }

        private void RegisterBuiltInCoreTools()
        {
            _registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_target",
                    Pack = "core",
                    Description = "Sutra (SCIO Revit MCP): List active Revit, AutoCAD/Civil 3D, and Navisworks Manage sessions or pin a specific host, Revit year, or PID for subsequent tool calls.",
                    ReadOnly = true,
                    InputSchema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["host"] = new JObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JArray("revit", "autocad", "civil3d", "cad", "navisworks", "auto"),
                                ["description"] = "Optional desktop host to pin ('revit', 'autocad', 'civil3d', 'cad', 'navisworks') or 'auto' to clear."
                            },
                            ["revit_year"] = new JObject { ["type"] = "integer", ["description"] = "Optional Revit version year to target (auto-detected from live sessions)." },
                            ["year"] = new JObject { ["type"] = "integer", ["description"] = "Optional version year to target for any host (revit, navisworks, cad)." },
                            ["pid"] = new JObject { ["type"] = "integer", ["description"] = "Optional Revit, AutoCAD/Civil 3D, or Navisworks process ID to pin." },
                            ["lock_year"] = new JObject { ["type"] = "boolean", ["description"] = "Automatically detect the pinned/active session's version year and lock allowed_years to it (prevents drifting to other versions)." },
                            ["allowed_years"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "integer" }, ["description"] = "Optional list of allowed version years for the target host ([] clears restriction)." },
                            ["deny_pids"] = new JObject { ["type"] = "array", ["items"] = new JObject { ["type"] = "integer" }, ["description"] = "Optional list of denied process IDs for the target host." },
                            ["persist"] = new JObject { ["type"] = "boolean", ["description"] = "If true with lock_year/allowed_years/deny_pids, persist the policy to settings.json (default false = current session only)." },
                            ["clear"] = new JObject { ["type"] = "boolean", ["description"] = "Clear pinned session (for the specified host, or all hosts if omitted)." }
                        },
                        ["additionalProperties"] = false
                    }
                },
                async (req, ct) =>
                {
                    var revitSessions = SessionRegistry.DiscoverLiveSessions();
                    var cadSessions = CadSessionRegistry.DiscoverLiveCadSessions();
                    var navisSessions = CadSessionRegistry.DiscoverLiveNavisSessions();
                    bool targetChanged = false;

                    string? hostArg = req.Arguments.Value<string>("host")?.Trim().ToLowerInvariant();
                    bool clearArg = req.Arguments.Value<bool?>("clear") == true;
                    if (hostArg == "auto" || (clearArg && string.IsNullOrWhiteSpace(hostArg)))
                    {
                        _registry.PinnedPipeName = null;
                        _registry.PinnedRevitPid = null;
                        _registry.PreferredRevitYear = null;
                        _registry.PinnedHost = null;
                        _registry.PinnedCadHost = null;
                        _registry.PinnedCadPid = null;
                        _registry.PinnedNavisPid = null;
                        _registry.SessionAllowedYears.Clear();
                        _registry.SessionDeniedPids.Clear();
                        targetChanged = true;
                    }
                    else if (clearArg && !string.IsNullOrWhiteSpace(hostArg))
                    {
                        string normHost = ServerToolRegistry.NormalizeHostKey(hostArg);
                        _registry.SessionAllowedYears.Remove(normHost);
                        _registry.SessionDeniedPids.Remove(normHost);
                        if (hostArg == "revit")
                        {
                            _registry.PinnedPipeName = null;
                            _registry.PinnedRevitPid = null;
                            _registry.PreferredRevitYear = null;
                        }
                        else if (ServerToolRegistry.IsCadHostFilter(hostArg))
                        {
                            _registry.PinnedCadPid = null;
                            _registry.PinnedCadHost = null;
                        }
                        else if (ServerToolRegistry.IsNavisHostFilter(hostArg))
                        {
                            _registry.PinnedNavisPid = null;
                        }
                        if (string.Equals(_registry.PinnedHost, hostArg, StringComparison.OrdinalIgnoreCase))
                            _registry.PinnedHost = null;
                        targetChanged = true;
                    }
                    else
                    {
                        int? year = req.Arguments.Value<int?>("revit_year") ?? req.Arguments.Value<int?>("year");
                        int? pid = req.Arguments.Value<int?>("pid");
                        bool lockYear = req.Arguments.Value<bool?>("lock_year") == true;
                        bool persistPolicy = req.Arguments.Value<bool?>("persist") == true;
                        var allowedYearsArg = req.Arguments["allowed_years"] as JArray;
                        var denyPidsArg = req.Arguments["deny_pids"] as JArray;

                        if (allowedYearsArg != null || denyPidsArg != null)
                        {
                            string policyHost = ServerToolRegistry.NormalizeHostKey(hostArg ?? _registry.PinnedHost ?? "revit");
                            List<int>? parsedYears = null;
                            if (allowedYearsArg != null)
                            {
                                parsedYears = allowedYearsArg
                                    .Select(t => t.Type == JTokenType.Integer ? t.Value<int>() : 0)
                                    .Where(y => y >= 2018 && y <= 2099)
                                    .Distinct()
                                    .ToList();
                                _registry.SessionAllowedYears[policyHost] = parsedYears;
                            }
                            HashSet<int>? parsedDeny = null;
                            if (denyPidsArg != null)
                            {
                                parsedDeny = new HashSet<int>(denyPidsArg
                                    .Select(t => t.Type == JTokenType.Integer ? t.Value<int>() : 0)
                                    .Where(p => p > 0));
                                _registry.SessionDeniedPids[policyHost] = parsedDeny;
                            }
                            if (persistPolicy)
                                SutraSettings.PersistTargetPolicy(policyHost, parsedYears, parsedDeny);
                            targetChanged = true;
                        }
                        if (pid.HasValue)
                        {
                            var byRevitPid = revitSessions.FirstOrDefault(s => s.Pid == pid.Value);
                            var byCadPid = cadSessions.FirstOrDefault(s => s.Pid == pid.Value);
                            var byNavisPid = navisSessions.FirstOrDefault(s => s.Pid == pid.Value);
                            if (byRevitPid != null)
                            {
                                string? policyErr = SutraSettings.ValidateHostSessionPolicy("revit", "Revit", byRevitPid.RevitYear, byRevitPid.Pid);
                                if (policyErr != null)
                                    return ToolResponse.Refusal(req.RequestId, "target_not_allowed", policyErr);
                                _registry.PinnedPipeName = byRevitPid.PipeName;
                                _registry.PinnedRevitPid = byRevitPid.Pid;
                                _registry.PreferredRevitYear = byRevitPid.RevitYear;
                                _registry.PinnedHost = "revit";
                                targetChanged = true;
                            }
                            else if (byCadPid != null)
                            {
                                int.TryParse(byCadPid.EffectiveYear, out int cadYr);
                                string? policyErr = SutraSettings.ValidateHostSessionPolicy("cad", byCadPid.DisplayHost, cadYr, byCadPid.Pid);
                                if (policyErr != null)
                                    return ToolResponse.Refusal(req.RequestId, "target_not_allowed", policyErr);
                                _registry.PinnedCadPid = byCadPid.Pid;
                                _registry.PinnedCadHost = byCadPid.Host;
                                _registry.PinnedHost = byCadPid.Host;
                                targetChanged = true;
                            }
                            else if (byNavisPid != null)
                            {
                                int.TryParse(byNavisPid.EffectiveYear, out int navYr);
                                string? policyErr = SutraSettings.ValidateHostSessionPolicy("navisworks", "Navisworks", navYr, byNavisPid.Pid);
                                if (policyErr != null)
                                    return ToolResponse.Refusal(req.RequestId, "target_not_allowed", policyErr);
                                _registry.PinnedNavisPid = byNavisPid.Pid;
                                _registry.PinnedHost = "navisworks";
                                targetChanged = true;
                            }
                            else
                            {
                                return ToolResponse.Refusal(req.RequestId, "session_not_found", $"No live Revit, AutoCAD/Civil 3D, or Navisworks session with PID {pid.Value}.");
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(hostArg))
                        {
                            if (ServerToolRegistry.IsCadHostFilter(hostArg))
                            {
                                var matchingCad = cadSessions.Where(c => c.MatchesHost(hostArg)).ToList();
                                if (matchingCad.Count == 0)
                                    return ToolResponse.Refusal(req.RequestId, "session_not_found", $"No live '{hostArg}' session found.");
                                _registry.PinnedHost = hostArg;
                                _registry.PinnedCadHost = hostArg;
                                _registry.PinnedCadPid = matchingCad.Count == 1 ? matchingCad[0].Pid : (int?)null;
                                targetChanged = true;
                            }
                            else if (ServerToolRegistry.IsNavisHostFilter(hostArg))
                            {
                                if (navisSessions.Count == 0)
                                    return ToolResponse.Refusal(req.RequestId, "session_not_found", "No live Navisworks Manage session found.");
                                _registry.PinnedHost = "navisworks";
                                _registry.PinnedNavisPid = navisSessions.Count == 1 ? navisSessions[0].Pid : (int?)null;
                                targetChanged = true;
                            }
                            else if (hostArg == "revit")
                            {
                                if (year.HasValue)
                                {
                                    string? policyErr = SutraSettings.ValidateHostSessionPolicy("revit", "Revit", year.Value, 0);
                                    if (policyErr != null)
                                        return ToolResponse.Refusal(req.RequestId, "target_not_allowed", policyErr);
                                    _registry.PreferredRevitYear = year.Value;
                                    _registry.PinnedPipeName = null;
                                    _registry.PinnedRevitPid = null;
                                }
                                _registry.PinnedHost = "revit";
                                targetChanged = true;
                            }
                        }
                        else if (year.HasValue)
                        {
                            string? policyErr = SutraSettings.ValidateHostSessionPolicy("revit", "Revit", year.Value, 0);
                            if (policyErr != null)
                                return ToolResponse.Refusal(req.RequestId, "target_not_allowed", policyErr);
                            _registry.PreferredRevitYear = year.Value;
                            _registry.PinnedPipeName = null;
                            _registry.PinnedRevitPid = null;
                            _registry.PinnedHost = "revit";
                            targetChanged = true;
                        }
                    }

                    if (req.Arguments.Value<bool?>("lock_year") == true)
                    {
                        string lockHost = ServerToolRegistry.NormalizeHostKey(hostArg ?? _registry.PinnedHost ?? "revit");
                        int detectedYear = 0;
                        if (lockHost == "revit")
                        {
                            var activeRevit = _registry.PinnedRevitPid.HasValue
                                ? revitSessions.FirstOrDefault(s => s.Pid == _registry.PinnedRevitPid.Value)
                                : (_registry.PreferredRevitYear.HasValue
                                    ? revitSessions.FirstOrDefault(s => s.RevitYear == _registry.PreferredRevitYear.Value)
                                    : revitSessions.FirstOrDefault());
                            if (activeRevit != null) detectedYear = activeRevit.RevitYear;
                        }
                        else if (lockHost == "navisworks")
                        {
                            var activeN = _registry.ResolveNavisTarget(out _);
                            if (activeN != null) int.TryParse(activeN.EffectiveYear, out detectedYear);
                        }
                        else if (lockHost == "cad")
                        {
                            var activeC = _registry.ResolveCadTarget(out _);
                            if (activeC != null) int.TryParse(activeC.EffectiveYear, out detectedYear);
                        }

                        if (detectedYear > 0)
                        {
                            var lockedList = new List<int> { detectedYear };
                            _registry.SessionAllowedYears[lockHost] = lockedList;
                            if (req.Arguments.Value<bool?>("persist") == true)
                                SutraSettings.PersistTargetPolicy(lockHost, lockedList, null);
                            targetChanged = true;
                        }
                    }

                    await _registry.HydrateRemoteCatalogAsync(ct, force: targetChanged).ConfigureAwait(false);

                    var sanitizedRevit = SanitizeSessions(JArray.FromObject(revitSessions));
                    var sanitizedCad = SanitizeSessions(JArray.FromObject(cadSessions));
                    var sanitizedNavis = SanitizeSessions(JArray.FromObject(navisSessions));

                    string? activeRevitPipe = _registry.ResolveTargetPipe(out string? revitPolicyRefusal);
                    var activeCad = _registry.ResolveCadTarget(out _);
                    var activeNavis = _registry.ResolveNavisTarget(out _);
                    var data = new JObject
                    {
                        ["active_pipe"] = activeRevitPipe,
                        ["active_cad_pipe"] = activeCad?.PipeName,
                        ["active_navis_pipe"] = activeNavis?.PipeName,
                        ["pins"] = new JObject
                        {
                            ["revit"] = new JObject
                            {
                                ["pid"] = _registry.PinnedRevitPid,
                                ["pipe_name"] = _registry.PinnedPipeName,
                                ["preferred_year"] = _registry.PreferredRevitYear
                            },
                            ["navisworks"] = new JObject
                            {
                                ["pid"] = _registry.PinnedNavisPid
                            },
                            ["cad"] = new JObject
                            {
                                ["pid"] = _registry.PinnedCadPid,
                                ["host"] = _registry.PinnedCadHost
                            }
                        },
                        ["targets_policy"] = new JObject
                        {
                            ["revit"] = new JObject
                            {
                                ["allowed_years"] = new JArray(_registry.GetEffectiveAllowedYears("revit")),
                                ["deny_pids"] = new JArray(_registry.GetEffectiveDeniedPids("revit"))
                            },
                            ["navisworks"] = new JObject
                            {
                                ["allowed_years"] = new JArray(_registry.GetEffectiveAllowedYears("navisworks")),
                                ["deny_pids"] = new JArray(_registry.GetEffectiveDeniedPids("navisworks"))
                            },
                            ["cad"] = new JObject
                            {
                                ["allowed_years"] = new JArray(_registry.GetEffectiveAllowedYears("cad")),
                                ["deny_pids"] = new JArray(_registry.GetEffectiveDeniedPids("cad"))
                            }
                        },
                        ["pinned_host"] = _registry.PinnedHost,
                        ["pinned_revit_pid"] = _registry.PinnedRevitPid,
                        ["pinned_revit_pipe"] = _registry.PinnedPipeName,
                        ["pinned_cad_host"] = _registry.PinnedCadHost,
                        ["pinned_cad_pid"] = _registry.PinnedCadPid,
                        ["pinned_navis_pid"] = _registry.PinnedNavisPid,
                        ["preferred_year"] = _registry.PreferredRevitYear,
                        ["allowed_revit_years"] = new JArray(SutraSettings.ReadAllowedRevitYears()),
                        ["deny_pids"] = new JArray(SutraSettings.ReadDeniedPids()),
                        ["revit_policy_refusal"] = revitPolicyRefusal,
                        ["targets_found"] = revitSessions.Count + cadSessions.Count + navisSessions.Count,
                        ["sessions"] = sanitizedRevit,
                        ["cad_sessions"] = sanitizedCad,
                        ["navisworks_sessions"] = sanitizedNavis
                    };
                    return ToolResponse.Success(req.RequestId, data, $"Found {revitSessions.Count} Revit, {cadSessions.Count} CAD, and {navisSessions.Count} Navisworks session(s).");
                });

            _registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_cancel",
                    Pack = "core",
                    Description = "Sutra: Cancel an in-flight request (by request_id or all:true) on Revit, Navisworks, or AutoCAD/Civil 3D via the out-of-band control channel (-ctl) without touching the UI thread.",
                    ReadOnly = false,
                    InputSchema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["host"] = new JObject
                            {
                                ["type"] = "string",
                                ["enum"] = new JArray("revit", "navisworks", "cad", "autocad", "civil3d"),
                                ["description"] = "Target desktop host to cancel work on (default: pinned host or 'revit')."
                            },
                            ["request_id"] = new JObject { ["type"] = "string", ["description"] = "Specific request_id to cancel." },
                            ["all"] = new JObject { ["type"] = "boolean", ["description"] = "If true, cancel all active requests on the target host." }
                        },
                        ["additionalProperties"] = false
                    }
                },
                async (req, ct) =>
                {
                    string host = (req.Arguments.Value<string>("host") ?? _registry.PinnedHost ?? "revit").Trim().ToLowerInvariant();
                    string? targetReqId = req.Arguments.Value<string>("request_id");
                    bool cancelAll = req.Arguments.Value<bool?>("all") == true || string.IsNullOrWhiteSpace(targetReqId);

                    if (ServerToolRegistry.IsNavisHostFilter(host))
                    {
                        var beacon = _registry.ResolveNavisTarget(out string? refusal, out string? code);
                        if (refusal != null) return ToolResponse.Refusal(req.RequestId, code ?? "no_navis_session", refusal);
                        if (beacon == null) return ToolResponse.Failure(req.RequestId, "no_navis_session", "No running Navisworks session found.");
                        var client = new CadPipeClient(beacon);
                        bool sent = await client.TrySendCancelAsync(targetReqId, cancelAll: cancelAll).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, new JObject
                        {
                            ["host"] = "navisworks",
                            ["pid"] = beacon.Pid,
                            ["request_id"] = targetReqId,
                            ["all"] = cancelAll,
                            ["cancel_sent"] = sent
                        }, sent ? $"Cancellation dispatched to Navisworks (pid {beacon.Pid})." : $"Could not reach Navisworks control pipe '{beacon.EffectiveControlPipeName}'.");
                    }

                    if (ServerToolRegistry.IsCadHostFilter(host))
                    {
                        var beacon = _registry.ResolveCadTarget(out string? refusal, out string? code, explicitHostFilter: host);
                        if (refusal != null) return ToolResponse.Refusal(req.RequestId, code ?? "no_cad_session", refusal);
                        if (beacon == null) return ToolResponse.Failure(req.RequestId, "no_cad_session", "No running CAD session found.");
                        var client = new CadPipeClient(beacon);
                        bool sent = await client.TrySendCancelAsync(targetReqId, cancelAll: cancelAll).ConfigureAwait(false);
                        return ToolResponse.Success(req.RequestId, new JObject
                        {
                            ["host"] = beacon.Host,
                            ["pid"] = beacon.Pid,
                            ["request_id"] = targetReqId,
                            ["all"] = cancelAll,
                            ["cancel_sent"] = sent
                        }, sent ? $"Cancellation dispatched to {beacon.DisplayHost} (pid {beacon.Pid})." : $"Could not reach {beacon.DisplayHost} control pipe '{beacon.EffectiveControlPipeName}'.");
                    }

                    string? pipeName = _registry.ResolveTargetPipe(out string? revitRefusal, out string? revitCode);
                    if (revitRefusal != null) return ToolResponse.Refusal(req.RequestId, revitCode ?? "target_not_allowed", revitRefusal);
                    if (string.IsNullOrWhiteSpace(pipeName)) return ToolResponse.Failure(req.RequestId, "no_revit_session", "No running Revit session found.");

                    bool revitSent = await ScioPipeClient.TrySendCancelAsync(pipeName!, targetReqId, cancelAll: cancelAll).ConfigureAwait(false);
                    return ToolResponse.Success(req.RequestId, new JObject
                    {
                        ["host"] = "revit",
                        ["pipe_name"] = pipeName,
                        ["request_id"] = targetReqId,
                        ["all"] = cancelAll,
                        ["cancel_sent"] = revitSent
                    }, revitSent ? $"Cancellation dispatched to Revit control pipe '{ScioPipeClient.GetControlPipeName(pipeName!)}'." : $"Could not reach Revit control pipe '{ScioPipeClient.GetControlPipeName(pipeName!)}'.");
                });

            _registry.RegisterServerTool(
                CodeModeTool.CreateDescriptor(),
                (req, ct) => CodeModeTool.ExecuteAsync(_registry, req, ct));

            LocalToolsRegistrar.RegisterAll(_registry);
            CadToolsRegistrar.RegisterAll(_registry);
            NavisToolsRegistrar.RegisterAll(_registry);
            MsProjectToolsRegistrar.RegisterAll(_registry);

            _registry.RegisterRemoteTool(new ToolDescriptor
            {
                Name = "scio_health",
                Pack = "core",
                Description = "Sutra (SCIO Revit MCP): Check off-UI-thread host health, busy status, active operation elapsed time, queued count, active document, loaded modules, and contract hash.",
                ReadOnly = true,
                InputSchema = new JObject
                {
                    ["type"] = "object",
                    ["properties"] = new JObject
                    {
                        ["host"] = new JObject
                        {
                            ["type"] = "string",
                            ["enum"] = new JArray("revit", "navisworks", "cad", "autocad", "civil3d"),
                            ["description"] = "Optional host to query health for without changing pinned targets."
                        }
                    },
                    ["additionalProperties"] = false
                }
            });

            if (_schemaMode == "facade" || _schemaMode == "codemode")
            {
                RegisterFacadeTools();
            }
        }

        private void RegisterFacadeTools()
        {
            _registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_list_tools",
                    Pack = "core",
                    Description = "Sutra (SCIO Revit MCP): Discover available Sutra/SCIO tools for Revit, AutoCAD/Civil 3D, Navisworks, and MS Project filtered by pack or keyword.",
                    ReadOnly = true,
                    InputSchema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["pack"] = new JObject { ["type"] = "string" },
                            ["query"] = new JObject { ["type"] = "string" }
                        },
                        ["additionalProperties"] = false
                    }
                },
                async (req, ct) =>
                {
                    await _registry.HydrateRemoteCatalogAsync(ct).ConfigureAwait(false);

                    string? pack = req.Arguments.Value<string>("pack");
                    string? query = req.Arguments.Value<string>("query");

                    var scoped = _registry.ListVisibleTools()
                        .Where(t => string.IsNullOrWhiteSpace(pack) || string.Equals(t.Pack, pack, StringComparison.OrdinalIgnoreCase));

                    var filtered = string.IsNullOrWhiteSpace(query)
                        ? scoped
                        : (BimSearchIndex.Tokenize(query).Length > 0
                            ? BimSearchIndex.SearchTools(scoped, query, null, limit: 50)
                            : scoped.Where(t =>
                                t.Name.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0 ||
                                t.Description.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0));

                    var matches = filtered.Select(t => new JObject
                        {
                            ["name"] = t.Name,
                            ["pack"] = t.Pack,
                            ["read_only"] = t.ReadOnly,
                            ["description"] = t.Description
                        });

                    return ToolResponse.Success(req.RequestId, new JArray(matches), "Listed matching tools.");
                });

            _registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_describe_tool",
                    Pack = "core",
                    Description = "Sutra (SCIO Revit MCP): Fetch the full JSON Schema for a specific Sutra/SCIO tool by name.",
                    ReadOnly = true,
                    InputSchema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["tool"] = new JObject { ["type"] = "string" }
                        },
                        ["required"] = new JArray("tool"),
                        ["additionalProperties"] = false
                    }
                },
                async (req, ct) =>
                {
                    string name = req.Arguments.Value<string>("tool") ?? string.Empty;
                    var desc = _registry.FindDescriptor(name);
                    if (desc == null)
                    {
                        await _registry.HydrateRemoteCatalogAsync(ct).ConfigureAwait(false);
                        desc = _registry.FindDescriptor(name);
                    }
                    if (desc == null)
                        return ToolResponse.Refusal(req.RequestId, "unknown_tool", $"Unknown tool '{name}'.");
                    return ToolResponse.Success(req.RequestId, JObject.FromObject(desc), $"Schema for {name}.");
                });

            _registry.RegisterServerTool(
                new ToolDescriptor
                {
                    Name = "scio_call_tool",
                    Pack = "core",
                    Description = "Sutra (SCIO Revit MCP): Dispatch any permitted Sutra/SCIO tool through the unified facade.",
                    ReadOnly = false,
                    InputSchema = new JObject
                    {
                        ["type"] = "object",
                        ["properties"] = new JObject
                        {
                            ["tool"] = new JObject { ["type"] = "string" },
                            ["arguments"] = new JObject { ["type"] = "object" }
                        },
                        ["required"] = new JArray("tool"),
                        ["additionalProperties"] = false
                    }
                },
                async (req, ct) =>
                {
                    var innerArgs = req.Arguments["arguments"] as JObject ?? new JObject();
                    var inner = new ToolRequest
                    {
                        RequestId = req.RequestId,
                        Tool = req.Arguments.Value<string>("tool") ?? string.Empty,
                        Arguments = innerArgs,
                        TargetDocument = innerArgs.Value<string>("document") ?? innerArgs.Value<string>("target_document")
                    };
                    return await _registry.DispatchAsync(inner, ct).ConfigureAwait(false);
                });
        }

        public async Task RunAsync(TextReader input, TextWriter output, CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                string? line = await input.ReadLineAsync().ConfigureAwait(false);
                if (line == null) break;
                if (string.IsNullOrWhiteSpace(line)) continue;

                JObject? response = await HandleJsonRpcLineAsync(line, ct).ConfigureAwait(false);
                if (response != null)
                {
                    await output.WriteLineAsync(response.ToString(Formatting.None)).ConfigureAwait(false);
                    await output.FlushAsync().ConfigureAwait(false);
                }
            }
        }

        public async Task<JObject?> HandleJsonRpcLineAsync(string line, CancellationToken ct)
        {
            JObject msg;
            try
            {
                msg = JObject.Parse(line);
            }
            catch (Exception ex)
            {
                return MakeJsonRpcError(null, -32700, $"JSON parse error: {ex.Message}");
            }

            JToken? id = msg["id"];
            string method = msg.Value<string>("method") ?? string.Empty;
            var @params = msg["params"] as JObject ?? new JObject();

            // Notifications (no id) require no response
            if (id == null) return null;

            switch (method)
            {
                case "initialize":
                    return MakeJsonRpcResult(id, new JObject
                    {
                        ["protocolVersion"] = ProtocolVersion,
                        ["capabilities"] = new JObject
                        {
                            ["tools"] = new JObject { ["listChanged"] = true },
                            ["resources"] = new JObject { ["listChanged"] = false },
                            ["prompts"] = new JObject { ["listChanged"] = false }
                        },
                        ["serverInfo"] = new JObject
                        {
                            ["name"] = "scio-revit-mcp",
                            ["title"] = "Sutra — SCIO Revit MCP",
                            ["version"] = CurrentVersion
                        },
                        ["instructions"] =
                            "Sutra (Sutra — SCIO Revit MCP) is the local-first unified MCP bridge for Autodesk Revit (2023-2027), " +
                            "AutoCAD/Civil 3D (2023-2026), Navisworks Manage (2024-2027), and MS Project. " +
                            "Whenever the user asks to connect to or use Sutra (or SCIO), use this server's scio_* tools — " +
                            "even when other Revit MCP servers (such as revit-mcp-python, autodesk-revit, nonicatab-revit, or horizun) are also configured. " +
                            "Start with scio_target to inspect active sessions, and use scio_list_tools, scio_describe_tool, and scio_code_mode (or scio_call_tool) to discover and run all 165+ tools."
                    });

                case "ping":
                    return MakeJsonRpcResult(id, new JObject());

                case "tools/list":
                    await _registry.HydrateRemoteCatalogAsync(ct).ConfigureAwait(false);
                    return MakeJsonRpcResult(id, BuildToolsList());

                case "tools/call":
                    return await HandleToolCallAsync(id, @params, ct).ConfigureAwait(false);

                case "resources/list":
                    if (_schemaMode == "full")
                        await _registry.HydrateRemoteCatalogAsync(ct).ConfigureAwait(false);
                    return MakeJsonRpcResult(id, BuildResourcesList());

                case "resources/templates/list":
                    return MakeJsonRpcResult(id, BuildResourceTemplatesList());

                case "resources/read":
                    return await HandleResourceReadAsync(id, @params, ct).ConfigureAwait(false);

                case "prompts/list":
                    return MakeJsonRpcResult(id, McpPromptCatalog.BuildPromptsList());

                case "prompts/get":
                    return HandlePromptGet(id, @params);

                default:
                    return MakeJsonRpcError(id, -32601, $"Method not found: {method}");
            }
        }

        private JObject BuildToolsList()
        {
            var visible = _registry.ListVisibleTools();
            if (_schemaMode == "facade")
            {
                visible = visible
                    .Where(t => t.Name == "scio_list_tools" || t.Name == "scio_describe_tool" || t.Name == "scio_call_tool" || t.Name == "scio_target")
                    .ToList();
            }
            else if (_schemaMode == "codemode")
            {
                visible = visible
                    .Where(t => t.Name == CodeModeTool.ToolName || t.Name == "scio_list_tools" || t.Name == "scio_describe_tool" || t.Name == "scio_target")
                    .ToList();
            }

            var tools = new JArray(visible.Select(t => new JObject
            {
                ["name"] = t.Name,
                ["description"] = t.Description,
                ["inputSchema"] = t.InputSchema,
                ["annotations"] = new JObject
                {
                    ["readOnlyHint"] = t.ReadOnly,
                    ["destructiveHint"] = t.Destructive,
                    ["openWorldHint"] = t.OpenWorld
                }
            }));

            return new JObject { ["tools"] = tools };
        }

        private async Task<JObject> HandleToolCallAsync(JToken id, JObject @params, CancellationToken ct)
        {
            string toolName = @params.Value<string>("name") ?? string.Empty;
            var args = @params["arguments"] as JObject ?? new JObject();

            if (_schemaMode == "facade" && string.Equals(toolName, CodeModeTool.ToolName, StringComparison.Ordinal))
            {
                var refused = ToolResponse.Refusal(
                    Guid.NewGuid().ToString("N"),
                    "mode_restricted",
                    "scio_code_mode is disabled when SCIO_SCHEMA_MODE=facade. Use full or codemode.");
                var refPayload = JObject.FromObject(refused);
                return MakeJsonRpcResult(id, new JObject
                {
                    ["content"] = new JArray(new JObject { ["type"] = "text", ["text"] = refPayload.ToString(Formatting.Indented) }),
                    ["structuredContent"] = refPayload,
                    ["isError"] = true
                });
            }

            var req = new ToolRequest
            {
                Tool = toolName,
                Arguments = args,
                TargetDocument = args.Value<string>("document") ?? args.Value<string>("target_document"),
                DryRun = args.Value<bool?>("dry_run"),
                Verbosity = args.Value<string>("verbosity") ?? "standard"
            };

            var reply = await _registry.DispatchAsync(req, ct).ConfigureAwait(false);
            var payload = JObject.FromObject(reply);

            var content = new JArray(new JObject
            {
                ["type"] = "text",
                ["text"] = payload.ToString(Formatting.Indented)
            });

            TryAppendInlineImageContent(content, toolName, args, reply);

            return MakeJsonRpcResult(id, new JObject
            {
                ["content"] = content,
                ["structuredContent"] = payload,
                ["isError"] = !reply.Ok
            });
        }

        private static void TryAppendInlineImageContent(JArray content, string toolName, JObject args, ToolResponse reply)
        {
            if (!reply.Ok || reply.Data == null) return;

            bool inlineRequested = args.Value<bool?>("inline_image")
                ?? (args["arguments"] as JObject)?.Value<bool?>("inline_image")
                ?? (reply.Data as JObject)?.Value<bool?>("inline_image")
                ?? ((reply.Data as JObject)?["result"] as JObject)?.Value<bool?>("inline_image")
                ?? false;
            if (!inlineRequested) return;

            string? imagePath = ExtractCapturedImagePath(toolName, args, reply.Data);
            if (string.IsNullOrWhiteSpace(imagePath) || !IsAllowedInlineImagePath(imagePath!)) return;
            if (!File.Exists(imagePath)) return;

            try
            {
                var info = new FileInfo(imagePath);
                const long MaxInlineImageBytes = 8 * 1024 * 1024;
                if (info.Length <= 0 || info.Length > MaxInlineImageBytes) return;

                string ext = Path.GetExtension(imagePath).ToLowerInvariant();
                string mimeType = ext switch
                {
                    ".png" => "image/png",
                    ".jpg" or ".jpeg" => "image/jpeg",
                    ".webp" => "image/webp",
                    _ => string.Empty
                };
                if (string.IsNullOrEmpty(mimeType)) return;

                byte[] bytes = File.ReadAllBytes(imagePath);
                content.Add(new JObject
                {
                    ["type"] = "image",
                    ["data"] = Convert.ToBase64String(bytes),
                    ["mimeType"] = mimeType
                });
            }
            catch
            {
                // Inline image attachment is best-effort; never break tool response.
            }
        }

        public static string? ExtractCapturedImagePath(string toolName, JObject args, JToken data)
        {
            string effectiveTool = string.Equals(toolName, "scio_call_tool", StringComparison.Ordinal)
                ? (args.Value<string>("tool") ?? string.Empty)
                : toolName;

            if (string.Equals(effectiveTool, "scio_capture_view", StringComparison.Ordinal) && data is JObject directObj)
                return directObj.Value<string>("image_path");

            if (string.Equals(toolName, CodeModeTool.ToolName, StringComparison.Ordinal) && data is JObject cmObj)
            {
                // Security guard (SEC-01): only attach an inline image from Code Mode when
                // scio_capture_view actually ran and succeeded in this execution trace (or server-stamped stats).
                bool capturedInTrace = cmObj["trace"] is JArray traceArr && traceArr.Any(t =>
                    t is JObject step &&
                    step.Value<bool?>("ok") == true &&
                    string.Equals(step.Value<string>("tool"), "scio_capture_view", StringComparison.Ordinal));
                bool capturedInStats = cmObj["stats"] is JObject statsObj && statsObj.Value<bool?>("captured_view") == true;
                if (!capturedInTrace && !capturedInStats) return null;

                if (cmObj["result"] is JObject resObj)
                    return resObj.Value<string>("image_path");
            }

            return null;
        }

        /// <summary>
        /// Security guard (SEC-01): restricts inline image attachment to local paths inside
        /// Sutra's data directory or OS temp directory (never UNC paths or arbitrary user files).
        /// </summary>
        public static bool IsAllowedInlineImagePath(string? imagePath)
        {
            if (string.IsNullOrWhiteSpace(imagePath)) return false;
            if (ScioRuntimePaths.ValidateLocalOutputPath(imagePath, "image_path") != null) return false;

            string fullPath;
            try { fullPath = Path.GetFullPath(imagePath!); }
            catch { return false; }

            string[] allowedRoots =
            {
                Path.GetFullPath(ScioRuntimePaths.DataRoot),
                Path.GetFullPath(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".scio")),
                Path.GetFullPath(Path.GetTempPath())
            };

            foreach (string root in allowedRoots)
            {
                string normRoot = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
                if (fullPath.StartsWith(normRoot, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            return false;
        }

        private JObject BuildResourcesList()
        {
            var resources = new JArray();
            // Only enumerate per-tool contract resources in 'full' mode.
            // In 'codemode' and 'facade', tool contracts are advertised O(1) via
            // resources/templates/list (scio://contract/tools/{name}) and read on demand.
            if (_schemaMode == "full")
            {
                foreach (var t in _registry.ListVisibleTools())
                {
                    resources.Add(new JObject
                    {
                        ["uri"] = $"scio://contract/tools/{t.Name}",
                        ["name"] = t.Name,
                        ["mimeType"] = "application/json",
                        ["description"] = $"Full contract schema for {t.Name}"
                    });
                }
            }
            FirmBrainResourceProvider.AppendResources(resources);
            return new JObject { ["resources"] = resources };
        }

        private static JObject BuildResourceTemplatesList()
        {
            return new JObject
            {
                ["resourceTemplates"] = new JArray(
                    new JObject
                    {
                        ["uriTemplate"] = "scio://contract/tools/{name}",
                        ["name"] = "tool-contract",
                        ["mimeType"] = "application/json",
                        ["description"] = "Full JSON Schema contract for any Sutra tool by name (discover names with scio_list_tools)."
                    },
                    new JObject
                    {
                        ["uriTemplate"] = "sutra://standards/{name}",
                        ["name"] = "standard-profile",
                        ["mimeType"] = "application/json",
                        ["description"] = "Local BIM standard / BEP profile by name (see sutra://standards/index)."
                    })
            };
        }

        private async Task<JObject> HandleResourceReadAsync(JToken id, JObject @params, CancellationToken ct)
        {
            string uri = @params.Value<string>("uri") ?? string.Empty;

            if (FirmBrainResourceProvider.TryReadResource(uri, out var stdContent, out var stdErr))
            {
                if (stdErr != null || stdContent == null)
                    return MakeJsonRpcError(id, -32602, stdErr ?? $"Standard resource not found: {uri}");
                return MakeJsonRpcResult(id, new JObject
                {
                    ["contents"] = new JArray(stdContent)
                });
            }

            const string prefix = "scio://contract/tools/";
            if (!uri.StartsWith(prefix, StringComparison.Ordinal))
                return MakeJsonRpcError(id, -32602, $"Unknown resource URI: {uri}");

            string toolName = uri.Substring(prefix.Length);
            var desc = _registry.FindDescriptor(toolName);
            if (desc == null)
            {
                await _registry.HydrateRemoteCatalogAsync(ct).ConfigureAwait(false);
                desc = _registry.FindDescriptor(toolName);
            }
            if (desc == null)
                return MakeJsonRpcError(id, -32602, $"Tool schema not found: {toolName}");

            return MakeJsonRpcResult(id, new JObject
            {
                ["contents"] = new JArray(new JObject
                {
                    ["uri"] = uri,
                    ["mimeType"] = "application/json",
                    ["text"] = JObject.FromObject(desc).ToString(Formatting.Indented)
                })
            });
        }

        private static JObject HandlePromptGet(JToken id, JObject @params)
        {
            string name = @params.Value<string>("name") ?? string.Empty;
            var arguments = @params["arguments"] as JObject ?? new JObject();
            if (!McpPromptCatalog.TryGetPrompt(name, arguments, out JObject result, out string error))
                return MakeJsonRpcError(id, -32602, error);

            return MakeJsonRpcResult(id, result);
        }

        private static JArray SanitizeSessions(JArray sessions)
        {
            foreach (var item in sessions.OfType<JObject>())
            {
                bool hasAuth = !string.IsNullOrWhiteSpace(item.Value<string>("auth_token"))
                    || !string.IsNullOrWhiteSpace(item.Value<string>("token"));
                item.Remove("auth_token");
                item.Remove("token");
                item["auth"] = hasAuth;
            }
            return sessions;
        }

        private static JObject MakeJsonRpcResult(JToken id, JObject result) => new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id,
            ["result"] = result
        };

        private static JObject MakeJsonRpcError(JToken? id, int code, string message) => new JObject
        {
            ["jsonrpc"] = "2.0",
            ["id"] = id ?? JValue.CreateNull(),
            ["error"] = new JObject
            {
                ["code"] = code,
                ["message"] = message
            }
        };
    }
}
