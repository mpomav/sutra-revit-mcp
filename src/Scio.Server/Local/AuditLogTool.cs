using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    public sealed class AuditLogEntry
    {
        public string TimestampUtc { get; set; } = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        public string SessionId { get; set; } = string.Empty;
        public string? ProcedureRunId { get; set; }
        public string OsUser { get; set; } = string.Empty;
        public string MachineName { get; set; } = string.Empty;
        public string HostApp { get; set; } = "revit";
        public string? DocumentTitle { get; set; }
        public string ToolName { get; set; } = string.Empty;
        public string Mode { get; set; } = "read";
        public bool HostVerified { get; set; }
        public string ArgsRedactedJson { get; set; } = "{}";
        public string AffectedElementIdsJson { get; set; } = "[]";
        public int AffectedCount { get; set; }
        public string Status { get; set; } = "ok";
        public long ElapsedMs { get; set; }
        public string Summary { get; set; } = string.Empty;
    }

    /// <summary>
    /// User-attributable audit trail for mutating BIM tool calls (scio_audit_log).
    /// Persists automatically into scio_local.db without inflating LLM context.
    /// </summary>
    public static class AuditLogTool
    {
        private static readonly HashSet<string> SkipTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "scio_audit_log",
            "scio_audit_access",
            "scio_query_local",
            "scio_telemetry",
            "scio_suggest_workflow",
            "scio_list_tools",
            "scio_describe_tool",
            "scio_target"
        };

        public static void RecordFromDispatch(
            ServerToolRegistry registry,
            ToolRequest request,
            ToolResponse response,
            ToolDescriptor? descriptor,
            long elapsedMs,
            string? dbPathOverride = null)
        {
            try
            {
                RecordFromDispatchCore(registry, request, response, descriptor, elapsedMs, dbPathOverride);
            }
            catch
            {
                // Audit logging must never abort or mask a completed tool dispatch.
            }
        }

        private static void RecordFromDispatchCore(
            ServerToolRegistry registry,
            ToolRequest request,
            ToolResponse response,
            ToolDescriptor? descriptor,
            long elapsedMs,
            string? dbPathOverride)
        {
            if (request == null || response == null || string.IsNullOrWhiteSpace(request.Tool)) return;
            if (SkipTools.Contains(request.Tool)) return;

            string ver = (response.Verification ?? string.Empty).Trim().ToLowerInvariant();
            bool isPythonExec = string.Equals(request.Tool, "scio_execute_python", StringComparison.OrdinalIgnoreCase);
            bool isLispExec = string.Equals(request.Tool, "scio_cad_run_lisp", StringComparison.OrdinalIgnoreCase);
            bool isMutatingTool = descriptor != null && !descriptor.ReadOnly;
            bool isMutatingVerification =
                ver == "verified" ||
                ver == "dry_run_preview" ||
                ver == "partial" ||
                ver == "self_reported_verified";
            bool hasDryRunArg = request.Arguments?["dry_run"] != null;
            string? errCode = response.Error?.Code;
            bool isResilienceCode = !string.IsNullOrWhiteSpace(errCode) && (
                errCode == "expired_in_queue" ||
                errCode == "cancelled" ||
                errCode == "busy" ||
                errCode == "host_busy" ||
                errCode == "target_not_allowed" ||
                errCode == "pinned_target_gone" ||
                errCode == "blocked_by_dialog");

            if (!isPythonExec && !isLispExec && !isMutatingTool && !isMutatingVerification && !hasDryRunArg && !isResilienceCode)
                return;

            string mode = ResolveMode(request, response);
            var affectedIds = ExtractAffectedElementIds(response);
            string osUser = BuildOsUser();
            string hostApp = !string.IsNullOrWhiteSpace(descriptor?.TargetHost)
                ? descriptor!.TargetHost!.Trim().ToLowerInvariant()
                : (descriptor?.ServerSide == true ? "server" : "revit");

            string? docTitle = ExtractDocumentTitle(request, response);
            string? procRunId = request.Arguments?.Value<string>("procedure_run_id") ?? registry.ActiveProcedureRunId;

            string status = response.Ok
                ? "ok"
                : (isResilienceCode
                    ? errCode!
                    : (response.Error?.Code?.IndexOf("refus", StringComparison.OrdinalIgnoreCase) >= 0 ||
                       response.Error?.Code == "tool_not_permitted" ||
                       response.Error?.Code == "invalid_argument"
                        ? "refused"
                        : "error"));

            var argsForAudit = (JObject)(TraceRedactor.RedactToken(request.Arguments ?? new JObject()) as JObject ?? new JObject());
            string summary = response.Summary ?? response.Error?.Message ?? string.Empty;
            if (isPythonExec)
            {
                string? sp = response.Data?.Value<string>("script_path")
                             ?? request.Arguments?.Value<string>("code_path")
                             ?? request.Arguments?.Value<string>("script_path")
                             ?? "inline";
                string? sha = response.Data?.Value<string>("script_sha256");
                if (string.IsNullOrEmpty(sha))
                {
                    string? inlineCode = request.Arguments?.Value<string>("code");
                    if (!string.IsNullOrEmpty(inlineCode))
                        sha = SutraSettings.ComputeSha256Hex(inlineCode!);
                    else if (!string.IsNullOrEmpty(sp) && sp != "inline" && File.Exists(sp))
                    {
                        try { sha = SutraSettings.ComputeSha256Hex(File.ReadAllText(sp, Encoding.UTF8)); } catch { }
                    }
                }
                argsForAudit["script_path"] = sp;
                if (!string.IsNullOrEmpty(sha)) argsForAudit["script_sha256"] = sha;
                string shaShort = !string.IsNullOrEmpty(sha) && sha!.Length >= 12 ? sha.Substring(0, 12) : (sha ?? "n/a");
                summary = $"[{sp} sha256:{shaShort}] {summary}";
            }
            else if (isLispExec)
            {
                string? lp = response.Data?.Value<string>("lisp_path")
                             ?? request.Arguments?.Value<string>("lisp_path")
                             ?? string.Empty;
                string? fn = response.Data?.Value<string>("function")
                             ?? request.Arguments?.Value<string>("function")
                             ?? string.Empty;
                string? sha = response.Data?.Value<string>("sha256_lisp");
                if (string.IsNullOrEmpty(sha) && !string.IsNullOrEmpty(lp) && File.Exists(lp))
                {
                    try { sha = SutraSettings.ComputeFileSha256Hex(lp!); } catch { }
                }
                if (!string.IsNullOrEmpty(lp)) argsForAudit["lisp_path"] = lp;
                if (!string.IsNullOrEmpty(fn)) argsForAudit["function"] = fn;
                if (!string.IsNullOrEmpty(sha)) argsForAudit["sha256_lisp"] = sha;
                string shaShort = !string.IsNullOrEmpty(sha) && sha!.Length >= 12 ? sha.Substring(0, 12) : (sha ?? "n/a");
                summary = $"[{lp} ({fn}) sha256:{shaShort}] {summary}";
            }

            var entry = new AuditLogEntry
            {
                TimestampUtc = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                SessionId = registry.TraceRecorder.SessionId,
                ProcedureRunId = procRunId,
                OsUser = osUser,
                MachineName = Environment.MachineName ?? string.Empty,
                HostApp = hostApp,
                DocumentTitle = docTitle,
                ToolName = request.Tool,
                Mode = mode,
                HostVerified = response.HostVerified,
                ArgsRedactedJson = argsForAudit.ToString(Formatting.None),
                AffectedElementIdsJson = new JArray(affectedIds).ToString(Formatting.None),
                AffectedCount = affectedIds.Count,
                Status = status,
                ElapsedMs = Math.Max(0, elapsedMs),
                Summary = Truncate(summary, 280)
            };

            SqliteIngestor.RecordAuditEvent(entry, dbPathOverride);
        }

        public static JObject Handle(JObject? args, CancellationToken ct, string? dbPathOverride = null, string? outputDirOverride = null)
        {
            string op = (args?.Value<string>("operation") ?? "query").Trim().ToLowerInvariant();
            string? tool = args?.Value<string>("tool");
            string? user = args?.Value<string>("user");
            string? mode = args?.Value<string>("mode");
            string? resultCode = args?.Value<string>("result_code");
            string? procedureRunId = args?.Value<string>("procedure_run_id");
            long? elementId = args?["element_id"]?.Type == JTokenType.Integer ? args.Value<long>("element_id") : (long?)null;
            int limit = args?.Value<int?>("limit") ?? 25;

            switch (op)
            {
                case "query":
                {
                    var res = SqliteIngestor.QueryAuditLog(tool, user, mode, procedureRunId, elementId, Math.Min(Math.Max(limit, 1), 200), dbPathOverride, resultCode);
                    var rows = res["rows"] as JArray ?? new JArray();
                    // Keep response compact for LLM token efficiency
                    var compact = new JArray();
                    foreach (var r in rows.OfType<JObject>())
                    {
                        compact.Add(new JObject
                        {
                            ["id"] = r["id"],
                            ["timestamp_utc"] = r["timestamp_utc"],
                            ["os_user"] = r["os_user"],
                            ["host_app"] = r["host_app"],
                            ["document_title"] = r["document_title"],
                            ["tool_name"] = r["tool_name"],
                            ["mode"] = r["mode"],
                            ["host_verified"] = r.Value<long?>("host_verified") == 1,
                            ["affected_count"] = r["affected_count"],
                            ["status"] = r["status"],
                            ["result_code"] = r["status"],
                            ["procedure_run_id"] = r["procedure_run_id"],
                            ["summary"] = r["summary"]
                        });
                    }
                    return new JObject
                    {
                        ["operation"] = "query",
                        ["count"] = compact.Count,
                        ["entries"] = compact
                    };
                }

                case "summary":
                {
                    var res = SqliteIngestor.QueryAuditLog(tool, user, mode, procedureRunId, elementId, 500, dbPathOverride);
                    var rows = (res["rows"] as JArray ?? new JArray()).OfType<JObject>().ToList();
                    var byMode = new JObject();
                    foreach (var g in rows.GroupBy(r => r.Value<string>("mode") ?? "unknown"))
                        byMode[g.Key] = g.Count();

                    var byUser = new JObject();
                    foreach (var g in rows.GroupBy(r => r.Value<string>("os_user") ?? "unknown"))
                        byUser[g.Key] = g.Count();

                    var topTools = new JArray(rows
                        .GroupBy(r => r.Value<string>("tool_name") ?? "unknown")
                        .OrderByDescending(g => g.Count())
                        .Take(10)
                        .Select(g => new JObject
                        {
                            ["tool"] = g.Key,
                            ["calls"] = g.Count(),
                            ["commits"] = g.Count(r => string.Equals(r.Value<string>("mode"), "commit", StringComparison.OrdinalIgnoreCase)),
                            ["affected_elements"] = g.Sum(r => r.Value<long?>("affected_count") ?? 0)
                        }));

                    return new JObject
                    {
                        ["operation"] = "summary",
                        ["total_events"] = rows.Count,
                        ["verified_commits"] = rows.Count(r => string.Equals(r.Value<string>("mode"), "commit", StringComparison.OrdinalIgnoreCase) && r.Value<long?>("host_verified") == 1),
                        ["total_affected_elements"] = rows.Sum(r => r.Value<long?>("affected_count") ?? 0),
                        ["by_mode"] = byMode,
                        ["by_user"] = byUser,
                        ["top_tools"] = topTools
                    };
                }

                case "export":
                {
                    var res = SqliteIngestor.QueryAuditLog(tool, user, mode, procedureRunId, elementId, Math.Min(Math.Max(limit, 1), 500), dbPathOverride);
                    var rows = (res["rows"] as JArray ?? new JArray()).OfType<JObject>().ToList();

                    string outDir = string.IsNullOrWhiteSpace(outputDirOverride)
                        ? Path.Combine(ScioPaths.SalidasDir(), "audit_exports")
                        : outputDirOverride!;
                    Directory.CreateDirectory(outDir);

                    string stamp = DateTime.UtcNow.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
                    string jsonPath = Path.Combine(outDir, $"audit_log_{stamp}.json");
                    string csvPath = Path.Combine(outDir, $"audit_log_{stamp}.csv");
                    string shaPath = Path.Combine(outDir, $"audit_log_{stamp}.sha256");

                    var exportDoc = new JObject
                    {
                        ["exported_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                        ["exported_by"] = BuildOsUser(),
                        ["machine"] = Environment.MachineName ?? string.Empty,
                        ["count"] = rows.Count,
                        ["entries"] = new JArray(rows)
                    };
                    File.WriteAllText(jsonPath, exportDoc.ToString(Formatting.Indented), Encoding.UTF8);

                    var csv = new StringBuilder();
                    csv.AppendLine("id,timestamp_utc,session_id,procedure_run_id,os_user,machine_name,host_app,document_title,tool_name,mode,host_verified,affected_count,affected_element_ids,status,elapsed_ms,summary");
                    foreach (var r in rows)
                    {
                        csv.AppendLine(string.Join(",", new[]
                        {
                            Csv(r["id"]?.ToString()),
                            Csv(r.Value<string>("timestamp_utc")),
                            Csv(r.Value<string>("session_id")),
                            Csv(r.Value<string>("procedure_run_id")),
                            Csv(r.Value<string>("os_user")),
                            Csv(r.Value<string>("machine_name")),
                            Csv(r.Value<string>("host_app")),
                            Csv(r.Value<string>("document_title")),
                            Csv(r.Value<string>("tool_name")),
                            Csv(r.Value<string>("mode")),
                            Csv(r.Value<long?>("host_verified") == 1 ? "true" : "false"),
                            Csv(r["affected_count"]?.ToString()),
                            Csv(r.Value<string>("affected_element_ids_json")),
                            Csv(r.Value<string>("status")),
                            Csv(r["elapsed_ms"]?.ToString()),
                            Csv(r.Value<string>("summary"))
                        }));
                    }
                    File.WriteAllText(csvPath, csv.ToString(), new UTF8Encoding(true));

                    string jsonHash = ComputeSha256(jsonPath);
                    string csvHash = ComputeSha256(csvPath);
                    File.WriteAllText(shaPath, $"{jsonHash}  {Path.GetFileName(jsonPath)}\n{csvHash}  {Path.GetFileName(csvPath)}\n", Encoding.ASCII);

                    return new JObject
                    {
                        ["operation"] = "export",
                        ["count"] = rows.Count,
                        ["json_path"] = jsonPath,
                        ["csv_path"] = csvPath,
                        ["sha256_path"] = shaPath,
                        ["json_sha256"] = jsonHash,
                        ["csv_sha256"] = csvHash
                    };
                }

                default:
                    throw new ToolRefusalException($"Unsupported operation '{op}'. Expected: query, summary, export.");
            }
        }

        public static List<long> ExtractAffectedElementIds(ToolResponse response)
        {
            var ids = new HashSet<long>();
            if (response?.Data is not JObject data) return new List<long>();

            CollectIds(data, ids);
            return ids.OrderBy(x => x).Take(500).ToList();
        }

        private static void CollectIds(JObject obj, HashSet<long> ids)
        {
            foreach (string singleKey in new[] { "element_id", "created_id", "view_id", "sheet_id" })
            {
                if (obj[singleKey]?.Type == JTokenType.Integer)
                {
                    long v = obj.Value<long>(singleKey);
                    if (v > 0) ids.Add(v);
                }
            }

            foreach (string arrKey in new[] { "element_ids", "created_ids", "modified_ids", "deleted_ids", "affected_ids", "updated_ids" })
            {
                if (obj[arrKey] is JArray arr)
                {
                    foreach (var item in arr)
                    {
                        if (item.Type == JTokenType.Integer)
                        {
                            long v = item.Value<long>();
                            if (v > 0) ids.Add(v);
                        }
                        else if (item is JObject child && child["element_id"]?.Type == JTokenType.Integer)
                        {
                            long v = child.Value<long>("element_id");
                            if (v > 0) ids.Add(v);
                        }
                    }
                }
            }
        }

        private static string ResolveMode(ToolRequest request, ToolResponse response)
        {
            string ver = (response.Verification ?? string.Empty).Trim().ToLowerInvariant();
            if (ver == "dry_run_preview") return "dry_run";
            if (ver == "verified" || ver == "partial" || ver == "self_reported_verified") return "commit";
            if (request.Arguments?["dry_run"]?.Type == JTokenType.Boolean)
                return request.Arguments.Value<bool>("dry_run") ? "dry_run" : "commit";
            return "write";
        }

        private static string? ExtractDocumentTitle(ToolRequest request, ToolResponse response)
        {
            string? fromArg = request.Arguments?.Value<string>("target_document");
            if (!string.IsNullOrWhiteSpace(fromArg)) return fromArg;
            if (response.Data is JObject data)
            {
                string? direct = data.Value<string>("document")
                    ?? data.Value<string>("documento")
                    ?? data.Value<string>("document_title")
                    ?? data.Value<string>("doc_title");
                if (!string.IsNullOrWhiteSpace(direct)) return direct;

                JToken? activeDoc = data["active_document"];
                if (activeDoc?.Type == JTokenType.String)
                    return activeDoc.Value<string>();
                if (activeDoc is JObject activeDocObj)
                    return activeDocObj.Value<string>("title");
            }
            return null;
        }

        private static string BuildOsUser()
        {
            string domain = Environment.UserDomainName ?? string.Empty;
            string user = Environment.UserName ?? "unknown";
            return string.IsNullOrWhiteSpace(domain) ? user : $"{domain}\\{user}";
        }

        private static string Truncate(string s, int max)
            => string.IsNullOrEmpty(s) ? string.Empty : (s.Length <= max ? s : s.Substring(0, max) + "...");

        private static string Csv(string? value)
        {
            string s = value ?? string.Empty;
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }

        private static string ComputeSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(filePath);
            byte[] hash = sha.ComputeHash(fs);
            var sb = new StringBuilder(hash.Length * 2);
            foreach (byte b in hash) sb.Append(b.ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }
    }
}
