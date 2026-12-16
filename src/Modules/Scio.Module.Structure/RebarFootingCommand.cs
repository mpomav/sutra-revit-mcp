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
    /*
     *        |  COL  |
     *    +---+-------+---+
     *    |  |=========|  |  <- malla inferior con ganchos a 90 deg
     *    +---------------+
     *    "Ejes locales mandan; el bbox rotado engaña." — Marco
     */
    [ScioTool("scio_rebar_footing", "structure", "Batch-create bottom (and optional top) rebar mats in structural footings/foundations along each family's local axes (GetTransform), reading Width/Length parameters, hooks, and concrete covers. Includes T46 batching and T47 skip_if_armed / duplicate-host guards (T42).", ReadOnly = false)]
    public sealed class RebarFootingCommand : IRevitCommand
    {
        [ScioParam("filter", "Optional host selector: { host_ids?, level?, family?, type?, param_name?, param_value? } on Structural Foundations.")]
        public JObject? Filter { get; set; }

        [ScioParam("host_ids", "Optional explicit list of footing ElementIds.")]
        public JArray? HostIds { get; set; }

        [ScioParam("bar_type", "RebarBarType name for bottom/main mat (e.g. 'Ø5/8\"', '16M').", Required = true)]
        public string BarType { get; set; } = string.Empty;

        [ScioParam("top_bar_type", "Optional RebarBarType name for top mat when include_top=true (defaults to bar_type).")]
        public string TopBarType { get; set; } = string.Empty;

        [ScioParam("spacing_x_mm", "Spacing in mm for bars running along local X (distributed along Y; default 150 mm).")]
        public double SpacingXMm { get; set; } = 150.0;

        [ScioParam("spacing_y_mm", "Spacing in mm for bars running along local Y (distributed along X; default 150 mm).")]
        public double SpacingYMm { get; set; } = 150.0;

        [ScioParam("count_x", "Optional fixed bar count along local X (overrides spacing_x_mm when > 0).")]
        public int? CountX { get; set; }

        [ScioParam("count_y", "Optional fixed bar count along local Y (overrides spacing_y_mm when > 0).")]
        public int? CountY { get; set; }

        [ScioParam("include_top", "If true, also creates a top rebar mat (default false).")]
        public bool IncludeTop { get; set; } = false;

        [ScioParam("cover_bottom_mm", "Bottom concrete cover in mm (default 75).")]
        public double CoverBottomMm { get; set; } = 75.0;

        [ScioParam("cover_side_mm", "Side concrete cover in mm (default 75).")]
        public double CoverSideMm { get; set; } = 75.0;

        [ScioParam("cover_top_mm", "Top concrete cover in mm when include_top=true (default 50).")]
        public double CoverTopMm { get; set; } = 50.0;

        [ScioParam("hook_length_mm", "Optional 90-degree vertical hook length at both ends in mm (0 = straight bars, default 0).")]
        public double HookLengthMm { get; set; } = 0.0;

        [ScioParam("partition", "Optional Rebar Partition value.")]
        public string Partition { get; set; } = string.Empty;

        [ScioParam("comments", "Optional Comments / rule tag written to created Rebar sets (also used by skip_if_armed).")]
        public string Comments { get; set; } = string.Empty;

        [ScioParam("batch_size", "Maximum footings per call (default 25, 0 = unlimited; T46).")]
        public int BatchSize { get; set; } = 25;

        [ScioParam("offset", "Zero-based starting index into matching footings (T46).")]
        public int Offset { get; set; } = 0;

        [ScioParam("max_seconds_per_batch", "Soft time limit in seconds per call (default 25 s; T46).")]
        public double MaxSecondsPerBatch { get; set; } = 25.0;

        [ScioParam("skip_if_armed", "Skip footings already containing a Rebar matching 'comments' (default true; T47).")]
        public bool SkipIfArmed { get; set; } = true;

        [ScioParam("skip_duplicate_hosts", "Skip duplicate footings with same type and bbox within duplicate_tol_mm (default true; T47).")]
        public bool SkipDuplicateHosts { get; set; } = true;

        [ScioParam("duplicate_tol_mm", "Duplicate host bbox tolerance in mm (default 5; T47).")]
        public double DuplicateTolMm { get; set; } = 5.0;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarFootingCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            Document doc = context.RequireActiveDocument(request.TargetDocument);

            var filterObj = request.Arguments["filter"] as JObject ?? new JObject();
            if (request.Arguments["host_ids"] is JArray hIds && hIds.Count > 0)
                filterObj["host_ids"] = hIds;

            var allHosts = RebarGuardKit.FilterHosts(doc, BuiltInCategory.OST_StructuralFoundation, filterObj);
            if (allHosts.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_footings", "No Structural Foundation hosts matched the filter or host_ids.");

            string barTypeName = (request.Arguments.Value<string>("bar_type") ?? string.Empty).Trim();
            var botBarType = RebarGuardKit.ResolveBarType(doc, barTypeName);
            if (botBarType == null)
                return ToolResponse.Refusal(request.RequestId, "bar_type_not_found", $"RebarBarType '{barTypeName}' not found.");

            string topBarTypeName = (request.Arguments.Value<string>("top_bar_type") ?? string.Empty).Trim();
            var topBarType = string.IsNullOrEmpty(topBarTypeName) ? botBarType : (RebarGuardKit.ResolveBarType(doc, topBarTypeName) ?? botBarType);

            double spacingXMm = Math.Max(25.0, request.Arguments.Value<double?>("spacing_x_mm") ?? 150.0);
            double spacingYMm = Math.Max(25.0, request.Arguments.Value<double?>("spacing_y_mm") ?? 150.0);
            int? countX = request.Arguments.Value<int?>("count_x");
            int? countY = request.Arguments.Value<int?>("count_y");
            bool includeTop = request.Arguments.Value<bool?>("include_top") ?? false;
            double coverBotMm = Math.Max(10.0, request.Arguments.Value<double?>("cover_bottom_mm") ?? 75.0);
            double coverSideMm = Math.Max(10.0, request.Arguments.Value<double?>("cover_side_mm") ?? 75.0);
            double coverTopMm = Math.Max(10.0, request.Arguments.Value<double?>("cover_top_mm") ?? 50.0);
            double hookLenMm = Math.Max(0.0, request.Arguments.Value<double?>("hook_length_mm") ?? 0.0);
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

            double botDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(botBarType));
            double topDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(topBarType));
            double covBotFt = UnitKit.MmToFeet(coverBotMm);
            double covSideFt = UnitKit.MmToFeet(coverSideMm);
            double covTopFt = UnitKit.MmToFeet(coverTopMm);
            double hookFt = UnitKit.MmToFeet(hookLenMm);
            double spXFt = UnitKit.MmToFeet(spacingXMm);
            double spYFt = UnitKit.MmToFeet(spacingYMm);

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Footing Rebar ({batchHosts.Count} footing(s))",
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

                        if (!TryExtractFootingFrame(host, out XYZ center, out XYZ axisX, out XYZ axisY, out double lenXFt, out double lenYFt, out double zMinFt, out double zMaxFt))
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Could not extract footing local geometry." });
                            continue;
                        }

                        double clearX = lenXFt - 2.0 * covSideFt;
                        double clearY = lenYFt - 2.0 * covSideFt;
                        double heightFt = zMaxFt - zMinFt;
                        if (clearX <= 0.05 || clearY <= 0.05 || heightFt <= 0.05)
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Footing dimensions too small for requested cover." });
                            continue;
                        }

                        double effHookFt = Math.Min(hookFt, Math.Max(0.0, heightFt - covBotFt - covTopFt - botDiaFt));
                        var createdIds = new JArray();
                        double hostKg = 0.0;
                        int hostBars = 0;

                        try
                        {
                            // Bottom mat: Layer 1 along local X (distributed along local Y)
                            double zBot1 = zMinFt + covBotFt + 0.5 * botDiaFt;
                            var (rbX, kgX, qX) = CreateMatSet(d, host, botBarType, center, axisX, axisY, clearX, clearY, zBot1, effHookFt, +1.0, countX, spXFt, partition, comments);
                            if (rbX != null) { createdIds.Add(IdCompat.ToInt64(rbX.Id)); hostBars += qX; hostKg += kgX; totalSets++; }

                            // Bottom mat: Layer 2 along local Y (distributed along local X)
                            double zBot2 = zBot1 + botDiaFt;
                            var (rbY, kgY, qY) = CreateMatSet(d, host, botBarType, center, axisY, axisX, clearY, clearX, zBot2, effHookFt, +1.0, countY, spYFt, partition, comments);
                            if (rbY != null) { createdIds.Add(IdCompat.ToInt64(rbY.Id)); hostBars += qY; hostKg += kgY; totalSets++; }

                            if (includeTop)
                            {
                                double zTop1 = zMaxFt - covTopFt - 0.5 * topDiaFt;
                                var (rtX, tkgX, tqX) = CreateMatSet(d, host, topBarType, center, axisX, axisY, clearX, clearY, zTop1, effHookFt, -1.0, countX, spXFt, partition, comments);
                                if (rtX != null) { createdIds.Add(IdCompat.ToInt64(rtX.Id)); hostBars += tqX; hostKg += tkgX; totalSets++; }

                                double zTop2 = zTop1 - topDiaFt;
                                var (rtY, tkgY, tqY) = CreateMatSet(d, host, topBarType, center, axisY, axisX, clearY, clearX, zTop2, effHookFt, -1.0, countY, spYFt, partition, comments);
                                if (rtY != null) { createdIds.Add(IdCompat.ToInt64(rtY.Id)); hostBars += tqY; hostKg += tkgY; totalSets++; }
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
                            ["len_x_mm"] = Math.Round(UnitKit.FeetToMm(lenXFt), 1),
                            ["len_y_mm"] = Math.Round(UnitKit.FeetToMm(lenYFt), 1),
                            ["height_mm"] = Math.Round(UnitKit.FeetToMm(heightFt), 1),
                            ["bars_created"] = hostBars,
                            ["rebar_ids"] = createdIds,
                            ["weight_kg"] = Math.Round(hostKg, 2)
                        });
                    }

                    int nextOffset = offset + visited;
                    int remaining = Math.Max(0, totalCandidates - nextOffset);
                    return new JObject
                    {
                        ["total_candidates"] = totalCandidates,
                        ["batch_offset"] = offset,
                        ["batch_size"] = batchSize,
                        ["items_visited"] = visited,
                        ["remaining_count"] = remaining,
                        ["next_offset"] = remaining > 0 ? nextOffset : -1,
                        ["completed"] = remaining == 0,
                        ["timed_out"] = timedOut,
                        ["elapsed_ms"] = sw.ElapsedMilliseconds,
                        ["footings_processed"] = results.Count,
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
                $"Processed footing rebar for {batchHosts.Count} footing(s).");
        }

        private static (Rebar? rebar, double kg, int qty) CreateMatSet(
            Document doc,
            Element host,
            RebarBarType barType,
            XYZ center,
            XYZ barDir,
            XYZ distDir,
            double barClearLenFt,
            double distClearLenFt,
            double zFt,
            double hookFt,
            double hookSignZ,
            int? fixedCount,
            double spacingFt,
            string partition,
            string comments)
        {
            XYZ startMid = new XYZ(center.X, center.Y, zFt) - distDir * (0.5 * distClearLenFt);
            XYZ p1 = startMid - barDir * (0.5 * barClearLenFt);
            XYZ p2 = startMid + barDir * (0.5 * barClearLenFt);

            var curves = new List<Curve>();
            if (hookFt > 0.02)
            {
                XYZ h1 = p1 + new XYZ(0, 0, hookSignZ * hookFt);
                XYZ h2 = p2 + new XYZ(0, 0, hookSignZ * hookFt);
                curves.Add(Line.CreateBound(h1, p1));
                curves.Add(Line.CreateBound(p1, p2));
                curves.Add(Line.CreateBound(p2, h2));
            }
            else
            {
                curves.Add(Line.CreateBound(p1, p2));
            }

            var rebar = RebarGuardKit.CreateFromCurvesCompat(doc, RebarStyle.Standard, barType, host, distDir, curves);
            if (rebar == null) return (null, 0.0, 0);
            RebarGuardKit.ApplyLayoutAndMetadata(rebar, fixedCount, spacingFt, distClearLenFt, true, partition, comments);
            int estQty = fixedCount.HasValue && fixedCount.Value > 1
                ? fixedCount.Value
                : Math.Max(2, (int)Math.Ceiling(distClearLenFt / spacingFt) + 1);
            int q = Math.Max(estQty, rebar.Quantity);
            double kg = RebarGuardKit.EstimateRebarWeightKg(doc, rebar, curves, barType, q);
            return (rebar, kg, q);
        }

        private static bool TryExtractFootingFrame(
            Element host,
            out XYZ center,
            out XYZ axisX,
            out XYZ axisY,
            out double lenXFt,
            out double lenYFt,
            out double zMinFt,
            out double zMaxFt)
        {
            center = XYZ.Zero;
            axisX = XYZ.BasisX;
            axisY = XYZ.BasisY;
            lenXFt = lenYFt = zMinFt = zMaxFt = 0.0;

            var bb = host.get_BoundingBox(null);
            if (bb == null) return false;
            zMinFt = bb.Min.Z;
            zMaxFt = bb.Max.Z;
            center = new XYZ(0.5 * (bb.Min.X + bb.Max.X), 0.5 * (bb.Min.Y + bb.Max.Y), 0.5 * (bb.Min.Z + bb.Max.Z));

            if (host is FamilyInstance fi)
            {
                Transform xf = fi.GetTransform();
                axisX = new XYZ(xf.BasisX.X, xf.BasisX.Y, 0.0);
                axisX = axisX.GetLength() > 1e-6 ? axisX.Normalize() : XYZ.BasisX;
                axisY = new XYZ(-axisX.Y, axisX.X, 0.0);

                double? pLen = ReadDoubleParam(fi, "Length", "Largo", "L", "STRUCTURAL_FOUNDATION_LENGTH");
                double? pWid = ReadDoubleParam(fi, "Width", "Ancho", "B", "STRUCTURAL_FOUNDATION_WIDTH");
                if (pLen.HasValue && pLen.Value > 0.05 && pWid.HasValue && pWid.Value > 0.05)
                {
                    lenXFt = pLen.Value;
                    lenYFt = pWid.Value;
                    return true;
                }
            }
            else if (host.Location is LocationCurve lc && lc.Curve != null)
            {
                XYZ p0 = lc.Curve.GetEndPoint(0);
                XYZ p1 = lc.Curve.GetEndPoint(1);
                XYZ dir = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0.0);
                if (dir.GetLength() > 1e-5)
                {
                    axisX = dir.Normalize();
                    axisY = new XYZ(-axisX.Y, axisX.X, 0.0);
                    lenXFt = lc.Curve.Length;
                    double? pWid = ReadDoubleParam(host, "Width", "Ancho", "B");
                    lenYFt = pWid ?? Math.Min(bb.Max.X - bb.Min.X, bb.Max.Y - bb.Min.Y);
                    return true;
                }
            }

            lenXFt = bb.Max.X - bb.Min.X;
            lenYFt = bb.Max.Y - bb.Min.Y;
            return lenXFt > 0.05 && lenYFt > 0.05;
        }

        private static double? ReadDoubleParam(Element el, params string[] names)
        {
            foreach (string n in names)
            {
                var p = RevitElementKit.FindParameter(el, n, includeType: true);
                if (p != null && p.StorageType == StorageType.Double)
                {
                    double v = p.AsDouble();
                    if (v > 1e-4) return v;
                }
            }
            return null;
        }
    }
}
