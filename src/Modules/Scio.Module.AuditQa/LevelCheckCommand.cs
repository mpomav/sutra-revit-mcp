using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.AuditQa
{
    [ScioTool("scio_level_check", "audit", "Compare structural (EST) elevations (foundations, columns, floors, framing) against linked architecture (ARQ) floor/roof elevations and optional plan reference levels (e.g. 'NPT=+0.15; NFZ=-1.50; techo=+3.00') for a zone (WBS2 / parameter filter or bbox_mm).", ReadOnly = true)]
    public sealed class LevelCheckCommand : IRevitCommand
    {
        [ScioParam("link_name", "Optional ARQ RevitLinkInstance name substring to compare against.")]
        public string LinkName { get; set; } = string.Empty;

        [ScioParam("zone_param", "Optional parameter name to define the zone (e.g. 'WBS2').")]
        public string ZoneParam { get; set; } = string.Empty;

        [ScioParam("zone_value", "Optional substring value for zone_param (e.g. '09', '13', 'HOTEL').")]
        public string ZoneValue { get; set; } = string.Empty;

        [ScioParam("bbox_mm", "Optional 2D XY bounding box [minX, minY, maxX, maxY] in host mm to restrict the zone.")]
        public List<double>? BboxMm { get; set; }

        [ScioParam("datum_m", "Optional base datum elevation in meters (added to relative reference_levels like NPT=+0.15).")]
        public double? DatumM { get; set; }

        [ScioParam("reference_levels", "Optional plan target levels as string ('NPT=+0.15; NFZ=-1.50; techo=+3.00') or JSON object ({ NPT: 0.15, NFZ: -1.50 }).")]
        public JToken? ReferenceLevels { get; set; }

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(LevelCheckCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document doc = context.RequireActiveDocument(request.TargetDocument);
            string linkName = (request.Arguments.Value<string>("link_name") ?? string.Empty).Trim();
            string zoneParam = (request.Arguments.Value<string>("zone_param") ?? string.Empty).Trim();
            string zoneValue = (request.Arguments.Value<string>("zone_value") ?? string.Empty).Trim();
            double datumMm = (request.Arguments.Value<double?>("datum_m") ?? 0.0) * 1000.0;

            bool hasBbox = false;
            double minX = double.PositiveInfinity, minY = double.PositiveInfinity;
            double maxX = double.NegativeInfinity, maxY = double.NegativeInfinity;
            if (request.Arguments["bbox_mm"] is JArray bbArr && bbArr.Count >= 4)
            {
                minX = Math.Min(bbArr[0].Value<double>(), bbArr[2].Value<double>());
                maxX = Math.Max(bbArr[0].Value<double>(), bbArr[2].Value<double>());
                minY = Math.Min(bbArr[1].Value<double>(), bbArr[3].Value<double>());
                maxY = Math.Max(bbArr[1].Value<double>(), bbArr[3].Value<double>());
                hasBbox = true;
            }

            bool FilterHost(Element el, out double eMinZ, out double eMaxZ)
            {
                eMinZ = eMaxZ = 0.0;
                var bb = el.get_BoundingBox(null);
                if (bb == null) return false;
                double x0 = UnitKit.FeetToMm(bb.Min.X), x1 = UnitKit.FeetToMm(bb.Max.X);
                double y0 = UnitKit.FeetToMm(bb.Min.Y), y1 = UnitKit.FeetToMm(bb.Max.Y);
                eMinZ = UnitKit.FeetToMm(bb.Min.Z);
                eMaxZ = UnitKit.FeetToMm(bb.Max.Z);

                if (!string.IsNullOrEmpty(zoneParam))
                {
                    var p = RevitElementKit.FindParameter(el, zoneParam, includeType: true);
                    if (p == null) return false;
                    if (!string.IsNullOrEmpty(zoneValue) &&
                        RevitElementKit.ReadParameterDisplay(p).IndexOf(zoneValue, StringComparison.OrdinalIgnoreCase) < 0)
                        return false;
                }
                if (hasBbox && (x1 < minX || x0 > maxX || y1 < minY || y0 > maxY))
                    return false;

                // Expand auto-zone bbox from matched EST elements so ARQ link lookup uses the same footprint
                if (!hasBbox && !string.IsNullOrEmpty(zoneParam))
                {
                    if (x0 < minX) minX = x0; if (x1 > maxX) maxX = x1;
                    if (y0 < minY) minY = y0; if (y1 > maxY) maxY = y1;
                }
                return true;
            }

            var estFound = CollectZStats(doc, BuiltInCategory.OST_StructuralFoundation, FilterHost);
            var estCols = CollectZStats(doc, BuiltInCategory.OST_StructuralColumns, FilterHost);
            var estFloors = CollectZStats(doc, BuiltInCategory.OST_Floors, FilterHost);
            var estBeams = CollectZStats(doc, BuiltInCategory.OST_StructuralFraming, FilterHost);

            bool hasZoneFootprint = !double.IsInfinity(minX) && !double.IsInfinity(maxX);

            JObject? arqObj = null;
            double? arqFloorTopMm = null;
            if (!string.IsNullOrEmpty(linkName))
            {
                var linkInst = new FilteredElementCollector(doc)
                    .OfClass(typeof(RevitLinkInstance))
                    .Cast<RevitLinkInstance>()
                    .FirstOrDefault(li =>
                        (li.Name ?? string.Empty).IndexOf(linkName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (li.GetLinkDocument()?.Title ?? string.Empty).IndexOf(linkName, StringComparison.OrdinalIgnoreCase) >= 0);

                Document? linkDoc = linkInst?.GetLinkDocument();
                if (linkInst != null && linkDoc != null)
                {
                    Transform xf = linkInst.GetTotalTransform();
                    double pad = 500.0;
                    bool FilterLink(Element el, out double eMinZ, out double eMaxZ)
                    {
                        eMinZ = eMaxZ = 0.0;
                        var bb = el.get_BoundingBox(null);
                        if (bb == null) return false;
                        var pMin = xf.OfPoint(bb.Min);
                        var pMax = xf.OfPoint(bb.Max);
                        double x0 = UnitKit.FeetToMm(Math.Min(pMin.X, pMax.X));
                        double x1 = UnitKit.FeetToMm(Math.Max(pMin.X, pMax.X));
                        double y0 = UnitKit.FeetToMm(Math.Min(pMin.Y, pMax.Y));
                        double y1 = UnitKit.FeetToMm(Math.Max(pMin.Y, pMax.Y));
                        eMinZ = UnitKit.FeetToMm(Math.Min(pMin.Z, pMax.Z));
                        eMaxZ = UnitKit.FeetToMm(Math.Max(pMin.Z, pMax.Z));
                        if (hasZoneFootprint && (x1 < minX - pad || x0 > maxX + pad || y1 < minY - pad || y0 > maxY + pad))
                            return false;
                        return true;
                    }

                    var arqFloors = CollectZStats(linkDoc, BuiltInCategory.OST_Floors, FilterLink);
                    var arqRoofs = CollectZStats(linkDoc, BuiltInCategory.OST_Roofs, FilterLink);
                    arqFloorTopMm = arqFloors.MinTopMm;

                    arqObj = new JObject
                    {
                        ["link_name"] = linkInst.Name ?? linkDoc.Title,
                        ["floors"] = arqFloors.ToJson(),
                        ["roofs"] = arqRoofs.ToJson()
                    };
                }
            }

            var refTargets = ParseReferenceLevels(request.Arguments["reference_levels"]);
            var refDeltas = new JObject();
            foreach (var kv in refTargets)
            {
                double targetAbsMm = datumMm + kv.Value * 1000.0;
                string keyLower = kv.Key.ToLowerInvariant();
                double? actualMm = null;
                if (keyLower.Contains("nfz") || keyLower.Contains("cim")) actualMm = estFound.MinBottomMm;
                else if (keyLower.Contains("nsc") || keyLower.Contains("base")) actualMm = estCols.MinBottomMm;
                else if (keyLower.Contains("techo") || keyLower.Contains("losa") || keyLower.Contains("roof")) actualMm = estBeams.MaxTopMm ?? estFloors.MaxTopMm;
                else if (keyLower.Contains("npt") || keyLower.Contains("piso")) actualMm = arqFloorTopMm ?? estFloors.MinTopMm;

                refDeltas[kv.Key] = new JObject
                {
                    ["target_mm"] = Math.Round(targetAbsMm, 1),
                    ["actual_mm"] = actualMm.HasValue ? (JToken)Math.Round(actualMm.Value, 1) : JValue.CreateNull(),
                    ["delta_mm"] = actualMm.HasValue ? (JToken)Math.Round(actualMm.Value - targetAbsMm, 1) : JValue.CreateNull()
                };
            }

            var data = new JObject
            {
                ["zone"] = !string.IsNullOrEmpty(zoneParam) ? $"{zoneParam}={zoneValue}" : "bbox",
                ["est"] = new JObject
                {
                    ["foundations"] = estFound.ToJson(),
                    ["columns"] = estCols.ToJson(),
                    ["floors"] = estFloors.ToJson(),
                    ["framing"] = estBeams.ToJson()
                }
            };
            if (arqObj != null)
            {
                data["arq"] = arqObj;
                if (arqFloorTopMm.HasValue && estFloors.MinTopMm.HasValue)
                    data["est_vs_arq_floor_delta_mm"] = Math.Round(estFloors.MinTopMm.Value - arqFloorTopMm.Value, 1);
            }
            if (refDeltas.Count > 0)
                data["reference_deltas"] = refDeltas;

            return ToolResponse.Success(request.RequestId, data, "Completed EST vs ARQ elevation check.");
        }

        private sealed class ZStats
        {
            public int Count;
            public double? MinBottomMm;
            public double? MaxBottomMm;
            public double? MinTopMm;
            public double? MaxTopMm;

            public JObject ToJson() => new JObject
            {
                ["count"] = Count,
                ["min_bottom_mm"] = MinBottomMm.HasValue ? (JToken)Math.Round(MinBottomMm.Value, 1) : JValue.CreateNull(),
                ["max_bottom_mm"] = MaxBottomMm.HasValue ? (JToken)Math.Round(MaxBottomMm.Value, 1) : JValue.CreateNull(),
                ["min_top_mm"] = MinTopMm.HasValue ? (JToken)Math.Round(MinTopMm.Value, 1) : JValue.CreateNull(),
                ["max_top_mm"] = MaxTopMm.HasValue ? (JToken)Math.Round(MaxTopMm.Value, 1) : JValue.CreateNull()
            };
        }

        private delegate bool ElementFilter(Element el, out double minZ, out double maxZ);

        private static ZStats CollectZStats(Document doc, BuiltInCategory bic, ElementFilter filter)
        {
            var st = new ZStats();
            foreach (var el in new FilteredElementCollector(doc).OfCategory(bic).WhereElementIsNotElementType())
            {
                if (!filter(el, out double z0, out double z1)) continue;
                st.Count++;
                if (!st.MinBottomMm.HasValue || z0 < st.MinBottomMm.Value) st.MinBottomMm = z0;
                if (!st.MaxBottomMm.HasValue || z0 > st.MaxBottomMm.Value) st.MaxBottomMm = z0;
                if (!st.MinTopMm.HasValue || z1 < st.MinTopMm.Value) st.MinTopMm = z1;
                if (!st.MaxTopMm.HasValue || z1 > st.MaxTopMm.Value) st.MaxTopMm = z1;
            }
            return st;
        }

        private static Dictionary<string, double> ParseReferenceLevels(JToken? tok)
        {
            var dict = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
            if (tok == null || tok.Type == JTokenType.Null) return dict;
            if (tok is JObject jo)
            {
                foreach (var p in jo.Properties())
                    if (double.TryParse(p.Value.ToString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                        dict[p.Name.Trim()] = v;
                return dict;
            }
            string raw = tok.ToString();
            foreach (Match m in Regex.Matches(raw, @"([A-Za-z0-9_]+)\s*[:=]\s*([+-]?\d+(?:\.\d+)?)"))
            {
                if (double.TryParse(m.Groups[2].Value, NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
                    dict[m.Groups[1].Value.Trim()] = v;
            }
            return dict;
        }
    }
}
