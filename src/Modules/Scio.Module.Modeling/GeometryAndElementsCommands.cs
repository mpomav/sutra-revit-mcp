using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Architecture;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Modeling
{
    internal static class ModelingGeometryKit
    {
        public static XYZ ParsePointMm(JToken? tok)
        {
            if (tok is JArray arr && arr.Count >= 2)
            {
                double x = arr[0].Value<double>();
                double y = arr[1].Value<double>();
                double z = arr.Count >= 3 ? arr[2].Value<double>() : 0.0;
                return new XYZ(UnitKit.MmToFeet(x), UnitKit.MmToFeet(y), UnitKit.MmToFeet(z));
            }
            if (tok is JObject obj)
            {
                double x = obj.Value<double?>("x") ?? 0.0;
                double y = obj.Value<double?>("y") ?? 0.0;
                double z = obj.Value<double?>("z") ?? 0.0;
                return new XYZ(UnitKit.MmToFeet(x), UnitKit.MmToFeet(y), UnitKit.MmToFeet(z));
            }
            throw new ArgumentException("Point must be [x,y] or [x,y,z] in mm.");
        }

        public static Level ResolveLevel(Document doc, string? levelName, long? levelId = null)
        {
            if (levelId.HasValue && levelId.Value > 0 && doc.GetElement(IdCompat.FromInt64(levelId.Value)) is Level byId)
                return byId;

            var levels = new FilteredElementCollector(doc).OfClass(typeof(Level)).Cast<Level>().OrderBy(l => l.Elevation).ToList();
            if (levels.Count == 0)
                throw new InvalidOperationException("Document has no levels.");

            if (!string.IsNullOrWhiteSpace(levelName))
            {
                var match = levels.FirstOrDefault(l => string.Equals(l.Name, levelName, StringComparison.OrdinalIgnoreCase));
                if (match == null)
                    throw new InvalidOperationException($"Level '{levelName}' not found.");
                return match;
            }
            return levels[0];
        }

        public static CurveLoop BuildClosedLoopMm(JArray points, double zFeet = 0.0)
        {
            if (points == null || points.Count < 3)
                throw new ArgumentException("At least 3 boundary points are required.");

            var pts = points.Select(p =>
            {
                var xyz = ParsePointMm(p);
                return new XYZ(xyz.X, xyz.Y, zFeet);
            }).ToList();

            var loop = new CurveLoop();
            for (int i = 0; i < pts.Count; i++)
            {
                var a = pts[i];
                var b = pts[(i + 1) % pts.Count];
                if (a.DistanceTo(b) < 1e-4) continue;
                loop.Append(Line.CreateBound(a, b));
            }
            return loop;
        }
    }

    [ScioTool("scio_create_elements", "modeling", "Create Revit elements (wall, floor, level, grid, family_instance, room) in mm coordinates with dry-run preview and post-commit verification.", ReadOnly = false)]
    public sealed class CreateElementsCommand : IRevitCommand
    {
        [ScioParam("items", "Array of creation specs. Per-kind fields: wall { kind:'wall', start_mm:[x,y], end_mm:[x,y], level|level_id, type|type_id, height_mm?, offset_mm?, structural? }; floor { kind:'floor', boundary_mm:[[x,y],...], level|level_id, type|type_id? }; level { kind:'level', elevation_mm, name? }; grid { kind:'grid', start_mm:[x,y], end_mm:[x,y], name? }; family_instance { kind:'family_instance', location_mm:[x,y,z_rel_mm?], family?, type|type_id, level|level_id, host_id?, like_element_id?, sill_height_mm?, offset_mm?, z_is_absolute?, rotation_deg?, flip_hand?, flip_facing?, mark?, comments?, parameters?, structural_type? }; room { kind:'room', location_mm:[x,y], level|level_id, name?, number? }.", Required = true)]
        public JArray Items { get; set; } = new JArray();

        [ScioParam("dry_run", "If true (default), previews creation and rolls back.")]
        public bool DryRun { get; set; } = true;

        [ScioParam("deduplicate_tolerance_mm", "Optional XY tolerance in mm (>0) to skip duplicate family_instance items of the same type and level within this batch (default 0 = disabled).")]
        public double DeduplicateToleranceMm { get; set; } = 0.0;

        [ScioParam("compact", "When true, returns flat created_ids and summary counts instead of per-element objects to save tokens on large batches (default false).")]
        public bool Compact { get; set; } = false;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(CreateElementsCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var items = request.Arguments["items"] as JArray;
            if (items == null || items.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_items", "Provide a non-empty 'items' array.");

            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;
            double dedupTolMm = Math.Max(0.0, request.Arguments.Value<double?>("deduplicate_tolerance_mm") ?? 0.0);
            bool compact = request.Arguments.Value<bool?>("compact") ?? false;

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create {items.Count} Element(s)",
                dryRun,
                d =>
                {
                    var created = new JArray();
                    var createdEls = new List<(Element el, JObject obj)>();
                    var createdIds = new JArray();
                    var errors = new JArray();
                    var seenPlacements = new List<(string key, double xMm, double yMm)>();
                    var sketchPlaneCache = new Dictionary<long, SketchPlane>();
                    int skippedDuplicates = 0;

                    foreach (var spec in items.OfType<JObject>())
                    {
                        string kind = (spec.Value<string>("kind") ?? string.Empty).Trim().ToLowerInvariant();
                        try
                        {
                            if (dedupTolMm > 0.0 && kind == "family_instance" && spec["location_mm"] != null)
                            {
                                var ptCheck = ModelingGeometryKit.ParsePointMm(spec["location_mm"]);
                                double xMm = UnitKit.FeetToMm(ptCheck.X);
                                double yMm = UnitKit.FeetToMm(ptCheck.Y);
                                string key = $"{spec.Value<long?>("type_id")}|{spec.Value<string>("family")}|{spec.Value<string>("type")}|{spec.Value<long?>("level_id")}|{spec.Value<string>("level")}".ToLowerInvariant();
                                bool isDup = seenPlacements.Any(p =>
                                    p.key == key &&
                                    Math.Sqrt((p.xMm - xMm) * (p.xMm - xMm) + (p.yMm - yMm) * (p.yMm - yMm)) <= dedupTolMm);
                                if (isDup)
                                {
                                    skippedDuplicates++;
                                    continue;
                                }
                                seenPlacements.Add((key, xMm, yMm));
                            }

                            Element el = CreateOne(d, kind, spec, sketchPlaneCache);
                            ApplyPostCreateParameters(el, spec);

                            long elId = IdCompat.ToInt64(el.Id);
                            createdIds.Add(elId);
                            if (!compact)
                            {
                                var itemObj = new JObject
                                {
                                    ["kind"] = kind,
                                    ["id"] = elId,
                                    ["unique_id"] = el.UniqueId,
                                    ["name"] = el.Name ?? string.Empty
                                };
                                created.Add(itemObj);
                                createdEls.Add((el, itemObj));
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new JObject { ["kind"] = kind, ["error"] = ex.Message });
                        }
                    }

                    if (!compact && createdEls.Count > 0)
                    {
                        try { d.Regenerate(); } catch { }
                        foreach (var (el, itemObj) in createdEls)
                        {
                            BoundingBoxXYZ? bb = null;
                            try { bb = el.get_BoundingBox(null); } catch { }
                            if (bb != null)
                            {
                                itemObj["z_min_mm"] = Math.Round(UnitKit.FeetToMm(bb.Min.Z), 1);
                                itemObj["z_max_mm"] = Math.Round(UnitKit.FeetToMm(bb.Max.Z), 1);
                            }
                        }
                    }

                    var payload = new JObject
                    {
                        ["created_count"] = createdIds.Count,
                        ["error_count"] = errors.Count
                    };
                    if (skippedDuplicates > 0) payload["skipped_duplicates"] = skippedDuplicates;
                    if (compact)
                    {
                        payload["created_ids"] = createdIds;
                        if (errors.Count > 0) payload["errors"] = errors;
                    }
                    else
                    {
                        payload["created"] = created;
                        payload["errors"] = errors;
                    }
                    return payload;
                },
                (d, staged) =>
                {
                    int verified = 0;
                    if (staged["created"] is JArray arr)
                        verified = arr.Count(t => RevitElementKit.ResolveElement(d, t["id"]) != null);
                    else if (staged["created_ids"] is JArray idArr)
                        verified = idArr.Count(t => RevitElementKit.ResolveElement(d, t) != null);
                    staged["verified_count"] = verified;
                    return staged;
                },
                $"Created elements from {items.Count} spec(s).");
        }

        private static void ApplyPostCreateParameters(Element el, JObject spec)
        {
            string? mark = spec.Value<string>("mark");
            if (mark != null)
            {
                var p = el.get_Parameter(BuiltInParameter.ALL_MODEL_MARK);
                if (p != null && !p.IsReadOnly) p.Set(mark);
            }

            string? comments = spec.Value<string>("comments");
            if (comments != null)
            {
                var p = el.get_Parameter(BuiltInParameter.ALL_MODEL_INSTANCE_COMMENTS);
                if (p != null && !p.IsReadOnly) p.Set(comments);
            }

            if (spec["parameters"] is JObject paramMap)
            {
                foreach (var prop in paramMap.Properties())
                {
                    var p = RevitElementKit.FindParameter(el, prop.Name);
                    if (p == null || p.IsReadOnly) continue;
                    JToken valTok = prop.Value;
                    string pUnit = "auto";
                    if (prop.Value is JObject specObj && specObj["value"] != null)
                    {
                        valTok = specObj["value"]!;
                        pUnit = specObj.Value<string>("unit") ?? "auto";
                    }
                    RevitElementKit.TrySetParameter(p, valTok, out _, pUnit);
                }
            }
        }

        private static Element CreateOne(Document doc, string kind, JObject spec, Dictionary<long, SketchPlane>? sketchPlaneCache = null)
        {
            switch (kind)
            {
                case "level":
                {
                    double elevMm = spec.Value<double>("elevation_mm");
                    var lvl = Level.Create(doc, UnitKit.MmToFeet(elevMm));
                    string? name = spec.Value<string>("name");
                    if (!string.IsNullOrWhiteSpace(name)) lvl.Name = name;
                    return lvl;
                }
                case "grid":
                {
                    var p0 = ModelingGeometryKit.ParsePointMm(spec["start_mm"]);
                    var p1 = ModelingGeometryKit.ParsePointMm(spec["end_mm"]);
                    var g = Grid.Create(doc, Line.CreateBound(new XYZ(p0.X, p0.Y, 0), new XYZ(p1.X, p1.Y, 0)));
                    string? name = spec.Value<string>("name");
                    if (!string.IsNullOrWhiteSpace(name)) g.Name = name;
                    return g;
                }
                case "wall":
                {
                    var lvl = ModelingGeometryKit.ResolveLevel(doc, spec.Value<string>("level"), spec.Value<long?>("level_id"));
                    var p0 = ModelingGeometryKit.ParsePointMm(spec["start_mm"]);
                    var p1 = ModelingGeometryKit.ParsePointMm(spec["end_mm"]);
                    double heightMm = spec.Value<double?>("height_mm") ?? 3000.0;
                    double offsetMm = spec.Value<double?>("offset_mm") ?? 0.0;
                    bool structural = spec.Value<bool?>("structural") ?? false;
                    var line = Line.CreateBound(new XYZ(p0.X, p0.Y, lvl.Elevation), new XYZ(p1.X, p1.Y, lvl.Elevation));

                    WallType? wt = ResolveType<WallType>(doc, spec.Value<string>("type"), spec.Value<long?>("type_id"));
                    if (wt != null)
                        return Wall.Create(doc, line, wt.Id, lvl.Id, UnitKit.MmToFeet(heightMm), UnitKit.MmToFeet(offsetMm), false, structural);
                    return Wall.Create(doc, line, lvl.Id, structural);
                }
                case "floor":
                {
                    var lvl = ModelingGeometryKit.ResolveLevel(doc, spec.Value<string>("level"), spec.Value<long?>("level_id"));
                    var pts = spec["boundary_mm"] as JArray ?? throw new ArgumentException("floor requires 'boundary_mm' array of [x,y] points.");
                    var loop = ModelingGeometryKit.BuildClosedLoopMm(pts, lvl.Elevation);
                    FloorType ft = ResolveType<FloorType>(doc, spec.Value<string>("type"), spec.Value<long?>("type_id"))
                        ?? new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().First();
                    return Floor.Create(doc, new List<CurveLoop> { loop }, ft.Id, lvl.Id);
                }
                case "family_instance":
                {
                    var lvl = ModelingGeometryKit.ResolveLevel(doc, spec.Value<string>("level"), spec.Value<long?>("level_id"));
                    var rawPt = ModelingGeometryKit.ParsePointMm(spec["location_mm"]);
                    bool zIsAbsolute = spec.Value<bool?>("z_is_absolute") ?? false;
                    double? sillMm = spec.Value<double?>("sill_height_mm") ?? spec.Value<double?>("offset_mm");
                    double relOffsetFeet = sillMm.HasValue
                        ? UnitKit.MmToFeet(sillMm.Value)
                        : (zIsAbsolute ? rawPt.Z - lvl.Elevation : rawPt.Z);
                    double absZFeet = lvl.Elevation + relOffsetFeet;

                    // T27: Optional like_element_id clones an existing FamilyInstance (preserving work-plane host & parameters)
                    // and translates it to the target (x, y, absZFeet).
                    FamilyInstance? fi = null;
                    if (spec["like_element_id"] != null && RevitElementKit.ResolveElement(doc, spec["like_element_id"]) is FamilyInstance templateFi)
                    {
                        XYZ refPt;
                        if (templateFi.Location is LocationPoint lp)
                            refPt = lp.Point;
                        else
                        {
                            var tbb = templateFi.get_BoundingBox(null);
                            refPt = tbb != null ? new XYZ((tbb.Min.X + tbb.Max.X) * 0.5, (tbb.Min.Y + tbb.Max.Y) * 0.5, tbb.Min.Z) : XYZ.Zero;
                        }

                        var delta = new XYZ(rawPt.X - refPt.X, rawPt.Y - refPt.Y, absZFeet - refPt.Z);
                        var copied = ElementTransformUtils.CopyElement(doc, templateFi.Id, delta);
                        if (copied.Count == 0 || doc.GetElement(copied.First()) is not FamilyInstance copiedFi)
                            throw new InvalidOperationException("Failed to clone template element specified by 'like_element_id'.");
                        fi = copiedFi;
                        try { if (fi.Pinned) fi.Pinned = false; } catch { }

                        FamilySymbol? overrideSym = ResolveFamilySymbol(doc, spec.Value<string>("family"), spec.Value<string>("type"), spec.Value<long?>("type_id"));
                        if (overrideSym != null && fi.GetTypeId() != overrideSym.Id)
                        {
                            if (!overrideSym.IsActive) overrideSym.Activate();
                            fi.ChangeTypeId(overrideSym.Id);
                        }
                    }
                    else
                    {
                        FamilySymbol sym = ResolveFamilySymbol(doc, spec.Value<string>("family"), spec.Value<string>("type"), spec.Value<long?>("type_id"))
                            ?? throw new InvalidOperationException("Matching FamilySymbol not found.");
                        if (!sym.IsActive) sym.Activate();

                        Element? host = RevitElementKit.ResolveElement(doc, spec["host_id"]);
                        var st = Enum.TryParse<StructuralType>(spec.Value<string>("structural_type") ?? "NonStructural", true, out var parsedSt)
                            ? parsedSt : StructuralType.NonStructural;

                        bool isWorkPlaneBased = host == null && sym.Family != null &&
                            sym.Family.FamilyPlacementType == FamilyPlacementType.WorkPlaneBased;

                        if (isWorkPlaneBased)
                        {
                            // T27: Create/reuse a horizontal SketchPlane at absZFeet so WorkPlaneBased families
                            // are placed at the exact requested elevation instead of Z=0 with read-only elevation.
                            long zKeyMm = (long)Math.Round(UnitKit.FeetToMm(absZFeet));
                            SketchPlane? sp = null;
                            if (sketchPlaneCache != null && sketchPlaneCache.TryGetValue(zKeyMm, out var cachedSp) && cachedSp.IsValidObject)
                                sp = cachedSp;
                            else
                            {
                                var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0.0, 0.0, absZFeet));
                                sp = SketchPlane.Create(doc, plane);
                                if (sketchPlaneCache != null) sketchPlaneCache[zKeyMm] = sp;
                            }

                            try
                            {
                                fi = doc.Create.NewFamilyInstance(sp.GetPlaneReference(), new XYZ(rawPt.X, rawPt.Y, absZFeet), XYZ.BasisX, sym);
                            }
                            catch
                            {
                                fi = doc.Create.NewFamilyInstance(new XYZ(rawPt.X, rawPt.Y, relOffsetFeet), sym, lvl, st);
                            }
                        }
                        else
                        {
                            // Revit API treats location.Z as a level-relative offset for OneLevelBased
                            // unhosted families when calling NewFamilyInstance(pt, sym, lvl, st).
                            bool zIsRelativeInApi = host == null && sym.Family != null &&
                                sym.Family.FamilyPlacementType == FamilyPlacementType.OneLevelBased;
                            var pt = new XYZ(rawPt.X, rawPt.Y, zIsRelativeInApi ? relOffsetFeet : absZFeet);

                            fi = host != null
                                ? doc.Create.NewFamilyInstance(pt, sym, host, lvl, st)
                                : doc.Create.NewFamilyInstance(pt, sym, lvl, st);
                        }

                        // Always normalize the instance elevation/offset parameter to the requested level-relative offset
                        // so families with non-zero defaults or Revit's Z-doubling quirk never drift off the target level.
                        Parameter? elevParam = host != null
                            ? (fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)
                                ?? fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                                ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM))
                            : (fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                                ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)
                                ?? fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM));
                        if (elevParam != null && !elevParam.IsReadOnly && Math.Abs(elevParam.AsDouble() - relOffsetFeet) > 1e-6)
                        {
                            try { elevParam.Set(relOffsetFeet); } catch { }
                        }
                        else if (host == null && (elevParam == null || elevParam.IsReadOnly) && fi.Location is LocationPoint placedLp)
                        {
                            // T27 fallback: if elevation parameter is read-only and instance landed at wrong Z, translate in Z.
                            double dzFt = absZFeet - placedLp.Point.Z;
                            if (Math.Abs(dzFt) > UnitKit.MmToFeet(2.0))
                            {
                                try { ElementTransformUtils.MoveElement(doc, fi.Id, new XYZ(0, 0, dzFt)); } catch { }
                            }
                        }
                    }

                    double? rotDeg = spec.Value<double?>("rotation_deg");
                    if (rotDeg.HasValue && Math.Abs(rotDeg.Value) > 1e-6)
                    {
                        var axis = Line.CreateBound(new XYZ(rawPt.X, rawPt.Y, absZFeet), new XYZ(rawPt.X, rawPt.Y, absZFeet + 1.0));
                        ElementTransformUtils.RotateElement(doc, fi.Id, axis, rotDeg.Value * Math.PI / 180.0);
                    }

                    if ((spec.Value<bool?>("flip_hand") ?? false) && fi.CanFlipHand)
                        fi.flipHand();
                    if ((spec.Value<bool?>("flip_facing") ?? false) && fi.CanFlipFacing)
                        fi.flipFacing();

                    return fi;
                }
                case "room":
                {
                    var lvl = ModelingGeometryKit.ResolveLevel(doc, spec.Value<string>("level"), spec.Value<long?>("level_id"));
                    var pt = ModelingGeometryKit.ParsePointMm(spec["location_mm"]);
                    Room r = doc.Create.NewRoom(lvl, new UV(pt.X, pt.Y));
                    string? name = spec.Value<string>("name");
                    string? num = spec.Value<string>("number");
                    if (!string.IsNullOrWhiteSpace(name)) r.Name = name;
                    if (!string.IsNullOrWhiteSpace(num)) r.Number = num;
                    return r;
                }
                default:
                    throw new ArgumentException($"Unsupported creation kind '{kind}'.");
            }
        }

        private static T? ResolveType<T>(Document doc, string? typeName, long? typeId) where T : ElementType
        {
            if (typeId.HasValue && typeId.Value > 0 && doc.GetElement(IdCompat.FromInt64(typeId.Value)) is T byId)
                return byId;
            if (!string.IsNullOrWhiteSpace(typeName))
            {
                return new FilteredElementCollector(doc).OfClass(typeof(T)).Cast<T>()
                    .FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase));
            }
            return null;
        }

        private static FamilySymbol? ResolveFamilySymbol(Document doc, string? familyName, string? typeName, long? typeId)
        {
            if (typeId.HasValue && typeId.Value > 0 && doc.GetElement(IdCompat.FromInt64(typeId.Value)) is FamilySymbol byId)
                return byId;
            var syms = new FilteredElementCollector(doc).OfClass(typeof(FamilySymbol)).Cast<FamilySymbol>();
            return syms.FirstOrDefault(s =>
                (string.IsNullOrWhiteSpace(familyName) || string.Equals(s.FamilyName, familyName, StringComparison.OrdinalIgnoreCase)) &&
                (string.IsNullOrWhiteSpace(typeName) || string.Equals(s.Name, typeName, StringComparison.OrdinalIgnoreCase)));
        }
    }

    [ScioTool("scio_transform_elements", "modeling", "Move, rotate, copy, mirror, pin/unpin, or change type of elements in mm/degrees with dry-run support.", ReadOnly = false)]
    public sealed class TransformElementsCommand : IRevitCommand
    {
        [ScioParam("action", "Transform operation.", Required = true, EnumValues = new[] { "move", "copy", "rotate", "pin", "unpin", "change_type" })]
        public string Action { get; set; } = "move";

        [ScioParam("element_ids", "Target element IDs.", Required = true)]
        public List<long> ElementIds { get; set; } = new List<long>();

        [ScioParam("translation_mm", "Translation vector [dx, dy, dz] in mm for move/copy.")]
        public List<double>? TranslationMm { get; set; }

        [ScioParam("origin_mm", "Rotation axis origin [x, y, z] in mm for rotate.")]
        public List<double>? OriginMm { get; set; }

        [ScioParam("angle_deg", "Rotation angle in degrees around Z axis for rotate.")]
        public double? AngleDeg { get; set; }

        [ScioParam("new_type_id", "Target ElementType ID for change_type.")]
        public long? NewTypeId { get; set; }

        [ScioParam("keep_base_level", "When true on vertical copy/move (dz != 0), preserves each element's original Base Constraint/Level, adds dz to Base Offset, and preserves Unconnected Height / Top Offset instead of letting Revit reassign to an intermediate level (default false).")]
        public bool KeepBaseLevel { get; set; } = false;

        [ScioParam("disallow_joins", "When true on move/rotate, temporarily unjoins geometry and disallows framing/wall end joins before transforming, then restores joins afterward in a single transaction so ElementId is preserved (default false).")]
        public bool DisallowJoins { get; set; } = false;

        [ScioParam("rejoin", "When disallow_joins=true, attempts to re-join previously joined elements and re-allow end joins after moving (default true).")]
        public bool Rejoin { get; set; } = true;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(TransformElementsCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            string action = (request.Arguments.Value<string>("action") ?? "move").Trim().ToLowerInvariant();
            var elements = RevitElementKit.ResolveElements(doc, request.Arguments["element_ids"] as JArray);
            if (elements.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_elements", "No matching elements found.");

            var ids = elements.Select(e => e.Id).ToList();
            bool keepBaseLevel = request.Arguments.Value<bool?>("keep_base_level") ?? false;
            bool disallowJoins = request.Arguments.Value<bool?>("disallow_joins") ?? false;
            bool rejoin = request.Arguments.Value<bool?>("rejoin") ?? true;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Transform ({action})",
                dryRun,
                d =>
                {
                    var result = new JObject { ["action"] = action, ["element_count"] = ids.Count };
                    switch (action)
                    {
                        case "move":
                        {
                            var vec = ModelingGeometryKit.ParsePointMm(request.Arguments["translation_mm"]);
                            var snaps = (keepBaseLevel && Math.Abs(vec.Z) > 1e-6) ? elements.Select(CaptureVerticalState).ToList() : null;
                            var joinState = disallowJoins ? ReleaseJoinsBeforeTransform(d, elements) : null;

                            if (Math.Abs(vec.Z) > 1e-6)
                            {
                                // T24 Ev3: MoveElements in Z does not shift level-constrained columns/walls;
                                // split XY translation and apply Z via Base/Top Offset parameters.
                                var xyVec = new XYZ(vec.X, vec.Y, 0.0);
                                if (xyVec.GetLength() > 1e-6)
                                    ElementTransformUtils.MoveElements(d, ids, xyVec);
                                foreach (var el in elements)
                                {
                                    if (el is Wall || (el is FamilyInstance fi && (fi.StructuralType == StructuralType.Column || fi.Category?.Id == new ElementId(BuiltInCategory.OST_StructuralColumns))))
                                        ShiftFrameCommand.ApplyVerticalOffsetDelta(d, el, vec.Z);
                                    else
                                        ElementTransformUtils.MoveElement(d, el.Id, new XYZ(0, 0, vec.Z));
                                }
                            }
                            else
                            {
                                ElementTransformUtils.MoveElements(d, ids, vec);
                            }

                            if (snaps != null)
                            {
                                d.Regenerate();
                                for (int i = 0; i < elements.Count; i++)
                                    RestoreVerticalState(elements[i], snaps[i], vec.Z);
                                result["keep_base_level_applied"] = true;
                            }
                            if (joinState != null)
                            {
                                d.Regenerate();
                                ApplyJoinRestoreReport(d, elements, joinState, rejoin, result);
                            }
                            break;
                        }
                        case "copy":
                        {
                            var vec = ModelingGeometryKit.ParsePointMm(request.Arguments["translation_mm"]);
                            if (keepBaseLevel && Math.Abs(vec.Z) > 1e-6)
                            {
                                var copiedIds = new List<ElementId>(elements.Count);
                                var snaps = elements.Select(CaptureVerticalState).ToList();
                                for (int i = 0; i < elements.Count; i++)
                                {
                                    var oneCopy = ElementTransformUtils.CopyElements(d, new List<ElementId> { elements[i].Id }, vec);
                                    foreach (var cid in oneCopy)
                                    {
                                        copiedIds.Add(cid);
                                        var copyEl = d.GetElement(cid);
                                        if (copyEl != null)
                                            RestoreVerticalState(copyEl, snaps[i], vec.Z);
                                    }
                                }
                                result["copied_ids"] = new JArray(copiedIds.Select(IdCompat.ToInt64));
                                result["keep_base_level_applied"] = true;
                            }
                            else
                            {
                                var copied = ElementTransformUtils.CopyElements(d, ids, vec);
                                result["copied_ids"] = new JArray(copied.Select(IdCompat.ToInt64));
                            }
                            break;
                        }
                        case "rotate":
                        {
                            var origin = request.Arguments["origin_mm"] != null
                                ? ModelingGeometryKit.ParsePointMm(request.Arguments["origin_mm"])
                                : XYZ.Zero;
                            double rad = UnitKit.DegToRad(request.Arguments.Value<double?>("angle_deg") ?? 0.0);
                            var axis = Line.CreateBound(origin, origin + XYZ.BasisZ);
                            var joinState = disallowJoins ? ReleaseJoinsBeforeTransform(d, elements) : null;
                            ElementTransformUtils.RotateElements(d, ids, axis, rad);
                            if (joinState != null)
                            {
                                d.Regenerate();
                                ApplyJoinRestoreReport(d, elements, joinState, rejoin, result);
                            }
                            break;
                        }
                        case "pin":
                        case "unpin":
                        {
                            bool pinVal = action == "pin";
                            foreach (var el in elements) el.Pinned = pinVal;
                            break;
                        }
                        case "change_type":
                        {
                            long tid = request.Arguments.Value<long?>("new_type_id") ?? 0;
                            if (tid <= 0) throw new ArgumentException("new_type_id is required for change_type.");
                            var targetTypeId = IdCompat.FromInt64(tid);
                            foreach (var el in elements) el.ChangeTypeId(targetTypeId);
                            break;
                        }
                        default:
                            throw new ArgumentException($"Unsupported action '{action}'.");
                    }
                    return result;
                },
                (d, staged) => staged,
                $"Applied '{action}' to {ids.Count} element(s).");
        }

        private sealed class ReleasedJoinState
        {
            public List<(ElementId A, ElementId B)> UnjoinedPairs { get; } = new List<(ElementId, ElementId)>();
            public int EndJoinsDisallowed { get; set; }
        }

        private static ReleasedJoinState ReleaseJoinsBeforeTransform(Document doc, List<Element> elements)
        {
            var state = new ReleasedJoinState();
            var seenPairs = new HashSet<(long, long)>();

            foreach (var el in elements)
            {
                // 1. Unjoin all geometry joins
                try
                {
                    var joined = JoinGeometryUtils.GetJoinedElements(doc, el);
                    if (joined != null)
                    {
                        long idA = IdCompat.ToInt64(el.Id);
                        foreach (ElementId otherId in joined)
                        {
                            long idB = IdCompat.ToInt64(otherId);
                            var pairKey = idA < idB ? (idA, idB) : (idB, idA);
                            if (!seenPairs.Add(pairKey)) continue;
                            var other = doc.GetElement(otherId);
                            if (other == null) continue;
                            try
                            {
                                if (JoinGeometryUtils.AreElementsJoined(doc, el, other))
                                {
                                    JoinGeometryUtils.UnjoinGeometry(doc, el, other);
                                    state.UnjoinedPairs.Add((el.Id, otherId));
                                }
                            }
                            catch { }
                        }
                    }
                }
                catch { }

                // 2. Disallow structural framing / wall end joins
                if (el is FamilyInstance fi)
                {
                    try
                    {
                        if (StructuralFramingUtils.CanSetEndReference(fi, 0) || fi.StructuralType == StructuralType.Beam || fi.StructuralType == StructuralType.Brace)
                        {
                            StructuralFramingUtils.DisallowJoinAtEnd(fi, 0);
                            StructuralFramingUtils.DisallowJoinAtEnd(fi, 1);
                            state.EndJoinsDisallowed += 2;
                        }
                    }
                    catch { }
                }
                else if (el is Wall w)
                {
                    try
                    {
                        WallUtils.DisallowWallJoinAtEnd(w, 0);
                        WallUtils.DisallowWallJoinAtEnd(w, 1);
                        state.EndJoinsDisallowed += 2;
                    }
                    catch { }
                }
            }

            doc.Regenerate();
            return state;
        }

        private static void ApplyJoinRestoreReport(Document doc, List<Element> elements, ReleasedJoinState state, bool rejoin, JObject result)
        {
            int rejoined = 0;
            int rejoinSkipped = 0;

            if (rejoin)
            {
                foreach (var el in elements)
                {
                    if (el is FamilyInstance fi)
                    {
                        try
                        {
                            if (fi.StructuralType == StructuralType.Beam || fi.StructuralType == StructuralType.Brace)
                            {
                                StructuralFramingUtils.AllowJoinAtEnd(fi, 0);
                                StructuralFramingUtils.AllowJoinAtEnd(fi, 1);
                            }
                        }
                        catch { }
                    }
                    else if (el is Wall w)
                    {
                        try
                        {
                            WallUtils.AllowWallJoinAtEnd(w, 0);
                            WallUtils.AllowWallJoinAtEnd(w, 1);
                        }
                        catch { }
                    }
                }

                foreach (var (idA, idB) in state.UnjoinedPairs)
                {
                    var a = doc.GetElement(idA);
                    var b = doc.GetElement(idB);
                    if (a == null || b == null) { rejoinSkipped++; continue; }
                    try
                    {
                        if (!JoinGeometryUtils.AreElementsJoined(doc, a, b))
                            JoinGeometryUtils.JoinGeometry(doc, a, b);
                        rejoined++;
                    }
                    catch
                    {
                        rejoinSkipped++;
                    }
                }
            }

            result["disallow_joins_applied"] = true;
            result["unjoined_count"] = state.UnjoinedPairs.Count;
            result["end_joins_disallowed"] = state.EndJoinsDisallowed;
            result["rejoined_count"] = rejoined;
            result["rejoin_skipped"] = rejoinSkipped;
        }

        private sealed class VerticalStateSnapshot
        {
            public ElementId? BaseLevelId;
            public double? BaseOffsetFt;
            public ElementId? TopLevelId;
            public double? TopOffsetFt;
            public double? UnconnectedHeightFt;
            public BuiltInParameter BaseLevelParam;
            public BuiltInParameter BaseOffsetParam;
        }

        private static VerticalStateSnapshot CaptureVerticalState(Element el)
        {
            var snap = new VerticalStateSnapshot();
            var baseCandidates = new[]
            {
                (BuiltInParameter.WALL_BASE_CONSTRAINT, BuiltInParameter.WALL_BASE_OFFSET),
                (BuiltInParameter.FAMILY_BASE_LEVEL_PARAM, BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM),
                (BuiltInParameter.SCHEDULE_BASE_LEVEL_PARAM, BuiltInParameter.SCHEDULE_BASE_LEVEL_OFFSET_PARAM),
                (BuiltInParameter.FAMILY_LEVEL_PARAM, BuiltInParameter.INSTANCE_ELEVATION_PARAM)
            };
            foreach (var (lvlP, offP) in baseCandidates)
            {
                var pLvl = el.get_Parameter(lvlP);
                var pOff = el.get_Parameter(offP);
                if (pLvl != null && pOff != null && !pLvl.IsReadOnly && !pOff.IsReadOnly)
                {
                    snap.BaseLevelParam = lvlP;
                    snap.BaseOffsetParam = offP;
                    snap.BaseLevelId = pLvl.AsElementId();
                    snap.BaseOffsetFt = pOff.AsDouble();
                    break;
                }
            }

            var pTopLvl = el.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
            if (pTopLvl != null && !pTopLvl.IsReadOnly)
                snap.TopLevelId = pTopLvl.AsElementId();

            var pTopOff = el.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
            if (pTopOff != null && !pTopOff.IsReadOnly)
                snap.TopOffsetFt = pTopOff.AsDouble();

            var pHeight = el.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
            if (pHeight != null && !pHeight.IsReadOnly)
                snap.UnconnectedHeightFt = pHeight.AsDouble();

            return snap;
        }

        private static void RestoreVerticalState(Element el, VerticalStateSnapshot snap, double dzFt)
        {
            try
            {
                if (snap.BaseLevelId != null && snap.BaseLevelId != ElementId.InvalidElementId)
                {
                    var pLvl = el.get_Parameter(snap.BaseLevelParam);
                    if (pLvl != null && !pLvl.IsReadOnly) pLvl.Set(snap.BaseLevelId);
                }
                if (snap.BaseOffsetFt.HasValue)
                {
                    var pOff = el.get_Parameter(snap.BaseOffsetParam);
                    if (pOff != null && !pOff.IsReadOnly) pOff.Set(snap.BaseOffsetFt.Value + dzFt);
                }
                bool isUnconnected = snap.TopLevelId == null || snap.TopLevelId == ElementId.InvalidElementId;
                if (isUnconnected && snap.UnconnectedHeightFt.HasValue)
                {
                    var pHeight = el.get_Parameter(BuiltInParameter.WALL_USER_HEIGHT_PARAM);
                    if (pHeight != null && !pHeight.IsReadOnly) pHeight.Set(snap.UnconnectedHeightFt.Value);
                }
                else if (!isUnconnected)
                {
                    var pTopLvl = el.get_Parameter(BuiltInParameter.WALL_HEIGHT_TYPE);
                    if (pTopLvl != null && !pTopLvl.IsReadOnly && snap.TopLevelId != null)
                        pTopLvl.Set(snap.TopLevelId);
                    if (snap.TopOffsetFt.HasValue)
                    {
                        var pTopOff = el.get_Parameter(BuiltInParameter.WALL_TOP_OFFSET);
                        if (pTopOff != null && !pTopOff.IsReadOnly) pTopOff.Set(snap.TopOffsetFt.Value + dzFt);
                    }
                }
            }
            catch { }
        }
    }

    [ScioTool("scio_manage_curtain", "modeling", "Inspect curtain wall grid/panels/mullions or add a curtain grid line at a 3D point (mm).", ReadOnly = false)]
    public sealed class ManageCurtainCommand : IRevitCommand
    {
        [ScioParam("action", "Operation: inspect (default) or add_grid_line.", EnumValues = new[] { "inspect", "add_grid_line" })]
        public string Action { get; set; } = "inspect";

        [ScioParam("wall_id", "Curtain Wall ElementId.", Required = true)]
        public long WallId { get; set; }

        [ScioParam("horizontal", "For add_grid_line: true for horizontal U-grid, false for vertical V-grid.")]
        public bool Horizontal { get; set; }

        [ScioParam("point_mm", "3D point [x,y,z] in mm through which the new curtain grid line passes.")]
        public List<double>? PointMm { get; set; }

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(ManageCurtainCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var wall = RevitElementKit.ResolveElement(doc, request.Arguments["wall_id"]) as Wall;
            if (wall == null || wall.CurtainGrid == null)
                return ToolResponse.Refusal(request.RequestId, "not_curtain_wall", "Target element is not a Curtain Wall.");

            string action = (request.Arguments.Value<string>("action") ?? "inspect").Trim().ToLowerInvariant();
            if (action == "inspect")
            {
                var cg = wall.CurtainGrid;
                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["wall_id"] = IdCompat.ToInt64(wall.Id),
                    ["u_grid_lines"] = cg.GetUGridLineIds().Count,
                    ["v_grid_lines"] = cg.GetVGridLineIds().Count,
                    ["panel_count"] = cg.GetPanelIds().Count,
                    ["mullion_count"] = cg.GetMullionIds().Count,
                    ["panel_ids"] = new JArray(cg.GetPanelIds().Take(100).Select(IdCompat.ToInt64))
                }, $"Curtain wall has {cg.GetPanelIds().Count} panels and {cg.GetMullionIds().Count} mullions.");
            }

            bool horiz = request.Arguments.Value<bool?>("horizontal") ?? false;
            var pt = ModelingGeometryKit.ParsePointMm(request.Arguments["point_mm"]);
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                "Add Curtain Grid Line",
                dryRun,
                d =>
                {
                    var line = wall.CurtainGrid.AddGridLine(horiz, pt, false);
                    return new JObject
                    {
                        ["wall_id"] = IdCompat.ToInt64(wall.Id),
                        ["grid_line_id"] = line == null ? -1 : IdCompat.ToInt64(line.Id),
                        ["horizontal"] = horiz
                    };
                },
                (d, staged) => staged,
                "Added curtain grid line.");
        }
    }

    [ScioTool("scio_slab_shape", "modeling", "Inspect, add elevation vertices, or reset a Floor/Roof SlabShapeEditor in mm.", ReadOnly = false)]
    public sealed class SlabShapeCommand : IRevitCommand
    {
        [ScioParam("action", "Operation: inspect (default), add_points, or reset.", EnumValues = new[] { "inspect", "add_points", "reset" })]
        public string Action { get; set; } = "inspect";

        [ScioParam("element_id", "Floor or FootPrintRoof ElementId.", Required = true)]
        public long ElementId { get; set; }

        [ScioParam("points_mm", "Array of [x, y, z_offset_mm] points for add_points.")]
        public JArray? PointsMm { get; set; }

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(SlabShapeCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var el = RevitElementKit.ResolveElement(doc, request.Arguments["element_id"]);
#if REVIT2024_OR_GREATER
            SlabShapeEditor? editor = (el as Floor)?.GetSlabShapeEditor() ?? (el as RoofBase)?.GetSlabShapeEditor();
#else
            SlabShapeEditor? editor = (el as Floor)?.SlabShapeEditor ?? (el as RoofBase)?.SlabShapeEditor;
#endif
            if (editor == null)
                return ToolResponse.Refusal(request.RequestId, "no_slab_editor", "Target element does not support SlabShapeEditor.");

            string action = (request.Arguments.Value<string>("action") ?? "inspect").Trim().ToLowerInvariant();
            if (action == "inspect")
            {
                var verts = new JArray();
                foreach (SlabShapeVertex v in editor.SlabShapeVertices)
                {
                    verts.Add(new JArray(
                        Math.Round(UnitKit.FeetToMm(v.Position.X), 1),
                        Math.Round(UnitKit.FeetToMm(v.Position.Y), 1),
                        Math.Round(UnitKit.FeetToMm(v.Position.Z), 1)));
                }
                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["element_id"] = IdCompat.ToInt64(el!.Id),
                    ["is_enabled"] = editor.IsEnabled,
                    ["vertex_count"] = verts.Count,
                    ["vertices_mm"] = verts
                }, $"SlabShapeEditor enabled={editor.IsEnabled}, {verts.Count} vertices.");
            }

            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;
            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Slab Shape ({action})",
                dryRun,
                d =>
                {
                    if (action == "reset")
                    {
                        editor.ResetSlabShape();
                        return new JObject { ["element_id"] = IdCompat.ToInt64(el!.Id), ["reset"] = true };
                    }
                    editor.Enable();
                    var pts = request.Arguments["points_mm"] as JArray ?? new JArray();
                    int added = 0;
                    foreach (var tok in pts)
                    {
                        var p = ModelingGeometryKit.ParsePointMm(tok);
#if REVIT2026_OR_GREATER
                        if (editor.AddPoint(p) != null) added++;
#else
                        if (editor.DrawPoint(p) != null) added++;
#endif
                    }
                    return new JObject
                    {
                        ["element_id"] = IdCompat.ToInt64(el!.Id),
                        ["added_points"] = added,
                        ["total_vertices"] = editor.SlabShapeVertices.Size
                    };
                },
                (d, staged) => staged,
                $"Slab shape '{action}' processed.");
        }
    }

    [ScioTool("scio_framing", "modeling", "Create structural beams or braces between 3D mm points on a level with dry-run support.", ReadOnly = false)]
    public sealed class FramingCommand : IRevitCommand
    {
        [ScioParam("beams", "Array of specs: { start_mm: [x,y,z], end_mm: [x,y,z], level?, family?, type?, type_id?, kind?: 'beam'|'brace' }.", Required = true)]
        public JArray Beams { get; set; } = new JArray();

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(FramingCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var beams = request.Arguments["beams"] as JArray;
            if (beams == null || beams.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_beams", "Provide non-empty 'beams' array.");

            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create {beams.Count} Framing Member(s)",
                dryRun,
                d =>
                {
                    var created = new JArray();
                    var errors = new JArray();
                    var symbols = new FilteredElementCollector(d)
                        .OfCategory(BuiltInCategory.OST_StructuralFraming)
                        .OfClass(typeof(FamilySymbol))
                        .Cast<FamilySymbol>()
                        .ToList();

                    foreach (var spec in beams.OfType<JObject>())
                    {
                        try
                        {
                            var p0 = ModelingGeometryKit.ParsePointMm(spec["start_mm"]);
                            var p1 = ModelingGeometryKit.ParsePointMm(spec["end_mm"]);
                            var lvl = ModelingGeometryKit.ResolveLevel(d, spec.Value<string>("level"), spec.Value<long?>("level_id"));
                            long? tid = spec.Value<long?>("type_id");
                            string? fam = spec.Value<string>("family");
                            string? typ = spec.Value<string>("type");

                            FamilySymbol? sym = tid.HasValue
                                ? d.GetElement(IdCompat.FromInt64(tid.Value)) as FamilySymbol
                                : symbols.FirstOrDefault(s =>
                                    (string.IsNullOrWhiteSpace(fam) || string.Equals(s.FamilyName, fam, StringComparison.OrdinalIgnoreCase)) &&
                                    (string.IsNullOrWhiteSpace(typ) || string.Equals(s.Name, typ, StringComparison.OrdinalIgnoreCase)))
                                  ?? symbols.FirstOrDefault();

                            if (sym == null) throw new InvalidOperationException("No Structural Framing FamilySymbol loaded.");
                            if (!sym.IsActive) sym.Activate();

                            var st = string.Equals(spec.Value<string>("kind"), "brace", StringComparison.OrdinalIgnoreCase)
                                ? StructuralType.Brace : StructuralType.Beam;

                            var inst = d.Create.NewFamilyInstance(Line.CreateBound(p0, p1), sym, lvl, st);

                            // T20: Enforce requested reference level, exact end level offsets, and z Offset Value = 0
                            try
                            {
                                var pRefLvl = inst.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);
                                if (pRefLvl != null && !pRefLvl.IsReadOnly) pRefLvl.Set(lvl.Id);
                                var pZOff = inst.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
                                if (pZOff != null && !pZOff.IsReadOnly) pZOff.Set(0.0);
                                var pStartOff = inst.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION);
                                if (pStartOff != null && !pStartOff.IsReadOnly) pStartOff.Set(p0.Z - lvl.Elevation);
                                var pEndOff = inst.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION);
                                if (pEndOff != null && !pEndOff.IsReadOnly) pEndOff.Set(p1.Z - lvl.Elevation);
                            }
                            catch { }

                            d.Regenerate();
                            var bb = inst.get_BoundingBox(null);
                            var row = new JObject
                            {
                                ["id"] = IdCompat.ToInt64(inst.Id),
                                ["type"] = $"{sym.FamilyName} : {sym.Name}",
                                ["level"] = lvl.Name,
                                ["length_mm"] = Math.Round(UnitKit.FeetToMm(p0.DistanceTo(p1)), 1),
                                ["start_offset_mm"] = Math.Round(UnitKit.FeetToMm(p0.Z - lvl.Elevation), 1),
                                ["end_offset_mm"] = Math.Round(UnitKit.FeetToMm(p1.Z - lvl.Elevation), 1),
                                ["z_offset_mm"] = 0.0
                            };
                            if (bb != null)
                            {
                                row["top_z_mm"] = Math.Round(UnitKit.FeetToMm(bb.Max.Z), 1);
                                row["bottom_z_mm"] = Math.Round(UnitKit.FeetToMm(bb.Min.Z), 1);
                            }
                            created.Add(row);
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new JObject { ["error"] = ex.Message });
                        }
                    }

                    return new JObject { ["created_count"] = created.Count, ["error_count"] = errors.Count, ["created"] = created, ["errors"] = errors };
                },
                (d, staged) => staged,
                $"Processed {beams.Count} framing member(s).");
        }
    }

    [ScioTool("scio_create_railing", "modeling", "Create a Railing along a 2D/3D polyline in mm on a specified level.", ReadOnly = false)]
    public sealed class CreateRailingCommand : IRevitCommand
    {
        [ScioParam("points_mm", "Ordered array of [x, y] or [x, y, z] points in mm defining the railing path.", Required = true)]
        public JArray PointsMm { get; set; } = new JArray();

        [ScioParam("level", "Level name (defaults to lowest level).")]
        public string LevelName { get; set; } = string.Empty;

        [ScioParam("type", "Optional RailingType name.")]
        public string TypeName { get; set; } = string.Empty;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(CreateRailingCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var pts = request.Arguments["points_mm"] as JArray;
            if (pts == null || pts.Count < 2)
                return ToolResponse.Refusal(request.RequestId, "missing_points", "Provide at least 2 points in 'points_mm'.");

            var lvl = ModelingGeometryKit.ResolveLevel(doc, request.Arguments.Value<string>("level"));
            string? typeName = request.Arguments.Value<string>("type");
            var rType = new FilteredElementCollector(doc).OfClass(typeof(RailingType)).Cast<RailingType>()
                .FirstOrDefault(t => string.IsNullOrWhiteSpace(typeName) || string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase));
            if (rType == null)
                return ToolResponse.Refusal(request.RequestId, "no_railing_type", "No RailingType found in document.");

            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                "Create Railing",
                dryRun,
                d =>
                {
                    var loop = new CurveLoop();
                    var xyzs = pts.Select(ModelingGeometryKit.ParsePointMm).Select(p => new XYZ(p.X, p.Y, lvl.Elevation)).ToList();
                    for (int i = 0; i < xyzs.Count - 1; i++)
                    {
                        if (xyzs[i].DistanceTo(xyzs[i + 1]) > 1e-4)
                            loop.Append(Line.CreateBound(xyzs[i], xyzs[i + 1]));
                    }
                    var railing = Railing.Create(d, loop, rType.Id, lvl.Id);
                    return new JObject
                    {
                        ["id"] = IdCompat.ToInt64(railing.Id),
                        ["type"] = rType.Name,
                        ["level"] = lvl.Name
                    };
                },
                (d, staged) =>
                {
                    staged["verified"] = RevitElementKit.ResolveElement(d, staged["id"]) != null;
                    return staged;
                },
                $"Created railing '{rType.Name}' on '{lvl.Name}'.");
        }
    }

    [ScioTool("scio_manage_assemblies_parts", "modeling", "List or create Assemblies, or convert eligible elements into Revit Parts.", ReadOnly = false)]
    public sealed class ManageAssembliesPartsCommand : IRevitCommand
    {
        [ScioParam("action", "Operation: list_assemblies (default), create_assembly, or create_parts.", EnumValues = new[] { "list_assemblies", "create_assembly", "create_parts" })]
        public string Action { get; set; } = "list_assemblies";

        [ScioParam("element_ids", "Element IDs for create_assembly or create_parts.")]
        public List<long>? ElementIds { get; set; }

        [ScioParam("assembly_name", "Optional name for the created assembly type.")]
        public string AssemblyName { get; set; } = string.Empty;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(ManageAssembliesPartsCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            string action = (request.Arguments.Value<string>("action") ?? "list_assemblies").Trim().ToLowerInvariant();

            if (action == "list_assemblies")
            {
                var items = new FilteredElementCollector(doc).OfClass(typeof(AssemblyInstance)).Cast<AssemblyInstance>()
                    .Select(a => new JObject
                    {
                        ["id"] = IdCompat.ToInt64(a.Id),
                        ["name"] = a.AssemblyTypeName,
                        ["member_count"] = a.GetMemberIds().Count
                    });
                var arr = new JArray(items);
                return ToolResponse.Success(request.RequestId, new JObject { ["count"] = arr.Count, ["assemblies"] = arr }, $"Found {arr.Count} assembly instance(s).");
            }

            var elements = RevitElementKit.ResolveElements(doc, request.Arguments["element_ids"] as JArray);
            if (elements.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_elements", "Provide valid 'element_ids'.");

            var ids = elements.Select(e => e.Id).ToList();
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Assemblies/Parts ({action})",
                dryRun,
                d =>
                {
                    if (action == "create_parts")
                    {
                        if (!PartUtils.AreElementsValidForCreateParts(d, ids))
                            throw new InvalidOperationException("One or more elements are not valid for CreateParts.");
                        PartUtils.CreateParts(d, ids);
                        return new JObject { ["action"] = action, ["source_count"] = ids.Count };
                    }

                    ElementId namingCat = elements[0].Category?.Id ?? ElementId.InvalidElementId;
                    var asm = AssemblyInstance.Create(d, ids, namingCat);
                    string? asmName = request.Arguments.Value<string>("assembly_name");
                    if (!string.IsNullOrWhiteSpace(asmName))
                    {
                        d.Regenerate();
                        asm.AssemblyTypeName = asmName;
                    }
                    return new JObject
                    {
                        ["action"] = action,
                        ["assembly_id"] = IdCompat.ToInt64(asm.Id),
                        ["name"] = asm.AssemblyTypeName,
                        ["member_count"] = ids.Count
                    };
                },
                (d, staged) => staged,
                $"Executed '{action}' on {ids.Count} element(s).");
        }
    }
}
