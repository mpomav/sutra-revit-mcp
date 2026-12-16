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
        [ScioParam("items", "Array of creation specs. Per-kind fields: wall { kind:'wall', start_mm:[x,y], end_mm:[x,y], level|level_id, type|type_id, height_mm?, offset_mm?, structural? }; floor { kind:'floor', boundary_mm:[[x,y],...], level|level_id, type|type_id? }; level { kind:'level', elevation_mm, name? }; grid { kind:'grid', start_mm:[x,y], end_mm:[x,y], name? }; family_instance { kind:'family_instance', location_mm:[x,y,z_rel_mm?], family?, type|type_id, level|level_id, host_id?, like_element_id?, sill_height_mm?, offset_mm?, z_is_absolute?, anchor? ('origin'|'bbox_bottom'|'bbox_center'|'bbox_top'), orient_to? ('none'|'nearest_wall'), link_name?, link_instance_id?, max_wall_distance_mm?, snap_to_wall?, rotation_deg?, flip_hand?, flip_facing?, mark?, comments?, parameters?, structural_type? }; room { kind:'room', location_mm:[x,y], level|level_id, name?, number? }.", Required = true)]
        public JArray Items { get; set; } = new JArray();

        [ScioParam("dry_run", "If true (default), previews creation and rolls back.")]
        public bool DryRun { get; set; } = true;

        [ScioParam("deduplicate_tolerance_mm", "Optional XY tolerance in mm (>0) to skip duplicate family_instance items of the same type and level within this batch (default 0 = disabled).")]
        public double DeduplicateToleranceMm { get; set; } = 0.0;

        [ScioParam("compact", "When true, returns flat created_ids and summary counts instead of per-element objects to save tokens on large batches (default false).")]
        public bool Compact { get; set; } = false;

        [ScioParam("anchor", "Default vertical placement anchor for family_instance items: 'origin' (default), 'bbox_bottom', 'bbox_center', or 'bbox_top' (T34). Sutra measures each type's bbox once and compensates automatically. Overridable per item.", EnumValues = new[] { "origin", "bbox_bottom", "bbox_center", "bbox_top" })]
        public string Anchor { get; set; } = ElementPlacementKit.AnchorOrigin;

        [ScioParam("orient_to", "Default orientation mode for family_instance items: 'none' (default) or 'nearest_wall' to rotate facing toward the room away from the nearest wall and snap back face to the wall (T35). Overridable per item.", EnumValues = new[] { "none", "nearest_wall" })]
        public string OrientTo { get; set; } = "none";

        [ScioParam("link_name", "Optional linked Revit model name/substring for orient_to:'nearest_wall' (e.g. 'ARQ-007'). Omit to search host walls (and loaded links as fallback). Overridable per item.")]
        public string LinkName { get; set; } = string.Empty;

        [ScioParam("max_wall_distance_mm", "Maximum distance in mm from point to nearest wall face for orient_to:'nearest_wall' (default 1500 mm). Overridable per item.")]
        public double MaxWallDistanceMm { get; set; } = 1500.0;

        [ScioParam("snap_to_wall", "When orient_to:'nearest_wall', also translate the instance so its back face sits flush against the wall face (default true). Overridable per item.")]
        public bool SnapToWall { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(CreateElementsCommand));

        private sealed class CreateBatchContext
        {
            public Dictionary<long, SketchPlane> SketchPlaneCache { get; } = new Dictionary<long, SketchPlane>();
            public Dictionary<long, (double OriginToMinFt, double OriginToMaxFt)> SymbolZOffsetCache { get; } = new Dictionary<long, (double, double)>();
            public Dictionary<string, List<ElementPlacementKit.WallSegment2D>> WallCache { get; } = new Dictionary<string, List<ElementPlacementKit.WallSegment2D>>(StringComparer.OrdinalIgnoreCase);
            public string DefaultAnchor { get; set; } = ElementPlacementKit.AnchorOrigin;
            public string DefaultOrientTo { get; set; } = "none";
            public string DefaultLinkName { get; set; } = string.Empty;
            public double DefaultMaxWallDistanceMm { get; set; } = 1500.0;
            public bool DefaultSnapToWall { get; set; } = true;
        }

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var items = request.Arguments["items"] as JArray;
            if (items == null || items.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_items", "Provide a non-empty 'items' array.");

            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;
            double dedupTolMm = Math.Max(0.0, request.Arguments.Value<double?>("deduplicate_tolerance_mm") ?? 0.0);
            bool compact = request.Arguments.Value<bool?>("compact") ?? false;

            string defaultAnchor;
            try
            {
                defaultAnchor = ElementPlacementKit.NormalizeAnchor(request.Arguments.Value<string>("anchor"));
            }
            catch (ArgumentException ex)
            {
                return ToolResponse.Refusal(request.RequestId, "invalid_anchor", ex.Message);
            }

            string defaultOrientTo = (request.Arguments.Value<string>("orient_to") ?? "none").Trim().ToLowerInvariant();
            string defaultLinkName = (request.Arguments.Value<string>("link_name") ?? string.Empty).Trim();
            double defaultMaxWallDistMm = Math.Max(0.0, request.Arguments.Value<double?>("max_wall_distance_mm") ?? 1500.0);
            bool defaultSnapToWall = request.Arguments.Value<bool?>("snap_to_wall") ?? true;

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
                    var batchCtx = new CreateBatchContext
                    {
                        DefaultAnchor = defaultAnchor,
                        DefaultOrientTo = defaultOrientTo,
                        DefaultLinkName = defaultLinkName,
                        DefaultMaxWallDistanceMm = defaultMaxWallDistMm,
                        DefaultSnapToWall = defaultSnapToWall
                    };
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

                            var itemMeta = new JObject();
                            Element el = CreateOne(d, kind, spec, batchCtx, itemMeta);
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
                                foreach (var prop in itemMeta.Properties())
                                    itemObj[prop.Name] = prop.Value;
                                created.Add(itemObj);
                                createdEls.Add((el, itemObj));
                            }
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new JObject { ["kind"] = kind, ["error"] = ex.Message });
                        }
                    }

                    if (createdEls.Count > 0)
                    {
                        try { d.Regenerate(); } catch { }

                        // P16 / T41 auto-correction pass: if any element with target_top/base_elevation_mm
                        // landed off-elevation by > 5 mm (e.g., level/work-plane quirk), shift by exact delta and re-verify.
                        bool anyAdjusted = false;
                        foreach (var (el, itemObj) in createdEls)
                        {
                            double? targetTopMm = itemObj.Value<double?>("target_top_elevation_mm");
                            double? targetBaseMm = itemObj.Value<double?>("target_base_elevation_mm");
                            if (!targetTopMm.HasValue && !targetBaseMm.HasValue) continue;

                            BoundingBoxXYZ? bbPre = null;
                            try { bbPre = el.get_BoundingBox(null); } catch { }
                            if (bbPre == null) continue;

                            double deltaMm = targetTopMm.HasValue
                                ? (targetTopMm.Value - UnitKit.FeetToMm(bbPre.Max.Z))
                                : (targetBaseMm!.Value - UnitKit.FeetToMm(bbPre.Min.Z));

                            if (Math.Abs(deltaMm) > 5.0)
                            {
                                double deltaFt = UnitKit.MmToFeet(deltaMm);
                                bool shifted = false;
                                if (el is FamilyInstance fiAdj)
                                {
                                    Parameter? ep = GetElevationParameter(fiAdj, fiAdj.Host != null);
                                    if (ep != null && !ep.IsReadOnly)
                                    {
                                        try { ep.Set(ep.AsDouble() + deltaFt); shifted = true; } catch { }
                                    }
                                }
                                if (!shifted)
                                {
                                    try { ElementTransformUtils.MoveElement(d, el.Id, new XYZ(0, 0, deltaFt)); shifted = true; } catch { }
                                }
                                if (shifted)
                                {
                                    anyAdjusted = true;
                                    itemObj["elevation_autocorrected_mm"] = Math.Round(deltaMm, 1);
                                }
                            }
                        }

                        if (anyAdjusted)
                        {
                            try { d.Regenerate(); } catch { }
                        }

                        if (!compact)
                        {
                            foreach (var (el, itemObj) in createdEls)
                            {
                                BoundingBoxXYZ? bb = null;
                                try { bb = el.get_BoundingBox(null); } catch { }
                                if (bb != null)
                                {
                                    double zMinMm = Math.Round(UnitKit.FeetToMm(bb.Min.Z), 1);
                                    double zMaxMm = Math.Round(UnitKit.FeetToMm(bb.Max.Z), 1);
                                    itemObj["z_min_mm"] = zMinMm;
                                    itemObj["z_max_mm"] = zMaxMm;
                                    itemObj["z_bbox_min_mm"] = zMinMm;
                                    itemObj["z_bbox_max_mm"] = zMaxMm;
                                    if (itemObj["target_top_elevation_mm"] != null)
                                    {
                                        double errMm = Math.Round(zMaxMm - itemObj.Value<double>("target_top_elevation_mm"), 1);
                                        itemObj["elevation_error_mm"] = errMm;
                                        itemObj["elevation_verified"] = Math.Abs(errMm) <= 10.0;
                                    }
                                    else if (itemObj["target_base_elevation_mm"] != null)
                                    {
                                        double errMm = Math.Round(zMinMm - itemObj.Value<double>("target_base_elevation_mm"), 1);
                                        itemObj["elevation_error_mm"] = errMm;
                                        itemObj["elevation_verified"] = Math.Abs(errMm) <= 10.0;
                                    }
                                }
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

        private static Element CreateOne(Document doc, string kind, JObject spec, CreateBatchContext batchCtx, JObject itemMeta)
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
                    double? topAtElevMm = spec.Value<double?>("top_at_elevation_mm");
                    double? baseAtElevMm = spec.Value<double?>("base_at_elevation_mm");
                    bool zIsAbsolute = spec.Value<bool?>("z_is_absolute") ?? false;
                    double? sillMm = spec.Value<double?>("sill_height_mm") ?? spec.Value<double?>("offset_mm");

                    string anchor;
                    double absZFeet;
                    double relOffsetFeet;
                    if (topAtElevMm.HasValue)
                    {
                        // T41: Place body top at absolute elevation top_at_elevation_mm
                        absZFeet = UnitKit.MmToFeet(topAtElevMm.Value);
                        relOffsetFeet = absZFeet - lvl.Elevation;
                        anchor = ElementPlacementKit.AnchorBboxTop;
                        itemMeta["target_top_elevation_mm"] = Math.Round(topAtElevMm.Value, 1);
                    }
                    else if (baseAtElevMm.HasValue)
                    {
                        // T41: Place body base at absolute elevation base_at_elevation_mm
                        absZFeet = UnitKit.MmToFeet(baseAtElevMm.Value);
                        relOffsetFeet = absZFeet - lvl.Elevation;
                        anchor = ElementPlacementKit.AnchorBboxBottom;
                        itemMeta["target_base_elevation_mm"] = Math.Round(baseAtElevMm.Value, 1);
                    }
                    else
                    {
                        relOffsetFeet = sillMm.HasValue
                            ? UnitKit.MmToFeet(sillMm.Value)
                            : (zIsAbsolute ? rawPt.Z - lvl.Elevation : rawPt.Z);
                        absZFeet = lvl.Elevation + relOffsetFeet;
                        anchor = ElementPlacementKit.NormalizeAnchor(spec.Value<string>("anchor") ?? batchCtx.DefaultAnchor);
                    }
                    string orientTo = (spec.Value<string>("orient_to") ?? batchCtx.DefaultOrientTo ?? "none").Trim().ToLowerInvariant();

                    // Resolve template or symbol up front so T34 can look up cached bbox compensation before creation.
                    FamilyInstance? templateFi = spec["like_element_id"] != null
                        ? RevitElementKit.ResolveElement(doc, spec["like_element_id"]) as FamilyInstance
                        : null;
                    FamilySymbol? overrideSym = ResolveFamilySymbol(doc, spec.Value<string>("family"), spec.Value<string>("type"), spec.Value<long?>("type_id"));
                    FamilySymbol? targetSym = templateFi != null
                        ? (overrideSym ?? templateFi.Symbol)
                        : (overrideSym ?? throw new InvalidOperationException("Matching FamilySymbol not found."));
                    long symId = targetSym != null ? IdCompat.ToInt64(targetSym.Id) : 0L;

                    bool anchorCompensatedBeforeCreate = false;
                    double appliedAnchorCompFt = 0.0;
                    if (anchor != ElementPlacementKit.AnchorOrigin && symId > 0 &&
                        batchCtx.SymbolZOffsetCache.TryGetValue(symId, out var cachedZOff))
                    {
                        appliedAnchorCompFt = ElementPlacementKit.ComputeAnchorCompensation(
                            anchor, cachedZOff.OriginToMinFt, cachedZOff.OriginToMaxFt);
                        relOffsetFeet += appliedAnchorCompFt;
                        absZFeet += appliedAnchorCompFt;
                        anchorCompensatedBeforeCreate = true;
                    }

                    Element? host = templateFi == null ? RevitElementKit.ResolveElement(doc, spec["host_id"]) : null;
                    var st = Enum.TryParse<StructuralType>(spec.Value<string>("structural_type") ?? "NonStructural", true, out var parsedSt)
                        ? parsedSt : StructuralType.NonStructural;
                    bool isWorkPlaneBased = templateFi == null && host == null && targetSym?.Family != null &&
                        targetSym.Family.FamilyPlacementType == FamilyPlacementType.WorkPlaneBased;

                    FamilyInstance fi = CreateFamilyInstanceCore(
                        doc, templateFi, targetSym!, host, lvl, st, isWorkPlaneBased, rawPt, relOffsetFeet, absZFeet, batchCtx.SketchPlaneCache);

                    // T34: First time this symbol is placed with a non-origin anchor, measure its bbox once,
                    // cache (originToMin, originToMax), and shift this first instance so its body lands at target Z.
                    if (anchor != ElementPlacementKit.AnchorOrigin && !anchorCompensatedBeforeCreate)
                    {
                        try { doc.Regenerate(); } catch { }
                        BoundingBoxXYZ? bbMeasure = null;
                        try { bbMeasure = fi.get_BoundingBox(null); } catch { }
                        if (bbMeasure != null)
                        {
                            double originToMinFt = bbMeasure.Min.Z - absZFeet;
                            double originToMaxFt = bbMeasure.Max.Z - absZFeet;
                            if (symId > 0)
                                batchCtx.SymbolZOffsetCache[symId] = (originToMinFt, originToMaxFt);

                            double compFt = ElementPlacementKit.ComputeAnchorCompensation(anchor, originToMinFt, originToMaxFt);
                            appliedAnchorCompFt = compFt;

                            if (Math.Abs(compFt) > UnitKit.MmToFeet(0.5))
                            {
                                double targetRelFt = relOffsetFeet + compFt;
                                double targetAbsFt = absZFeet + compFt;
                                bool shifted = TryApplyVerticalShift(doc, fi, host, targetRelFt, compFt);

                                if (!shifted || isWorkPlaneBased)
                                {
                                    // Verify the bbox actually moved; WorkPlaneBased instances bound to a SketchPlane
                                    // may ignore MoveElement in Z, in which case recreate on a SketchPlane at targetAbsFt.
                                    try { doc.Regenerate(); } catch { }
                                    BoundingBoxXYZ? bbCheck = null;
                                    try { bbCheck = fi.get_BoundingBox(null); } catch { }
                                    double expectedMinZ = bbMeasure.Min.Z + compFt;
                                    if (bbCheck == null || Math.Abs(bbCheck.Min.Z - expectedMinZ) > UnitKit.MmToFeet(5.0))
                                    {
                                        if (isWorkPlaneBased)
                                        {
                                            ElementId oldId = fi.Id;
                                            fi = CreateFamilyInstanceCore(
                                                doc, templateFi, targetSym!, host, lvl, st, true, rawPt, targetRelFt, targetAbsFt, batchCtx.SketchPlaneCache);
                                            try { doc.Delete(oldId); } catch { }
                                        }
                                        else
                                        {
                                            try { ElementTransformUtils.MoveElement(doc, fi.Id, new XYZ(0, 0, compFt)); } catch { }
                                        }
                                    }
                                }

                                relOffsetFeet = targetRelFt;
                                absZFeet = targetAbsFt;
                            }
                        }
                    }

                    if (anchor != ElementPlacementKit.AnchorOrigin)
                    {
                        itemMeta["anchor"] = anchor;
                        itemMeta["anchor_compensation_mm"] = Math.Round(UnitKit.FeetToMm(appliedAnchorCompFt), 1);
                    }

                    // T35: Orient wall-mounted equipment away from the nearest wall (host or linked ARQ model)
                    // and optionally snap its back face flush against the wall.
                    double? extraRotDeg = spec.Value<double?>("rotation_deg");
                    if (orientTo == "nearest_wall")
                    {
                        string linkName = (spec.Value<string>("link_name") ?? batchCtx.DefaultLinkName ?? string.Empty).Trim();
                        long? linkInstId = spec.Value<long?>("link_instance_id");
                        double maxWallDistMm = Math.Max(0.0,
                            spec.Value<double?>("max_wall_distance_mm")
                            ?? spec.Value<double?>("orient_max_distance_mm")
                            ?? batchCtx.DefaultMaxWallDistanceMm);
                        bool snapToWall = spec.Value<bool?>("snap_to_wall") ?? batchCtx.DefaultSnapToWall;

                        var walls = GetCachedWallSegments(doc, linkName, linkInstId, batchCtx.WallCache);
                        var nearest = ElementPlacementKit.FindNearestWall(
                            rawPt.X,
                            rawPt.Y,
                            absZFeet,
                            walls,
                            UnitKit.MmToFeet(maxWallDistMm),
                            zTolerance: UnitKit.MmToFeet(300.0));

                        if (nearest != null)
                        {
                            XYZ facing = XYZ.BasisY;
                            try
                            {
                                var fo = fi.FacingOrientation;
                                if (fo != null && (fo.X * fo.X + fo.Y * fo.Y) > 1e-6)
                                    facing = fo;
                            }
                            catch { }

                            double rotRad = ElementPlacementKit.ComputeSignedAngleRad(
                                facing.X, facing.Y, nearest.NormalX, nearest.NormalY);
                            if (extraRotDeg.HasValue && Math.Abs(extraRotDeg.Value) > 1e-6)
                                rotRad += extraRotDeg.Value * Math.PI / 180.0;

                            if (Math.Abs(rotRad) > 1e-5)
                            {
                                var axis = Line.CreateBound(
                                    new XYZ(rawPt.X, rawPt.Y, absZFeet),
                                    new XYZ(rawPt.X, rawPt.Y, absZFeet + 1.0));
                                ElementTransformUtils.RotateElement(doc, fi.Id, axis, rotRad);
                            }

                            bool snapped = false;
                            if (snapToWall)
                            {
                                try { doc.Regenerate(); } catch { }
                                BoundingBoxXYZ? bbSnap = null;
                                try { bbSnap = fi.get_BoundingBox(null); } catch { }
                                if (bbSnap != null)
                                {
                                    double shiftFt = ElementPlacementKit.ComputeBackFaceSnapShift(
                                        nearest.WallFaceX, nearest.WallFaceY,
                                        nearest.NormalX, nearest.NormalY,
                                        bbSnap.Min.X, bbSnap.Min.Y, bbSnap.Max.X, bbSnap.Max.Y);
                                    if (Math.Abs(shiftFt) > UnitKit.MmToFeet(0.5))
                                        ElementTransformUtils.MoveElement(doc, fi.Id, new XYZ(nearest.NormalX * shiftFt, nearest.NormalY * shiftFt, 0.0));
                                    snapped = true;
                                }
                                else
                                {
                                    double dxFt = nearest.WallFaceX - rawPt.X;
                                    double dyFt = nearest.WallFaceY - rawPt.Y;
                                    if (Math.Sqrt(dxFt * dxFt + dyFt * dyFt) > UnitKit.MmToFeet(0.5))
                                        ElementTransformUtils.MoveElement(doc, fi.Id, new XYZ(dxFt, dyFt, 0.0));
                                    snapped = true;
                                }
                            }

                            itemMeta["oriented_to_wall"] = true;
                            itemMeta["wall_distance_mm"] = Math.Round(UnitKit.FeetToMm(nearest.DistanceToFace), 1);
                            itemMeta["applied_rotation_deg"] = Math.Round(rotRad * 180.0 / Math.PI, 1);
                            itemMeta["snapped_to_wall"] = snapped;
                            if (!string.IsNullOrEmpty(nearest.Wall.Source))
                                itemMeta["wall_source"] = nearest.Wall.Source;
                        }
                        else
                        {
                            itemMeta["oriented_to_wall"] = false;
                            if (extraRotDeg.HasValue && Math.Abs(extraRotDeg.Value) > 1e-6)
                            {
                                var axis = Line.CreateBound(
                                    new XYZ(rawPt.X, rawPt.Y, absZFeet),
                                    new XYZ(rawPt.X, rawPt.Y, absZFeet + 1.0));
                                ElementTransformUtils.RotateElement(doc, fi.Id, axis, extraRotDeg.Value * Math.PI / 180.0);
                            }
                        }
                    }
                    else if (extraRotDeg.HasValue && Math.Abs(extraRotDeg.Value) > 1e-6)
                    {
                        var axis = Line.CreateBound(new XYZ(rawPt.X, rawPt.Y, absZFeet), new XYZ(rawPt.X, rawPt.Y, absZFeet + 1.0));
                        ElementTransformUtils.RotateElement(doc, fi.Id, axis, extraRotDeg.Value * Math.PI / 180.0);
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

        private static FamilyInstance CreateFamilyInstanceCore(
            Document doc,
            FamilyInstance? templateFi,
            FamilySymbol sym,
            Element? host,
            Level lvl,
            StructuralType st,
            bool isWorkPlaneBased,
            XYZ rawPt,
            double relOffsetFeet,
            double absZFeet,
            Dictionary<long, SketchPlane> sketchPlaneCache)
        {
            if (templateFi != null)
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
                try { if (copiedFi.Pinned) copiedFi.Pinned = false; } catch { }

                if (copiedFi.GetTypeId() != sym.Id)
                {
                    if (!sym.IsActive) sym.Activate();
                    copiedFi.ChangeTypeId(sym.Id);
                }
                return copiedFi;
            }

            if (!sym.IsActive) sym.Activate();

            FamilyInstance fi;
            if (isWorkPlaneBased)
            {
                // T27: Create/reuse a horizontal SketchPlane at absZFeet so WorkPlaneBased families
                // are placed at the exact requested elevation instead of Z=0 with read-only elevation.
                long zKeyMm = (long)Math.Round(UnitKit.FeetToMm(absZFeet));
                SketchPlane? sp = null;
                if (sketchPlaneCache.TryGetValue(zKeyMm, out var cachedSp) && cachedSp.IsValidObject)
                    sp = cachedSp;
                else
                {
                    var plane = Plane.CreateByNormalAndOrigin(XYZ.BasisZ, new XYZ(0.0, 0.0, absZFeet));
                    sp = SketchPlane.Create(doc, plane);
                    sketchPlaneCache[zKeyMm] = sp;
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
            Parameter? elevParam = GetElevationParameter(fi, host != null);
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

            return fi;
        }

        private static Parameter? GetElevationParameter(FamilyInstance fi, bool hasHost)
        {
            return hasHost
                ? (fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM)
                    ?? fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                    ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM))
                : (fi.get_Parameter(BuiltInParameter.INSTANCE_ELEVATION_PARAM)
                    ?? fi.get_Parameter(BuiltInParameter.INSTANCE_FREE_HOST_OFFSET_PARAM)
                    ?? fi.get_Parameter(BuiltInParameter.INSTANCE_SILL_HEIGHT_PARAM));
        }

        private static bool TryApplyVerticalShift(Document doc, FamilyInstance fi, Element? host, double targetRelFt, double deltaZFt)
        {
            Parameter? elevParam = GetElevationParameter(fi, host != null);
            if (elevParam != null && !elevParam.IsReadOnly)
            {
                try
                {
                    elevParam.Set(targetRelFt);
                    return true;
                }
                catch { }
            }
            try
            {
                ElementTransformUtils.MoveElement(doc, fi.Id, new XYZ(0, 0, deltaZFt));
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static List<ElementPlacementKit.WallSegment2D> GetCachedWallSegments(
            Document hostDoc,
            string linkName,
            long? linkInstId,
            Dictionary<string, List<ElementPlacementKit.WallSegment2D>> cache)
        {
            string key = $"{linkName}|{linkInstId}";
            if (cache.TryGetValue(key, out var existing))
                return existing;

            var segments = new List<ElementPlacementKit.WallSegment2D>();

            if (!string.IsNullOrEmpty(linkName) || linkInstId.HasValue)
            {
                var allLinks = new FilteredElementCollector(hostDoc)
                    .OfClass(typeof(RevitLinkInstance))
                    .Cast<RevitLinkInstance>()
                    .ToList();

                RevitLinkInstance? targetLink = null;
                if (linkInstId.HasValue && linkInstId.Value > 0)
                    targetLink = allLinks.FirstOrDefault(li => IdCompat.ToInt64(li.Id) == linkInstId.Value);
                if (targetLink == null && !string.IsNullOrEmpty(linkName))
                {
                    targetLink = allLinks.FirstOrDefault(li =>
                        string.Equals(li.Name, linkName, StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(li.GetLinkDocument()?.Title, linkName, StringComparison.OrdinalIgnoreCase))
                        ?? allLinks.FirstOrDefault(li =>
                            (li.Name ?? string.Empty).IndexOf(linkName, StringComparison.OrdinalIgnoreCase) >= 0 ||
                            (li.GetLinkDocument()?.Title ?? string.Empty).IndexOf(linkName, StringComparison.OrdinalIgnoreCase) >= 0);
                }

                if (targetLink != null)
                {
                    Document? linkDoc = targetLink.GetLinkDocument();
                    if (linkDoc != null)
                        CollectWallSegments(linkDoc, targetLink.GetTotalTransform(), linkDoc.Title ?? targetLink.Name ?? "link", segments);
                }
            }
            else
            {
                CollectWallSegments(hostDoc, Transform.Identity, "host", segments);
                // If the host model is a pure MEP/ACI model with no host walls, automatically fall back to loaded links.
                if (segments.Count == 0)
                {
                    var allLinks = new FilteredElementCollector(hostDoc)
                        .OfClass(typeof(RevitLinkInstance))
                        .Cast<RevitLinkInstance>();
                    foreach (var li in allLinks)
                    {
                        Document? ld = li.GetLinkDocument();
                        if (ld != null)
                            CollectWallSegments(ld, li.GetTotalTransform(), ld.Title ?? li.Name ?? "link", segments);
                    }
                }
            }

            cache[key] = segments;
            return segments;
        }

        private static void CollectWallSegments(
            Document sourceDoc,
            Transform xf,
            string sourceLabel,
            List<ElementPlacementKit.WallSegment2D> target)
        {
            var walls = new FilteredElementCollector(sourceDoc)
                .OfClass(typeof(Wall))
                .WhereElementIsNotElementType()
                .Cast<Wall>();

            foreach (var wall in walls)
            {
                if (wall.Location is not LocationCurve lc || lc.Curve == null)
                    continue;

                XYZ p0 = xf.OfPoint(lc.Curve.GetEndPoint(0));
                XYZ p1 = xf.OfPoint(lc.Curve.GetEndPoint(1));
                double halfWidth = Math.Max(0.0, wall.Width * 0.5);

                double zMin = Math.Min(p0.Z, p1.Z);
                double zMax = Math.Max(p0.Z, p1.Z);
                try
                {
                    var bb = wall.get_BoundingBox(null);
                    if (bb != null)
                    {
                        XYZ bMin = xf.OfPoint(bb.Min);
                        XYZ bMax = xf.OfPoint(bb.Max);
                        zMin = Math.Min(bMin.Z, bMax.Z);
                        zMax = Math.Max(bMin.Z, bMax.Z);
                    }
                }
                catch { }

                target.Add(new ElementPlacementKit.WallSegment2D(
                    p0.X, p0.Y, p1.X, p1.Y, zMin, zMax, halfWidth, sourceLabel));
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

        [ScioParam("element_ids", "Target element IDs (optional when 'moves' is provided).")]
        public List<long> ElementIds { get; set; } = new List<long>();

        [ScioParam("moves", "Optional array of per-element move/copy specs [{ id (or element_id), translation_mm:[dx,dy,dz] }] executed in a single transaction (T65).")]
        public JArray? Moves { get; set; }

        [ScioParam("translation_mm", "Shared translation vector [dx, dy, dz] in mm for move/copy when using element_ids.")]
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
            bool dryRunEarly = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            // T65: Batch per-element moves/copies [{ id, translation_mm }] in a single transaction
            if (request.Arguments["moves"] is JArray movesArr && movesArr.Count > 0 && (action == "move" || action == "copy"))
            {
                return TransactionPipeline.RunVerified(
                    doc,
                    request.RequestId,
                    $"Batch {action} ({movesArr.Count} element(s))",
                    dryRunEarly,
                    d =>
                    {
                        var movedIds = new JArray();
                        var copiedIds = new JArray();
                        var errors = new JArray();
                        foreach (var m in movesArr.OfType<JObject>())
                        {
                            var idTok = m["id"] ?? m["element_id"];
                            var el = RevitElementKit.ResolveElement(d, idTok);
                            if (el == null)
                            {
                                errors.Add(new JObject { ["id"] = idTok, ["error"] = "Element not found." });
                                continue;
                            }
                            try
                            {
                                XYZ vec = ModelingGeometryKit.ParsePointMm(m["translation_mm"]);
                                if (action == "move")
                                {
                                    ElementTransformUtils.MoveElement(d, el.Id, vec);
                                    movedIds.Add(IdCompat.ToInt64(el.Id));
                                }
                                else
                                {
                                    var cIds = ElementTransformUtils.CopyElement(d, el.Id, vec);
                                    foreach (var cid in cIds) copiedIds.Add(IdCompat.ToInt64(cid));
                                }
                            }
                            catch (Exception ex)
                            {
                                errors.Add(new JObject { ["id"] = IdCompat.ToInt64(el.Id), ["error"] = ex.Message });
                            }
                        }
                        var p = new JObject
                        {
                            ["action"] = action,
                            ["requested_count"] = movesArr.Count,
                            ["processed_count"] = action == "move" ? movedIds.Count : copiedIds.Count,
                            ["error_count"] = errors.Count
                        };
                        if (action == "move") p["moved_ids"] = movedIds;
                        else p["copied_ids"] = copiedIds;
                        if (errors.Count > 0) p["errors"] = errors;
                        return p;
                    },
                    (d, staged) => staged,
                    $"Batch {action} applied to {movesArr.Count} spec(s).");
            }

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
