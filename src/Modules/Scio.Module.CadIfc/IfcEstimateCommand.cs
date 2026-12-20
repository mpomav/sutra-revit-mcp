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

namespace Scio.Module.CadIfc
{
    /*
     *    "Antes de lanzar un export IFC de 3 horas, mide el acero y el historial real." — SCIO DC
     */
    [ScioTool("scio_ifc_estimate", "cad_ifc", "Estimate IFC export complexity and duration for the active Revit document (element counts by category with steel/rebar/MEP weighting calibrated against prior local exports) and report non-cancellable export guidance (F13).", ReadOnly = true)]
    public sealed class IfcEstimateCommand : IRevitCommand
    {
        private static readonly string HistoryFilePath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".scio", "telemetry", "ifc_export_history.jsonl");

        // Empirical weighting factors: steel/rebar/connections are ~4x slower in Revit's IFC exporter
        private static readonly Dictionary<BuiltInCategory, (string Group, double Weight)> WeightedCategories =
            new Dictionary<BuiltInCategory, (string, double)>
            {
                [BuiltInCategory.OST_StructuralFraming] = ("steel_structure", 4.0),
                [BuiltInCategory.OST_StructuralColumns] = ("steel_structure", 3.5),
                [BuiltInCategory.OST_StructConnections] = ("steel_connections", 5.0),
                [BuiltInCategory.OST_Rebar] = ("rebar", 4.5),
                [BuiltInCategory.OST_AreaRein] = ("rebar", 3.5),
                [BuiltInCategory.OST_PathRein] = ("rebar", 3.5),
                [BuiltInCategory.OST_StructuralTruss] = ("steel_structure", 4.0),
                [BuiltInCategory.OST_StructuralFoundation] = ("concrete_structure", 1.2),
                [BuiltInCategory.OST_Walls] = ("architecture", 1.0),
                [BuiltInCategory.OST_Floors] = ("architecture", 1.1),
                [BuiltInCategory.OST_Roofs] = ("architecture", 1.3),
                [BuiltInCategory.OST_Ceilings] = ("architecture", 1.0),
                [BuiltInCategory.OST_Doors] = ("architecture", 1.2),
                [BuiltInCategory.OST_Windows] = ("architecture", 1.2),
                [BuiltInCategory.OST_CurtainWallPanels] = ("curtain_wall", 2.0),
                [BuiltInCategory.OST_CurtainWallMullions] = ("curtain_wall", 2.0),
                [BuiltInCategory.OST_Stairs] = ("architecture", 2.5),
                [BuiltInCategory.OST_StairsRailing] = ("architecture", 2.5),
                [BuiltInCategory.OST_PipeCurves] = ("mep", 2.0),
                [BuiltInCategory.OST_PipeFitting] = ("mep", 2.5),
                [BuiltInCategory.OST_PipeAccessory] = ("mep", 2.5),
                [BuiltInCategory.OST_DuctCurves] = ("mep", 1.8),
                [BuiltInCategory.OST_DuctFitting] = ("mep", 2.2),
                [BuiltInCategory.OST_DuctAccessory] = ("mep", 2.2),
                [BuiltInCategory.OST_CableTray] = ("mep", 1.8),
                [BuiltInCategory.OST_CableTrayFitting] = ("mep", 2.2),
                [BuiltInCategory.OST_Conduit] = ("mep", 1.8),
                [BuiltInCategory.OST_ConduitFitting] = ("mep", 2.2),
                [BuiltInCategory.OST_MechanicalEquipment] = ("mep_equipment", 3.0),
                [BuiltInCategory.OST_ElectricalEquipment] = ("mep_equipment", 2.5),
                [BuiltInCategory.OST_ElectricalFixtures] = ("mep", 1.5),
                [BuiltInCategory.OST_LightingFixtures] = ("mep", 1.5),
                [BuiltInCategory.OST_PlumbingFixtures] = ("mep", 1.8),
                [BuiltInCategory.OST_GenericModel] = ("generic_models", 2.0)
            };

        [ScioParam("target_document", "Optional document title or path substring when multiple documents are open.")]
        public string TargetDocument { get; set; } = string.Empty;

