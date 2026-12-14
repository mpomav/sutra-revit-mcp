using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server
{
    /// <summary>
    /// Fault-tolerant unattended multi-model batch orchestrator (scio_batch_queue).
    /// Runs read-only inspection/takeoff/audit operations across a list of Revit models,
    /// ingests into scio_local.db, and writes a consolidated report without inflating chat context.
    /// </summary>
    public static class BatchQueueOrchestrator
    {
        private static readonly HashSet<string> DefaultAllowedBatchTools = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "scio_health",
            "scio_censo",
            "scio_metrado_partidas",
            "scio_quantities",
            "scio_auditoria_parametros",
            "scio_audit_model",
            "scio_naming_check",
            "scio_clash",
            "scio_presync_check",
            "scio_query_model",
            "scio_cad_censo",
            "scio_c3d_export",
            "scio_cad_inspect",
            "scio_cad_revit_snapshot",
            "get_document_info"
        };

        public static async Task<JObject> HandleAsync(
            ServerToolRegistry registry,
            JObject? args,
            CancellationToken ct,
            string? outputDirOverride = null)
        {
            ct.ThrowIfCancellationRequested();
            args = args ?? new JObject();
            string op = (args.Value<string>("operation") ?? "plan").Trim().ToLowerInvariant();

            if (op == "status")
            {
                string dir = string.IsNullOrWhiteSpace(outputDirOverride)
                    ? Path.Combine(ScioPaths.SalidasDir(), "batch_runs")
                    : outputDirOverride!;
                var recent = new JArray();
                if (Directory.Exists(dir))
                {
                    foreach (string f in Directory.GetFiles(dir, "batch_*.json").OrderByDescending(x => x).Take(10))
                    {
                        try
                        {
                            var j = JObject.Parse(File.ReadAllText(f, Encoding.UTF8));
                            recent.Add(new JObject
                            {
                                ["batch_id"] = j["batch_id"],
                                ["generated_utc"] = j["generated_utc"],
                                ["models_total"] = j["models_total"],
                                ["succeeded"] = j["succeeded"],
                                ["failed"] = j["failed"],
                                ["report_path"] = f
                            });
                        }
                        catch { }
                    }
                }
                return new JObject { ["operation"] = "status", ["recent_runs"] = recent, ["count"] = recent.Count };
            }

            // Load manifest either inline or from manifest_path
            JObject manifest = args;
            string? manifestPath = args.Value<string>("manifest_path");
            if (!string.IsNullOrWhiteSpace(manifestPath))
            {
                if (!File.Exists(manifestPath))
                    throw new ToolRefusalException($"Batch manifest not found: '{manifestPath}'.");
                manifest = JObject.Parse(File.ReadAllText(manifestPath, Encoding.UTF8));
            }

            var models = (manifest["models"] as JArray ?? new JArray())
                .Select(t => t?.ToString()?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Cast<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (models.Count == 0)
                throw new ToolRefusalException("Batch job requires a non-empty 'models' array (model titles or paths).");

            var operations = (manifest["operations"] as JArray ?? new JArray())
                .Select(t => t?.ToString()?.Trim())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Cast<string>()
                .ToList();

            if (operations.Count == 0)
                operations.AddRange(new[] { "scio_audit_model", "scio_censo" });

            // Fail-closed read-only guard for unattended execution
            foreach (string toolName in operations)
            {
                if (!DefaultAllowedBatchTools.Contains(toolName))
                {
                    var desc = registry.FindDescriptor(toolName);
                    if (desc == null || !desc.ReadOnly)
                    {
                        throw new ToolRefusalException(
                            $"Tool '{toolName}' is not permitted in unattended scio_batch_queue (read-only inspection/export tools only).");
                    }
                }
            }

            string? standardProfile = manifest.Value<string>("standard_profile")?.Trim();
            bool continueOnError = manifest.Value<bool?>("continue_on_error") ?? true;
            bool autoOpen = manifest.Value<bool?>("auto_open") ?? false;
            bool autoClose = manifest.Value<bool?>("auto_close") ?? autoOpen;
            bool detach = manifest.Value<bool?>("detach") ?? true;
            bool auditOnOpen = manifest.Value<bool?>("audit") ?? false;
            bool launchRevitIfNeeded = manifest.Value<bool?>("launch_revit_if_needed") ?? false;
            int? revitYear = manifest.Value<int?>("revit_year");
            int launchTimeoutSec = Math.Max(15, Math.Min(300, manifest.Value<int?>("launch_timeout_sec") ?? 90));

            if (op == "plan")
            {
                return new JObject
                {
                    ["operation"] = "plan",
                    ["models_count"] = models.Count,
                    ["operations_count"] = operations.Count,
                    ["total_steps"] = models.Count * operations.Count,
                    ["standard_profile"] = string.IsNullOrWhiteSpace(standardProfile) ? JValue.CreateNull() : new JValue(standardProfile),
                    ["continue_on_error"] = continueOnError,
                    ["auto_open"] = autoOpen,
                    ["auto_close"] = autoClose,
                    ["detach"] = detach,
                    ["audit"] = auditOnOpen,
                    ["launch_revit_if_needed"] = launchRevitIfNeeded,
                    ["models"] = new JArray(models),
                    ["operations"] = new JArray(operations)
                };
            }

            if (op != "run")
                throw new ToolRefusalException($"Unsupported operation '{op}'. Expected: plan, run, status.");

            bool revitLaunched = false;
            if (launchRevitIfNeeded)
            {
                revitLaunched = await EnsureRevitBackgroundSessionAsync(registry, revitYear, launchTimeoutSec, ct).ConfigureAwait(false);
            }

            string batchId = "batch-" + DateTime.UtcNow.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            var totalSw = Stopwatch.StartNew();
            var results = new JArray();
            int succeeded = 0, failed = 0;

            foreach (string model in models)
            {
                ct.ThrowIfCancellationRequested();
                bool modelFailed = false;
                var opResults = new JArray();
                string effectiveTarget = model;
                string? openedTitle = null;
                bool openedByBatch = false;

                try
                {
                    if (autoOpen && LooksLikeRevitFilePath(model))
                    {
                        var openReq = new ToolRequest
                        {
                            Tool = "scio_open_document",
                            Arguments = new JObject
                            {
                                ["path"] = model,
                                ["activate"] = false,
                                ["detach"] = detach,
                                ["audit"] = auditOnOpen
                            }
                        };

                        var openSw = Stopwatch.StartNew();
                        ToolResponse openResp;
                        try
                        {
                            openResp = await registry.DispatchAsync(openReq, ct).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            openResp = ToolResponse.Failure(openReq.RequestId, "batch_open_exception", ex.Message);
                        }
                        openSw.Stop();

                        opResults.Add(new JObject
                        {
                            ["tool"] = "scio_open_document",
                            ["ok"] = openResp.Ok,
                            ["elapsed_ms"] = openSw.ElapsedMilliseconds,
                            ["summary"] = openResp.Summary ?? openResp.Error?.Message ?? string.Empty,
                            ["error_code"] = openResp.Error?.Code
                        });

                        if (!openResp.Ok)
                        {
                            failed++;
                            modelFailed = true;
                        }
                        else
                        {
                            openedByBatch = true;
                            openedTitle = (openResp.Data as JObject)?.Value<string>("title");
                            if (!string.IsNullOrWhiteSpace(openedTitle))
                                effectiveTarget = openedTitle!;
                        }
                    }

                    if (!modelFailed)
                    {
                        foreach (string toolName in operations)
                        {
                            ct.ThrowIfCancellationRequested();
                            var callArgs = new JObject
                            {
                                ["target_document"] = effectiveTarget
                            };
                            if (!string.IsNullOrWhiteSpace(standardProfile))
                                callArgs["standard_profile"] = standardProfile;

                            var req = new ToolRequest
                            {
                                Tool = toolName,
                                Arguments = callArgs,
                                TargetDocument = effectiveTarget
                            };

                            var stepSw = Stopwatch.StartNew();
                            ToolResponse resp;
                            try
                            {
                                resp = await registry.DispatchAsync(req, ct).ConfigureAwait(false);
                            }
                            catch (Exception ex)
                            {
                                resp = ToolResponse.Failure(req.RequestId, "batch_step_exception", ex.Message);
                            }
                            stepSw.Stop();

                            if (resp.Ok)
                            {
                                succeeded++;
                            }
                            else
                            {
                                failed++;
                                modelFailed = true;
                            }

                            opResults.Add(new JObject
                            {
                                ["tool"] = toolName,
                                ["ok"] = resp.Ok,
                                ["elapsed_ms"] = stepSw.ElapsedMilliseconds,
                                ["summary"] = resp.Summary ?? resp.Error?.Message ?? string.Empty,
                                ["error_code"] = resp.Error?.Code
                            });

                            if (modelFailed && !continueOnError) break;
                        }
                    }
                }
                finally
                {
                    if (openedByBatch && autoClose && !string.IsNullOrWhiteSpace(openedTitle))
                    {
                        var closeSw = Stopwatch.StartNew();
                        ToolResponse closeResp;
                        try
                        {
                            var closeReq = new ToolRequest
                            {
                                Tool = "scio_document_session",
                                Arguments = new JObject
                                {
                                    ["action"] = "close",
                                    ["title"] = openedTitle!,
                                    ["save_modified"] = false
                                }
                            };
                            closeResp = await registry.DispatchAsync(closeReq, CancellationToken.None).ConfigureAwait(false);
                        }
                        catch (Exception ex)
                        {
                            closeResp = ToolResponse.Failure("batch-close", "batch_close_exception", ex.Message);
                        }
                        closeSw.Stop();
                        opResults.Add(new JObject
                        {
                            ["tool"] = "scio_document_session:close",
                            ["ok"] = closeResp.Ok,
                            ["elapsed_ms"] = closeSw.ElapsedMilliseconds,
                            ["summary"] = closeResp.Summary ?? closeResp.Error?.Message ?? string.Empty,
                            ["error_code"] = closeResp.Error?.Code
                        });
                    }
                }

                results.Add(new JObject
                {
                    ["model"] = model,
                    ["opened_in_background"] = openedByBatch,
                    ["ok"] = !modelFailed,
                    ["operations"] = opResults
                });

                if (modelFailed && !continueOnError) break;
            }

            totalSw.Stop();

            string outDir = string.IsNullOrWhiteSpace(outputDirOverride)
                ? Path.Combine(ScioPaths.SalidasDir(), "batch_runs")
                : outputDirOverride!;
            Directory.CreateDirectory(outDir);

            string jsonPath = Path.Combine(outDir, $"{batchId}.json");
            string mdPath = Path.Combine(outDir, $"{batchId}.md");

            var report = new JObject
            {
                ["batch_id"] = batchId,
                ["generated_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                ["standard_profile"] = string.IsNullOrWhiteSpace(standardProfile) ? JValue.CreateNull() : new JValue(standardProfile),
                ["auto_open"] = autoOpen,
                ["auto_close"] = autoClose,
                ["revit_launched"] = revitLaunched,
                ["models_total"] = models.Count,
                ["steps_total"] = succeeded + failed,
                ["succeeded"] = succeeded,
                ["failed"] = failed,
                ["elapsed_ms"] = totalSw.ElapsedMilliseconds,
                ["results"] = results
            };
            File.WriteAllText(jsonPath, report.ToString(Formatting.Indented), Encoding.UTF8);

            var md = new StringBuilder();
            md.AppendLine($"# Sutra Batch Queue Report — `{batchId}`");
            md.AppendLine();
            md.AppendLine($"- **Models:** {models.Count} · **Steps succeeded:** {succeeded} · **Steps failed:** {failed} · **Elapsed:** {totalSw.ElapsedMilliseconds} ms");
            md.AppendLine();
            md.AppendLine("| Model | Tool | Status | Elapsed (ms) | Summary |");
            md.AppendLine("| --- | --- | --- | ---: | --- |");
            foreach (var mr in results.OfType<JObject>())
            {
                string mName = mr.Value<string>("model") ?? string.Empty;
                foreach (var or in (mr["operations"] as JArray ?? new JArray()).OfType<JObject>())
                {
                    string st = or.Value<bool>("ok") ? "OK" : "FAIL";
                    md.AppendLine($"| {mName} | `{or["tool"]}` | {st} | {or["elapsed_ms"]} | {or["summary"]} |");
                }
            }
            File.WriteAllText(mdPath, md.ToString(), Encoding.UTF8);

            return new JObject
            {
                ["operation"] = "run",
                ["batch_id"] = batchId,
                ["auto_open"] = autoOpen,
                ["auto_close"] = autoClose,
                ["revit_launched"] = revitLaunched,
                ["models_total"] = models.Count,
                ["succeeded"] = succeeded,
                ["failed"] = failed,
                ["elapsed_ms"] = totalSw.ElapsedMilliseconds,
                ["report_json"] = jsonPath,
                ["report_md"] = mdPath
            };
        }

        internal static bool LooksLikeRevitFilePath(string value)
        {
            if (string.IsNullOrWhiteSpace(value)) return false;
            return value.EndsWith(".rvt", StringComparison.OrdinalIgnoreCase) ||
                   value.EndsWith(".rfa", StringComparison.OrdinalIgnoreCase);
        }

        internal static string? FindInstalledRevitExe(int? preferredYear = null)
        {
            var years = preferredYear.HasValue
                ? new[] { preferredYear.Value, 2027, 2026, 2025, 2024, 2023 }
                : new[] { 2026, 2025, 2024, 2027, 2023 };

            foreach (int yr in years.Distinct())
            {
                string candidate = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                    "Autodesk",
                    $"Revit {yr}",
                    "Revit.exe");
                if (File.Exists(candidate))
                    return candidate;
            }
            return null;
        }

        internal static async Task<bool> EnsureRevitBackgroundSessionAsync(
            ServerToolRegistry registry,
            int? preferredYear,
            int timeoutSec,
            CancellationToken ct)
        {
            if (registry.MockMode) return false;

            // Check if a live Revit bridge is already responding
            var health = await registry.DispatchAsync(new ToolRequest { Tool = "scio_health", Arguments = new JObject() }, ct).ConfigureAwait(false);
            if (health.Ok) return false;

            string? revitExe = FindInstalledRevitExe(preferredYear);
            if (string.IsNullOrWhiteSpace(revitExe))
                throw new ToolRefusalException("No live Revit session found and no installed Revit.exe (2023-2027) was detected.");

            var psi = new ProcessStartInfo
            {
                FileName = revitExe,
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Minimized
            };
            Process.Start(psi);

            var deadline = DateTime.UtcNow.AddSeconds(timeoutSec);
            while (DateTime.UtcNow < deadline)
            {
                ct.ThrowIfCancellationRequested();
                await Task.Delay(2000, ct).ConfigureAwait(false);
                await registry.HydrateRemoteCatalogAsync(ct, force: true).ConfigureAwait(false);
                var probe = await registry.DispatchAsync(new ToolRequest { Tool = "scio_health", Arguments = new JObject() }, ct).ConfigureAwait(false);
                if (probe.Ok) return true;
            }

            throw new ToolRefusalException($"Launched '{revitExe}' minimized, but Sutra Revit bridge did not become ready within {timeoutSec}s.");
        }
    }
}
