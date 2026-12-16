using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Structure
{
    /*
     *    "Si el dry-run se pasa del +-15% del presupuesto, se frena antes del commit." — Marco
     */
    [ScioTool("scio_rebar_from_rules", "structure", "Orchestrator that executes a list of rebar rules (inline JSON or CSV file) across column/footing/beam/mesh tools: runs dry-run first, checks total kg against budget_kg (+-budget_tolerance_pct), commits in batches when dry_run=false, and returns a per-rule summary (T45).", ReadOnly = false)]
    public sealed class RebarFromRulesCommand : IRevitCommand
    {
        [ScioParam("rules", "Array of rule specs: [{ name?, kind:'column'|'footing'|'beam'|'mesh', args:{...}, budget_kg? }].")]
        public JArray? Rules { get; set; }

        [ScioParam("rules_path", "Optional path to a .json or .csv file containing rebar rules (columns: name, kind, bar_type, filter_type, filter_wbs2, spacing_mm, budget_kg, comments, partition).")]
        public string RulesPath { get; set; } = string.Empty;

        [ScioParam("budget_kg", "Optional overall target budget in kg for the zone. When > 0 and dry-run deviates by more than budget_tolerance_pct, commit is aborted automatically.")]
        public double? BudgetKg { get; set; }

        [ScioParam("budget_tolerance_pct", "Maximum allowed deviation (%) from budget_kg before halting commit (default 15%).")]
        public double BudgetTolerancePct { get; set; } = 15.0;

        [ScioParam("batch_size", "Default batch_size passed to each rebar sub-command (default 25; T46).")]
        public int BatchSize { get; set; } = 25;

        [ScioParam("dry_run", "If true (default), runs dry-run only and reports estimated kg vs budget. Set false to dry-run + budget-check + commit in batches.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarFromRulesCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            context.RequireActiveDocument(request.TargetDocument);

            var rulesArr = request.Arguments["rules"] as JArray;
            string rulesPath = (request.Arguments.Value<string>("rules_path") ?? string.Empty).Trim();
            if ((rulesArr == null || rulesArr.Count == 0) && !string.IsNullOrEmpty(rulesPath))
            {
                if (!File.Exists(rulesPath))
                    return ToolResponse.Refusal(request.RequestId, "file_not_found", $"Rules file not found: '{rulesPath}'.");
                rulesArr = LoadRulesFromFile(rulesPath);
            }
            if (rulesArr == null || rulesArr.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_rules", "Provide a non-empty 'rules' array or 'rules_path' (.json or .csv).");

            double? globalBudgetKg = request.Arguments.Value<double?>("budget_kg");
            double budgetTolPct = Math.Max(0.1, request.Arguments.Value<double?>("budget_tolerance_pct") ?? 15.0);
            int defaultBatchSize = Math.Max(1, request.Arguments.Value<int?>("batch_size") ?? 25);
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            var colCmd = new RebarColumnCommand();
            var footCmd = new RebarFootingCommand();
            var beamCmd = new RebarBeamCommand();
            var meshCmd = new RebarMeshCommand();
            var wallBeamCmd = new RebarWallBeamCommand();
            var joistCmd = new RebarJoistSlabCommand();

            // Phase 1: Dry-run every rule across all batches to estimate total kg and check budget guard
            var dryReports = new JArray();
            double dryTotalKg = 0.0;
            int dryTotalSets = 0;
            int budgetViolations = 0;

            foreach (var rule in rulesArr.OfType<JObject>())
            {
                string ruleName = (rule.Value<string>("name") ?? rule.Value<string>("kind") ?? "rule").Trim();
                string kind = (rule.Value<string>("kind") ?? string.Empty).Trim().ToLowerInvariant();
                var ruleArgs = (rule["args"] as JObject)?.DeepClone() as JObject ?? new JObject();
                double? ruleBudget = rule.Value<double?>("budget_kg");

                var agg = RunBatchedCommand(context, request.TargetDocument, kind, ruleArgs, defaultBatchSize, dryRun: true, colCmd, footCmd, beamCmd, meshCmd, wallBeamCmd, joistCmd);
                dryTotalKg += agg.TotalKg;
                dryTotalSets += agg.TotalSets;

                var rep = new JObject
                {
                    ["name"] = ruleName,
                    ["kind"] = kind,
                    ["batches"] = agg.Batches,
                    ["rebar_sets"] = agg.TotalSets,
                    ["estimated_kg"] = Math.Round(agg.TotalKg, 2),
                    ["errors"] = agg.Errors
                };
                if (ruleBudget.HasValue && ruleBudget.Value > 0)
                {
                    double devPct = Math.Abs(agg.TotalKg - ruleBudget.Value) / ruleBudget.Value * 100.0;
                    rep["budget_kg"] = ruleBudget.Value;
                    rep["deviation_pct"] = Math.Round(devPct, 1);
                    if (devPct > budgetTolPct)
                    {
                        rep["budget_exceeded"] = true;
                        budgetViolations++;
                    }
                }
                dryReports.Add(rep);
            }

            bool globalBudgetExceeded = false;
            double globalDevPct = 0.0;
            if (globalBudgetKg.HasValue && globalBudgetKg.Value > 0)
            {
                globalDevPct = Math.Abs(dryTotalKg - globalBudgetKg.Value) / globalBudgetKg.Value * 100.0;
                globalBudgetExceeded = globalDevPct > budgetTolPct;
            }

            if (dryRun || globalBudgetExceeded || budgetViolations > 0)
            {
                string status = (globalBudgetExceeded || budgetViolations > 0) ? "budget_guard_triggered" : "dry_run_ok";
                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["status"] = status,
                    ["dry_run"] = true,
                    ["committed"] = false,
                    ["rules_count"] = rulesArr.Count,
                    ["dry_run_total_sets"] = dryTotalSets,
                    ["dry_run_total_kg"] = Math.Round(dryTotalKg, 2),
                    ["budget_kg"] = globalBudgetKg,
                    ["budget_deviation_pct"] = globalBudgetKg.HasValue ? Math.Round(globalDevPct, 1) : (double?)null,
                    ["budget_tolerance_pct"] = budgetTolPct,
                    ["budget_violations"] = budgetViolations + (globalBudgetExceeded ? 1 : 0),
                    ["elapsed_ms"] = sw.ElapsedMilliseconds,
                    ["rules"] = dryReports
                }, status == "budget_guard_triggered"
                    ? $"Budget guard halted commit: estimated {Math.Round(dryTotalKg, 1)} kg deviates > {budgetTolPct}% from budget."
                    : $"Dry-run completed for {rulesArr.Count} rule(s): {dryTotalSets} sets, {Math.Round(dryTotalKg, 1)} kg.");
            }

            // Phase 2: Commit each rule in batches
            var commitReports = new JArray();
            double commitTotalKg = 0.0;
            int commitTotalSets = 0;

            foreach (var rule in rulesArr.OfType<JObject>())
            {
                string ruleName = (rule.Value<string>("name") ?? rule.Value<string>("kind") ?? "rule").Trim();
                string kind = (rule.Value<string>("kind") ?? string.Empty).Trim().ToLowerInvariant();
                var ruleArgs = (rule["args"] as JObject)?.DeepClone() as JObject ?? new JObject();

                var agg = RunBatchedCommand(context, request.TargetDocument, kind, ruleArgs, defaultBatchSize, dryRun: false, colCmd, footCmd, beamCmd, meshCmd, wallBeamCmd, joistCmd);
                commitTotalKg += agg.TotalKg;
                commitTotalSets += agg.TotalSets;

                commitReports.Add(new JObject
                {
                    ["name"] = ruleName,
                    ["kind"] = kind,
                    ["batches"] = agg.Batches,
                    ["rebar_sets_created"] = agg.TotalSets,
                    ["weight_kg"] = Math.Round(agg.TotalKg, 2),
                    ["errors"] = agg.Errors
                });
            }

            return ToolResponse.Success(request.RequestId, new JObject
            {
                ["status"] = "committed",
                ["dry_run"] = false,
                ["committed"] = true,
                ["rules_count"] = rulesArr.Count,
                ["total_rebar_sets_created"] = commitTotalSets,
                ["total_weight_kg"] = Math.Round(commitTotalKg, 2),
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["rules"] = commitReports
            }, $"Committed {rulesArr.Count} rebar rule(s): {commitTotalSets} sets, {Math.Round(commitTotalKg, 1)} kg.");
        }

        private sealed class BatchAgg
        {
            public int Batches;
            public int TotalSets;
            public double TotalKg;
            public int Errors;
        }

        private static BatchAgg RunBatchedCommand(
            RevitContext context,
            string? targetDocument,
            string kind,
            JObject baseArgs,
            int defaultBatchSize,
            bool dryRun,
            RebarColumnCommand colCmd,
            RebarFootingCommand footCmd,
            RebarBeamCommand beamCmd,
            RebarMeshCommand meshCmd,
            RebarWallBeamCommand wallBeamCmd,
            RebarJoistSlabCommand joistCmd)
        {
            var agg = new BatchAgg();
            IRevitCommand? cmd = kind switch
            {
                "column" or "columns" => colCmd,
                "footing" or "footings" or "foundation" => footCmd,
                "beam" or "beams" or "framing" => beamCmd,
                "mesh" or "slab" or "floor" or "wall" => meshCmd,
                "wall_beam" or "sobrecimiento" or "grade_beam" => wallBeamCmd,
                "joist_slab" or "losa_aligerada" or "joist" => joistCmd,
                _ => null
            };
            if (cmd == null) { agg.Errors = 1; return agg; }

            int offset = 0;
            int safetyMaxBatches = 100;
            for (int b = 0; b < safetyMaxBatches; b++)
            {
                var callArgs = (JObject)baseArgs.DeepClone();
                callArgs["dry_run"] = dryRun;
                callArgs["offset"] = offset;
                if (callArgs["batch_size"] == null) callArgs["batch_size"] = defaultBatchSize;

                var req = new ToolRequest
                {
                    RequestId = Guid.NewGuid().ToString("N"),
                    Tool = cmd.Descriptor.Name,
                    Arguments = callArgs,
                    DryRun = dryRun,
                    TargetDocument = targetDocument
                };

                var resp = cmd.Execute(context, req);
                agg.Batches++;
                if (!resp.Ok || resp.Data is not JObject data)
                {
                    agg.Errors++;
                    break;
                }

                agg.TotalSets += data.Value<int?>("rebar_sets_created") ?? 0;
                agg.TotalKg += data.Value<double?>("total_weight_kg") ?? 0.0;
                agg.Errors += data.Value<int?>("error_count") ?? 0;

                bool completed = data.Value<bool?>("completed") ?? true;
                int nextOffset = data.Value<int?>("next_offset") ?? -1;
                if (completed || nextOffset < 0 || nextOffset <= offset)
                    break;
                offset = nextOffset;
            }
            return agg;
        }

        private static JArray LoadRulesFromFile(string path)
        {
            if (path.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                var tok = JToken.Parse(File.ReadAllText(path));
                if (tok is JArray arr) return arr;
                if (tok is JObject obj && obj["rules"] is JArray inner) return inner;
                return new JArray();
            }

            // Simple CSV loader: name,kind,bar_type,filter_type,filter_wbs2,spacing_mm,budget_kg,comments,partition
            var lines = File.ReadAllLines(path);
            var result = new JArray();
            if (lines.Length < 2) return result;
            var headers = lines[0].Split(',').Select(h => h.Trim().Trim('"').ToLowerInvariant()).ToArray();

            for (int i = 1; i < lines.Length; i++)
            {
                if (string.IsNullOrWhiteSpace(lines[i])) continue;
                var cols = lines[i].Split(',').Select(c => c.Trim().Trim('"')).ToArray();
                string Get(string colName)
                {
                    int idx = Array.IndexOf(headers, colName);
                    return idx >= 0 && idx < cols.Length ? cols[idx] : string.Empty;
                }

                string kind = Get("kind");
                if (string.IsNullOrEmpty(kind)) continue;

                var filter = new JObject();
                string fType = Get("filter_type");
                if (!string.IsNullOrEmpty(fType)) filter["type"] = fType;
                string fWbs2 = Get("filter_wbs2");
                if (!string.IsNullOrEmpty(fWbs2)) { filter["param_name"] = "WBS2"; filter["param_value"] = fWbs2; }

                var rArgs = new JObject { ["filter"] = filter };
                string bt = Get("bar_type");
                if (!string.IsNullOrEmpty(bt))
                {
                    if (kind.StartsWith("beam", StringComparison.OrdinalIgnoreCase)) rArgs["top_bar_type"] = bt;
                    else rArgs["bar_type"] = bt;
                }
                if (double.TryParse(Get("spacing_mm"), NumberStyles.Float, CultureInfo.InvariantCulture, out double sp) && sp > 0)
                {
                    rArgs["spacing_x_mm"] = sp;
                    rArgs["spacing_y_mm"] = sp;
                }
                string comm = Get("comments");
                if (!string.IsNullOrEmpty(comm)) rArgs["comments"] = comm;
                string part = Get("partition");
                if (!string.IsNullOrEmpty(part)) rArgs["partition"] = part;

                var ruleObj = new JObject
                {
                    ["name"] = string.IsNullOrEmpty(Get("name")) ? $"rule_{i}" : Get("name"),
                    ["kind"] = kind,
                    ["args"] = rArgs
                };
                if (double.TryParse(Get("budget_kg"), NumberStyles.Float, CultureInfo.InvariantCulture, out double bKg) && bKg > 0)
                    ruleObj["budget_kg"] = bKg;

                result.Add(ruleObj);
            }
            return result;
        }
    }
}
