using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.CoreRead
{
    /*
     *    "Lo que no esta en el anfitrion, vive en el vinculo." — Marco
     */
    [ScioTool("scio_link_search", "core", "Search across all loaded Revit links using regex on family, type, name, comments, or mark; returns host-transformed bounding boxes grouped by link, category, family, and type (T40).", ReadOnly = true)]
    public sealed class LinkSearchCommand : IRevitCommand
    {
        [ScioParam("pattern", "Regex pattern (case-insensitive) matched against family, type, element name, Comments, and Mark.", Required = true)]
        public string Pattern { get; set; } = string.Empty;

        [ScioParam("link_filter", "Optional substring filter on RevitLinkInstance name or linked document title. Omit to search all loaded links.")]
        public string LinkFilter { get; set; } = string.Empty;

        [ScioParam("category", "Optional category name or BuiltInCategory filter inside each link.")]
        public string CategoryName { get; set; } = string.Empty;

        [ScioParam("param_name", "Optional extra parameter name to also test against 'pattern' (e.g. 'WBS2').")]
        public string ParamName { get; set; } = string.Empty;

        [ScioParam("bbox_mm", "Optional spatial filter in host coordinates: [minX, minY, maxX, maxY] or [minX, minY, minZ, maxX, maxY, maxZ] in mm (P14).")]
        public JArray? BboxMm { get; set; }

        [ScioParam("group_only", "When true (default), returns grouped summaries with combined host bbox_mm per (link, category, family, type) to stay compact. Set false to include individual matches up to 'limit'.")]
        public bool GroupOnly { get; set; } = true;

        [ScioParam("limit", "Maximum individual matches to return when group_only=false (default 100, max 1000).")]
        public int Limit { get; set; } = 100;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(LinkSearchCommand));

        private sealed class GroupAcc
        {
            public string LinkName { get; set; } = string.Empty;
            public string Category { get; set; } = string.Empty;
            public string Family { get; set; } = string.Empty;
            public string Type { get; set; } = string.Empty;
            public int Count { get; set; }
            public double MinX { get; set; } = double.MaxValue;
            public double MinY { get; set; } = double.MaxValue;
            public double MinZ { get; set; } = double.MaxValue;
            public double MaxX { get; set; } = double.MinValue;
            public double MaxY { get; set; } = double.MinValue;
            public double MaxZ { get; set; } = double.MinValue;
            public bool HasBbox { get; set; }
        }

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document hostDoc = context.RequireActiveDocument(request.TargetDocument);
            string pattern = (request.Arguments.Value<string>("pattern") ?? string.Empty).Trim();
            if (string.IsNullOrEmpty(pattern))
                return ToolResponse.Refusal(request.RequestId, "missing_pattern", "Provide a non-empty regex 'pattern'.");

            Regex rx;
            try
            {
                rx = new Regex(pattern, RegexOptions.IgnoreCase | RegexOptions.Compiled, TimeSpan.FromSeconds(2));
            }
            catch (Exception ex)
            {
                return ToolResponse.Refusal(request.RequestId, "invalid_regex", $"Invalid regex '{pattern}': {ex.Message}");
            }

            string linkFilter = (request.Arguments.Value<string>("link_filter") ?? string.Empty).Trim();
            string catFilter = (request.Arguments.Value<string>("category") ?? string.Empty).Trim();
            string extraParam = (request.Arguments.Value<string>("param_name") ?? string.Empty).Trim();
            bool groupOnly = request.Arguments.Value<bool?>("group_only") ?? true;
            int limit = Math.Max(1, Math.Min(1000, request.Arguments.Value<int?>("limit") ?? 100));

            bool hasBboxFilter = false, hasZFilter = false;
            double fMinX = 0, fMinY = 0, fMinZ = 0, fMaxX = 0, fMaxY = 0, fMaxZ = 0;
            if (request.Arguments["bbox_mm"] is JArray bbArr && bbArr.Count >= 4)
            {
                hasBboxFilter = true;
                if (bbArr.Count >= 6)
                {
                    hasZFilter = true;
                    fMinX = Math.Min(bbArr[0].Value<double>(), bbArr[3].Value<double>());
                    fMaxX = Math.Max(bbArr[0].Value<double>(), bbArr[3].Value<double>());
                    fMinY = Math.Min(bbArr[1].Value<double>(), bbArr[4].Value<double>());
                    fMaxY = Math.Max(bbArr[1].Value<double>(), bbArr[4].Value<double>());
                    fMinZ = Math.Min(bbArr[2].Value<double>(), bbArr[5].Value<double>());
                    fMaxZ = Math.Max(bbArr[2].Value<double>(), bbArr[5].Value<double>());
                }
                else
                {
                    fMinX = Math.Min(bbArr[0].Value<double>(), bbArr[2].Value<double>());
                    fMaxX = Math.Max(bbArr[0].Value<double>(), bbArr[2].Value<double>());
                    fMinY = Math.Min(bbArr[1].Value<double>(), bbArr[3].Value<double>());
                    fMaxY = Math.Max(bbArr[1].Value<double>(), bbArr[3].Value<double>());
                }
            }

            BuiltInCategory? bic = !string.IsNullOrEmpty(catFilter)
                ? RevitElementKit.ResolveBuiltInCategory(catFilter)
                : null;

            var links = new FilteredElementCollector(hostDoc)
                .OfClass(typeof(RevitLinkInstance))
                .Cast<RevitLinkInstance>()
                .ToList();

            var groups = new Dictionary<string, GroupAcc>(StringComparer.OrdinalIgnoreCase);
            var matches = new JArray();
            int linksScanned = 0;
            int totalMatched = 0;

            foreach (var li in links)
            {
                Document? linkDoc = li.GetLinkDocument();
                if (linkDoc == null) continue;

                string linkLabel = !string.IsNullOrEmpty(linkDoc.Title) ? linkDoc.Title : (li.Name ?? string.Empty);
                if (!string.IsNullOrEmpty(linkFilter) &&
                    linkLabel.IndexOf(linkFilter, StringComparison.OrdinalIgnoreCase) < 0 &&
                    (li.Name ?? string.Empty).IndexOf(linkFilter, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                linksScanned++;
                Transform xf = li.GetTotalTransform();
                var typeCache = new Dictionary<long, (string fam, string type)>();

                FilteredElementCollector col = bic.HasValue
                    ? new FilteredElementCollector(linkDoc).OfCategory(bic.Value).WhereElementIsNotElementType()
                    : new FilteredElementCollector(linkDoc).WhereElementIsNotElementType();

                foreach (Element el in col)
                {
                    Category? cat = el.Category;
                    if (cat == null || cat.CategoryType != CategoryType.Model) continue;
                    if (el is ElementType || el is View || el is Level) continue;
                    if (!bic.HasValue && !string.IsNullOrEmpty(catFilter) &&
                        (cat.Name ?? string.Empty).IndexOf(catFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        continue;

                    long typeId = IdCompat.ToInt64(el.GetTypeId());
                    string famName = string.Empty;
                    string typeName = el.Name ?? string.Empty;
                    if (typeId > 0)
                    {
                        if (!typeCache.TryGetValue(typeId, out var pair))
                        {
                            var et = linkDoc.GetElement(el.GetTypeId()) as ElementType;
                            pair = (et?.FamilyName ?? string.Empty, et?.Name ?? el.Name ?? string.Empty);
                            typeCache[typeId] = pair;
                        }
                        famName = pair.fam;
                        typeName = pair.type;
                    }

                    string comments = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS)?.AsString() ?? string.Empty;
                    string mark = el.get_Parameter(BuiltInParameter.ALL_MODEL_MARK)?.AsString() ?? string.Empty;
                    string extraVal = string.Empty;
                    if (!string.IsNullOrEmpty(extraParam))
                    {
                        var ep = RevitElementKit.FindParameter(el, extraParam, includeType: true);
                        if (ep != null) extraVal = RevitElementKit.ReadParameterDisplay(ep);
                    }

                    bool isMatch = rx.IsMatch(famName) || rx.IsMatch(typeName) || rx.IsMatch(el.Name ?? string.Empty)
                        || (!string.IsNullOrEmpty(comments) && rx.IsMatch(comments))
                        || (!string.IsNullOrEmpty(mark) && rx.IsMatch(mark))
                        || (!string.IsNullOrEmpty(extraVal) && rx.IsMatch(extraVal));
                    if (!isMatch) continue;

                    totalMatched++;

                    double minX = 0, minY = 0, minZ = 0, maxX = 0, maxY = 0, maxZ = 0;
                    bool hasBb = TryGetTransformedBboxMm(el, xf, out minX, out minY, out minZ, out maxX, out maxY, out maxZ);
                    if (hasBboxFilter)
                    {
                        if (!hasBb) continue;
                        if (maxX < fMinX || minX > fMaxX || maxY < fMinY || minY > fMaxY) continue;
                        if (hasZFilter && (maxZ < fMinZ || minZ > fMaxZ)) continue;
                    }

                    string gKey = $"{linkLabel}\u001f{cat.Name}\u001f{famName}\u001f{typeName}";
                    if (!groups.TryGetValue(gKey, out var g))
                    {
                        g = new GroupAcc { LinkName = linkLabel, Category = cat.Name ?? string.Empty, Family = famName, Type = typeName };
                        groups[gKey] = g;
                    }
                    g.Count++;
                    if (hasBb)
                    {
                        g.HasBbox = true;
                        if (minX < g.MinX) g.MinX = minX;
                        if (minY < g.MinY) g.MinY = minY;
                        if (minZ < g.MinZ) g.MinZ = minZ;
                        if (maxX > g.MaxX) g.MaxX = maxX;
                        if (maxY > g.MaxY) g.MaxY = maxY;
                        if (maxZ > g.MaxZ) g.MaxZ = maxZ;
                    }

                    if (!groupOnly && matches.Count < limit)
                    {
                        var mObj = new JObject
                        {
                            ["link"] = linkLabel,
                            ["id"] = IdCompat.ToInt64(el.Id),
                            ["category"] = cat.Name ?? string.Empty,
                            ["family"] = famName,
                            ["type"] = typeName
                        };
                        if (!string.IsNullOrEmpty(comments)) mObj["comments"] = comments;
                        if (!string.IsNullOrEmpty(mark)) mObj["mark"] = mark;
                        if (hasBb)
                        {
                            mObj["bbox_mm"] = new JArray(
                                Math.Round(minX, 1), Math.Round(minY, 1), Math.Round(minZ, 1),
                                Math.Round(maxX, 1), Math.Round(maxY, 1), Math.Round(maxZ, 1));
                        }
                        matches.Add(mObj);
                    }
                }
            }

            var groupArr = new JArray();
            foreach (var g in groups.Values.OrderByDescending(x => x.Count).ThenBy(x => x.LinkName))
            {
                var gObj = new JObject
                {
                    ["link"] = g.LinkName,
                    ["category"] = g.Category,
                    ["family"] = g.Family,
                    ["type"] = g.Type,
                    ["count"] = g.Count
                };
                if (g.HasBbox)
                {
                    gObj["bbox_mm"] = new JArray(
                        Math.Round(g.MinX, 1), Math.Round(g.MinY, 1), Math.Round(g.MinZ, 1),
                        Math.Round(g.MaxX, 1), Math.Round(g.MaxY, 1), Math.Round(g.MaxZ, 1));
                }
                groupArr.Add(gObj);
            }

            var payload = new JObject
            {
                ["pattern"] = pattern,
                ["links_scanned"] = linksScanned,
                ["total_matched"] = totalMatched,
                ["group_count"] = groupArr.Count,
                ["groups"] = groupArr
            };
            if (!groupOnly) payload["matches"] = matches;

            return ToolResponse.Success(request.RequestId, payload,
                $"Matched {totalMatched} element(s) across {linksScanned} link(s) in {groupArr.Count} group(s).");
        }

        private static bool TryGetTransformedBboxMm(
            Element el, Transform xf,
            out double minX, out double minY, out double minZ,
            out double maxX, out double maxY, out double maxZ)
        {
            minX = minY = minZ = maxX = maxY = maxZ = 0.0;
            BoundingBoxXYZ? bb = null;
            try { bb = el.get_BoundingBox(null); } catch { }
            if (bb == null) return false;

            double x0 = bb.Min.X, y0 = bb.Min.Y, z0 = bb.Min.Z;
            double x1 = bb.Max.X, y1 = bb.Max.Y, z1 = bb.Max.Z;
            XYZ[] corners =
            {
                xf.OfPoint(new XYZ(x0, y0, z0)), xf.OfPoint(new XYZ(x1, y0, z0)),
                xf.OfPoint(new XYZ(x0, y1, z0)), xf.OfPoint(new XYZ(x1, y1, z0)),
                xf.OfPoint(new XYZ(x0, y0, z1)), xf.OfPoint(new XYZ(x1, y0, z1)),
                xf.OfPoint(new XYZ(x0, y1, z1)), xf.OfPoint(new XYZ(x1, y1, z1))
            };
            minX = UnitKit.FeetToMm(corners.Min(c => c.X));
            minY = UnitKit.FeetToMm(corners.Min(c => c.Y));
            minZ = UnitKit.FeetToMm(corners.Min(c => c.Z));
            maxX = UnitKit.FeetToMm(corners.Max(c => c.X));
            maxY = UnitKit.FeetToMm(corners.Max(c => c.Y));
            maxZ = UnitKit.FeetToMm(corners.Max(c => c.Z));
            return true;
        }
    }
}
