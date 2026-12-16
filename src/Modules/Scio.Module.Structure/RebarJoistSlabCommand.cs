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
     *    =============================  <- malla de temperatura @250 mm
     *      |   |       |   |       |
     *      o   o       o   o       o    <- viguetas @400 mm (losa aligerada)
     */
    [ScioTool("scio_rebar_joist_slab", "structure", "Batch-create joist rebar (top & bottom bars at joist_spacing_mm, default 400 mm) plus optional orthogonal temperature mesh in one-way ribbed/aligerada slabs (Floors). Includes T46 batching, T47 dedup, and T54 dry-run weight (T59).", ReadOnly = false)]
    public sealed class RebarJoistSlabCommand : IRevitCommand
    {
        [ScioParam("filter", "Optional host selector: { host_ids?, level?, family?, type?, type_exact?, param_name?, param_value? } on Floors.")]
        public JObject? Filter { get; set; }

        [ScioParam("host_ids", "Optional explicit list of Floor ElementIds.")]
        public JArray? HostIds { get; set; }

        [ScioParam("bottom_bar_type", "RebarBarType name for positive (bottom) joist bars.", Required = true)]
        public string BottomBarType { get; set; } = string.Empty;

        [ScioParam("top_bar_type", "Optional RebarBarType name for negative (top) joist bars (defaults to bottom_bar_type).")]
        public string TopBarType { get; set; } = string.Empty;

        [ScioParam("temp_bar_type", "Optional RebarBarType name for top temperature shrinkage mesh (e.g. 'Ø1/4\"' or '6mm'). Omit to skip temperature bars.")]
        public string TempBarType { get; set; } = string.Empty;

        [ScioParam("joist_spacing_mm", "Center-to-center joist spacing in mm (default 400 mm).")]
        public double JoistSpacingMm { get; set; } = 400.0;

        [ScioParam("temp_spacing_mm", "Temperature bar spacing in mm perpendicular to joists (default 250 mm).")]
        public double TempSpacingMm { get; set; } = 250.0;

        [ScioParam("direction", "Joist span direction: 'auto' (default, shorter XY span), 'x', or 'y'.", EnumValues = new[] { "auto", "x", "y" })]
        public string Direction { get; set; } = "auto";

        [ScioParam("include_top_joist", "When true (default), creates both top and bottom joist bars.")]
        public bool IncludeTopJoist { get; set; } = true;

        [ScioParam("cover_mm", "Concrete cover in mm (default 25 mm).")]
        public double CoverMm { get; set; } = 25.0;

        [ScioParam("partition", "Optional Rebar Partition value.")]
        public string Partition { get; set; } = string.Empty;

        [ScioParam("comments", "Optional Comments / rule tag.")]
        public string Comments { get; set; } = string.Empty;

        [ScioParam("batch_size", "Maximum slabs per call (default 25, 0 = unlimited; T46).")]
        public int BatchSize { get; set; } = 25;

        [ScioParam("offset", "Zero-based starting index into matching slabs (T46).")]
        public int Offset { get; set; } = 0;

        [ScioParam("max_seconds_per_batch", "Soft time limit in seconds per call (default 25 s; T46).")]
        public double MaxSecondsPerBatch { get; set; } = 25.0;

        [ScioParam("skip_if_armed", "Skip slabs already containing Rebar matching 'comments' (default true; T47).")]
        public bool SkipIfArmed { get; set; } = true;

        [ScioParam("skip_duplicate_hosts", "Skip duplicate slabs sharing type and bbox +-5mm (default true; T47).")]
        public bool SkipDuplicateHosts { get; set; } = true;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarJoistSlabCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var sw = Stopwatch.StartNew();
            Document doc = context.RequireActiveDocument(request.TargetDocument);

            var filterObj = request.Arguments["filter"] as JObject ?? new JObject();
            if (request.Arguments["host_ids"] is JArray hIds && hIds.Count > 0)
                filterObj["host_ids"] = hIds;

            var allHosts = RebarGuardKit.FilterHosts(doc, BuiltInCategory.OST_Floors, filterObj);
            if (allHosts.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_slabs", "No Floor hosts matched the filter or host_ids.");

            var botBar = RebarGuardKit.ResolveBarType(doc, request.Arguments.Value<string>("bottom_bar_type"));
            if (botBar == null)
                return ToolResponse.Refusal(request.RequestId, "bar_type_not_found", "Matching bottom_bar_type not found.");

            string topName = (request.Arguments.Value<string>("top_bar_type") ?? string.Empty).Trim();
            var topBar = string.IsNullOrEmpty(topName) ? botBar : (RebarGuardKit.ResolveBarType(doc, topName) ?? botBar);
            string tempName = (request.Arguments.Value<string>("temp_bar_type") ?? string.Empty).Trim();
            RebarBarType? tempBar = string.IsNullOrEmpty(tempName) ? null : RebarGuardKit.ResolveBarType(doc, tempName);

            double joistSpFt = UnitKit.MmToFeet(Math.Max(100.0, request.Arguments.Value<double?>("joist_spacing_mm") ?? 400.0));
            double tempSpFt = UnitKit.MmToFeet(Math.Max(50.0, request.Arguments.Value<double?>("temp_spacing_mm") ?? 250.0));
            string dirMode = (request.Arguments.Value<string>("direction") ?? "auto").Trim().ToLowerInvariant();
            bool includeTop = request.Arguments.Value<bool?>("include_top_joist") ?? true;
            double covFt = UnitKit.MmToFeet(Math.Max(15.0, request.Arguments.Value<double?>("cover_mm") ?? 25.0));
            string partition = (request.Arguments.Value<string>("partition") ?? string.Empty).Trim();
            string comments = (request.Arguments.Value<string>("comments") ?? string.Empty).Trim();
            int batchSize = request.Arguments.Value<int?>("batch_size") ?? 25;
            int offset = Math.Max(0, request.Arguments.Value<int?>("offset") ?? 0);
            double maxSec = Math.Max(2.0, request.Arguments.Value<double?>("max_seconds_per_batch") ?? 25.0);
            bool skipIfArmed = request.Arguments.Value<bool?>("skip_if_armed") ?? true;
            bool skipDupHosts = request.Arguments.Value<bool?>("skip_duplicate_hosts") ?? true;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            var allIds = allHosts.Select(h => IdCompat.ToInt64(h.Id)).ToList();
            var dupIds = skipDupHosts ? RebarGuardKit.DetectDuplicateHostIds(doc, allIds, 5.0, out _) : new HashSet<long>();
            var armedIds = skipIfArmed ? RebarGuardKit.CollectArmedHostIds(doc, comments) : new HashSet<long>();

            int totalCandidates = allHosts.Count;
            int takeCount = batchSize > 0 ? Math.Min(batchSize, Math.Max(0, totalCandidates - offset)) : Math.Max(0, totalCandidates - offset);
            var batchHosts = allHosts.Skip(offset).Take(takeCount).ToList();

            double botDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(botBar));
            double topDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(topBar));

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Joist Slab Rebar ({batchHosts.Count} slab(s))",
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

                        if (!RebarGuardKit.TryGetSolidWorldBounds(host, out double minX, out double minY, out double minZ, out double maxX, out double maxY, out double maxZ))
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Slab bounds unavailable." });
                            continue;
                        }

                        double lenX = (maxX - minX) - 2.0 * covFt;
                        double lenY = (maxY - minY) - 2.0 * covFt;
                        if (lenX <= 0.1 || lenY <= 0.1)
                        {
                            errors.Add(new JObject { ["host_id"] = hostId, ["error"] = "Slab too small for cover." });
                            continue;
                        }

                        bool spanAlongX = dirMode == "x" || (dirMode == "auto" && lenX <= lenY);
                        double x0 = minX + covFt, x1 = maxX - covFt;
                        double y0 = minY + covFt, y1 = maxY - covFt;
                        double spanDistFt = spanAlongX ? lenY : lenX;
                        double perpDistFt = spanAlongX ? lenX : lenY;
                        XYZ joistDistNorm = spanAlongX ? XYZ.BasisY : XYZ.BasisX;
                        XYZ tempDistNorm = spanAlongX ? XYZ.BasisX : XYZ.BasisY;

                        var createdIds = new JArray();
                        double hostKg = 0.0;
                        int hostBars = 0;

                        try
                        {
                            double zBot = minZ + covFt + 0.5 * botDiaFt;
                            var cBot = new List<Curve>
                            {
                                spanAlongX
                                    ? Line.CreateBound(new XYZ(x0, y0, zBot), new XYZ(x1, y0, zBot))
                                    : Line.CreateBound(new XYZ(x0, y0, zBot), new XYZ(x0, y1, zBot))
                            };
                            var rbBot = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, botBar, host, joistDistNorm, cBot);
                            if (rbBot != null)
                            {
                                RebarGuardKit.ApplyLayoutAndMetadata(rbBot, null, joistSpFt, spanDistFt, true, partition, comments);
                                int q = Math.Max(Math.Max(2, (int)Math.Ceiling(spanDistFt / joistSpFt) + 1), rbBot.Quantity);
                                createdIds.Add(IdCompat.ToInt64(rbBot.Id)); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, rbBot, cBot, botBar, q); totalSets++;
                            }

                            if (includeTop)
                            {
                                double zTop = maxZ - covFt - 0.5 * topDiaFt;
                                var cTop = new List<Curve>
                                {
                                    spanAlongX
                                        ? Line.CreateBound(new XYZ(x0, y0, zTop), new XYZ(x1, y0, zTop))
                                        : Line.CreateBound(new XYZ(x0, y0, zTop), new XYZ(x0, y1, zTop))
                                };
                                var rbTop = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, topBar, host, joistDistNorm, cTop);
                                if (rbTop != null)
                                {
                                    RebarGuardKit.ApplyLayoutAndMetadata(rbTop, null, joistSpFt, spanDistFt, true, partition, comments);
                                    int q = Math.Max(Math.Max(2, (int)Math.Ceiling(spanDistFt / joistSpFt) + 1), rbTop.Quantity);
                                    createdIds.Add(IdCompat.ToInt64(rbTop.Id)); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, rbTop, cTop, topBar, q); totalSets++;
                                }
                            }

                            if (tempBar != null)
                            {
                                double tempDiaFt = UnitKit.MmToFeet(RebarGuardKit.GetBarDiameterMm(tempBar));
                                double zTemp = maxZ - covFt - 0.5 * tempDiaFt;
                                var cTemp = new List<Curve>
                                {
                                    spanAlongX
                                        ? Line.CreateBound(new XYZ(x0, y0, zTemp), new XYZ(x0, y1, zTemp))
                                        : Line.CreateBound(new XYZ(x0, y0, zTemp), new XYZ(x1, y0, zTemp))
                                };
                                var rbTemp = RebarGuardKit.CreateFromCurvesCompat(d, RebarStyle.Standard, tempBar, host, tempDistNorm, cTemp);
                                if (rbTemp != null)
                                {
                                    RebarGuardKit.ApplyLayoutAndMetadata(rbTemp, null, tempSpFt, perpDistFt, true, partition, comments);
                                    int q = Math.Max(Math.Max(2, (int)Math.Ceiling(perpDistFt / tempSpFt) + 1), rbTemp.Quantity);
                                    createdIds.Add(IdCompat.ToInt64(rbTemp.Id)); hostBars += q; hostKg += RebarGuardKit.EstimateRebarWeightKg(d, rbTemp, cTemp, tempBar, q); totalSets++;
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
                            ["joist_direction"] = spanAlongX ? "X" : "Y",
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
                        ["slabs_processed"] = results.Count,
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
                $"Processed joist-slab rebar for {batchHosts.Count} slab(s).");
        }
    }
}
