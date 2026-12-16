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

        [ScioParam("stirrup_bar_type", "Optional RebarBarType name to also generate 3-zone closed column stirrups (end confinement + center) in local axes (T57).")]
        public string StirrupBarType { get; set; } = string.Empty;

        [ScioParam("stirrups_only", "When true (with stirrup_bar_type set), creates only column stirrups without longitudinal bars (T57).")]
        public bool StirrupsOnly { get; set; } = false;

        [ScioParam("confinement_length_mm", "Length of bottom and top stirrup confinement zones in mm (default 600; T57).")]
        public double ConfinementLengthMm { get; set; } = 600.0;

        [ScioParam("stirrup_spacing_ends_mm", "Stirrup spacing in confinement zones in mm (default 100; T57).")]
        public double StirrupSpacingEndsMm { get; set; } = 100.0;

        [ScioParam("stirrup_spacing_center_mm", "Stirrup spacing in central zone in mm (default 200; T57).")]
        public double StirrupSpacingCenterMm { get; set; } = 200.0;

        [ScioParam("group_by_face", "When true (default), groups identical longitudinal bars per column face into 1 multi-bar set instead of 1 set per bar (T55).")]
        public bool GroupByFace { get; set; } = true;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        [ScioParam("batch_size", "Maximum columns to process per call (default 25, 0 = unlimited). Use 'offset' to advance across batches without blocking Revit (T46).")]
        public int BatchSize { get; set; } = 25;

        [ScioParam("offset", "Zero-based starting index into the candidate columns list for batched execution (T46).")]
        public int Offset { get; set; } = 0;

        [ScioParam("max_seconds_per_batch", "Soft time limit in seconds per batch call (default 25 s) so Revit stays responsive (T46).")]
        public double MaxSecondsPerBatch { get; set; } = 25.0;

        [ScioParam("skip_if_armed", "When true (default), skips host columns that already have a Rebar set matching 'comments' (or any Rebar if comments is empty) (T47).")]
        public bool SkipIfArmed { get; set; } = true;

        [ScioParam("skip_duplicate_hosts", "When true (default), detects and skips duplicate host columns sharing the same type and bbox within duplicate_tol_mm (T47).")]
        public bool SkipDuplicateHosts { get; set; } = true;

        [ScioParam("duplicate_tol_mm", "Bounding-box tolerance in mm for duplicate host detection (default 5 mm; T47).")]
        public double DuplicateTolMm { get; set; } = 5.0;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarColumnCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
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

            int batchSize = request.Arguments.Value<int?>("batch_size") ?? 25;
            int offset = Math.Max(0, request.Arguments.Value<int?>("offset") ?? 0);
            double maxSec = Math.Max(2.0, request.Arguments.Value<double?>("max_seconds_per_batch") ?? 25.0);
            bool skipIfArmed = request.Arguments.Value<bool?>("skip_if_armed") ?? true;
            bool skipDupHosts = request.Arguments.Value<bool?>("skip_duplicate_hosts") ?? true;
            double dupTolMm = Math.Max(0.5, request.Arguments.Value<double?>("duplicate_tol_mm") ?? 5.0);

            string defaultBarType = (request.Arguments.Value<string>("bar_type") ?? string.Empty).Trim();
            var barTable = request.Arguments["bar_table"] as JObject;
            bool autoClassify = request.Arguments.Value<bool?>("auto_classify") ?? false;
            string defaultPartition = (request.Arguments.Value<string>("partition") ?? string.Empty).Trim();
            string defaultComments = (request.Arguments.Value<string>("comments") ?? string.Empty).Trim();
            double defaultCoverMm = request.Arguments.Value<double?>("cover_mm") ?? 40.0;
            double defaultStirrupMm = request.Arguments.Value<double?>("stirrup_diameter_mm") ?? 10.0;
            string stirrupBarTypeName = (request.Arguments.Value<string>("stirrup_bar_type") ?? string.Empty).Trim();
            RebarBarType? stirrupBarType = string.IsNullOrEmpty(stirrupBarTypeName) ? null : RebarGuardKit.ResolveBarType(doc, stirrupBarTypeName);
            bool stirrupsOnly = request.Arguments.Value<bool?>("stirrups_only") ?? false;
            double confLenFt = UnitKit.MmToFeet(Math.Max(0.0, request.Arguments.Value<double?>("confinement_length_mm") ?? 600.0));
            double spEndsFt = UnitKit.MmToFeet(Math.Max(25.0, request.Arguments.Value<double?>("stirrup_spacing_ends_mm") ?? 100.0));
            double spCenterFt = UnitKit.MmToFeet(Math.Max(25.0, request.Arguments.Value<double?>("stirrup_spacing_center_mm") ?? 200.0));
            bool groupByFace = request.Arguments.Value<bool?>("group_by_face") ?? true;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            // T47: Pre-compute duplicate hosts and already-armed hosts once across the full candidate list
            var allSpecs = columnsArr.OfType<JObject>().ToList();
            var allCandidateHostIds = allSpecs
                .Select(s => s.Value<long?>("host_id") ?? 0L)
                .Where(id => id > 0)
                .ToList();

            var duplicateHostIds = skipDupHosts
                ? RebarGuardKit.DetectDuplicateHostIds(doc, allCandidateHostIds, dupTolMm, out var duplicatePairs)
                : new HashSet<long>();
            var armedHostIds = skipIfArmed
                ? RebarGuardKit.CollectArmedHostIds(doc, defaultComments)
                : new HashSet<long>();

            int totalCandidates = allSpecs.Count;
            int effectiveCount = batchSize > 0 ? Math.Min(batchSize, Math.Max(0, totalCandidates - offset)) : Math.Max(0, totalCandidates - offset);
            var batchSpecs = allSpecs.Skip(offset).Take(effectiveCount).ToList();
            bool summaryOnly = request.Arguments.Value<bool?>("summary_only") ?? (batchSpecs.Count > 50);

            // P18: Fast O(N) 2D spatial-grid auto-classification (A = on foundation, B = column above, C = top story)
            var onFoundationIds = new HashSet<long>();
            var hasColumnAboveIds = new HashSet<long>();
            if (autoClassify)
            {
                RebarGuardKit.ClassifyColumnsFastGrid(doc, out onFoundationIds, out hasColumnAboveIds);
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
                    var skippedArmed = new JArray();
                    var skippedDups = new JArray();
                    int totalSets = 0;
                    int totalBars = 0;
                    double totalKg = 0.0;
                    int itemsVisited = 0;
                    bool timedOut = false;
                    var countsByCase = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                    var kgByCase = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);

                    foreach (var item in batchSpecs)
                    {
                        if (itemsVisited > 0 && sw.Elapsed.TotalSeconds >= maxSec)
                        {
                            timedOut = true;
                            break;
                        }
                        itemsVisited++;

                        var host = RevitElementKit.ResolveElement(d, item["host_id"]);
                        if (host == null)
                        {
                            errors.Add(new JObject { ["host_id"] = item["host_id"], ["error"] = "Column host element not found." });
                            continue;
                        }

                        long hostId = IdCompat.ToInt64(host.Id);
                        if (skipDupHosts && duplicateHostIds.Contains(hostId))
                        {
                            skippedDups.Add(hostId);
                            continue;
                        }
                        if (skipIfArmed && armedHostIds.Contains(hostId))
                        {
                            skippedArmed.Add(hostId);
                            continue;
                        }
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
                            // T51: Respect top-level count_x / count_y defaults when columns:[...] items omit them
                            CountX = item.Value<int?>("count_x") ?? defaultCountX,
                            CountY = item.Value<int?>("count_y") ?? defaultCountY,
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

                        string partVal = (item.Value<string>("partition") ?? defaultPartition).Trim();
                        string commVal = (item.Value<string>("comments") ?? defaultComments).Trim();

                        // Longitudinal bars (unless stirrups_only=true)
                        if (!stirrupsOnly)
                        {
                            // T55: Optionally group straight-top/bottom identical face bars into 1 multi-bar set per face
                            bool canGroupByFace = groupByFace && barPaths.Count >= 4 &&
                                barPaths.All(bp => bp.PointsMm.Count == 2);

                            if (canGroupByFace)
                            {
                                // Group vertical straight bars by Y-face (2 sets of CountX) + interior side bars if CountY > 2
                                double cosR = Math.Cos(rotRad), sinR = Math.Sin(rotRad);
                                XYZ axX = new XYZ(cosR, sinR, 0.0);
                                XYZ axY = new XYZ(-sinR, cosR, 0.0);
                                double insetMm = spec.CoverMm + spec.StirrupDiameterMm + 0.5 * barDiaMm;
                                double clearXFt = UnitKit.MmToFeet(Math.Max(20.0, wxMm - 2.0 * insetMm));
                                double clearYFt = UnitKit.MmToFeet(Math.Max(20.0, dyMm - 2.0 * insetMm));
                                double z0Ft = UnitKit.MmToFeet(barPaths[0].PointsMm[0].Z);
                                double z1Ft = UnitKit.MmToFeet(barPaths[0].PointsMm[1].Z);
                                XYZ cBase = new XYZ(UnitKit.MmToFeet(cxMm), UnitKit.MmToFeet(cyMm), z0Ft);

                                // South & North faces (each with CountX bars distributed along axX)
                                foreach (double sy in new[] { -0.5 * clearYFt, +0.5 * clearYFt })
                                {
                                    XYZ startPt = cBase + axY * sy - axX * (0.5 * clearXFt);
                                    var curves = new List<Curve> { Line.CreateBound(startPt, new XYZ(startPt.X, startPt.Y, z1Ft)) };
                                    try
                                    {
                                        var rb = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, axX, curves);
                                        if (rb != null)
                                        {
                                            RebarGuardKit.ApplyLayoutAndMetadata(rb, spec.CountX, null, clearXFt, true, partVal, commVal);
                                            createdIds.Add(IdCompat.ToInt64(rb.Id));
                                            int q = Math.Max(spec.CountX, rb.Quantity);
                                            colBars += q;
                                            colKg += RebarGuardKit.EstimateRebarWeightKg(d, rb, curves, barType, q);
                                            totalSets++;
                                        }
                                    }
                                    catch (Exception ex) { errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Face rebar failed: " + ex.Message }); }
                                }
                                // Interior Y-side bars when CountY > 2
                                if (spec.CountY > 2)
                                {
                                    int innerCount = spec.CountY - 2;
                                    double stepY = clearYFt / (spec.CountY - 1);
                                    double innerSpan = stepY * Math.Max(1, innerCount - 1);
                                    foreach (double sx in new[] { -0.5 * clearXFt, +0.5 * clearXFt })
                                    {
                                        XYZ startPt = cBase + axX * sx + axY * (-0.5 * clearYFt + stepY);
                                        var curves = new List<Curve> { Line.CreateBound(startPt, new XYZ(startPt.X, startPt.Y, z1Ft)) };
                                        try
                                        {
                                            var rb = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, axY, curves);
                                            if (rb != null)
                                            {
                                                RebarGuardKit.ApplyLayoutAndMetadata(rb, innerCount > 1 ? innerCount : (int?)null, null, innerSpan, true, partVal, commVal);
                                                createdIds.Add(IdCompat.ToInt64(rb.Id));
                                                int q = Math.Max(innerCount, rb.Quantity);
                                                colBars += q;
                                                colKg += RebarGuardKit.EstimateRebarWeightKg(d, rb, curves, barType, q);
                                                totalSets++;
                                            }
                                        }
                                        catch (Exception ex) { errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Side rebar failed: " + ex.Message }); }
                                    }
                                }
                            }
                            else
                            {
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
                                        var rebar = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, normal, curves);
                                        if (rebar != null)
                                        {
                                            RebarGuardKit.ApplyLayoutAndMetadata(rebar, null, null, 0.0, true, partVal, commVal);
                                            createdIds.Add(IdCompat.ToInt64(rebar.Id));
                                            colBars += rebar.Quantity;
                                            colKg += RebarGuardKit.EstimateRebarWeightKg(d, rebar, curves, barType, rebar.Quantity);
                                            totalSets++;
                                        }
                                    }
                                    catch (Exception ex)
                                    {
                                        errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Rebar creation failed: " + ex.Message });
                                    }
                                }
                            }
                        }

                        // T57: Optional 3-zone closed column stirrups (bottom confinement, center, top confinement) in local axes
                        if (stirrupBarType != null)
                        {
                            double stDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(stirrupBarType));
                            double covFt = UnitKit.MmToFeet(spec.CoverMm);
                            double halfX = UnitKit.MmToFeet(0.5 * wxMm) - covFt - 0.5 * stDiaFt;
                            double halfY = UnitKit.MmToFeet(0.5 * dyMm) - covFt - 0.5 * stDiaFt;
                            double zB = UnitKit.MmToFeet(zBotMm) + covFt;
                            double zT = UnitKit.MmToFeet(zTopMm) - covFt;
                            double clearH = zT - zB;

                            if (halfX > 0.02 && halfY > 0.02 && clearH > 0.1)
                            {
                                double cosR = Math.Cos(rotRad), sinR = Math.Sin(rotRad);
                                XYZ axX = new XYZ(cosR, sinR, 0.0);
                                XYZ axY = new XYZ(-sinR, cosR, 0.0);
                                XYZ cXY = new XYZ(UnitKit.MmToFeet(cxMm), UnitKit.MmToFeet(cyMm), 0.0);

                                double zZone = Math.Min(confLenFt, clearH * 0.35);
                                double zCenter = Math.Max(0.0, clearH - 2.0 * zZone);

                                var zones = new List<(double zStart, double zLen, double spacing)>
                                {
                                    (zB, zZone, spEndsFt),
                                    (zB + zZone, zCenter, spCenterFt),
                                    (zB + zZone + zCenter, zZone, spEndsFt)
                                };

                                foreach (var (zStart, zLen, spacing) in zones)
                                {
                                    if (zLen <= 0.05) continue;
                                    XYZ o = new XYZ(cXY.X, cXY.Y, zStart);
                                    XYZ c0 = o - axX * halfX - axY * halfY;
                                    XYZ c1 = o + axX * halfX - axY * halfY;
                                    XYZ c2 = o + axX * halfX + axY * halfY;
                                    XYZ c3 = o - axX * halfX + axY * halfY;
                                    var stCurves = new List<Curve>
                                    {
                                        Line.CreateBound(c0, c1),
                                        Line.CreateBound(c1, c2),
                                        Line.CreateBound(c2, c3),
                                        Line.CreateBound(c3, c0)
                                    };
                                    try
                                    {
                                        var stRb = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.StirrupTie, stirrupBarType, host, XYZ.BasisZ, stCurves);
                                        if (stRb != null)
                                        {
                                            int estQty = Math.Max(2, (int)Math.Ceiling(zLen / spacing) + 1);
                                            RebarGuardKit.ApplyLayoutAndMetadata(stRb, null, spacing, zLen, true, partVal, commVal);
                                            createdIds.Add(IdCompat.ToInt64(stRb.Id));
                                            int q = Math.Max(estQty, stRb.Quantity);
                                            colBars += q;
                                            colKg += RebarGuardKit.EstimateRebarWeightKg(d, stRb, stCurves, stirrupBarType, q);
                                            totalSets++;
                                        }
                                    }
                                    catch (Exception ex) { errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Column stirrup failed: " + ex.Message }); }
                                }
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

                    int nextOffset = offset + itemsVisited;
                    int remaining = Math.Max(0, totalCandidates - nextOffset);
                    var payload = new JObject
                    {
                        ["total_candidates"] = totalCandidates,
                        ["batch_offset"] = offset,
                        ["batch_size"] = batchSize,
                        ["items_visited"] = itemsVisited,
                        ["remaining_count"] = remaining,
                        ["next_offset"] = remaining > 0 ? nextOffset : -1,
                        ["completed"] = remaining == 0,
                        ["timed_out"] = timedOut,
                        ["elapsed_ms"] = sw.ElapsedMilliseconds,
                        ["columns_requested"] = batchSpecs.Count,
                        ["columns_processed"] = results.Count,
                        ["skipped_already_armed_count"] = skippedArmed.Count,
                        ["duplicate_hosts_skipped_count"] = skippedDups.Count,
                        ["total_duplicate_hosts_detected"] = duplicateHostIds.Count,
                        ["error_count"] = errors.Count,
                        ["rebar_sets_created"] = totalSets,
                        ["total_bars"] = totalBars,
                        ["total_weight_kg"] = Math.Round(totalKg, 2),
                        ["counts_by_case"] = JObject.FromObject(countsByCase),
                        ["kg_by_case"] = kgByCaseObj,
                        ["errors"] = new JArray(errors.Take(30))
                    };
                    if (skippedArmed.Count > 0) payload["skipped_already_armed_ids"] = new JArray(skippedArmed.Take(50));
                    if (skippedDups.Count > 0) payload["duplicate_hosts_skipped_ids"] = new JArray(skippedDups.Take(50));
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

            // T52: Delegate to RebarGuardKit.FilterHosts (uses type_exact=true by default)
            foreach (var el in RebarGuardKit.FilterHosts(doc, BuiltInCategory.OST_StructuralColumns, filter))
            {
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
