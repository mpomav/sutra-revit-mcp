using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Structure
{
    [ScioTool("scio_rebar_column", "structure", "Batch-create longitudinal Rebar sets for one or many concrete columns in a single transaction, with configurable anchorage, lap splice, and 90-deg hooks (explicit modes or A/B/C convenience presets). Defaults to dry_run=true with post-commit verification.", ReadOnly = false)]
    public sealed class RebarColumnCommand : IRevitCommand
    {
        [ScioParam("columns", "Optional array of explicit column specs: [{ host_id, bar_type?, count_x?, count_y?, case_preset?, ... }]. Omit when using 'filter' to select columns server-side without echoing hundreds of IDs.")]
        public JArray? Columns { get; set; }

        [ScioParam("filter", "Optional server-side column selector: { level?, family?, type?, param_name?, param_value?, host_ids? } to process matching Structural Columns without listing IDs in the prompt.")]
        public JObject? Filter { get; set; }

        [ScioParam("count_x", "Default bars along X face when using 'filter' (default 2).")]
        public int DefaultCountX { get; set; } = 2;

        [ScioParam("count_y", "Default bars along Y face when using 'filter' (default 2).")]
        public int DefaultCountY { get; set; } = 2;

        [ScioParam("summary_only", "If true (auto-enabled when > 50 columns), returns counts/kg by case + CSV path instead of per-column results array to save tokens.")]
        public bool? SummaryOnly { get; set; }

        [ScioParam("bar_type", "Default exact RebarBarType name when omitted per column.")]
        public string BarType { get; set; } = string.Empty;

        [ScioParam("bar_table", "Optional JSON table of anchorage/splice lengths per bar_type: { '<bar_type>': { le_mm, ldg_mm, hook_mm } }.")]
        public JObject? BarTable { get; set; }

        [ScioParam("auto_classify", "If true, automatically classifies columns without explicit case_preset into Case A (on foundation), B (column stacked above), or C (top story) using scio_spatial_relate logic.")]
        public bool AutoClassify { get; set; } = false;

        [ScioParam("partition", "Optional Rebar Partition (Partición) value written to created rebar sets.")]
        public string Partition { get; set; } = string.Empty;

        [ScioParam("comments", "Optional Comments (Comentarios) value written to created rebar sets.")]
        public string Comments { get; set; } = string.Empty;

        [ScioParam("cover_mm", "Default concrete cover in mm (default 40).")]
        public double CoverMm { get; set; } = 40.0;

        [ScioParam("stirrup_diameter_mm", "Default stirrup diameter in mm for longitudinal bar inset (default 10).")]
        public double StirrupDiameterMm { get; set; } = 10.0;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarColumnCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document doc = context.RequireActiveDocument(request.TargetDocument);
            var columnsArr = request.Arguments["columns"] as JArray;
            var filterObj = request.Arguments["filter"] as JObject;
            int defaultCountX = request.Arguments.Value<int?>("count_x") ?? 2;
            int defaultCountY = request.Arguments.Value<int?>("count_y") ?? 2;

            if ((columnsArr == null || columnsArr.Count == 0) && filterObj != null)
            {
                columnsArr = BuildColumnsFromFilter(doc, filterObj, defaultCountX, defaultCountY);
            }
            if (columnsArr == null || columnsArr.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_columns", "Provide a non-empty 'columns' array or a 'filter' matching Structural Columns.");

            bool summaryOnly = request.Arguments.Value<bool?>("summary_only") ?? (columnsArr.Count > 50);

            string defaultBarType = (request.Arguments.Value<string>("bar_type") ?? string.Empty).Trim();
            var barTable = request.Arguments["bar_table"] as JObject;
            bool autoClassify = request.Arguments.Value<bool?>("auto_classify") ?? false;
            string defaultPartition = (request.Arguments.Value<string>("partition") ?? string.Empty).Trim();
            string defaultComments = (request.Arguments.Value<string>("comments") ?? string.Empty).Trim();
            double defaultCoverMm = request.Arguments.Value<double?>("cover_mm") ?? 40.0;
            double defaultStirrupMm = request.Arguments.Value<double?>("stirrup_diameter_mm") ?? 10.0;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            // Optional spatial auto-classification (T03 -> T06): A = on foundation, B = column above, C = top story
            var onFoundationIds = new HashSet<long>();
            var hasColumnAboveIds = new HashSet<long>();
            if (autoClassify)
            {
                var allCols = CollectCategoryBoxes(doc, BuiltInCategory.OST_StructuralColumns);
                var allFound = CollectCategoryBoxes(doc, BuiltInCategory.OST_StructuralFoundation);
                var onFound = SpatialRelateKit.Evaluate(allCols, allFound, "on_top_of", xyTolMm: 50, zTolMm: 100);
                foreach (var p in onFound.Pairs) onFoundationIds.Add(p.Source.Id);
                var stacked = SpatialRelateKit.Evaluate(allCols, allCols, "on_top_of", xyTolMm: 50, zTolMm: 100);
                // If upper rests on lower, then lower (Target) has a column above it
                foreach (var p in stacked.Pairs) hasColumnAboveIds.Add(p.Target.Id);
            }

            var loadedBarTypes = new FilteredElementCollector(doc)
                .OfClass(typeof(RebarBarType))
                .Cast<RebarBarType>()
                .ToList();
            var barTypeNames = loadedBarTypes.Select(b => b.Name).ToList();

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Column Rebar Batch ({columnsArr.Count} column(s))",
                dryRun,
                d =>
                {
                    var results = new JArray();
                    var errors = new JArray();
                    int totalSets = 0;
                    int totalBars = 0;
                    double totalKg = 0.0;
                    var countsByCase = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var kgByCase = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

                    foreach (var item in columnsArr.OfType<JObject>())
                    {
                        var host = RevitElementKit.ResolveElement(d, item["host_id"]);
                        if (host == null)
                        {
                            errors.Add(new JObject { ["host_id"] = item["host_id"], ["error"] = "Column host element not found." });
                            continue;
                        }

                        long hostId = IdCompat.ToInt64(host.Id);
                        string reqBarType = (item.Value<string>("bar_type") ?? defaultBarType).Trim();
                        var match = RebarBarTypeMatcher.MatchExact(reqBarType, barTypeNames);
                        if (!match.Ok)
                        {
                            var errObj = new JObject
                            {
                                ["host_id"] = hostId,
                                ["requested_bar_type"] = reqBarType,
                                ["error"] = match.ErrorMessage ?? "Invalid bar_type."
                            };
                            if (!string.IsNullOrEmpty(match.DidYouMean))
                                errObj["did_you_mean"] = match.DidYouMean;
                            errors.Add(errObj);
                            continue;
                        }

                        var barType = loadedBarTypes.First(b => string.Equals(b.Name.Trim(), match.MatchedName, StringComparison.OrdinalIgnoreCase));
                        double barDiaMm = GetBarDiameterMm(barType);

                        if (!TryExtractColumnGeometry(d, host, out double cxMm, out double cyMm, out double wxMm, out double dyMm, out double rotRad, out double zBotMm, out double zTopMm, out string geomErr))
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = geomErr });
                            continue;
                        }

                        string? casePreset = item.Value<string>("case_preset");
                        if (string.IsNullOrWhiteSpace(casePreset) && autoClassify &&
                            string.IsNullOrWhiteSpace(item.Value<string>("bottom_mode")) &&
                            string.IsNullOrWhiteSpace(item.Value<string>("top_mode")))
                        {
                            if (onFoundationIds.Contains(hostId)) casePreset = "A";
                            else if (hasColumnAboveIds.Contains(hostId)) casePreset = "B";
                            else casePreset = "C";
                        }

                        var tableEntry = barTable?[barType.Name] as JObject ?? barTable?[reqBarType] as JObject;
                        double tblLe = tableEntry?.Value<double?>("le_mm") ?? 0.0;
                        double tblLdg = tableEntry?.Value<double?>("ldg_mm") ?? 0.0;
                        double tblHook = tableEntry?.Value<double?>("hook_mm") ?? 300.0;

                        var spec = new ColumnRebarLayoutKit.ColumnBarSpec
                        {
                            CenterXMm = cxMm,
                            CenterYMm = cyMm,
                            WidthXMm = wxMm,
                            DepthYMm = dyMm,
                            RotationRad = rotRad,
                            BottomZMm = zBotMm,
                            TopZMm = zTopMm,
                            CountX = item.Value<int?>("count_x") ?? 2,
                            CountY = item.Value<int?>("count_y") ?? 2,
                            CoverMm = item.Value<double?>("cover_mm") ?? defaultCoverMm,
                            StirrupDiameterMm = item.Value<double?>("stirrup_diameter_mm") ?? defaultStirrupMm,
                            BarDiameterMm = barDiaMm,
                            CasePreset = casePreset,
                            BottomMode = item.Value<string>("bottom_mode"),
                            TopMode = item.Value<string>("top_mode"),
                            BottomExtensionMm = item.Value<double?>("bottom_extension_mm") ?? (string.Equals(casePreset, "A", StringComparison.OrdinalIgnoreCase) ? tblLdg : 0.0),
                            BottomHookLengthMm = item.Value<double?>("bottom_hook_length_mm") ?? tblHook,
                            TopExtensionMm = item.Value<double?>("top_extension_mm") ?? ((string.Equals(casePreset, "A", StringComparison.OrdinalIgnoreCase) || string.Equals(casePreset, "B", StringComparison.OrdinalIgnoreCase)) ? tblLe : 0.0),
                            TopHookLengthMm = item.Value<double?>("top_hook_length_mm") ?? tblHook,
                            BottomHookDirection = item.Value<string>("bottom_hook_direction") ?? "outward",
                            TopHookDirection = item.Value<string>("top_hook_direction") ?? "inward"
                        };

                        List<ColumnRebarLayoutKit.RebarPathSpec> barPaths;
                        try
                        {
                            barPaths = ColumnRebarLayoutKit.ComputeLongitudinalBars(spec);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = ex.Message });
                            continue;
                        }

                        var createdIds = new JArray();
                        double colKg = 0.0;
                        int colBars = 0;

                        foreach (var bp in barPaths)
                        {
                            var curves = new List<Curve>();
                            for (int i = 0; i < bp.PointsMm.Count - 1; i++)
                            {
                                var p1 = new XYZ(UnitKit.MmToFeet(bp.PointsMm[i].X), UnitKit.MmToFeet(bp.PointsMm[i].Y), UnitKit.MmToFeet(bp.PointsMm[i].Z));
                                var p2 = new XYZ(UnitKit.MmToFeet(bp.PointsMm[i + 1].X), UnitKit.MmToFeet(bp.PointsMm[i + 1].Y), UnitKit.MmToFeet(bp.PointsMm[i + 1].Z));
                                if (p1.DistanceTo(p2) > 1e-4) curves.Add(Line.CreateBound(p1, p2));
                            }
                            if (curves.Count == 0) continue;

                            var normal = new XYZ(bp.NormalX, bp.NormalY, bp.NormalZ);
                            if (normal.GetLength() < 1e-6) normal = XYZ.BasisX;
                            else normal = normal.Normalize();

                            try
                            {
#if REVIT2027
                                var rebar = Rebar.CreateFromCurves(d, RebarStyle.Standard, barType, host, normal, curves, new BarTerminationsData(d), true, true);
#else
                                var rebar = Rebar.CreateFromCurves(d, RebarStyle.Standard, barType, null, null, host, normal, curves, RebarHookOrientation.Right, RebarHookOrientation.Right, true, true);
#endif
                                if (rebar != null)
                                {
                                    string partVal = (item.Value<string>("partition") ?? defaultPartition).Trim();
                                    string commVal = (item.Value<string>("comments") ?? defaultComments).Trim();
                                    if (!string.IsNullOrEmpty(partVal))
                                    {
                                        var pPart = rebar.get_Parameter(BuiltInParameter.NUMBER_PARTITION_PARAM);
                                        if (pPart != null && !pPart.IsReadOnly) pPart.Set(partVal);
                                    }
                                    if (!string.IsNullOrEmpty(commVal))
                                    {
                                        var pComm = rebar.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                                        if (pComm != null && !pComm.IsReadOnly) pComm.Set(commVal);
                                    }
                                    createdIds.Add(IdCompat.ToInt64(rebar.Id));
                                    colBars += rebar.Quantity;
                                    colKg += QueryStructureCommand.EstimateRebarKg(d, rebar);
                                    totalSets++;
                                }
                            }
                            catch (Exception ex)
                            {
                                errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Rebar creation failed: " + ex.Message });
                            }
                        }

                        totalBars += colBars;
                        totalKg += colKg;
                        string caseKey = string.IsNullOrWhiteSpace(casePreset) ? "custom" : casePreset!.Trim().ToUpperInvariant();
                        countsByCase[caseKey] = countsByCase.TryGetValue(caseKey, out int cc) ? cc + 1 : 1;
                        kgByCase[caseKey] = (kgByCase.TryGetValue(caseKey, out double ck) ? ck : 0.0) + colKg;
                        ColumnRebarLayoutKit.ResolveModes(spec, out string resolvedBot, out string resolvedTop);

                        results.Add(new JObject
                        {
                            ["host_id"] = hostId,
                            ["case"] = caseKey,
                            ["bar_type"] = barType.Name,
                            ["bottom_mode"] = resolvedBot,
                            ["top_mode"] = resolvedTop,
                            ["bars_created"] = colBars,
                            ["rebar_ids"] = createdIds,
                            ["weight_kg"] = Math.Round(colKg, 2)
                        });
                    }

                    var kgByCaseObj = new JObject();
                    foreach (var kv in kgByCase) kgByCaseObj[kv.Key] = Math.Round(kv.Value, 2);

                    string? csvPath = null;
                    if (summaryOnly && results.Count > 0)
                    {
                        csvPath = Path.Combine(ScioPaths.SalidasDir(), $"rebar_column_{DateTime.Now:yyyyMMdd_HHmmss}.csv");
                        var sb = new StringBuilder();
                        sb.AppendLine("host_id,case,bar_type,bottom_mode,top_mode,bars_created,weight_kg");
                        foreach (var r in results.OfType<JObject>())
                        {
                            sb.Append(r.Value<long>("host_id").ToString(CultureInfo.InvariantCulture)).Append(',')
                              .Append(r.Value<string>("case")).Append(',')
                              .Append(r.Value<string>("bar_type")).Append(',')
                              .Append(r.Value<string>("bottom_mode")).Append(',')
                              .Append(r.Value<string>("top_mode")).Append(',')
                              .Append(r.Value<int>("bars_created").ToString(CultureInfo.InvariantCulture)).Append(',')
                              .AppendLine(r.Value<double>("weight_kg").ToString("0.##", CultureInfo.InvariantCulture));
                        }
                        File.WriteAllText(csvPath, sb.ToString(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
                    }

                    var payload = new JObject
                    {
                        ["columns_requested"] = columnsArr.Count,
                        ["columns_processed"] = results.Count,
                        ["error_count"] = errors.Count,
                        ["rebar_sets_created"] = totalSets,
                        ["total_bars"] = totalBars,
                        ["total_weight_kg"] = Math.Round(totalKg, 2),
                        ["counts_by_case"] = JObject.FromObject(countsByCase),
                        ["kg_by_case"] = kgByCaseObj,
                        ["errors"] = new JArray(errors.Take(30))
                    };
                    if (summaryOnly)
                    {
                        payload["summary_only"] = true;
                        if (!string.IsNullOrEmpty(csvPath)) payload["csv_path"] = csvPath;
                    }
                    else
                    {
                        payload["results"] = results;
                    }
                    return payload;
                },
                (d, staged) =>
                {
                    int verified = 0;
                    if (staged["results"] is JArray arr)
                    {
                        foreach (var row in arr.OfType<JObject>())
                        {
                            if (row["rebar_ids"] is JArray rids)
                            {
                                foreach (var idTok in rids)
                                {
                                    if (RevitElementKit.ResolveElement(d, idTok) is Rebar)
                                        verified++;
                                }
                            }
                        }
                    }
                    staged["verified_rebar_sets"] = verified;
                    return staged;
                },
                $"Processed longitudinal rebar for {columnsArr.Count} column(s).");
        }

        private static JArray BuildColumnsFromFilter(Document doc, JObject filter, int defaultCountX, int defaultCountY)
        {
            var arr = new JArray();
            if (filter["host_ids"] is JArray explicitIds && explicitIds.Count > 0)
            {
                foreach (var idTok in explicitIds)
                    arr.Add(new JObject { ["host_id"] = idTok, ["count_x"] = defaultCountX, ["count_y"] = defaultCountY });
                return arr;
            }

            string levelFilter = (filter.Value<string>("level") ?? string.Empty).Trim();
            string famFilter = (filter.Value<string>("family") ?? string.Empty).Trim();
            string typeFilter = (filter.Value<string>("type") ?? string.Empty).Trim();
            string paramName = (filter.Value<string>("param_name") ?? string.Empty).Trim();
            string paramVal = (filter.Value<string>("param_value") ?? string.Empty).Trim();

            foreach (var el in new FilteredElementCollector(doc).OfCategory(BuiltInCategory.OST_StructuralColumns).WhereElementIsNotElementType())
            {
                if (!string.IsNullOrEmpty(levelFilter))
                {
                    string lvlName = (el.LevelId != null && el.LevelId != ElementId.InvalidElementId)
                        ? (doc.GetElement(el.LevelId)?.Name ?? string.Empty)
                        : string.Empty;
                    if (!string.Equals(lvlName, levelFilter, StringComparison.OrdinalIgnoreCase)) continue;
                }
                if (!string.IsNullOrEmpty(famFilter) || !string.IsNullOrEmpty(typeFilter))
                {
                    var et = doc.GetElement(el.GetTypeId()) as ElementType;
                    if (!string.IsNullOrEmpty(famFilter) && (et?.FamilyName ?? string.Empty).IndexOf(famFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                    if (!string.IsNullOrEmpty(typeFilter) && (et?.Name ?? el.Name ?? string.Empty).IndexOf(typeFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }
                if (!string.IsNullOrEmpty(paramName))
                {
                    var p = RevitElementKit.FindParameter(el, paramName, includeType: true);
                    if (p == null) continue;
                    if (!string.IsNullOrEmpty(paramVal) && RevitElementKit.ReadParameterDisplay(p).IndexOf(paramVal, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;
                }
                arr.Add(new JObject
                {
                    ["host_id"] = IdCompat.ToInt64(el.Id),
                    ["count_x"] = defaultCountX,
                    ["count_y"] = defaultCountY
                });
            }
            return arr;
        }

        private static List<SpatialRelateKit.SpatialBox> CollectCategoryBoxes(Document doc, BuiltInCategory bic)
        {
            var list = new List<SpatialRelateKit.SpatialBox>();
            foreach (var el in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
            {
                var bb = el.get_BoundingBox(null);
                if (bb == null) continue;
                list.Add(new SpatialRelateKit.SpatialBox
                {
                    Id = IdCompat.ToInt64(el.Id),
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

        private static double GetBarDiameterMm(RebarBarType barType)
        {
            try
            {
                return UnitKit.FeetToMm(barType.BarModelDiameter);
            }
            catch
            {
                return 16.0;
            }
        }

        private static bool TryExtractColumnGeometry(
            Document doc,
            Element host,
            out double centerXMm,
            out double centerYMm,
            out double widthXMm,
            out double depthYMm,
            out double rotRad,
            out double zBotMm,
            out double zTopMm,
            out string error)
        {
            centerXMm = centerYMm = widthXMm = depthYMm = rotRad = zBotMm = zTopMm = 0.0;
            error = string.Empty;

            var bb = host.get_BoundingBox(null);
            if (bb == null)
            {
                error = "Column has no 3D bounding box.";
                return false;
            }

            zBotMm = UnitKit.FeetToMm(bb.Min.Z);
            zTopMm = UnitKit.FeetToMm(bb.Max.Z);

            if (host.Location is LocationPoint lp)
            {
                centerXMm = UnitKit.FeetToMm(lp.Point.X);
                centerYMm = UnitKit.FeetToMm(lp.Point.Y);
                rotRad = lp.Rotation;
            }
            else
            {
                centerXMm = UnitKit.FeetToMm(0.5 * (bb.Min.X + bb.Max.X));
                centerYMm = UnitKit.FeetToMm(0.5 * (bb.Min.Y + bb.Max.Y));
                rotRad = 0.0;
            }

            // Try reading b/h type parameters first for accurate rotated column dimensions, fallback to bbox
            double? bFt = TryReadDoubleParam(doc, host, "b", "Width", "Ancho");
            double? hFt = TryReadDoubleParam(doc, host, "h", "Depth", "Profundidad", "Largo");
            if (bFt.HasValue && hFt.HasValue && bFt.Value > 0.05 && hFt.Value > 0.05)
            {
                widthXMm = UnitKit.FeetToMm(bFt.Value);
                depthYMm = UnitKit.FeetToMm(hFt.Value);
            }
            else
            {
                widthXMm = UnitKit.FeetToMm(bb.Max.X - bb.Min.X);
                depthYMm = UnitKit.FeetToMm(bb.Max.Y - bb.Min.Y);
                rotRad = 0.0;
            }

            if (widthXMm < 100.0 || depthYMm < 100.0 || zTopMm - zBotMm < 100.0)
            {
                error = $"Degenerate column dimensions ({widthXMm:0}x{depthYMm:0}x{(zTopMm - zBotMm):0} mm).";
                return false;
            }
            return true;
        }

        private static double? TryReadDoubleParam(Document doc, Element el, params string[] names)
        {
            foreach (string n in names)
            {
                var p = RevitElementKit.FindParameter(el, n, includeType: true);
                if (p != null && p.StorageType == StorageType.Double)
                {
                    double v = p.AsDouble();
                    if (v > 0) return v;
                }
            }
            return null;
        }
    }
}
