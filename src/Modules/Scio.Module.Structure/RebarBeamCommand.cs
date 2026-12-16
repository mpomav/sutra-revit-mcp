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
     *    +-----------------------------------------+
     *    | ||||  |   |   |   |   |   |   |  ||||   |
     *    | conf. |      zona central     | conf.   |
     *    +-----------------------------------------+
     *    "Confinamiento en apoyos, ritmo en el centro, cero acero fuera del concreto."
     */
    [ScioTool("scio_rebar_beam", "structure", "Batch-create longitudinal top/bottom rebar with optional end hooks and 3-zone closed stirrups (end confinement + center) for Structural Framing beams. Includes T46 batching and T47 duplicate/already-armed guards (T43).", ReadOnly = false)]
    public sealed class RebarBeamCommand : IRevitCommand
    {
        [ScioParam("filter", "Optional host selector: { host_ids?, level?, family?, type?, param_name?, param_value? } on Structural Framing.")]
        public JObject? Filter { get; set; }

        [ScioParam("host_ids", "Optional explicit list of beam ElementIds.")]
        public JArray? HostIds { get; set; }

        [ScioParam("top_bar_type", "RebarBarType name for top longitudinal bars.", Required = true)]
        public string TopBarType { get; set; } = string.Empty;

        [ScioParam("bottom_bar_type", "RebarBarType name for bottom longitudinal bars (defaults to top_bar_type).")]
        public string BottomBarType { get; set; } = string.Empty;

        [ScioParam("stirrup_bar_type", "Optional RebarBarType name for closed stirrups. Omit to skip stirrups.")]
        public string StirrupBarType { get; set; } = string.Empty;

        [ScioParam("top_count", "Number of top longitudinal bars (default 2).")]
        public int TopCount { get; set; } = 2;

        [ScioParam("bottom_count", "Number of bottom longitudinal bars (default 2).")]
        public int BottomCount { get; set; } = 2;

        [ScioParam("cover_mm", "Concrete cover in mm (default 40).")]
        public double CoverMm { get; set; } = 40.0;

        [ScioParam("end_extension_mm", "Optional anchorage extension beyond beam ends in mm (default 0).")]
        public double EndExtensionMm { get; set; } = 0.0;

        [ScioParam("end_hook_mm", "Optional 90-degree vertical hook length at beam ends in mm (default 0).")]
        public double EndHookMm { get; set; } = 0.0;

        [ScioParam("confinement_length_mm", "Length of each end confinement zone for stirrups in mm (default 600).")]
        public double ConfinementLengthMm { get; set; } = 600.0;

        [ScioParam("stirrup_spacing_ends_mm", "Stirrup spacing in end confinement zones in mm (default 100).")]
        public double StirrupSpacingEndsMm { get; set; } = 100.0;

        [ScioParam("stirrup_spacing_center_mm", "Stirrup spacing in central zone in mm (default 200).")]
        public double StirrupSpacingCenterMm { get; set; } = 200.0;

        [ScioParam("partition", "Optional Rebar Partition value.")]
        public string Partition { get; set; } = string.Empty;

        [ScioParam("comments", "Optional Comments / rule tag written to created Rebar sets.")]
        public string Comments { get; set; } = string.Empty;

        [ScioParam("batch_size", "Maximum beams per call (default 25, 0 = unlimited; T46).")]
        public int BatchSize { get; set; } = 25;

        [ScioParam("offset", "Zero-based starting index into matching beams (T46).")]
        public int Offset { get; set; } = 0;

        [ScioParam("max_seconds_per_batch", "Soft time limit in seconds per call (default 25 s; T46).")]
        public double MaxSecondsPerBatch { get; set; } = 25.0;

        [ScioParam("skip_if_armed", "Skip beams already containing a Rebar matching 'comments' (default true; T47).")]
        public bool SkipIfArmed { get; set; } = true;

        [ScioParam("skip_duplicate_hosts", "Skip duplicate beams with same type and bbox within duplicate_tol_mm (default true; T47).")]
        public bool SkipDuplicateHosts { get; set; } = true;

        [ScioParam("duplicate_tol_mm", "Duplicate host bbox tolerance in mm (default 5; T47).")]
        public double DuplicateTolMm { get; set; } = 5.0;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarBeamCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            Document doc = context.RequireActiveDocument(request.TargetDocument);

            var filterObj = request.Arguments["filter"] as JObject ?? new JObject();
            if (request.Arguments["host_ids"] is JArray hIds && hIds.Count > 0)
                filterObj["host_ids"] = hIds;

            var allHosts = RebarGuardKit.FilterHosts(doc, BuiltInCategory.OST_StructuralFraming, filterObj);
            if (allHosts.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_beams", "No Structural Framing hosts matched the filter or host_ids.");

            var topBar = RebarGuardKit.ResolveBarType(doc, request.Arguments.Value<string>("top_bar_type"));
            if (topBar == null)
                return ToolResponse.Refusal(request.RequestId, "bar_type_not_found", "Matching top_bar_type not found.");

            string botName = (request.Arguments.Value<string>("bottom_bar_type") ?? string.Empty).Trim();
            var botBar = string.IsNullOrEmpty(botName) ? topBar : (RebarGuardKit.ResolveBarType(doc, botName) ?? topBar);

            string stName = (request.Arguments.Value<string>("stirrup_bar_type") ?? string.Empty).Trim();
            RebarBarType? stirrupBar = string.IsNullOrEmpty(stName) ? null : RebarGuardKit.ResolveBarType(doc, stName);

            int topCount = Math.Max(0, request.Arguments.Value<int?>("top_count") ?? 2);
            int botCount = Math.Max(0, request.Arguments.Value<int?>("bottom_count") ?? 2);
            double covFt = UnitKit.MmToFeet(Math.Max(10.0, request.Arguments.Value<double?>("cover_mm") ?? 40.0));
            double extFt = UnitKit.MmToFeet(Math.Max(0.0, request.Arguments.Value<double?>("end_extension_mm") ?? 0.0));
            double hookFt = UnitKit.MmToFeet(Math.Max(0.0, request.Arguments.Value<double?>("end_hook_mm") ?? 0.0));
            double confLenFt = UnitKit.MmToFeet(Math.Max(0.0, request.Arguments.Value<double?>("confinement_length_mm") ?? 600.0));
            double spEndsFt = UnitKit.MmToFeet(Math.Max(25.0, request.Arguments.Value<double?>("stirrup_spacing_ends_mm") ?? 100.0));
            double spCenterFt = UnitKit.MmToFeet(Math.Max(25.0, request.Arguments.Value<double?>("stirrup_spacing_center_mm") ?? 200.0));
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

            double stDiaFt = stirrupBar != null ? UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(stirrupBar)) : UnitKit.MmToFeet(10.0);
            double topDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(topBar));
            double botDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(botBar));

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Beam Rebar ({batchHosts.Count} beam(s))",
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

                        if (!TryExtractBeamFrame(host, out XYZ p0, out XYZ p1, out XYZ dir, out XYZ perpY, out double widthFt, out double heightFt, out double zBotFt, out double zTopFt))
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Could not extract beam LocationCurve/section." });
                            continue;
                        }

                        double spanFt = p0.DistanceTo(p1);
                        double insetY = covFt + stDiaFt + 0.5 * Math.Max(topDiaFt, botDiaFt);
                        double clearWidth = widthFt - 2.0 * insetY;
                        if (spanFt < 0.2 || clearWidth < 0.02 || heightFt < 0.15)
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Beam dimensions too small for requested cover." });
                            continue;
                        }

                        var createdIds = new JArray();
                        double hostKg = 0.0;
                        int hostBars = 0;

                        try
                        {
                            double effHookFt = Math.Min(hookFt, Math.Max(0.0, heightFt - 2.0 * covFt - topDiaFt));

                            // Top longitudinal bars
                            if (topCount > 0)
                            {
                                double zTopBar = zTopFt - covFt - stDiaFt - 0.5 * topDiaFt;
                                var (rbTop, topKg, topQty) = CreateLongitudinalLayer(d, host, topBar, p0, p1, dir, perpY, clearWidth, zTopBar, covFt, extFt, effHookFt, -1.0, topCount, partition, comments);
                                if (rbTop != null) { createdIds.Add(IdCompat.ToInt64(rbTop.Id)); hostBars += topQty; hostKg += topKg; totalSets++; }
                            }

                            // Bottom longitudinal bars
                            if (botCount > 0)
                            {
                                double zBotBar = zBotFt + covFt + stDiaFt + 0.5 * botDiaFt;
                                var (rbBot, botKg, botQty) = CreateLongitudinalLayer(d, host, botBar, p0, p1, dir, perpY, clearWidth, zBotBar, covFt, extFt, effHookFt, +1.0, botCount, partition, comments);
                                if (rbBot != null) { createdIds.Add(IdCompat.ToInt64(rbBot.Id)); hostBars += botQty; hostKg += botKg; totalSets++; }
                            }

                            // Closed stirrups (3 zones: start confinement, center, end confinement)
                            if (stirrupBar != null)
                            {
                                double clearSpan = Math.Max(0.1, spanFt - 2.0 * covFt);
                                double halfW = 0.5 * widthFt - covFt - 0.5 * stDiaFt;
                                double zSBot = zBotFt + covFt + 0.5 * stDiaFt;
                                double zSTop = zTopFt - covFt - 0.5 * stDiaFt;

                                if (halfW > 0.02 && (zSTop - zSBot) > 0.05)
                                {
                                    double zoneEnd = Math.Min(confLenFt, clearSpan * 0.35);
                                    double centerLen = Math.Max(0.0, clearSpan - 2.0 * zoneEnd);

                                    if (zoneEnd > 0.05)
                                    {
                                        var (s1, kg1, q1) = CreateStirrupZone(d, host, stirrupBar, p0 + dir * covFt, dir, perpY, halfW, zSBot, zSTop, zoneEnd, spEndsFt, partition, comments);
                                        if (s1 != null) { createdIds.Add(IdCompat.ToInt64(s1.Id)); hostBars += q1; hostKg += kg1; totalSets++; }
                                    }
                                    if (centerLen > 0.05)
                                    {
                                        var (s2, kg2, q2) = CreateStirrupZone(d, host, stirrupBar, p0 + dir * (covFt + zoneEnd), dir, perpY, halfW, zSBot, zSTop, centerLen, spCenterFt, partition, comments);
                                        if (s2 != null) { createdIds.Add(IdCompat.ToInt64(s2.Id)); hostBars += q2; hostKg += kg2; totalSets++; }
                                    }
                                    if (zoneEnd > 0.05)
                                    {
                                        var (s3, kg3, q3) = CreateStirrupZone(d, host, stirrupBar, p0 + dir * (covFt + zoneEnd + centerLen), dir, perpY, halfW, zSBot, zSTop, zoneEnd, spEndsFt, partition, comments);
                                        if (s3 != null) { createdIds.Add(IdCompat.ToInt64(s3.Id)); hostBars += q3; hostKg += kg3; totalSets++; }
                                    }
                                }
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
                            ["span_mm"] = Math.Round(UnitKit.FeetToMm(spanFt), 1),
                            ["b_mm"] = Math.Round(UnitKit.FeetToMm(widthFt), 1),
                            ["h_mm"] = Math.Round(UnitKit.FeetToMm(heightFt), 1),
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
                        ["beams_processed"] = results.Count,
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
                $"Processed beam rebar for {batchHosts.Count} beam(s).");
        }

        private static (Rebar? rebar, double kg, int qty) CreateLongitudinalLayer(
            Document doc, Element host, RebarBarType barType,
            XYZ p0, XYZ p1, XYZ dir, XYZ perpY,
            double clearWidthFt, double zFt, double covFt, double extFt, double hookFt, double hookSignZ,
            int count, string partition, string comments)
        {
            XYZ yStart = count > 1 ? (-perpY * (0.5 * clearWidthFt)) : XYZ.Zero;
            XYZ a = new XYZ(p0.X, p0.Y, zFt) + yStart + dir * (covFt - extFt);
            XYZ b = new XYZ(p1.X, p1.Y, zFt) + yStart - dir * (covFt - extFt);

            var curves = new List<Curve>();
            if (hookFt > 0.02)
            {
                XYZ ha = a + new XYZ(0, 0, hookSignZ * hookFt);
                XYZ hb = b + new XYZ(0, 0, hookSignZ * hookFt);
                curves.Add(Line.CreateBound(ha, a));
                curves.Add(Line.CreateBound(a, b));
                curves.Add(Line.CreateBound(b, hb));
            }
            else
            {
                curves.Add(Line.CreateBound(a, b));
            }

            var rb = RebarGuardKit.CreateFromCurvesCompat(doc, RebarStyle.Standard, barType, host, perpY, curves);
            if (rb == null) return (null, 0.0, 0);
            RebarGuardKit.ApplyLayoutAndMetadata(rb, count > 1 ? count : (int?)null, null, clearWidthFt, true, partition, comments);
            int q = Math.Max(count, rb.Quantity);
            double kg = RebarGuardKit.EstimateRebarWeightKg(doc, rb, curves, barType, q);
            return (rb, kg, q);
        }

        private static (Rebar? rebar, double kg, int qty) CreateStirrupZone(
            Document doc, Element host, RebarBarType stirrupBar,
            XYZ originAtZ0, XYZ beamDir, XYZ perpY,
            double halfWFt, double zBotFt, double zTopFt,
            double zoneLenFt, double spacingFt,
            string partition, string comments)
        {
            XYZ c0 = new XYZ(originAtZ0.X, originAtZ0.Y, zBotFt) - perpY * halfWFt;
            XYZ c1 = new XYZ(originAtZ0.X, originAtZ0.Y, zBotFt) + perpY * halfWFt;
            XYZ c2 = new XYZ(originAtZ0.X, originAtZ0.Y, zTopFt) + perpY * halfWFt;
            XYZ c3 = new XYZ(originAtZ0.X, originAtZ0.Y, zTopFt) - perpY * halfWFt;

            var curves = new List<Curve>
            {
                Line.CreateBound(c0, c1),
                Line.CreateBound(c1, c2),
                Line.CreateBound(c2, c3),
                Line.CreateBound(c3, c0)
            };

            var rb = RebarGuardKit.CreateFromCurvesCompat(doc, RebarStyle.StirrupTie, stirrupBar, host, beamDir, curves);
            if (rb == null) return (null, 0.0, 0);
            RebarGuardKit.ApplyLayoutAndMetadata(rb, null, spacingFt, zoneLenFt, true, partition, comments);
            int estQty = Math.Max(2, (int)Math.Ceiling(zoneLenFt / spacingFt) + 1);
            int q = Math.Max(estQty, rb.Quantity);
            double kg = RebarGuardKit.EstimateRebarWeightKg(doc, rb, curves, stirrupBar, q);
            return (rb, kg, q);
        }

        private static bool TryExtractBeamFrame(
            Element host,
            out XYZ p0, out XYZ p1, out XYZ dir, out XYZ perpY,
            out double widthFt, out double heightFt, out double zBotFt, out double zTopFt)
        {
            p0 = p1 = dir = perpY = XYZ.Zero;
            widthFt = heightFt = zBotFt = zTopFt = 0.0;

            if (host.Location is not LocationCurve lc || lc.Curve == null) return false;
            // T50: Extract true concrete solid Z bounds (never trust Element.get_BoundingBox which includes
            // offset LocationCurves / analytical lines and caused 10 m stirrups on offset beams).
            if (!RebarGuardKit.TryGetSolidWorldBounds(host, out double sMinX, out double sMinY, out double sMinZ, out double sMaxX, out double sMaxY, out double sMaxZ))
                return false;

            p0 = lc.Curve.GetEndPoint(0);
            p1 = lc.Curve.GetEndPoint(1);
            XYZ flat = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0.0);
            if (flat.GetLength() < 1e-5) return false;
            dir = flat.Normalize();
            perpY = new XYZ(-dir.Y, dir.X, 0.0);

            zBotFt = sMinZ;
            zTopFt = sMaxZ;
            double solidH = zTopFt - zBotFt;
            double? paramH = ReadBeamDim(host, "h", "Height", "Alto", "Peralte", "Depth");
            // If solidH is valid and close to paramH, use solidH; if paramH is smaller (e.g. sloped beam), cap to paramH.
            heightFt = (paramH.HasValue && paramH.Value > 0.05 && Math.Abs(solidH - paramH.Value) > 0.25)
                ? paramH.Value
                : solidH;
            if (paramH.HasValue && solidH > paramH.Value + 0.25)
            {
                // Anchor to solid top when beam has z-offset quirks
                zBotFt = zTopFt - heightFt;
            }

            widthFt = ReadBeamDim(host, "b", "Width", "Ancho", "Base") ?? Math.Min(sMaxX - sMinX, sMaxY - sMinY);
            if (widthFt <= 0.05) widthFt = 0.8;
            return heightFt > 0.05;
        }

        private static double? ReadBeamDim(Element el, params string[] names)
        {
            foreach (string n in names)
            {
                var p = RevitElementKit.FindParameter(el, n, includeType: true);
                if (p != null && p.StorageType == StorageType.Double)
                {
                    double v = p.AsDouble();
                    if (v > 0.05) return v;
                }
            }
            return null;
        }
    }
}
