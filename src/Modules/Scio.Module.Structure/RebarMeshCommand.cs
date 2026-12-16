using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Structure
{
    [ScioTool("scio_rebar_mesh", "structure", "Batch-create orthogonal rebar mesh (bottom/top or wall faces) in floors, mat foundations, or structural walls with T46 batching and T47 duplicate/already-armed guards (T44).", ReadOnly = false)]
    public sealed class RebarMeshCommand : IRevitCommand
    {
        [ScioParam("category", "Target host category: 'Floors' (default), 'Structural Foundations', or 'Walls'.")]
        public string CategoryName { get; set; } = "Floors";

        [ScioParam("filter", "Optional host selector: { host_ids?, level?, family?, type?, param_name?, param_value? }.")]
        public JObject? Filter { get; set; }

        [ScioParam("host_ids", "Optional explicit list of slab/wall ElementIds.")]
        public JArray? HostIds { get; set; }

        [ScioParam("bar_type", "RebarBarType name for mesh bars.", Required = true)]
        public string BarType { get; set; } = string.Empty;

        [ScioParam("spacing_x_mm", "Spacing in mm for primary direction bars (default 150).")]
        public double SpacingXMm { get; set; } = 150.0;

        [ScioParam("spacing_y_mm", "Spacing in mm for secondary direction bars (default 150).")]
        public double SpacingYMm { get; set; } = 150.0;

        [ScioParam("layers", "Which mesh layers to create: 'both' (default), 'bottom', or 'top'.", EnumValues = new[] { "both", "bottom", "top" })]
        public string Layers { get; set; } = "both";

        [ScioParam("cover_mm", "Concrete cover in mm (default 40 for slabs/walls, 75 for mat foundations).")]
        public double? CoverMm { get; set; }

        [ScioParam("partition", "Optional Rebar Partition value.")]
        public string Partition { get; set; } = string.Empty;

        [ScioParam("comments", "Optional Comments / rule tag written to created Rebar sets.")]
        public string Comments { get; set; } = string.Empty;

        [ScioParam("batch_size", "Maximum hosts per call (default 25, 0 = unlimited; T46).")]
        public int BatchSize { get; set; } = 25;

        [ScioParam("offset", "Zero-based starting index into matching hosts (T46).")]
        public int Offset { get; set; } = 0;

        [ScioParam("max_seconds_per_batch", "Soft time limit in seconds per call (default 25 s; T46).")]
        public double MaxSecondsPerBatch { get; set; } = 25.0;

        [ScioParam("skip_if_armed", "Skip hosts already containing a Rebar matching 'comments' (default true; T47).")]
        public bool SkipIfArmed { get; set; } = true;

        [ScioParam("skip_duplicate_hosts", "Skip duplicate hosts with same type and bbox within duplicate_tol_mm (default true; T47).")]
        public bool SkipDuplicateHosts { get; set; } = true;

        [ScioParam("duplicate_tol_mm", "Duplicate host bbox tolerance in mm (default 5; T47).")]
        public double DuplicateTolMm { get; set; } = 5.0;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarMeshCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            Document doc = context.RequireActiveDocument(request.TargetDocument);

            string catArg = (request.Arguments.Value<string>("category") ?? "Floors").Trim();
            BuiltInCategory bic = RevitElementKit.ResolveBuiltInCategory(catArg) ?? BuiltInCategory.OST_Floors;
            bool isWall = bic == BuiltInCategory.OST_Walls;

            var filterObj = request.Arguments["filter"] as JObject ?? new JObject();
            if (request.Arguments["host_ids"] is JArray hIds && hIds.Count > 0)
                filterObj["host_ids"] = hIds;

            var allHosts = RebarGuardKit.FilterHosts(doc, bic, filterObj);
            if (allHosts.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_hosts", $"No hosts matched in category '{catArg}'.");

            var barType = RebarGuardKit.ResolveBarType(doc, request.Arguments.Value<string>("bar_type"));
            if (barType == null)
                return ToolResponse.Refusal(request.RequestId, "bar_type_not_found", "Matching bar_type not found.");

            double spXFt = UnitKit.MmToFeet(Math.Max(25.0, request.Arguments.Value<double?>("spacing_x_mm") ?? 150.0));
            double spYFt = UnitKit.MmToFeet(Math.Max(25.0, request.Arguments.Value<double?>("spacing_y_mm") ?? 150.0));
            string layers = (request.Arguments.Value<string>("layers") ?? "both").Trim().ToLowerInvariant();
            double defaultCov = bic == BuiltInCategory.OST_StructuralFoundation ? 75.0 : 40.0;
            double covFt = UnitKit.MmToFeet(Math.Max(10.0, request.Arguments.Value<double?>("cover_mm") ?? defaultCov));
            double diaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(barType));
            string partition = (request.Arguments.Value<string>("partition") ?? string.Empty).Trim();
            string comments = (request.Arguments.Value<string>("comments") ?? string.Empty).Trim();
            int batchSize = request.Arguments.Value<int?>("batch_size") ?? 25;
            int offset = Math.Max(0, request.Arguments.Value<int?>("offset") ?? 0);
            double maxSec = Math.Max(2.0, request.Arguments.Value<double?>("max_seconds_per_batch") ?? 25.0);
            bool skipIfArmed = request.Arguments.Value<bool?>("skip_if_armed") ?? true;
            bool skipDupHosts = request.Arguments.Value<bool?>("skip_duplicate_hosts") ?? true;
            double dupTolMm = Math.Max(0.5, request.Arguments.Value<double?>("duplicate_tol_mm") ?? 5.0);
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            var allIds = allHosts.Select(h => IdCompat.ToInt64(h.Id)).ToList();
            var dupIds = skipDupHosts ? RebarGuardKit.DetectDuplicateHostIds(doc, allIds, dupTolMm, out _) : new HashSet<long>();
            var armedIds = skipIfArmed ? RebarGuardKit.CollectArmedHostIds(doc, comments) : new HashSet<long>();

            int totalCandidates = allHosts.Count;
            int takeCount = batchSize > 0 ? Math.Min(batchSize, Math.Max(0, totalCandidates - offset)) : Math.Max(0, totalCandidates - offset);
            var batchHosts = allHosts.Skip(offset).Take(takeCount).ToList();

            bool doLayer1 = layers == "both" || layers == "bottom";
            bool doLayer2 = layers == "both" || layers == "top";

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Rebar Mesh ({batchHosts.Count} host(s))",
                dryRun,
                d =>
                {
                    var results = new JArray();
                    var errors = new JArray();
                    var skippedArmed = new JArray();
                    var skippedDups = new JArray();
                    int totalSets = 0, totalBars = 0, visited = 0;
                    double totalKg = 0.0;
                    bool timedOut = false;

                    foreach (Element host in batchHosts)
                    {
                        if (visited > 0 && sw.Elapsed.TotalSeconds >= maxSec) { timedOut = true; break; }
                        visited++;
                        long hostId = IdCompat.ToInt64(host.Id);

                        if (skipDupHosts && dupIds.Contains(hostId)) { skippedDups.Add(hostId); continue; }
                        if (skipIfArmed && armedIds.Contains(hostId)) { skippedArmed.Add(hostId); continue; }

                        var bb = host.get_BoundingBox(null);
                        if (bb == null)
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Host bounding box unavailable." });
                            continue;
                        }

                        var createdIds = new JArray();
                        double hostKg = 0.0;
                        int hostBars = 0;

                        try
                        {
                            if (isWall && host is Wall w && w.Location is LocationCurve wlc && wlc.Curve != null)
                            {
                                XYZ p0 = wlc.Curve.GetEndPoint(0);
                                XYZ p1 = wlc.Curve.GetEndPoint(1);
                                XYZ dir = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0.0);
                                if (dir.GetLength() < 1e-5) throw new InvalidOperationException("Degenerate wall curve.");
                                dir = dir.Normalize();
                                XYZ norm = new XYZ(-dir.Y, dir.X, 0.0);
                                double wallLen = wlc.Curve.Length - 2.0 * covFt;
                                double wallH = (bb.Max.Z - bb.Min.Z) - 2.0 * covFt;
                                double halfT = Math.Max(0.05, 0.5 * w.Width - covFt - 0.5 * diaFt);
                                if (wallLen <= 0.05 || wallH <= 0.05) throw new InvalidOperationException("Wall too small for cover.");

                                XYZ midBase = new XYZ(0.5 * (p0.X + p1.X), 0.5 * (p0.Y + p1.Y), bb.Min.Z + covFt);
                                double[] faceSigns = (doLayer1 && doLayer2) ? new[] { -1.0, +1.0 } : (doLayer1 ? new[] { -1.0 } : new[] { +1.0 });
                                foreach (double sgn in faceSigns)
                                {
                                    XYZ faceBase = midBase + norm * (sgn * halfT);
                                    // Vertical bars along Z, distributed along wall dir
                                    XYZ vStart = faceBase - dir * (0.5 * wallLen);
                                    var vRebar = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, dir,
                                        new List<Curve> { Line.CreateBound(vStart, vStart + new XYZ(0, 0, wallH)) });
                                    if (vRebar != null)
                                    {
                                        RebarGuardKit.ApplyLayoutAndMetadata(vRebar, null, spXFt, wallLen, true, partition, comments);
                                        createdIds.Add(IdCompat.ToInt64(vRebar.Id)); hostBars += vRebar.Quantity; hostKg += QueryStructureCommand.EstimateRebarKg(d, vRebar); totalSets++;
                                    }

                                    // Horizontal bars along wall dir, distributed along Z
                                    XYZ hA = faceBase - dir * (0.5 * wallLen) + norm * (sgn * -diaFt);
                                    XYZ hB = faceBase + dir * (0.5 * wallLen) + norm * (sgn * -diaFt);
                                    var hRebar = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, XYZ.BasisZ,
                                        new List<Curve> { Line.CreateBound(hA, hB) });
                                    if (hRebar != null)
                                    {
                                        RebarGuardKit.ApplyLayoutAndMetadata(hRebar, null, spYFt, wallH, true, partition, comments);
                                        createdIds.Add(IdCompat.ToInt64(hRebar.Id)); hostBars += hRebar.Quantity; hostKg += QueryStructureCommand.EstimateRebarKg(d, hRebar); totalSets++;
                                    }
                                }
                            }
                            else
                            {
                                // Slab / Floor / Mat Foundation horizontal mesh (T50 solid bounds + T60 cover guard)
                                RebarGuardKit.TryGetSolidWorldBounds(host, out double sMinX, out double sMinY, out double sMinZ, out double sMaxX, out double sMaxY, out double sMaxZ);
                                double thickFt = sMaxZ - sMinZ;
                                double effCovZ = covFt;
                                if (doLayer1 && doLayer2 && thickFt < 2.0 * covFt + 4.0 * diaFt)
                                    effCovZ = Math.Max(UnitKit.MmToFeet(20.0), 0.2 * thickFt);

                                double clearX = (sMaxX - sMinX) - 2.0 * covFt;
                                double clearY = (sMaxY - sMinY) - 2.0 * covFt;
                                if (clearX <= 0.05 || clearY <= 0.05) throw new InvalidOperationException($"Slab XY ({Math.Round(UnitKit.FeetToMm(sMaxX - sMinX))}x{Math.Round(UnitKit.FeetToMm(sMaxY - sMinY))} mm) too small for cover.");

                                double x0 = sMinX + covFt;
                                double x1 = sMaxX - covFt;
                                double y0 = sMinY + covFt;
                                double y1 = sMaxY - covFt;
                                int estQtyY = Math.Max(2, (int)Math.Ceiling(clearY / spXFt) + 1);
                                int estQtyX = Math.Max(2, (int)Math.Ceiling(clearX / spYFt) + 1);

                                if (doLayer1)
                                {
                                    double z1 = sMinZ + effCovZ + 0.5 * diaFt;
                                    var c1 = new List<Curve> { Line.CreateBound(new XYZ(x0, y0, z1), new XYZ(x1, y0, z1)) };
                                    var r1 = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, XYZ.BasisY, c1);
                                    if (r1 != null) { RebarGuardKit.ApplyLayoutAndMetadata(r1, null, spXFt, clearY, true, partition, comments); createdIds.Add(IdCompat.ToInt64(r1.Id)); int q = Math.Max(estQtyY, r1.Quantity); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, r1, c1, barType, q); totalSets++; }

                                    double z2 = z1 + diaFt;
                                    var c2 = new List<Curve> { Line.CreateBound(new XYZ(x0, y0, z2), new XYZ(x0, y1, z2)) };
                                    var r2 = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, XYZ.BasisX, c2);
                                    if (r2 != null) { RebarGuardKit.ApplyLayoutAndMetadata(r2, null, spYFt, clearX, true, partition, comments); createdIds.Add(IdCompat.ToInt64(r2.Id)); int q = Math.Max(estQtyX, r2.Quantity); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, r2, c2, barType, q); totalSets++; }
                                }
                                if (doLayer2)
                                {
                                    double z1 = sMaxZ - effCovZ - 0.5 * diaFt;
                                    var c1 = new List<Curve> { Line.CreateBound(new XYZ(x0, y0, z1), new XYZ(x1, y0, z1)) };
                                    var r1 = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, XYZ.BasisY, c1);
                                    if (r1 != null) { RebarGuardKit.ApplyLayoutAndMetadata(r1, null, spXFt, clearY, true, partition, comments); createdIds.Add(IdCompat.ToInt64(r1.Id)); int q = Math.Max(estQtyY, r1.Quantity); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, r1, c1, barType, q); totalSets++; }

                                    double z2 = z1 - diaFt;
                                    var c2 = new List<Curve> { Line.CreateBound(new XYZ(x0, y0, z2), new XYZ(x0, y1, z2)) };
                                    var r2 = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, barType, host, XYZ.BasisX, c2);
                                    if (r2 != null) { RebarGuardKit.ApplyLayoutAndMetadata(r2, null, spYFt, clearX, true, partition, comments); createdIds.Add(IdCompat.ToInt64(r2.Id)); int q = Math.Max(estQtyX, r2.Quantity); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, r2, c2, barType, q); totalSets++; }
                                }
                                if (createdIds.Count == 0)
                                    throw new InvalidOperationException($"Revit returned 0 Rebar sets for slab host {hostId} (thickness={Math.Round(UnitKit.FeetToMm(thickFt))} mm). Verify host is Structural and supports rebar.");
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = ex.Message });
                            continue;
                        }

                        totalBars += hostBars;
                        totalKg += hostKg;
                        results.Add(new JObject
                        {
                            ["host_id"] = hostId,
                            ["bars_created"] = hostBars,
                            ["rebar_ids"] = createdIds,
                            ["weight_kg"] = Math.Round(hostKg, 2)
                        });
                    }

                    int nextOffset = offset + visited;
                    int remaining = Math.Max(0, totalCandidates - nextOffset);
                    return new JObject
                    {
                        ["category"] = catArg,
                        ["total_candidates"] = totalCandidates,
                        ["batch_offset"] = offset,
                        ["batch_size"] = batchSize,
                        ["items_visited"] = visited,
                        ["remaining_count"] = remaining,
                        ["next_offset"] = remaining > 0 ? nextOffset : -1,
                        ["completed"] = remaining == 0,
                        ["timed_out"] = timedOut,
                        ["elapsed_ms"] = sw.ElapsedMilliseconds,
                        ["hosts_processed"] = results.Count,
                        ["skipped_already_armed_count"] = skippedArmed.Count,
                        ["duplicate_hosts_skipped_count"] = skippedDups.Count,
                        ["total_duplicate_hosts_detected"] = dupIds.Count,
                        ["rebar_sets_created"] = totalSets,
                        ["total_bars"] = totalBars,
                        ["total_weight_kg"] = Math.Round(totalKg, 2),
                        ["error_count"] = errors.Count,
                        ["results"] = results.Count <= 50 ? results : new JArray(results.Take(50)),
                        ["errors"] = new JArray(errors.Take(30))
                    };
                },
                (d, staged) => staged,
                $"Processed rebar mesh for {batchHosts.Count} host(s).");
        }
    }
}
