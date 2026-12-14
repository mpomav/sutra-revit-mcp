using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.AuditQa
{
    [ScioTool("scio_spatial_relate", "audit", "Fast server-side 3D bounding-box spatial relation query between two sets of Revit elements (intersects, rests_on/supports, pierces/passes_through, contains, within_distance). Scales cleanly to thousands of elements without code_mode step limits.", ReadOnly = true, OpenWorld = true)]
    public sealed class SpatialRelateCommand : IRevitCommand
    {
        [ScioParam("set_a", "Optional object defining source set A: { category?, ids?, family?, type?, param_name?, param_value? }.")]
        public JObject? SetA { get; set; }

        [ScioParam("set_b", "Optional object defining target set B: { category?, ids?, family?, type?, param_name?, param_value? }. Omissible when relation='stacked'.")]
        public JObject? SetB { get; set; }

        [ScioParam("source_category", "Category name for source elements (A), e.g. 'Structural Columns'. Optional if set_a or source_ids is provided.")]
        public string SourceCategory { get; set; } = string.Empty;

        [ScioParam("target_category", "Category name for target elements (B), e.g. 'Structural Foundations'. Optional if set_b or target_ids is provided.")]
        public string TargetCategory { get; set; } = string.Empty;

        [ScioParam("source_ids", "Optional explicit list of source ElementIds (A).")]
        public List<long>? SourceIds { get; set; }

        [ScioParam("target_ids", "Optional explicit list of target ElementIds (B).")]
        public List<long>? TargetIds { get; set; }

        [ScioParam("source_name_filter", "Optional substring filter on source Family/Type name.")]
        public string SourceNameFilter { get; set; } = string.Empty;

        [ScioParam("target_name_filter", "Optional substring filter on target Family/Type name.")]
        public string TargetNameFilter { get; set; } = string.Empty;

        [ScioParam("relation", "Spatial relation: intersects (default), on_top_of / rests_on / supports, inside_xy, penetrates / pierces, stacked (A on top of A), contains, within_distance.", EnumValues = new[] { "intersects", "on_top_of", "rests_on", "supports", "inside_xy", "penetrates", "pierces", "passes_through", "stacked", "contains", "within_distance" })]
        public string Relation { get; set; } = "intersects";

        [ScioParam("tol_mm", "Optional unified tolerance in mm (overrides xy_tolerance_mm and z_tolerance_mm when set).")]
        public double? TolMm { get; set; }

        [ScioParam("xy_tolerance_mm", "Horizontal tolerance in mm (default 20).")]
        public double XyToleranceMm { get; set; } = 20.0;

        [ScioParam("z_tolerance_mm", "Vertical tolerance in mm (default 50).")]
        public double ZToleranceMm { get; set; } = 50.0;

        [ScioParam("min_overlap_mm", "Optional minimum linear overlap in mm along X and Y (converted to min_xy_overlap_mm2 = min_overlap_mm^2).")]
        public double MinOverlapMm { get; set; } = 0.0;

        [ScioParam("min_xy_overlap_mm2", "Optional minimum horizontal overlap area in mm2 (default 0).")]
        public double MinXyOverlapMm2 { get; set; } = 0.0;

        [ScioParam("max_pairs", "Maximum pairs returned inline (default 200, max 5000). Full pairs are always exported to CSV if exceeded or export_csv=true.")]
        public int MaxPairs { get; set; } = 200;

        [ScioParam("format", "Output format for pairs: 'compact' (default, [id_a, id_b, dz_mm, sx_mm, sy_mm]), 'objects', or 'summary_only' (counts & summary_by_type only, zero pair rows).")]
        public string Format { get; set; } = "compact";

        [ScioParam("export_csv", "If true, writes all matched pairs to %USERPROFILE%\\.scio\\salidas\\spatial_relate_<ts>.csv.")]
        public bool ExportCsv { get; set; } = false;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(SpatialRelateCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document doc = context.RequireActiveDocument(request.TargetDocument);

            var setA = request.Arguments["set_a"] as JObject;
            var setB = request.Arguments["set_b"] as JObject;
            string rawRel = (request.Arguments.Value<string>("relation") ?? "intersects").Trim().ToLowerInvariant();
            bool isStacked = rawRel == "stacked";

            string srcCat = (setA?.Value<string>("category") ?? request.Arguments.Value<string>("source_category") ?? string.Empty).Trim();
            string tgtCat = (setB?.Value<string>("category") ?? request.Arguments.Value<string>("target_category") ?? string.Empty).Trim();
            var srcIds = (setA?["ids"] as JArray) ?? (request.Arguments["source_ids"] as JArray);
            var tgtIds = (setB?["ids"] as JArray) ?? (request.Arguments["target_ids"] as JArray);
            string srcNameFilter = (setA?.Value<string>("type") ?? setA?.Value<string>("family") ?? request.Arguments.Value<string>("source_name_filter") ?? string.Empty).Trim();
            string tgtNameFilter = (setB?.Value<string>("type") ?? setB?.Value<string>("family") ?? request.Arguments.Value<string>("target_name_filter") ?? string.Empty).Trim();
            string srcParamName = (setA?.Value<string>("param_name") ?? string.Empty).Trim();
            string srcParamVal = (setA?.Value<string>("param_value") ?? string.Empty).Trim();
            string tgtParamName = (setB?.Value<string>("param_name") ?? string.Empty).Trim();
            string tgtParamVal = (setB?.Value<string>("param_value") ?? string.Empty).Trim();

            if (string.IsNullOrEmpty(srcCat) && (srcIds == null || srcIds.Count == 0))
                return ToolResponse.Refusal(request.RequestId, "invalid_request", "Provide 'set_a' (or 'source_category' / 'source_ids').");
            if (!isStacked && string.IsNullOrEmpty(tgtCat) && (tgtIds == null || tgtIds.Count == 0))
                return ToolResponse.Refusal(request.RequestId, "invalid_request", "Provide 'set_b' (or 'target_category' / 'target_ids').");

            var sources = CollectBoxes(doc, srcCat, srcIds, srcNameFilter, srcParamName, srcParamVal, out string? srcErr);
            if (srcErr != null)
                return ToolResponse.Refusal(request.RequestId, "invalid_source", srcErr);

            var targets = (isStacked && string.IsNullOrEmpty(tgtCat) && (tgtIds == null || tgtIds.Count == 0))
                ? sources
                : CollectBoxes(doc, tgtCat, tgtIds, tgtNameFilter, tgtParamName, tgtParamVal, out string? tgtErr);
            if (!isStacked && targets == null)
                return ToolResponse.Refusal(request.RequestId, "invalid_target", "Failed to resolve target set.");

            string relation = SpatialRelateKit.NormalizeRelation(rawRel);
            double? unifiedTol = request.Arguments.Value<double?>("tol_mm");
            double xyTol = Math.Max(0.0, unifiedTol ?? request.Arguments.Value<double?>("xy_tolerance_mm") ?? 20.0);
            double zTol = Math.Max(0.0, unifiedTol ?? request.Arguments.Value<double?>("z_tolerance_mm") ?? 50.0);
            double minOvLin = Math.Max(0.0, request.Arguments.Value<double?>("min_overlap_mm") ?? 0.0);
            double minXyOv = Math.Max(minOvLin * minOvLin, request.Arguments.Value<double?>("min_xy_overlap_mm2") ?? 0.0);
            int maxPairs = Math.Max(1, Math.Min(5000, request.Arguments.Value<int?>("max_pairs") ?? 200));
            string format = (request.Arguments.Value<string>("format") ?? "compact").Trim().ToLowerInvariant();
            bool exportCsv = request.Arguments.Value<bool?>("export_csv") ?? false;

            var eval = SpatialRelateKit.Evaluate(sources, targets!, relation, xyTol, zTol, minXyOv);

            string? csvPath = null;
            if (exportCsv || (format != "summary_only" && eval.Pairs.Count > maxPairs))
            {
                csvPath = Path.Combine(ScioPaths.SalidasDir(), $"spatial_relate_{relation}_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                WritePairsCsv(csvPath, eval.Pairs, relation);
            }

            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            foreach (var p in eval.Pairs)
            {
                string tk = $"{p.Source.Name} -> {p.Target.Name}";
                byType[tk] = byType.TryGetValue(tk, out int c) ? c + 1 : 1;
            }

            var summaryByType = new JObject();
            foreach (var kv in byType.OrderByDescending(k => k.Value).Take(30))
                summaryByType[kv.Key] = kv.Value;

            var unmatchedIds = new JArray(eval.UnmatchedSources.Take(format == "summary_only" ? 50 : 200).Select(u => u.Id));

            var data = new JObject
            {
                ["relation"] = rawRel,
                ["format"] = format,
                ["source_count"] = sources.Count,
                ["target_count"] = targets!.Count,
                ["pairs_total"] = eval.Pairs.Count,
                ["matched_sources"] = eval.MatchedSourceCount,
                ["unmatched_sources"] = eval.UnmatchedSources.Count,
                ["unmatched_source_ids"] = unmatchedIds,
                ["summary_by_type"] = summaryByType
            };

            if (format == "objects")
            {
                var pairsArr = new JArray();
                foreach (var p in eval.Pairs.Take(maxPairs))
                {
                    pairsArr.Add(new JObject
                    {
                        ["source_id"] = p.Source.Id,
                        ["source_name"] = p.Source.Name,
                        ["target_id"] = p.Target.Id,
                        ["target_name"] = p.Target.Name,
                        ["overlap_x_mm"] = p.OverlapXMm,
                        ["overlap_y_mm"] = p.OverlapYMm,
                        ["xy_overlap_mm2"] = p.XyOverlapMm2,
                        ["z_gap_mm"] = p.ZGapMm,
                        ["distance_mm"] = p.DistanceMm
                    });
                }
                data["pairs_returned"] = pairsArr.Count;
                data["truncated"] = eval.Pairs.Count > pairsArr.Count;
                data["pairs"] = pairsArr;
            }
            else if (format != "summary_only")
            {
                var pairsCompact = new JArray();
                foreach (var p in eval.Pairs.Take(maxPairs))
                    pairsCompact.Add(new JArray(p.Source.Id, p.Target.Id, p.ZGapMm, p.OverlapXMm, p.OverlapYMm));
                data["pairs_returned"] = pairsCompact.Count;
                data["truncated"] = eval.Pairs.Count > pairsCompact.Count;
                data["pairs_compact_format"] = "[id_a, id_b, dz_mm, solape_x_mm, solape_y_mm]";
                data["pairs_compact"] = pairsCompact;
            }
            if (!string.IsNullOrEmpty(csvPath))
                data["csv_path"] = csvPath;

            return ToolResponse.Success(
                request.RequestId,
                data,
                $"Evaluated '{relation}' across {sources.Count}x{targets.Count} elements: {eval.Pairs.Count} pair(s), {eval.UnmatchedSources.Count} unmatched source(s).");
        }

        private static List<SpatialRelateKit.SpatialBox> CollectBoxes(
            Document doc,
            string categoryName,
            JArray? explicitIds,
            string nameFilter,
            string paramName,
            string paramVal,
            out string? error)
        {
            error = null;
            IEnumerable<Element> elements;

            if (explicitIds != null && explicitIds.Count > 0)
            {
                elements = RevitElementKit.ResolveElements(doc, explicitIds);
            }
            else
            {
                var cat = RevitElementKit.ResolveDocumentCategory(doc, categoryName);
                if (cat == null)
                {
                    error = $"Category '{categoryName}' not found in document.";
                    return new List<SpatialRelateKit.SpatialBox>();
                }
                elements = new FilteredElementCollector(doc)
                    .OfCategoryId(cat.Id)
                    .WhereElementIsNotElementType()
                    .ToElements();
            }

            var list = new List<SpatialRelateKit.SpatialBox>();
            foreach (var el in elements)
            {
                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;

                var et = doc.GetElement(el.GetTypeId()) as ElementType;
                string dispName = et != null ? $"{et.FamilyName}: {et.Name}" : (el.Name ?? string.Empty);

                if (!string.IsNullOrEmpty(nameFilter) &&
                    dispName.IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (!string.IsNullOrEmpty(paramName))
                {
                    var p = RevitElementKit.FindParameter(el, paramName, includeType: true);
                    if (p == null) continue;
                    if (!string.IsNullOrEmpty(paramVal))
                    {
                        string pDisp = RevitElementKit.ReadParameterDisplay(p);
                        if (pDisp.IndexOf(paramVal, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                    }
                }

                list.Add(new SpatialRelateKit.SpatialBox
                {
                    Id = IdCompat.ToInt64(el.Id),
                    Name = dispName,
                    Category = el.Category?.Name ?? string.Empty,
                    MinX = UnitKit.FeetToMm(bb.Min.X),
                    MinY = UnitKit.FeetToMm(bb.Min.Y),
                    MinZ = UnitKit.FeetToMm(bb.Min.Z),
                    MaxX = UnitKit.FeetToMm(bb.Max.X),
                    MaxY = UnitKit.FeetToMm(bb.Max.Y),
                    MaxZ = UnitKit.FeetToMm(bb.Max.Z)
                });
            }
            return list;
        }

        private static void WritePairsCsv(string path, List<SpatialRelateKit.SpatialPair> pairs, string relation)
        {
            var sb = new StringBuilder();
            sb.AppendLine("relation,source_id,source_name,target_id,target_name,xy_overlap_mm2,z_gap_mm,distance_mm");
            foreach (var p in pairs)
            {
                sb.Append(Csv(relation)).Append(',')
                  .Append(p.Source.Id.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(Csv(p.Source.Name)).Append(',')
                  .Append(p.Target.Id.ToString(CultureInfo.InvariantCulture)).Append(',')
                  .Append(Csv(p.Target.Name)).Append(',')
                  .Append(p.XyOverlapMm2.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .Append(p.ZGapMm.ToString("0.#", CultureInfo.InvariantCulture)).Append(',')
                  .AppendLine(p.DistanceMm.ToString("0.#", CultureInfo.InvariantCulture));
            }
            File.WriteAllText(path, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }

        private static string Csv(string value)
        {
            string s = value ?? string.Empty;
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
    }
}
