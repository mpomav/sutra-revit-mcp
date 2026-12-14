using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.CoreRead
{
    /// <summary>
    /// T28: Compact batch element inspector returning family, type, orientation (facing/hand/rotation),
    /// pinned state, group membership, host, location, bbox, optional sketch contours, and instance/type parameters
    /// in a single call instead of Python scripts.
    /// </summary>
    [ScioTool("scio_element_info", "core", "Inspect one or more elements in full detail (family, type, orientation, pinned, group_id, host_id, location, bbox, optional sketch & parameters) in one compact call (T28).", ReadOnly = true)]
    public sealed class ElementInfoCommand : IRevitCommand
    {
        [ScioParam("ids", "Array of element IDs to inspect (max 200 per call).", Required = true)]
        public List<long> Ids { get; set; } = new List<long>();

        [ScioParam("include_params", "When true (default), include non-empty instance parameters.")]
        public bool IncludeParams { get; set; } = true;

        [ScioParam("include_type_params", "When true, include non-empty type parameters (default false).")]
        public bool IncludeTypeParams { get; set; } = false;

        [ScioParam("param_names", "Optional whitelist of parameter names to return (cuts tokens dramatically when only a few params are needed).")]
        public List<string>? ParamNames { get; set; }

        [ScioParam("include_sketch", "When true, extract sketch boundary loops in mm for floors/slabs/roofs/walls (default false).")]
        public bool IncludeSketch { get; set; } = false;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(ElementInfoCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var idArr = request.Arguments["ids"] as JArray ?? request.Arguments["element_ids"] as JArray;
            if (idArr == null || idArr.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_ids", "Provide a non-empty 'ids' array.");

            bool includeParams = request.Arguments.Value<bool?>("include_params") ?? true;
            bool includeTypeParams = request.Arguments.Value<bool?>("include_type_params") ?? false;
            bool includeSketch = request.Arguments.Value<bool?>("include_sketch") ?? false;
            var paramFilter = (request.Arguments["param_names"] as JArray)?
                .Select(t => t?.ToString()?.Trim() ?? string.Empty)
                .Where(s => !string.IsNullOrEmpty(s))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            var elements = new JArray();
            var missing = new JArray();

            foreach (var tok in idArr.Take(200))
            {
                var el = RevitElementKit.ResolveElement(doc, tok);
                if (el == null)
                {
                    missing.Add(tok);
                    continue;
                }

                var et = doc.GetElement(el.GetTypeId()) as ElementType;
                var obj = new JObject
                {
                    ["id"] = IdCompat.ToInt64(el.Id),
                    ["unique_id"] = el.UniqueId ?? string.Empty,
                    ["category"] = el.Category?.Name ?? string.Empty,
                    ["family"] = et?.FamilyName ?? string.Empty,
                    ["type"] = et?.Name ?? el.Name ?? string.Empty,
                    ["type_id"] = IdCompat.ToInt64(el.GetTypeId()),
                    ["pinned"] = el.Pinned
                };

                if (el.LevelId != null && el.LevelId != ElementId.InvalidElementId)
                {
                    obj["level_id"] = IdCompat.ToInt64(el.LevelId);
                    obj["level"] = doc.GetElement(el.LevelId)?.Name ?? string.Empty;
                }

                if (el.GroupId != null && el.GroupId != ElementId.InvalidElementId)
                {
                    obj["group_id"] = IdCompat.ToInt64(el.GroupId);
                    obj["group_name"] = doc.GetElement(el.GroupId)?.Name ?? string.Empty;
                }

                if (el is FamilyInstance fi)
                {
                    if (fi.Host != null) obj["host_id"] = IdCompat.ToInt64(fi.Host.Id);
                    var orient = ExtractOrientation(fi);
                    if (orient != null) obj["orientation"] = orient;
                }
                else if (el is Wall w)
                {
                    obj["wall_width_mm"] = Math.Round(UnitKit.FeetToMm(w.Width), 1);
                    obj["flipped"] = w.Flipped;
                    obj["orientation"] = new JObject
                    {
                        ["normal"] = Vec3(w.Orientation)
                    };
                }

                var loc = RevitElementKit.SerializeLocationMm(el);
                if (loc != null) obj["location"] = loc;

                var bb = el.get_BoundingBox(null);
                if (bb != null)
                {
                    obj["bbox_mm"] = new JArray(
                        Math.Round(UnitKit.FeetToMm(bb.Min.X), 1),
                        Math.Round(UnitKit.FeetToMm(bb.Min.Y), 1),
                        Math.Round(UnitKit.FeetToMm(bb.Min.Z), 1),
                        Math.Round(UnitKit.FeetToMm(bb.Max.X), 1),
                        Math.Round(UnitKit.FeetToMm(bb.Max.Y), 1),
                        Math.Round(UnitKit.FeetToMm(bb.Max.Z), 1));
                }

                if (includeSketch)
                {
                    var sketch = ExtractSketchLoopsMm(doc, el);
                    if (sketch != null && sketch.Count > 0) obj["sketch_mm"] = sketch;
                }

                if (includeParams)
                    obj["params"] = ReadParamsObject(el, paramFilter);

                if (includeTypeParams && et != null)
                    obj["type_params"] = ReadParamsObject(et, paramFilter);

                elements.Add(obj);
            }

            var data = new JObject
            {
                ["count"] = elements.Count,
                ["elements"] = elements
            };
            if (missing.Count > 0) data["missing_ids"] = missing;

            return ToolResponse.Success(request.RequestId, data, $"Inspected {elements.Count} element(s).");
        }

        internal static JObject? ExtractOrientation(Element el)
        {
            if (el is FamilyInstance fi)
            {
                var o = new JObject
                {
                    ["facing"] = Vec3(fi.FacingOrientation),
                    ["hand"] = Vec3(fi.HandOrientation),
                    ["facing_flipped"] = fi.FacingFlipped,
                    ["hand_flipped"] = fi.HandFlipped,
                    ["mirrored"] = fi.Mirrored
                };
                if (fi.Location is LocationPoint lp)
                    o["rotation_deg"] = Math.Round(lp.Rotation * 180.0 / Math.PI, 2);
                return o;
            }
            if (el is Wall w)
            {
                return new JObject
                {
                    ["normal"] = Vec3(w.Orientation),
                    ["wall_width_mm"] = Math.Round(UnitKit.FeetToMm(w.Width), 1)
                };
            }
            return null;
        }

        internal static JArray? ExtractSketchLoopsMm(Document doc, Element el)
        {
            var loops = new JArray();
            try
            {
                var depIds = el.GetDependentElements(new ElementClassFilter(typeof(Sketch)));
                foreach (var sid in depIds)
                {
                    if (doc.GetElement(sid) is not Sketch sk) continue;
                    foreach (CurveArray ca in sk.Profile)
                    {
                        var loop = new JArray();
                        foreach (Curve c in ca)
                        {
                            var p0 = c.GetEndPoint(0);
                            loop.Add(new JArray(
                                Math.Round(UnitKit.FeetToMm(p0.X), 1),
                                Math.Round(UnitKit.FeetToMm(p0.Y), 1),
                                Math.Round(UnitKit.FeetToMm(p0.Z), 1)));
                        }
                        if (loop.Count > 0) loops.Add(loop);
                    }
                }
            }
            catch { }
            return loops.Count > 0 ? loops : null;
        }

        private static JObject ReadParamsObject(Element el, HashSet<string>? filter)
        {
            var jo = new JObject();
            foreach (Parameter p in el.Parameters)
            {
                string name = p.Definition?.Name ?? string.Empty;
                if (string.IsNullOrEmpty(name)) continue;
                if (filter != null && filter.Count > 0 && !filter.Contains(name)) continue;
                string val = RevitElementKit.ReadParameterDisplay(p);
                if (filter == null && string.IsNullOrEmpty(val)) continue;
                if (!jo.ContainsKey(name)) jo[name] = val;
            }
            return jo;
        }

        private static JArray Vec3(XYZ v) => new JArray(
            Math.Round(v.X, 4),
            Math.Round(v.Y, 4),
            Math.Round(v.Z, 4));
    }
}