        [ScioParam("top_categories", "Maximum number of categories to return in breakdown (default 20).")]
        public int TopCategories { get; set; } = 20;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(IfcEstimateCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            string? targetDoc = request.TargetDocument ?? request.Arguments.Value<string>("target_document");
            Document doc = context.RequireActiveDocument(targetDoc);
            int topN = Math.Max(5, Math.Min(60, request.Arguments.Value<int?>("top_categories") ?? 20));

            var stats = ComputeModelStats(doc);
            var history = LoadExportHistory();

            // Calibrate ms per weighted element using median from local export history if available
            double msPerWeighted = 12.0; // conservative empirical baseline
            string calibrationSource = "empirical_default";
            if (history.Count > 0)
            {
                var rates = history
                    .Where(h => h.WeightedElements > 50 && h.ElapsedMs > 1000)
                    .Select(h => (double)h.ElapsedMs / h.WeightedElements)
                    .OrderBy(x => x)
                    .ToList();
                if (rates.Count > 0)
                {
                    msPerWeighted = rates[rates.Count / 2];
                    calibrationSource = $"local_history ({rates.Count} prior export(s))";
                }
            }

            double estimatedSec = Math.Max(15.0, Math.Round((stats.WeightedScore * msPerWeighted) / 1000.0, 0));
            double minSec = Math.Max(10.0, Math.Round(estimatedSec * 0.65, 0));
            double maxSec = Math.Round(estimatedSec * 1.60, 0);
            int recommendedTimeout = Math.Min(10800, Math.Max(1800, (int)Math.Ceiling(maxSec * 1.35 / 60.0) * 60));

            string riskLevel = estimatedSec >= 3600 ? "high" : (estimatedSec >= 900 ? "medium" : "low");
            string warning = $"Revit's native IFC export cannot be cancelled once started. Estimated duration: ~{FormatDuration(estimatedSec)} (range {FormatDuration(minSec)}–{FormatDuration(maxSec)}). Submit via scio_submit_job with job_timeout_sec={recommendedTimeout} and monitor progress via scio_health.";

            var catArray = new JArray(
                stats.ByCategory
                    .OrderByDescending(kv => kv.Value.Weighted)
                    .Take(topN)
                    .Select(kv => new JObject
                    {
                        ["category"] = kv.Key,
                        ["count"] = kv.Value.Count,
                        ["weight"] = kv.Value.Weight,
                        ["weighted_score"] = Math.Round(kv.Value.Weighted, 1)
                    }));

            var groupObj = new JObject();
            foreach (var kv in stats.ByGroup.OrderByDescending(k => k.Value))
                groupObj[kv.Key] = kv.Value;

            sw.Stop();
            var data = new JObject
            {
                ["document"] = doc.Title,
                ["total_physical_elements"] = stats.TotalElements,
                ["steel_and_rebar_elements"] = stats.SteelAndRebarElements,
                ["mep_elements"] = stats.MepElements,
                ["cad_imports_count"] = stats.CadImportsCount,
                ["revit_links_count"] = stats.RevitLinksCount,
                ["weighted_complexity_score"] = Math.Round(stats.WeightedScore, 1),
                ["steel_ratio_pct"] = stats.TotalElements > 0
                    ? Math.Round(100.0 * stats.SteelAndRebarElements / stats.TotalElements, 1)
                    : 0.0,
                ["estimated_seconds"] = estimatedSec,
                ["estimated_human"] = FormatDuration(estimatedSec),
                ["estimated_range_sec"] = new JArray(minSec, maxSec),
                ["recommended_job_timeout_sec"] = recommendedTimeout,
                ["risk_level"] = riskLevel,
                ["cancellable"] = false,
                ["warning"] = warning,
                ["calibration_source"] = calibrationSource,
                ["history_samples"] = history.Count,
                ["by_group"] = groupObj,
                ["top_categories"] = catArray,
                ["elapsed_ms"] = sw.ElapsedMilliseconds
            };

            return ToolResponse.Success(
                request.RequestId,
                data,
                $"IFC estimate for '{doc.Title}': {stats.TotalElements} elements ({stats.SteelAndRebarElements} steel/rebar), est. {FormatDuration(estimatedSec)} [{riskLevel}]. Non-cancellable once started.");
        }

