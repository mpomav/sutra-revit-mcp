using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;

namespace Scio.Server.Local
{
    /// <summary>
    /// T79: End-to-end JSON recipe orchestrator for weekly/nightly Navisworks coordination cycles:
    /// chains nwc_export -> batch_nwd -> federate -> model_audit -> sets -> appearance -> qa ->
    /// clash_matrix -> clash_triage -> viewpoints -> coord_report, logging each step.
    /// </summary>
    internal static class NavisPipelineTool
    {
        public static async Task<JObject> HandleAsync(ServerToolRegistry registry, JObject args, CancellationToken ct)
        {
            var totalSw = Stopwatch.StartNew();
            var steps = args["steps"] as JArray;
            string recipePath = (args.Value<string>("recipe_path") ?? string.Empty).Trim();
            if ((steps == null || steps.Count == 0) && !string.IsNullOrEmpty(recipePath))
            {
                if (!File.Exists(recipePath))
                    throw new ToolRefusalException($"Recipe file not found: '{recipePath}'.");
                var parsed = JObject.Parse(File.ReadAllText(recipePath, Encoding.UTF8));
                steps = parsed["steps"] as JArray;
            }
            if (steps == null || steps.Count == 0)
                throw new ToolRefusalException("Provide a non-empty 'steps' array or 'recipe_path' JSON file.");

            bool stopOnError = args.Value<bool?>("stop_on_error") ?? true;
            var stepLogs = new JArray();
            int okCount = 0, failCount = 0;

            JArray? lastModelsAudit = null;
            JArray? lastClashSummary = null;
            JArray? lastViewpointPngs = null;

            foreach (var step in steps.OfType<JObject>())
            {
                ct.ThrowIfCancellationRequested();
                string stage = (step.Value<string>("stage") ?? step.Value<string>("tool") ?? string.Empty).Trim().ToLowerInvariant();
                string toolName = MapStageToTool(stage);
                var stepArgs = (step["args"] as JObject)?.DeepClone() as JObject ?? new JObject();

                // Auto-wire outputs from earlier stages into coord_report when omitted
                if (toolName == "scio_coord_report")
                {
                    if (stepArgs["models"] == null && lastModelsAudit != null) stepArgs["models"] = lastModelsAudit;
                    if (stepArgs["clash_summary"] == null && lastClashSummary != null) stepArgs["clash_summary"] = lastClashSummary;
                    if (stepArgs["viewpoint_images"] == null && lastViewpointPngs != null) stepArgs["viewpoint_images"] = lastViewpointPngs;
                }

                var sw = Stopwatch.StartNew();
                var req = new ToolRequest
                {
                    RequestId = Guid.NewGuid().ToString("N"),
                    Tool = toolName,
                    Arguments = stepArgs,
                    TimeoutMs = 600_000
                };

                var resp = await registry.DispatchAsync(req, ct).ConfigureAwait(false);
                sw.Stop();

                if (resp.Ok && resp.Data is JObject data)
                {
                    okCount++;
                    if (toolName == "scio_navis_model_audit" && data["models"] is JArray mArr) lastModelsAudit = mArr;
                    if (toolName == "scio_navis_clash_matrix" && data["summary"] is JArray csArr) lastClashSummary = csArr;
                    if (toolName == "scio_navis_viewpoints_batch" && data["exported_pngs"] is JArray pngArr) lastViewpointPngs = pngArr;
                }
                else
                {
                    failCount++;
                }

                stepLogs.Add(new JObject
                {
                    ["stage"] = stage,
                    ["tool"] = toolName,
                    ["ok"] = resp.Ok,
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                    ["summary"] = resp.Summary ?? string.Empty,
                    ["error"] = resp.Ok ? null : (resp.Error?.Message ?? "failed")
                });

                if (!resp.Ok && stopOnError)
                    break;
            }

            totalSw.Stop();
            string logDir = Path.Combine(ScioPaths.SalidasDir(), "navis_pipeline");
            Directory.CreateDirectory(logDir);
            string logPath = Path.Combine(logDir, $"pipeline_{DateTime.Now:yyyyMMdd_HHmmss}.json");

            var result = new JObject
            {
                ["ok"] = failCount == 0,
                ["steps_executed"] = stepLogs.Count,
                ["ok_count"] = okCount,
                ["fail_count"] = failCount,
                ["elapsed_ms"] = totalSw.ElapsedMilliseconds,
                ["log_path"] = logPath,
                ["steps"] = stepLogs
            };
            File.WriteAllText(logPath, result.ToString(Formatting.Indented), Encoding.UTF8);
            return result;
        }

        private static string MapStageToTool(string stage)
        {
            switch (stage)
            {
                case "nwc_export":
                case "nwc_batch": return "scio_nwc_batch_export";
                case "batch_nwd":
                case "navis_batch": return "scio_navis_batch";
                case "federate": return "scio_navis_federate";
                case "model_audit":
                case "audit": return "scio_navis_model_audit";
                case "sets": return "scio_navis_sets";
                case "appearance": return "scio_navis_appearance";
                case "qa": return "scio_navis_qa";
                case "viewpoints":
                case "viewpoints_batch": return "scio_navis_viewpoints_batch";
                case "clash_matrix": return "scio_navis_clash_matrix";
                case "clash_triage": return "scio_navis_clash_triage";
                case "coord_report":
                case "report": return "scio_coord_report";
                default: return stage;
            }
        }
    }
}
