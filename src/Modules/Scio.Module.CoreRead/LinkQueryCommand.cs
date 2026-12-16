using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.CoreRead
{
    [ScioTool("scio_link_query", "core", "Read-only query of elements inside a linked Revit model (RevitLinkInstance), returning bounding boxes and optional locations transformed into host coordinates (mm). Omit link_name/link_instance_id to list loaded links.", ReadOnly = true)]
    public sealed class LinkQueryCommand : IRevitCommand
    {
        [ScioParam("link_name", "Substring or exact name of the RevitLinkInstance or linked document title.")]
        public string LinkName { get; set; } = string.Empty;

        [ScioParam("link_instance_id", "Explicit RevitLinkInstance ElementId in the host document.")]
        public long? LinkInstanceId { get; set; }

        [ScioParam("category", "Category name or BuiltInCategory inside the linked document (e.g. Stairs, Walls, Doors).")]
        public string CategoryName { get; set; } = string.Empty;

        [ScioParam("level", "Optional level name filter inside the linked document.")]
        public string LevelName { get; set; } = string.Empty;

        [ScioParam("family", "Optional family name substring filter.")]
        public string FamilyFilter { get; set; } = string.Empty;

        [ScioParam("type", "Optional type name substring filter.")]
        public string TypeFilter { get; set; } = string.Empty;

        [ScioParam("param_name", "Optional parameter name to filter by.")]
        public string ParamName { get; set; } = string.Empty;

        [ScioParam("param_value", "Optional expected value substring when param_name is set.")]
        public string ParamValue { get; set; } = string.Empty;

        [ScioParam("fields", "Optional list of fields/parameter names to project (e.g. ['id','family','type','level','bbox_mm']).")]
        public List<string>? Fields { get; set; }

        [ScioParam("format", "Output format: 'objects' (default) or 'rows' (compact array-of-arrays).", EnumValues = new[] { "objects", "rows" })]
        public string Format { get; set; } = "objects";

        [ScioParam("group_by", "Optional field/parameter name (e.g. 'type', 'level', 'WBS2') to return server-side counts grouped by value instead of streaming individual elements.")]
        public string GroupBy { get; set; } = string.Empty;

        [ScioParam("include_bbox", "If true (default), include host-transformed bounding box in mm.")]
        public bool IncludeBbox { get; set; } = true;

        [ScioParam("include_location", "If true, include host-transformed LocationCurve/LocationPoint in mm (default false).")]
        public bool IncludeLocation { get; set; } = false;

        [ScioParam("limit", "Maximum elements to return (default 200, max 2000).")]
        public int Limit { get; set; } = 200;

        [ScioParam("offset", "Number of matched elements to skip for pagination.")]
        public int Offset { get; set; }

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(LinkQueryCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document hostDoc = context.RequireActiveDocument(request.TargetDocument);

            var allLinks = new FilteredElementCollector(hostDoc)
                .OfClass(typeof(RevitLinkInstance))
                .Cast<RevitLinkInstance>()
                .ToList();

            string linkName = (request.Arguments.Value<string>("link_name") ?? string.Empty).Trim();
            long? linkInstId = request.Arguments.Value<long?>("link_instance_id");

            if (string.IsNullOrEmpty(linkName) && !linkInstId.HasValue)
            {
                var linksArr = new JArray();
                foreach (var li in allLinks)
                {
                    Document? ld = li.GetLinkDocument();
                    Transform xf = li.GetTotalTransform();
                    linksArr.Add(new JObject
                    {
                        ["link_instance_id"] = IdCompat.ToInt64(li.Id),
                        ["name"] = li.Name ?? string.Empty,
                        ["linked_title"] = ld?.Title ?? string.Empty,
                        ["is_loaded"] = ld != null,
                        ["origin_mm"] = new JArray(
                            Math.Round(UnitKit.FeetToMm(xf.Origin.X), 1),
                            Math.Round(UnitKit.FeetToMm(xf.Origin.Y), 1),
                            Math.Round(UnitKit.FeetToMm(xf.Origin.Z), 1))
                    });
                }
                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["link_count"] = linksArr.Count,
                    ["links"] = linksArr
                }, $"Listed {linksArr.Count} RevitLinkInstance(s). Pass 'link_name' or 'link_instance_id' to query elements.");
            }

            RevitLinkInstance? targetLink = null;
            if (linkInstId.HasValue && linkInstId.Value > 0)
                targetLink = allLinks.FirstOrDefault(li => IdCompat.ToInt64(li.Id) == linkInstId.Value);
            if (targetLink == null && !string.IsNullOrEmpty(linkName))
            {
                // Prefer loaded instances first when multiple RevitLinkInstances share a name/prefix.
                var orderedLinks = allLinks.OrderByDescending(li => li.GetLinkDocument() != null).ToList();
                targetLink = orderedLinks.FirstOrDefault(li =>
                    string.Equals(li.Name, linkName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(li.GetLinkDocument()?.Title, linkName, StringComparison.OrdinalIgnoreCase))
                    ?? orderedLinks.FirstOrDefault(li =>
                        (li.Name ?? string.Empty).IndexOf(linkName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                        (li.GetLinkDocument()?.Title ?? string.Empty).IndexOf(linkName, StringComparison.OrdinalIgnoreCase) >= 0);
            }

            if (targetLink == null)
                return ToolResponse.Refusal(request.RequestId, "link_not_found", $"No RevitLinkInstance matched '{linkName}' / id {linkInstId}. Check loaded_links in details.", details: BuildLinkStatusDetails(allLinks));

            Document? linkDoc = targetLink.GetLinkDocument();
            if (linkDoc == null)
                return ToolResponse.Refusal(request.RequestId, "link_not_loaded", $"Revit link '{targetLink.Name}' is currently unloaded. Check loaded_links in details (do not retry unloaded links).", details: BuildLinkStatusDetails(allLinks));

            Transform totalTransform = targetLink.GetTotalTransform();

            string? catArg = request.Arguments.Value<string>("category");
            string? levelArg = request.Arguments.Value<string>("level");
            string? familyArg = request.Arguments.Value<string>("family");
            string? typeArg = request.Arguments.Value<string>("type");
            string? paramName = request.Arguments.Value<string>("param_name");
            string? paramVal = request.Arguments.Value<string>("param_value");
            bool includeBbox = request.Arguments.Value<bool?>("include_bbox") ?? true;
            bool includeLocation = request.Arguments.Value<bool?>("include_location") ?? false;
            string format = (request.Arguments.Value<string>("format") ?? "objects").Trim().ToLowerInvariant();
            string groupBy = (request.Arguments.Value<string>("group_by") ?? string.Empty).Trim();
            var fields = (request.Arguments["fields"] as JArray)?
                .Select(t => t?.ToString()?.Trim() ?? string.Empty)
                .Where(s => !string.IsNullOrEmpty(s))
                .ToList() ?? new List<string>();
            if (format == "rows" && fields.Count == 0)
            {
                fields = new List<string> { "id", "category", "family", "type", "level" };
                if (includeBbox) fields.Add("bbox_mm");
                if (includeLocation) fields.Add("location");
            }
            int limit = Math.Max(1, Math.Min(2000, request.Arguments.Value<int?>("limit") ?? 200));
            int offset = Math.Max(0, request.Arguments.Value<int?>("offset") ?? 0);

            var collector = new FilteredElementCollector(linkDoc).WhereElementIsNotElementType();
            if (!string.IsNullOrWhiteSpace(catArg))
            {
                var cat = RevitElementKit.ResolveDocumentCategory(linkDoc, catArg);
                if (cat == null)
                    return ToolResponse.Refusal(request.RequestId, "unknown_category", $"Category '{catArg}' not found in linked document '{linkDoc.Title}'.");
                collector = collector.OfCategoryId(cat.Id);
            }

            ElementId? targetLevelId = null;
            if (!string.IsNullOrWhiteSpace(levelArg))
            {
                var lvl = new FilteredElementCollector(linkDoc).OfClass(typeof(Level)).Cast<Level>()
                    .FirstOrDefault(l => string.Equals(l.Name, levelArg, StringComparison.OrdinalIgnoreCase));
                if (lvl == null)
                    return ToolResponse.Refusal(request.RequestId, "unknown_level", $"Level '{levelArg}' not found in linked document '{linkDoc.Title}'.");
                targetLevelId = lvl.Id;
            }

            int totalMatched = 0;
            var items = new JArray();
            var groupCounts = !string.IsNullOrEmpty(groupBy)
                ? new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase)
                : null;

            foreach (Element el in collector)
            {
                if (el.Category == null) continue;
                if (targetLevelId != null && el.LevelId != targetLevelId) continue;

                var et = linkDoc.GetElement(el.GetTypeId()) as ElementType;
                if (!string.IsNullOrWhiteSpace(familyArg) &&
                    (et?.FamilyName ?? string.Empty).IndexOf(familyArg, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;
                if (!string.IsNullOrWhiteSpace(typeArg) &&
                    (et?.Name ?? el.Name ?? string.Empty).IndexOf(typeArg, StringComparison.OrdinalIgnoreCase) < 0)
                    continue;

                if (!string.IsNullOrWhiteSpace(paramName))
                {
                    var p = RevitElementKit.FindParameter(el, paramName!, includeType: true);
                    if (p == null) continue;
                    if (!string.IsNullOrWhiteSpace(paramVal))
                    {
                        string display = RevitElementKit.ReadParameterDisplay(p);
                        if (display.IndexOf(paramVal, StringComparison.OrdinalIgnoreCase) < 0)
                            continue;
                    }
                }

                totalMatched++;
                if (groupCounts != null)
                {
                    string gKey = ReadLinkField(linkDoc, el, et, groupBy, totalTransform)?.ToString() ?? string.Empty;
                    if (string.IsNullOrWhiteSpace(gKey)) gKey = "(empty)";
                    groupCounts[gKey] = groupCounts.TryGetValue(gKey, out int gc) ? gc + 1 : 1;
                    continue;
                }
                if (totalMatched <= offset) continue;
                if (items.Count >= limit) continue;

                if (fields.Count > 0)
                {
                    if (format == "rows")
                    {
                        var row = new JArray();
                        foreach (string f in fields) row.Add(ReadLinkField(linkDoc, el, et, f, totalTransform));
                        items.Add(row);
                    }
                    else
                    {
                        var obj = new JObject();
                        foreach (string f in fields) obj[f] = ReadLinkField(linkDoc, el, et, f, totalTransform);
                        items.Add(obj);
                    }
                }
                else
                {
                    var obj = RevitElementKit.SummarizeElement(el, includeParams: false, includeBbox: false, includeLocation: false);
                    if (includeBbox)
                    {
                        var bb = RevitElementKit.SerializeBoundingBoxMm(el.get_BoundingBox(null), totalTransform);
                        if (bb != null) obj["bbox_mm"] = bb;
                    }
                    if (includeLocation)
                    {
                        var loc = RevitElementKit.SerializeLocationMm(el, totalTransform);
                        if (loc != null) obj["location"] = loc;
                    }
                    items.Add(obj);
                }
            }

            if (groupCounts != null)
            {
                var groupsObj = new JObject();
                foreach (var kv in groupCounts.OrderByDescending(k => k.Value).ThenBy(k => k.Key))
                    groupsObj[kv.Key] = kv.Value;
                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["link_instance_id"] = IdCompat.ToInt64(targetLink.Id),
                    ["link_name"] = targetLink.Name ?? string.Empty,
                    ["linked_document"] = linkDoc.Title,
                    ["total_matched"] = totalMatched,
                    ["group_by"] = groupBy,
                    ["group_count"] = groupCounts.Count,
                    ["groups"] = groupsObj
                }, $"Grouped {totalMatched} linked element(s) from '{linkDoc.Title}' into {groupCounts.Count} '{groupBy}' bucket(s).");
            }

            var data = new JObject
            {
                ["link_instance_id"] = IdCompat.ToInt64(targetLink.Id),
                ["link_name"] = targetLink.Name ?? string.Empty,
                ["linked_document"] = linkDoc.Title,
                ["coordinates"] = "host_mm",
                ["total_matched"] = totalMatched,
                ["returned"] = items.Count,
                ["offset"] = offset,
                ["limit"] = limit,
                ["format"] = format
            };
            if (format == "rows")
            {
                data["columns"] = new JArray(fields);
                data["rows"] = items;
            }
            else
            {
                data["elements"] = items;
            }

            return ToolResponse.Success(request.RequestId, data, $"Queried {items.Count} of {totalMatched} linked element(s) from '{linkDoc.Title}'.");
        }

        private static JObject BuildLinkStatusDetails(List<RevitLinkInstance> allLinks)
        {
            var loaded = new JArray();
            var unloaded = new JArray();
            foreach (var li in allLinks)
            {
                Document? ld = li.GetLinkDocument();
                if (ld != null)
                {
                    loaded.Add(new JObject
                    {
                        ["link_instance_id"] = IdCompat.ToInt64(li.Id),
                        ["name"] = li.Name ?? string.Empty,
                        ["linked_title"] = ld.Title ?? string.Empty
                    });
                }
                else
                {
                    unloaded.Add(new JObject
                    {
                        ["link_instance_id"] = IdCompat.ToInt64(li.Id),
                        ["name"] = li.Name ?? string.Empty
                    });
                }
            }
            return new JObject
            {
                ["loaded_count"] = loaded.Count,
                ["unloaded_count"] = unloaded.Count,
                ["loaded_links"] = loaded,
                ["unloaded_links"] = unloaded
            };
        }

        private static JToken ReadLinkField(Document linkDoc, Element el, ElementType? et, string field, Transform xf)
        {
            switch (field.Trim().ToLowerInvariant())
            {
                case "id":
                case "element_id":
                    return IdCompat.ToInt64(el.Id);
                case "unique_id":
                    return el.UniqueId ?? string.Empty;
                case "category":
                    return el.Category?.Name ?? string.Empty;
                case "family":
                    return et?.FamilyName ?? string.Empty;
                case "type":
                    return et?.Name ?? el.Name ?? string.Empty;
                case "name":
                    return el.Name ?? string.Empty;
                case "level":
                    return (el.LevelId != null && el.LevelId != ElementId.InvalidElementId)
                        ? (linkDoc.GetElement(el.LevelId)?.Name ?? string.Empty)
                        : string.Empty;
                case "bbox_mm":
                    return (JToken?)RevitElementKit.SerializeBoundingBoxMm(el.get_BoundingBox(null), xf) ?? JValue.CreateNull();
                case "location":
                    return (JToken?)RevitElementKit.SerializeLocationMm(el, xf) ?? JValue.CreateNull();
                default:
                    return RevitElementKit.ReadParameterDisplay(RevitElementKit.FindParameter(el, field, includeType: true));
            }
        }
    }
}