        internal sealed class ModelIfcStats
        {
            public int TotalElements { get; set; }
            public int SteelAndRebarElements { get; set; }
            public int MepElements { get; set; }
            public int CadImportsCount { get; set; }
            public int RevitLinksCount { get; set; }
            public double WeightedScore { get; set; }
            public Dictionary<string, (int Count, double Weight, double Weighted)> ByCategory { get; } =
                new Dictionary<string, (int, double, double)>(StringComparer.OrdinalIgnoreCase);
            public Dictionary<string, int> ByGroup { get; } =
                new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        }

        internal static ModelIfcStats ComputeModelStats(Document doc)
        {
            var stats = new ModelIfcStats();
            var collector = new FilteredElementCollector(doc).WhereElementIsNotElementType();

            foreach (Element e in collector)
            {
                if (e is ImportInstance)
                {
                    stats.CadImportsCount++;
                    continue;
                }
                if (e is RevitLinkInstance)
                {
                    stats.RevitLinksCount++;
                    continue;
                }

                Category? cat = e.Category;
                if (cat == null || cat.CategoryType != CategoryType.Model)
                    continue;

                stats.TotalElements++;
                string catName = cat.Name ?? "Other";
                double weight = 1.0;
                string group = "other_model";

                long catIdVal = IdCompat.ToInt64(cat.Id);
                if (Enum.IsDefined(typeof(BuiltInCategory), (int)catIdVal) &&
                    WeightedCategories.TryGetValue((BuiltInCategory)(int)catIdVal, out var info))
                {
                    group = info.Group;
                    weight = info.Weight;
                }

                if (group == "steel_structure" || group == "steel_connections" || group == "rebar")
                    stats.SteelAndRebarElements++;
                else if (group == "mep" || group == "mep_equipment")
                    stats.MepElements++;

                stats.WeightedScore += weight;

                if (stats.ByCategory.TryGetValue(catName, out var prev))
                    stats.ByCategory[catName] = (prev.Count + 1, weight, prev.Weighted + weight);
                else
                    stats.ByCategory[catName] = (1, weight, weight);

                stats.ByGroup[group] = stats.ByGroup.TryGetValue(group, out int gc) ? gc + 1 : 1;
            }

            return stats;
        }

        internal static void AppendExportHistory(string modelName, ModelIfcStats stats, long elapsedMs, double sizeMb, string ifcVersion)
        {
            try
            {
                string? dir = Path.GetDirectoryName(HistoryFilePath);
                if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                var entry = new JObject
                {
                    ["timestamp_utc"] = DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture),
                    ["model"] = modelName,
                    ["ifc_version"] = ifcVersion,
                    ["total_elements"] = stats.TotalElements,
                    ["steel_and_rebar"] = stats.SteelAndRebarElements,
                    ["mep_elements"] = stats.MepElements,
                    ["weighted_elements"] = Math.Round(stats.WeightedScore, 1),
                    ["elapsed_ms"] = elapsedMs,
                    ["size_mb"] = Math.Round(sizeMb, 2)
                };
                File.AppendAllText(HistoryFilePath, entry.ToString(Newtonsoft.Json.Formatting.None) + Environment.NewLine);
            }
            catch
            {
                // Telemetry append is best-effort and must never fail an export.
            }
        }

        private sealed class HistorySample
        {
            public double WeightedElements { get; set; }
            public long ElapsedMs { get; set; }
        }

        private static List<HistorySample> LoadExportHistory()
        {
            var list = new List<HistorySample>();
            try
            {
                if (!File.Exists(HistoryFilePath)) return list;
                foreach (string line in File.ReadLines(HistoryFilePath).Reverse().Take(50))
                {
                    if (string.IsNullOrWhiteSpace(line)) continue;
                    try
                    {
                        var obj = JObject.Parse(line);
                        double w = obj.Value<double?>("weighted_elements") ?? obj.Value<double?>("total_elements") ?? 0;
                        long ms = obj.Value<long?>("elapsed_ms") ?? 0;
                        if (w > 0 && ms > 0)
                            list.Add(new HistorySample { WeightedElements = w, ElapsedMs = ms });
                    }
                    catch { }
                }
            }
            catch { }
            return list;
        }

        internal static string FormatDuration(double seconds)
        {
            if (seconds < 60) return $"{Math.Round(seconds)} s";
            if (seconds < 3600) return $"{Math.Round(seconds / 60.0, 1)} min";
            return $"{Math.Round(seconds / 3600.0, 2)} h";
        }
    }
}
