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
     *    +===+===============+===+
     *    | o |  SOBRECIMIENTO| o |  N barras longitudinales + estribos por zonas en Walls
     *    +===+===============+===+
     */
    [ScioTool("scio_rebar_wall_beam", "structure", "Batch-create longitudinal top/bottom bars and 3-zone closed stirrups inside Walls used as grade beams / sobrecimientos / wall beams. Includes T46 batching, T47 dedup, T50 solid bounds, T52 exact type filter, and T54 dry-run weight (T58).", ReadOnly = false)]
    public sealed class RebarWallBeamCommand : IRevitCommand
    {
        [ScioParam("filter", "Optional host selector: { host_ids?, level?, family?, type?, type_exact?, param_name?, param_value? } on Walls.")]
        public JObject? Filter { get; set; }

        [ScioParam("host_ids", "Optional explicit list of Wall ElementIds.")]
        public JArray? HostIds { get; set; }

        [ScioParam("top_bar_type", "RebarBarType name for top longitudinal bars.", Required = true)]
        public string TopBarType { get; set; } = string.Empty;

        [ScioParam("bottom_bar_type", "RebarBarType name for bottom longitudinal bars (defaults to top_bar_type).")]
        public string BottomBarType { get; set; } = string.Empty;

        [ScioParam("stirrup_bar_type", "Optional RebarBarType name for closed stirrups.")]
        public string StirrupBarType { get; set; } = string.Empty;

        [ScioParam("top_count", "Number of top longitudinal bars (default 2).")]
        public int TopCount { get; set; } = 2;

        [ScioParam("bottom_count", "Number of bottom longitudinal bars (default 2).")]
        public int BottomCount { get; set; } = 2;

        [ScioParam("cover_mm", "Concrete cover in mm (default 40).")]
        public double CoverMm { get; set; } = 40.0;

        [ScioParam("confinement_length_mm", "End confinement zone length in mm (default 500).")]
        public double ConfinementLengthMm { get; set; } = 500.0;

        [ScioParam("stirrup_spacing_ends_mm", "Stirrup spacing in end zones in mm (default 100).")]
        public double StirrupSpacingEndsMm { get; set; } = 100.0;

        [ScioParam("stirrup_spacing_center_mm", "Stirrup spacing in central zone in mm (default 200).")]
        public double StirrupSpacingCenterMm { get; set; } = 200.0;

        [ScioParam("partition", "Optional Rebar Partition value.")]
        public string Partition { get; set; } = string.Empty;

        [ScioParam("comments", "Optional Comments / rule tag.")]
        public string Comments { get; set; } = string.Empty;

        [ScioParam("batch_size", "Maximum walls per call (default 25, 0 = unlimited; T46).")]
        public int BatchSize { get; set; } = 25;

        [ScioParam("offset", "Zero-based starting index into matching walls (T46).")]
        public int Offset { get; set; } = 0;

        [ScioParam("max_seconds_per_batch", "Soft time limit in seconds per call (default 25 s; T46).")]
        public double MaxSecondsPerBatch { get; set; } = 25.0;

        [ScioParam("skip_if_armed", "Skip walls already containing Rebar matching 'comments' (default true; T47).")]
        public bool SkipIfArmed { get; set; } = true;

        [ScioParam("skip_duplicate_hosts", "Skip duplicate walls sharing type and bbox +-5mm (default true; T47).")]
        public bool SkipDuplicateHosts { get; set; } = true;

        [ScioParam("duplicate_tol_mm", "Duplicate host bbox tolerance in mm (default 5; T47).")]
        public double DuplicateTolMm { get; set; } = 5.0;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarWallBeamCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            Document doc = context.RequireActiveDocument(request.TargetDocument);

            var filterObj = request.Arguments["filter"] as JObject ?? new JObject();
            if (request.Arguments["host_ids"] is JArray hIds && hIds.Count > 0)
                filterObj["host_ids"] = hIds;

            var allHosts = RebarGuardKit.FilterHosts(doc, BuiltInCategory.OST_Walls, filterObj);
            if (allHosts.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_walls", "No Wall hosts matched the filter or host_ids.");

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
            double confLenFt = UnitKit.MmToFeet(Math.Max(0.0, request.Arguments.Value<double?>("confinement_length_mm") ?? 500.0));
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

            double stDiaFt = stirrupBar != null ? UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(stirrupBar)) : UnitKit.MmToFeet(9.5);
            double topDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(topBar));
            double botDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(botBar));

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Wall-Beam Rebar ({batchHosts.Count} wall(s))",
                dryRun,
                d =>
                {
                    var results = new JArray();
                    var errors = new JArray();
                    int totalSets = 0, totalBars = 0, visited = 0, skippedArmedCount = 0, skippedDupCount = 0;
                    double totalKg = 0.0;
                    bool timedOut = false;

                    foreach (Element host in batchHosts)
                    {
                        if (visited > 0 && sw.Elapsed.TotalSeconds >= maxSec) { timedOut = true; break; }
                        visited++;
                        long hostId = IdCompat.ToInt64(host.Id);

                        if (skipDupHosts && dupIds.Contains(hostId)) { skippedDupCount++; continue; }
                        if (skipIfArmed && armedIds.Contains(hostId)) { skippedArmedCount++; continue; }

                        if (host is not Wall wall || wall.Location is not LocationCurve lc || lc.Curve == null ||
                            !RebarGuardKit.TryGetSolidWorldBounds(wall, out _, out _, out double zBotFt, out _, out _, out double zTopFt))
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Could not extract wall curve or solid Z bounds." });
                            continue;
                        }

                        XYZ p0 = lc.Curve.GetEndPoint(0);
                        XYZ p1 = lc.Curve.GetEndPoint(1);
                        XYZ flat = new XYZ(p1.X - p0.X, p1.Y - p0.Y, 0.0);
                        double spanFt = flat.GetLength();
                        if (spanFt < 0.2)
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Wall length too short." });
                            continue;
                        }
                        XYZ dir = flat.Normalize();
                        XYZ perpY = new XYZ(-dir.Y, dir.X, 0.0);
                        double widthFt = wall.Width;
                        double heightFt = zTopFt - zBotFt;
                        double insetY = covFt + stDiaFt + 0.5 * Math.Max(topDiaFt, botDiaFt);
                        double clearWidth = Math.Max(0.02, widthFt - 2.0 * insetY);
                        if (heightFt < 0.15)
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Wall height too small for cover." });
                            continue;
                        }

                        var createdIds = new JArray();
                        double hostKg = 0.0;
                        int hostBars = 0;

                        try
                        {
                            if (topCount > 0)
                            {
                                double zTopBar = zTopFt - covFt - stDiaFt - 0.5 * topDiaFt;
                                XYZ yStart = topCount > 1 ? (-perpY * (0.5 * clearWidth)) : XYZ.Zero;
                                var c = new List<Curve> { Line.CreateBound(new XYZ(p0.X, p0.Y, zTopBar) + yStart + dir * covFt, new XYZ(p1.X, p1.Y, zTopBar) + yStart - dir * covFt) };
                                var rb = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, topBar, wall, perpY, c);
                                if (rb != null)
                                {
                                    RebarGuardKit.ApplyLayoutAndMetadata(rb, topCount > 1 ? topCount : (int?)null, null, clearWidth, true, partition, comments);
                                    int q = Math.Max(topCount, rb.Quantity);
                                    createdIds.Add(IdCompat.ToInt64(rb.Id)); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, rb, c, topBar, q); totalSets++;
                                }
                            }

                            if (botCount > 0)
                            {
                                double zBotBar = zBotFt + covFt + stDiaFt + 0.5 * botDiaFt;
                                XYZ yStart = botCount > 1 ? (-perpY * (0.5 * clearWidth)) : XYZ.Zero;
                                var c = new List<Curve> { Line.CreateBound(new XYZ(p0.X, p0.Y, zBotBar) + yStart + dir * covFt, new XYZ(p1.X, p1.Y, zBotBar) + yStart - dir * covFt) };
                                var rb = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, botBar, wall, perpY, c);
                                if (rb != null)
                                {
                                    RebarGuardKit.ApplyLayoutAndMetadata(rb, botCount > 1 ? botCount : (int?)null, null, clearWidth, true, partition, comments);
                                    int q = Math.Max(botCount, rb.Quantity);
                                    createdIds.Add(IdCompat.ToInt64(rb.Id)); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, rb, c, botBar, q); totalSets++;
                                }
                            }

                            if (stirrupBar != null)
                            {
                                double clearSpan = Math.Max(0.1, spanFt - 2.0 * covFt);
                                double halfW = Math.Max(0.02, 0.5 * widthFt - covFt - 0.5 * stDiaFt);
                                double zSBot = zBotFt + covFt + 0.5 * stDiaFt;
                                double zSTop = zTopFt - covFt - 0.5 * stDiaFt;
                                if ((zSTop - zSBot) > 0.05)
                                {
                                    double zoneEnd = Math.Min(confLenFt, clearSpan * 0.35);
                                    double centerLen = Math.Max(0.0, clearSpan - 2.0 * zoneEnd);
                                    var zones = new[]
                                    {
                                        (covFt, zoneEnd, spEndsFt),
                                        (covFt + zoneEnd, centerLen, spCenterFt),
                                        (covFt + zoneEnd + centerLen, zoneEnd, spEndsFt)
                                    };
                                    foreach (var (sOff, zLen, sp) in zones)
                                    {
                                        if (zLen <= 0.05) continue;
                                        XYZ o = p0 + dir * sOff;
                                        XYZ c0 = new XYZ(o.X, o.Y, zSBot) - perpY * halfW;
                                        XYZ c1 = new XYZ(o.X, o.Y, zSBot) + perpY * halfW;
                                        XYZ c2 = new XYZ(o.X, o.Y, zSTop) + perpY * halfW;
                                        XYZ c3 = new XYZ(o.X, o.Y, zSTop) - perpY * halfW;
                                        var sc = new List<Curve> { Line.CreateBound(c0, c1), Line.CreateBound(c1, c2), Line.CreateBound(c2, c3), Line.CreateBound(c3, c0) };
                                        var srb = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.StirrupTie, stirrupBar, wall, dir, sc);
                                        if (srb != null)
                                        {
                                            RebarGuardKit.ApplyLayoutAndMetadata(srb, null, sp, zLen, true, partition, comments);
                                            int q = Math.Max(Math.Max(2, (int)Math.Ceiling(zLen / sp) + 1), srb.Quantity);
                                            createdIds.Add(IdCompat.ToInt64(srb.Id)); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, srb, sc, stirrupBar, q); totalSets++;
                                        }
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
                            ["length_mm"] = Math.Round(UnitKit.FeetToMm(spanFt), 1),
                            ["width_mm"] = Math.Round(UnitKit.FeetToMm(widthFt), 1),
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
                        ["walls_processed"] = results.Count,
                        ["skipped_already_armed_count"] = skippedArmedCount,
                        ["duplicate_hosts_skipped_count"] = skippedDupCount,
                        ["rebar_sets_created"] = totalSets,
                        ["total_bars"] = totalBars,
                        ["total_weight_kg"] = Math.Round(totalKg, 2),
                        ["error_count"] = errors.Count,
                        ["results"] = results.Count <= 50 ? results : new JArray(results.Take(50)),
                        ["errors"] = new JArray(errors.Take(30))
                    };
                },
                (d, staged) => staged,
                $"Processed wall-beam rebar for {batchHosts.Count} wall(s).");
        }
    }
}
