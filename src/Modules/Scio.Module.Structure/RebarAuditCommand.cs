using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Structure
{
    /*
     *    "Si la cuantia kg/m3 canta raro, mejor enterarse en Revit que en el vaciado." — SCIO DC
     */
    [ScioTool("scio_rebar_audit", "structure", "QA audit of all Rebar sets in the model: detects orphans, sets outside host (with vertical anchorage/splice exception), duplicate rebar sets, kg rollup by WBS2/WBS4 (or custom parameter), and out-of-range steel ratios (kg/m3) (T48).", ReadOnly = true)]
    public sealed class RebarAuditCommand : IRevitCommand
    {
        [ScioParam("tolerance_mm", "Geometric containment tolerance in mm when checking if rebar is inside its host (default 25 mm).")]
        public double ToleranceMm { get; set; } = 25.0;

        [ScioParam("anchorage_max_z_mm", "Maximum vertical (Z) protrusion in mm allowed as anchorage/lap-splice extension before flagging as outside_host (default 1800 mm).")]
        public double AnchorageMaxZMm { get; set; } = 1800.0;

        [ScioParam("anchorage_max_xy_mm", "Maximum horizontal (XY) protrusion in mm allowed for column footing hooks / beam end anchorage extensions (default 550 mm; T56).")]
        public double AnchorageMaxXyMm { get; set; } = 550.0;

        [ScioParam("duplicate_tol_mm", "Bbox tolerance in mm for detecting duplicate Rebar sets on the same host (default 5 mm).")]
        public double DuplicateTolMm { get; set; } = 5.0;

        [ScioParam("group_by_param", "Primary host parameter for kg and kg/m3 rollup (default 'WBS2').")]
        public string GroupByParam { get; set; } = "WBS2";

        [ScioParam("sub_group_param", "Optional secondary host parameter for rollup (default 'WBS4').")]
        public string SubGroupParam { get; set; } = "WBS4";

        [ScioParam("min_ratio_kg_m3", "Minimum expected reinforcement ratio in kg/m3 (default 30).")]
        public double MinRatioKgM3 { get; set; } = 30.0;

        [ScioParam("max_ratio_kg_m3", "Maximum expected reinforcement ratio in kg/m3 (default 260).")]
        public double MaxRatioKgM3 { get; set; } = 260.0;

        [ScioParam("max_samples", "Maximum sample IDs per issue category (default 50).")]
        public int MaxSamples { get; set; } = 50;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(RebarAuditCommand));

        private sealed class GroupStats
        {
            public string GroupKey { get; set; } = string.Empty;
            public int RebarSets { get; set; }
            public double RebarKg { get; set; }
            public HashSet<long> HostIds { get; } = new HashSet<long>();
            public double ConcreteM3 { get; set; }
        }

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document doc = context.RequireActiveDocument(request.TargetDocument);
            double tolFt = UnitKit.MmToFeet(Math.Max(1.0, request.Arguments.Value<double?>("tolerance_mm") ?? 25.0));
            double anchZFt = UnitKit.MmToFeet(Math.Max(0.0, request.Arguments.Value<double?>("anchorage_max_z_mm") ?? 1800.0));
            double anchXyFt = UnitKit.MmToFeet(Math.Max(0.0, request.Arguments.Value<double?>("anchorage_max_xy_mm") ?? 550.0));
            double dupTolFt = UnitKit.MmToFeet(Math.Max(0.5, request.Arguments.Value<double?>("duplicate_tol_mm") ?? 5.0));
            string groupParam = (request.Arguments.Value<string>("group_by_param") ?? "WBS2").Trim();
            string subParam = (request.Arguments.Value<string>("sub_group_param") ?? "WBS4").Trim();
            double minRatio = request.Arguments.Value<double?>("min_ratio_kg_m3") ?? 30.0;
            double maxRatio = request.Arguments.Value<double?>("max_ratio_kg_m3") ?? 260.0;
            int maxSamples = Math.Max(5, Math.Min(200, request.Arguments.Value<int?>("max_samples") ?? 50));

            var allRebars = new FilteredElementCollector(doc)
                .OfClass(typeof(Rebar))
                .WhereElementIsNotElementType()
                .Cast<Rebar>()
                .ToList();

            var orphans = new JArray();
            var outsideHost = new JArray();
            var anchorageAllowed = new JArray();
            var duplicates = new JArray();
            int orphanCount = 0, outsideCount = 0, anchorageCount = 0, duplicateCount = 0;
            double totalKg = 0.0;

            var hostBbCache = new Dictionary<long, BoundingBoxXYZ?>();
            var seenByHost = new Dictionary<long, List<(long Id, long TypeId, int Qty, BoundingBoxXYZ Bb)>>();
            var groupRollup = new Dictionary<string, GroupStats>(StringComparer.OrdinalIgnoreCase);

            foreach (Rebar rb in allRebars)
            {
                long rbId = IdCompat.ToInt64(rb.Id);
                double kg = QueryStructureCommand.EstimateRebarKg(doc, rb);
                totalKg += kg;

                ElementId hostElemId = rb.GetHostId();
                long hostId = IdCompat.ToInt64(hostElemId);
                Element? host = hostId > 0 ? doc.GetElement(hostElemId) : null;

                if (host == null)
                {
                    orphanCount++;
                    if (orphans.Count < maxSamples)
                        orphans.Add(new JObject { ["rebar_id"] = rbId, ["host_id"] = hostId, ["weight_kg"] = Math.Round(kg, 2) });
                    continue;
                }

                // Group rollup by host WBS2 / WBS4 (or custom parameter)
                string g1 = ReadParamOrDefault(host, groupParam, "(sin " + groupParam + ")");
                string g2 = !string.IsNullOrEmpty(subParam) ? ReadParamOrDefault(host, subParam, string.Empty) : string.Empty;
                string gKey = string.IsNullOrEmpty(g2) ? g1 : (g1 + " / " + g2);

                if (!groupRollup.TryGetValue(gKey, out var gs))
                {
                    gs = new GroupStats { GroupKey = gKey };
                    groupRollup[gKey] = gs;
                }
                gs.RebarSets++;
                gs.RebarKg += kg;
                if (gs.HostIds.Add(hostId))
                {
                    var volP = host.get_Parameter(BuiltInParameter.HOST_VOLUME_COMPUTED);
                    if (volP != null && volP.StorageType == StorageType.Double)
                        gs.ConcreteM3 += volP.AsDouble() * 0.028316846592;
                }

                BoundingBoxXYZ? rbBb = null;
                try { rbBb = rb.get_BoundingBox(null); } catch { }
                if (rbBb == null) continue;

                // Containment check against host bbox
                if (!hostBbCache.TryGetValue(hostId, out var hostBb))
                {
                    try { hostBb = host.get_BoundingBox(null); } catch { hostBb = null; }
                    hostBbCache[hostId] = hostBb;
                }

                if (hostBb != null)
                {
                    double overX = Math.Max(0.0, Math.Max(hostBb.Min.X - rbBb.Min.X, rbBb.Max.X - hostBb.Max.X));
                    double overY = Math.Max(0.0, Math.Max(hostBb.Min.Y - rbBb.Min.Y, rbBb.Max.Y - hostBb.Max.Y));
                    double overZ = Math.Max(0.0, Math.Max(hostBb.Min.Z - rbBb.Min.Z, rbBb.Max.Z - hostBb.Max.Z));

                    if (overX > tolFt || overY > tolFt || overZ > tolFt)
                    {
                        // T56: Allow column footing horizontal hooks (XY <= anchorage_max_xy_mm & Z <= anchorage_max_z_mm)
                        // as well as vertical lap splices and tagged anchorage extensions.
                        bool xyInside = overX <= tolFt && overY <= tolFt;
                        bool isColumnOrBeam = host.Category != null &&
                            ((BuiltInCategory)IdCompat.ToInt64(host.Category.Id) == BuiltInCategory.OST_StructuralColumns ||
                             (BuiltInCategory)IdCompat.ToInt64(host.Category.Id) == BuiltInCategory.OST_StructuralFraming);
                        bool xyHookAllowed = isColumnOrBeam && overX <= anchXyFt && overY <= anchXyFt && overZ <= anchZFt;
                        string comm = (rb.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? string.Empty).ToLowerInvariant();
                        bool isAnchorageTagged = comm.Contains("anclaje") || comm.Contains("empalme") || comm.Contains("splice") || comm.Contains("dowel") || comm.Contains("gancho");
                        bool allowedAnchorage = (xyInside && overZ <= anchZFt) || xyHookAllowed || (isAnchorageTagged && overZ <= anchZFt && overX <= anchXyFt && overY <= anchXyFt);

                        if (allowedAnchorage)
                        {
                            anchorageCount++;
                            if (anchorageAllowed.Count < maxSamples)
                            {
                                anchorageAllowed.Add(new JObject
                                {
                                    ["rebar_id"] = rbId,
                                    ["host_id"] = hostId,
                                    ["z_protrusion_mm"] = Math.Round(UnitKit.FeetToMm(overZ), 1)
                                });
                            }
                        }
                        else
                        {
                            outsideCount++;
                            if (outsideHost.Count < maxSamples)
                            {
                                outsideHost.Add(new JObject
                                {
                                    ["rebar_id"] = rbId,
                                    ["host_id"] = hostId,
                                    ["over_x_mm"] = Math.Round(UnitKit.FeetToMm(overX), 1),
                                    ["over_y_mm"] = Math.Round(UnitKit.FeetToMm(overY), 1),
                                    ["over_z_mm"] = Math.Round(UnitKit.FeetToMm(overZ), 1)
                                });
                            }
                        }
                    }
                }

                // Duplicate Rebar set detection on same host
                long barTypeId = IdCompat.ToInt64(rb.GetTypeId());
                int qty = rb.Quantity;
                if (!seenByHost.TryGetValue(hostId, out var hostList))
                {
                    hostList = new List<(long, long, int, BoundingBoxXYZ)>();
                    seenByHost[hostId] = hostList;
                }

                long dupOfId = -1;
                foreach (var prev in hostList)
                {
                    if (prev.TypeId == barTypeId && prev.Qty == qty &&
                        Math.Abs(rbBb.Min.X - prev.Bb.Min.X) <= dupTolFt &&
                        Math.Abs(rbBb.Min.Y - prev.Bb.Min.Y) <= dupTolFt &&
                        Math.Abs(rbBb.Min.Z - prev.Bb.Min.Z) <= dupTolFt &&
                        Math.Abs(rbBb.Max.X - prev.Bb.Max.X) <= dupTolFt &&
                        Math.Abs(rbBb.Max.Y - prev.Bb.Max.Y) <= dupTolFt &&
                        Math.Abs(rbBb.Max.Z - prev.Bb.Max.Z) <= dupTolFt)
                    {
                        dupOfId = prev.Id;
                        break;
                    }
                }

                if (dupOfId > 0)
                {
                    duplicateCount++;
                    if (duplicates.Count < maxSamples)
                    {
                        duplicates.Add(new JObject
                        {
                            ["rebar_id"] = rbId,
                            ["duplicate_of"] = dupOfId,
                            ["host_id"] = hostId,
                            ["weight_kg"] = Math.Round(kg, 2)
                        });
                    }
                }
                else
                {
                    hostList.Add((rbId, barTypeId, qty, rbBb));
                }
            }

            var groupArr = new JArray();
            var ratioAlerts = new JArray();
            foreach (var gs in groupRollup.Values.OrderByDescending(g => g.RebarKg))
            {
                double ratio = gs.ConcreteM3 > 1e-4 ? gs.RebarKg / gs.ConcreteM3 : 0.0;
                bool outOfRange = gs.ConcreteM3 > 1e-4 && (ratio < minRatio || ratio > maxRatio);
                var gObj = new JObject
                {
                    ["group"] = gs.GroupKey,
                    ["hosts_armed"] = gs.HostIds.Count,
                    ["rebar_sets"] = gs.RebarSets,
                    ["weight_kg"] = Math.Round(gs.RebarKg, 2),
                    ["concrete_m3"] = Math.Round(gs.ConcreteM3, 2),
                    ["ratio_kg_m3"] = Math.Round(ratio, 1),
                    ["ratio_out_of_range"] = outOfRange
                };
                groupArr.Add(gObj);
                if (outOfRange) ratioAlerts.Add(gObj);
            }

            return ToolResponse.Success(request.RequestId, new JObject
            {
                ["total_rebar_sets"] = allRebars.Count,
                ["total_weight_kg"] = Math.Round(totalKg, 2),
                ["orphan_count"] = orphanCount,
                ["outside_host_count"] = outsideCount,
                ["anchorage_allowed_count"] = anchorageCount,
                ["duplicate_sets_count"] = duplicateCount,
                ["ratio_alert_count"] = ratioAlerts.Count,
                ["orphans"] = orphans,
                ["outside_host"] = outsideHost,
                ["anchorage_allowed"] = anchorageAllowed,
                ["duplicates"] = duplicates,
                ["by_group"] = groupArr,
                ["ratio_alerts"] = ratioAlerts
            }, $"Rebar audit: {allRebars.Count} set(s), {Math.Round(totalKg, 1)} kg; orphans={orphanCount}, outside={outsideCount}, anchorage_allowed={anchorageCount}, duplicates={duplicateCount}.");
        }

        private static string ReadParamOrDefault(Element el, string paramName, string fallback)
        {
            if (string.IsNullOrWhiteSpace(paramName)) return fallback;
            var p = RevitElementKit.FindParameter(el, paramName, includeType: true);
            if (p == null) return fallback;
            string v = RevitElementKit.ReadParameterDisplay(p).Trim();
            return string.IsNullOrEmpty(v) ? fallback : v;
        }
    }
}
