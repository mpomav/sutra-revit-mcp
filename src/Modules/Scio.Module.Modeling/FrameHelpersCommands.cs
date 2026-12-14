using System;
using System.Collections.Generic;
using System.Linq;
using Autodesk.Revit.DB;
using Autodesk.Revit.DB.Structure;
using Newtonsoft.Json.Linq;
using Scio.Abstractions;
using Scio.Revit.Sdk;

namespace Scio.Module.Modeling
{
    /// <summary>
    /// T31: Safely inspect, ungroup, unpin, shift (XY + vertical Z offsets), and regroup Revit model Groups
    /// while filtering non-groupable sketch elements and preserving the original GroupType name.
    /// </summary>
    [ScioTool("scio_group_edit", "modeling", "Inspect, ungroup, unpin, shift (XY + vertical Z offsets on columns/walls), and safely regroup Revit model Groups while filtering sketches and preserving the group name (T31).", ReadOnly = false)]
    public sealed class GroupEditCommand : IRevitCommand
    {
        [ScioParam("group_id", "Model Group ElementId to edit.")]
        public long? GroupId { get; set; }

        [ScioParam("group_name", "Optional model Group name substring when group_id is omitted.")]
        public string GroupName { get; set; } = string.Empty;

        [ScioParam("action", "Operation: inspect, ungroup, unpin_members, or shift (default inspect).", EnumValues = new[] { "inspect", "ungroup", "unpin_members", "shift" })]
        public string Action { get; set; } = "inspect";

        [ScioParam("translation_mm", "Translation [dx, dy, dz] in mm for action='shift'.")]
        public JArray? TranslationMm { get; set; }

        [ScioParam("regroup", "When true (default for shift/unpin_members), regroups model members after editing.")]
        public bool Regroup { get; set; } = true;

        [ScioParam("preserve_name", "When true (default), restores the original GroupType name when regrouping.")]
        public bool PreserveName { get; set; } = true;

        [ScioParam("dry_run", "If true (default), previews and rolls back.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(GroupEditCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            string action = (request.Arguments.Value<string>("action") ?? "inspect").Trim().ToLowerInvariant();
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;
            bool regroup = request.Arguments.Value<bool?>("regroup") ?? (action != "ungroup");
            bool preserveName = request.Arguments.Value<bool?>("preserve_name") ?? true;

            Group? target = RevitElementKit.ResolveElement(doc, request.Arguments["group_id"]) as Group;
            if (target == null)
            {
                string nameFilter = (request.Arguments.Value<string>("group_name") ?? string.Empty).Trim();
                if (!string.IsNullOrEmpty(nameFilter))
                {
                    target = new FilteredElementCollector(doc)
                        .OfClass(typeof(Group))
                        .Cast<Group>()
                        .FirstOrDefault(g => (g.Name ?? string.Empty).IndexOf(nameFilter, StringComparison.OrdinalIgnoreCase) >= 0);
                }
            }
            if (target == null)
                return ToolResponse.Refusal(request.RequestId, "group_not_found", "Provide a valid 'group_id' or matching 'group_name'.");

            if (action == "inspect")
            {
                var memIds = target.GetMemberIds();
                var byCat = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
                foreach (var mid in memIds)
                {
                    string cat = doc.GetElement(mid)?.Category?.Name ?? "(no category)";
                    byCat[cat] = byCat.TryGetValue(cat, out int c) ? c + 1 : 1;
                }
                var catObj = new JObject();
                foreach (var kv in byCat.OrderByDescending(k => k.Value)) catObj[kv.Key] = kv.Value;

                return ToolResponse.Success(request.RequestId, new JObject
                {
                    ["group_id"] = IdCompat.ToInt64(target.Id),
                    ["name"] = target.Name ?? string.Empty,
                    ["pinned"] = target.Pinned,
                    ["member_count"] = memIds.Count,
                    ["by_category"] = catObj,
                    ["member_ids"] = new JArray(memIds.Select(IdCompat.ToInt64))
                }, $"Group '{target.Name}' has {memIds.Count} member(s).");
            }

            XYZ shiftVec = XYZ.Zero;
            if (action == "shift")
            {
                if (request.Arguments["translation_mm"] == null)
                    return ToolResponse.Refusal(request.RequestId, "missing_translation", "action='shift' requires 'translation_mm': [dx, dy, dz].");
                shiftVec = ModelingGeometryKit.ParsePointMm(request.Arguments["translation_mm"]);
            }

            long origGroupId = IdCompat.ToInt64(target.Id);
            string origName = target.Name ?? string.Empty;

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Group Edit ({action}): {origName}",
                dryRun,
                d =>
                {
                    var grp = d.GetElement(IdCompat.FromInt64(origGroupId)) as Group
                        ?? throw new InvalidOperationException("Target group no longer exists.");
                    bool wasPinned = grp.Pinned;
                    if (wasPinned) grp.Pinned = false;

                    var memberIds = grp.UngroupMembers().ToList();
                    int unpinnedMembers = 0;
                    int movedMembers = 0;

                    foreach (var mid in memberIds)
                    {
                        var el = d.GetElement(mid);
                        if (el == null) continue;
                        if (el.Pinned)
                        {
                            try { el.Pinned = false; unpinnedMembers++; } catch { }
                        }
                    }

                    if (action == "shift")
                    {
                        var xyVec = new XYZ(shiftVec.X, shiftVec.Y, 0.0);
                        bool hasXy = xyVec.GetLength() > 1e-6;
                        bool hasZ = Math.Abs(shiftVec.Z) > 1e-6;

                        foreach (var mid in memberIds)
                        {
                            var el = d.GetElement(mid);
                            if (el == null) continue;
                            bool movedAny = false;
                            if (hasXy)
                            {
                                try { ElementTransformUtils.MoveElement(d, mid, xyVec); movedAny = true; } catch { }
                            }
                            if (hasZ)
                            {
                                bool isWallOrCol = el is Wall ||
                                    el.Category?.Id == new ElementId(BuiltInCategory.OST_StructuralColumns) ||
                                    el.Category?.Id == new ElementId(BuiltInCategory.OST_Columns);
                                if (isWallOrCol)
                                {
                                    if (ShiftFrameCommand.ApplyVerticalOffsetDelta(d, el, shiftVec.Z)) movedAny = true;
                                }
                                else
                                {
                                    try { ElementTransformUtils.MoveElement(d, mid, new XYZ(0, 0, shiftVec.Z)); movedAny = true; } catch { }
                                }
                            }
                            if (movedAny) movedMembers++;
                        }
                    }

                    long? newGroupId = null;
                    string? finalGroupName = null;
                    int regroupedCount = 0;
                    if (regroup && memberIds.Count > 0)
                    {
                        var groupable = ShiftFrameCommand.FilterGroupableModelElements(d, memberIds);
                        if (groupable.Count > 0)
                        {
                            var newGrp = d.Create.NewGroup(groupable);
                            newGroupId = IdCompat.ToInt64(newGrp.Id);
                            regroupedCount = groupable.Count;
                            if (preserveName && !string.IsNullOrWhiteSpace(origName))
                            {
                                try { newGrp.GroupType.Name = origName; } catch { }
                            }
                            finalGroupName = newGrp.Name;
                        }
                    }

                    var payload = new JObject
                    {
                        ["action"] = action,
                        ["original_group_id"] = origGroupId,
                        ["original_name"] = origName,
                        ["was_pinned"] = wasPinned,
                        ["member_count"] = memberIds.Count,
                        ["unpinned_members"] = unpinnedMembers,
                        ["moved_members"] = movedMembers,
                        ["regrouped"] = newGroupId.HasValue,
                        ["regrouped_count"] = regroupedCount
                    };
                    if (newGroupId.HasValue)
                    {
                        payload["new_group_id"] = newGroupId.Value;
                        payload["new_group_name"] = finalGroupName ?? string.Empty;
                    }
                    return payload;
                },
                (d, staged) => staged,
                $"Edited group '{origName}' ({action}).");
        }
    }

    /// <summary>
    /// T32: Create structural framing beams directly along the centerlines of existing walls
    /// with proper reference level and zero z-offset (T20).
    /// </summary>
    [ScioTool("scio_beams_from_walls", "modeling", "Create structural framing beams along the centerlines of given walls at wall top or specified top_z_mm (T32).", ReadOnly = false)]
    public sealed class BeamsFromWallsCommand : IRevitCommand
    {
        [ScioParam("wall_ids", "Array of Wall ElementIds.", Required = true)]
        public List<long> WallIds { get; set; } = new List<long>();

        [ScioParam("type", "Structural framing type name (e.g. '25x50', 'V-25x40').")]
        public string TypeName { get; set; } = string.Empty;

        [ScioParam("type_id", "Optional Structural Framing FamilySymbol ElementId.")]
        public long? TypeId { get; set; }

        [ScioParam("level", "Optional reference level name (defaults to each wall's base level).")]
        public string LevelName { get; set; } = string.Empty;

        [ScioParam("level_id", "Optional reference level ElementId.")]
        public long? LevelId { get; set; }

        [ScioParam("top_z_mm", "Optional absolute beam top elevation in mm (defaults to each wall's top Z).")]
        public double? TopZMm { get; set; }

        [ScioParam("offset_z_mm", "Optional vertical shift in mm added to wall top Z when top_z_mm is omitted (default 0).")]
        public double OffsetZMm { get; set; } = 0.0;

        [ScioParam("dry_run", "If true (default), previews and rolls back.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(BeamsFromWallsCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var wallIdArr = request.Arguments["wall_ids"] as JArray;
            if (wallIdArr == null || wallIdArr.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "missing_wall_ids", "Provide a non-empty 'wall_ids' array.");

            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;
            double? topZMm = request.Arguments.Value<double?>("top_z_mm");
            double offsetZMm = request.Arguments.Value<double?>("offset_z_mm") ?? 0.0;
            string? explicitLvlName = request.Arguments.Value<string>("level");
            long? explicitLvlId = request.Arguments.Value<long?>("level_id");

            FamilySymbol? sym = ResolveFramingSymbol(doc, request.Arguments.Value<string>("type"), request.Arguments.Value<long?>("type_id"));
            if (sym == null)
                return ToolResponse.Refusal(request.RequestId, "type_not_found", "Structural Framing FamilySymbol not found. Pass 'type' or 'type_id'.");

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Beams From {wallIdArr.Count} Wall(s)",
                dryRun,
                d =>
                {
                    if (!sym.IsActive) sym.Activate();
                    Level? explicitLvl = (!string.IsNullOrWhiteSpace(explicitLvlName) || explicitLvlId.HasValue)
                        ? ModelingGeometryKit.ResolveLevel(d, explicitLvlName, explicitLvlId)
                        : null;

                    var created = new JArray();
                    var createdEls = new List<(FamilyInstance fi, JObject obj)>();
                    var errors = new JArray();

                    foreach (var tok in wallIdArr)
                    {
                        var el = RevitElementKit.ResolveElement(d, tok);
                        if (el is not Wall wall)
                        {
                            errors.Add(new JObject { ["wall_id"] = tok, ["error"] = "Not a Wall." });
                            continue;
                        }
                        if (wall.Location is not LocationCurve lc || lc.Curve == null)
                        {
                            errors.Add(new JObject { ["wall_id"] = IdCompat.ToInt64(wall.Id), ["error"] = "Wall has no LocationCurve." });
                            continue;
                        }

                        try
                        {
                            Level lvl = explicitLvl
                                ?? (d.GetElement(wall.LevelId) as Level)
                                ?? ModelingGeometryKit.ResolveLevel(d, null);

                            double zFt;
                            if (topZMm.HasValue)
                                zFt = UnitKit.MmToFeet(topZMm.Value);
                            else
                            {
                                var bb = wall.get_BoundingBox(null);
                                double wallTopFt = bb != null ? bb.Max.Z : (lvl.Elevation + UnitKit.MmToFeet(3000.0));
                                zFt = wallTopFt + UnitKit.MmToFeet(offsetZMm);
                            }

                            var p0 = lc.Curve.GetEndPoint(0);
                            var p1 = lc.Curve.GetEndPoint(1);
                            var beamLine = Line.CreateBound(new XYZ(p0.X, p0.Y, zFt), new XYZ(p1.X, p1.Y, zFt));
                            var fi = d.Create.NewFamilyInstance(beamLine, sym, lvl, StructuralType.Beam);

                            // T20: enforce reference level and zero z-offset
                            var refLvlP = fi.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);
                            if (refLvlP != null && !refLvlP.IsReadOnly) try { refLvlP.Set(lvl.Id); } catch { }
                            var zOffP = fi.get_Parameter(BuiltInParameter.Z_OFFSET_VALUE);
                            if (zOffP != null && !zOffP.IsReadOnly) try { zOffP.Set(0.0); } catch { }
                            double relZ = zFt - lvl.Elevation;
                            var e0 = fi.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION);
                            if (e0 != null && !e0.IsReadOnly) try { e0.Set(relZ); } catch { }
                            var e1 = fi.get_Parameter(BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION);
                            if (e1 != null && !e1.IsReadOnly) try { e1.Set(relZ); } catch { }

                            var itemObj = new JObject
                            {
                                ["id"] = IdCompat.ToInt64(fi.Id),
                                ["wall_id"] = IdCompat.ToInt64(wall.Id),
                                ["level"] = lvl.Name,
                                ["length_mm"] = Math.Round(UnitKit.FeetToMm(beamLine.Length), 1)
                            };
                            created.Add(itemObj);
                            createdEls.Add((fi, itemObj));
                        }
                        catch (Exception ex)
                        {
                            errors.Add(new JObject { ["wall_id"] = IdCompat.ToInt64(wall.Id), ["error"] = ex.Message });
                        }
                    }

                    if (createdEls.Count > 0)
                    {
                        try { d.Regenerate(); } catch { }
                        foreach (var (fi, obj) in createdEls)
                        {
                            var bb = fi.get_BoundingBox(null);
                            if (bb != null)
                            {
                                obj["top_z_mm"] = Math.Round(UnitKit.FeetToMm(bb.Max.Z), 1);
                                obj["bottom_z_mm"] = Math.Round(UnitKit.FeetToMm(bb.Min.Z), 1);
                            }
                        }
                    }

                    return new JObject
                    {
                        ["created_count"] = created.Count,
                        ["error_count"] = errors.Count,
                        ["beams"] = created,
                        ["errors"] = errors
                    };
                },
                (d, staged) => staged,
                $"Created beams from {wallIdArr.Count} wall(s).");
        }

        private static FamilySymbol? ResolveFramingSymbol(Document doc, string? typeName, long? typeId)
        {
            if (typeId.HasValue && typeId.Value > 0 && doc.GetElement(IdCompat.FromInt64(typeId.Value)) is FamilySymbol byId)
                return byId;
            var all = new FilteredElementCollector(doc)
                .OfCategory(BuiltInCategory.OST_StructuralFraming)
                .OfClass(typeof(FamilySymbol))
                .Cast<FamilySymbol>()
                .ToList();
            if (!string.IsNullOrWhiteSpace(typeName))
            {
                return all.FirstOrDefault(s => string.Equals(s.Name, typeName, StringComparison.OrdinalIgnoreCase))
                    ?? all.FirstOrDefault(s => (s.Name ?? string.Empty).IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0);
            }
            return all.FirstOrDefault();
        }
    }

    /// <summary>
    /// T33: Create a Floor slab whose boundary is derived from the outer perimeter of framing beam endpoints,
    /// with optional outward offset_mm and exact top_z_mm elevation.
    /// </summary>
    [ScioTool("scio_floor_from_frame", "modeling", "Create a Floor slab from the outer perimeter of structural framing beams with optional outward offset_mm and top_z_mm (T33).", ReadOnly = false)]
    public sealed class FloorFromFrameCommand : IRevitCommand
    {
        [ScioParam("beam_ids", "Array of Structural Framing ElementIds defining the perimeter.", Required = true)]
        public List<long> BeamIds { get; set; } = new List<long>();

        [ScioParam("type", "FloorType name (optional; defaults to first available FloorType).")]
        public string TypeName { get; set; } = string.Empty;

        [ScioParam("type_id", "Optional FloorType ElementId.")]
        public long? TypeId { get; set; }

        [ScioParam("level", "Optional reference level name.")]
        public string LevelName { get; set; } = string.Empty;

        [ScioParam("level_id", "Optional reference level ElementId.")]
        public long? LevelId { get; set; }

        [ScioParam("top_z_mm", "Optional absolute slab top elevation in mm (defaults to max beam top Z).")]
        public double? TopZMm { get; set; }

        [ScioParam("offset_mm", "Optional outward perimeter offset in mm (e.g. half beam width, default 0).")]
        public double OffsetMm { get; set; } = 0.0;

        [ScioParam("structural", "Mark floor as structural (default true).")]
        public bool Structural { get; set; } = true;

        [ScioParam("dry_run", "If true (default), previews and rolls back.")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(FloorFromFrameCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            var doc = context.RequireActiveDocument(request.TargetDocument);
            var beamIdArr = request.Arguments["beam_ids"] as JArray;
            if (beamIdArr == null || beamIdArr.Count < 2)
                return ToolResponse.Refusal(request.RequestId, "missing_beam_ids", "Provide at least 2 'beam_ids' forming a closed frame.");

            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;
            double? topZMm = request.Arguments.Value<double?>("top_z_mm");
            double offsetMm = request.Arguments.Value<double?>("offset_mm") ?? 0.0;
            bool structural = request.Arguments.Value<bool?>("structural") ?? true;

            var pts2d = new List<(double X, double Y)>();
            double maxBeamTopFt = double.NegativeInfinity;
            Level? inferredLvl = null;

            foreach (var tok in beamIdArr)
            {
                var el = RevitElementKit.ResolveElement(doc, tok);
                if (el == null) continue;
                if (inferredLvl == null)
                {
                    var rp = el.get_Parameter(BuiltInParameter.INSTANCE_REFERENCE_LEVEL_PARAM);
                    if (rp != null && rp.AsElementId() != ElementId.InvalidElementId)
                        inferredLvl = doc.GetElement(rp.AsElementId()) as Level;
                }
                var bb = el.get_BoundingBox(null);
                if (bb != null && bb.Max.Z > maxBeamTopFt) maxBeamTopFt = bb.Max.Z;

                if (el.Location is LocationCurve lc && lc.Curve != null)
                {
                    var p0 = lc.Curve.GetEndPoint(0);
                    var p1 = lc.Curve.GetEndPoint(1);
                    pts2d.Add((p0.X, p0.Y));
                    pts2d.Add((p1.X, p1.Y));
                }
                else if (bb != null)
                {
                    pts2d.Add((bb.Min.X, bb.Min.Y));
                    pts2d.Add((bb.Max.X, bb.Min.Y));
                    pts2d.Add((bb.Max.X, bb.Max.Y));
                    pts2d.Add((bb.Min.X, bb.Max.Y));
                }
            }

            var hull = ComputeConvexHullCCW(pts2d);
            if (hull.Count < 3)
                return ToolResponse.Refusal(request.RequestId, "degenerate_frame", "Could not derive a non-degenerate polygon (need at least 3 non-collinear beam endpoints).");

            if (Math.Abs(offsetMm) > 0.1)
                hull = OffsetPolygonCCW(hull, UnitKit.MmToFeet(offsetMm));

            Level lvl = (!string.IsNullOrWhiteSpace(request.Arguments.Value<string>("level")) || request.Arguments.Value<long?>("level_id").HasValue)
                ? ModelingGeometryKit.ResolveLevel(doc, request.Arguments.Value<string>("level"), request.Arguments.Value<long?>("level_id"))
                : (inferredLvl ?? ModelingGeometryKit.ResolveLevel(doc, null));

            double targetTopZFt = topZMm.HasValue
                ? UnitKit.MmToFeet(topZMm.Value)
                : (double.IsNegativeInfinity(maxBeamTopFt) ? lvl.Elevation : maxBeamTopFt);

            FloorType? ft = ResolveFloorType(doc, request.Arguments.Value<string>("type"), request.Arguments.Value<long?>("type_id"));
            if (ft == null)
                return ToolResponse.Refusal(request.RequestId, "type_not_found", "FloorType not found.");

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Create Floor From {beamIdArr.Count} Beam(s)",
                dryRun,
                d =>
                {
                    var loop = new CurveLoop();
                    for (int i = 0; i < hull.Count; i++)
                    {
                        var a = hull[i];
                        var b = hull[(i + 1) % hull.Count];
                        var pa = new XYZ(a.X, a.Y, lvl.Elevation);
                        var pb = new XYZ(b.X, b.Y, lvl.Elevation);
                        if (pa.DistanceTo(pb) < 1e-4) continue;
                        loop.Append(Line.CreateBound(pa, pb));
                    }

                    Floor floor = Floor.Create(d, new List<CurveLoop> { loop }, ft.Id, lvl.Id);
                    var structP = floor.get_Parameter(BuiltInParameter.FLOOR_PARAM_IS_STRUCTURAL);
                    if (structP != null && !structP.IsReadOnly) try { structP.Set(structural ? 1 : 0); } catch { }

                    double heightOffsetFt = targetTopZFt - lvl.Elevation;
                    var hP = floor.get_Parameter(BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM);
                    if (hP != null && !hP.IsReadOnly) try { hP.Set(heightOffsetFt); } catch { }

                    try { d.Regenerate(); } catch { }

                    var bb = floor.get_BoundingBox(null);
                    var areaP = floor.get_Parameter(BuiltInParameter.HOST_AREA_COMPUTED);
                    double areaM2 = areaP != null ? Math.Round(areaP.AsDouble() * 0.09290304, 2) : 0.0;

                    var boundaryArr = new JArray(hull.Select(p => new JArray(
                        Math.Round(UnitKit.FeetToMm(p.X), 1),
                        Math.Round(UnitKit.FeetToMm(p.Y), 1))));

                    var payload = new JObject
                    {
                        ["id"] = IdCompat.ToInt64(floor.Id),
                        ["unique_id"] = floor.UniqueId ?? string.Empty,
                        ["type"] = ft.Name,
                        ["level"] = lvl.Name,
                        ["area_m2"] = areaM2,
                        ["vertex_count"] = hull.Count,
                        ["boundary_mm"] = boundaryArr
                    };
                    if (bb != null)
                    {
                        payload["top_z_mm"] = Math.Round(UnitKit.FeetToMm(bb.Max.Z), 1);
                        payload["bottom_z_mm"] = Math.Round(UnitKit.FeetToMm(bb.Min.Z), 1);
                    }
                    return payload;
                },
                (d, staged) => staged,
                $"Created floor from {beamIdArr.Count} beam(s).");
        }

        private static FloorType? ResolveFloorType(Document doc, string? typeName, long? typeId)
        {
            if (typeId.HasValue && typeId.Value > 0 && doc.GetElement(IdCompat.FromInt64(typeId.Value)) is FloorType byId)
                return byId;
            var all = new FilteredElementCollector(doc).OfClass(typeof(FloorType)).Cast<FloorType>().ToList();
            if (!string.IsNullOrWhiteSpace(typeName))
            {
                return all.FirstOrDefault(t => string.Equals(t.Name, typeName, StringComparison.OrdinalIgnoreCase))
                    ?? all.FirstOrDefault(t => (t.Name ?? string.Empty).IndexOf(typeName, StringComparison.OrdinalIgnoreCase) >= 0);
            }
            return all.FirstOrDefault();
        }

        private static List<(double X, double Y)> ComputeConvexHullCCW(List<(double X, double Y)> input)
        {
            var pts = input
                .OrderBy(p => Math.Round(p.X, 4))
                .ThenBy(p => Math.Round(p.Y, 4))
                .ToList();

            var unique = new List<(double X, double Y)>();
            foreach (var p in pts)
            {
                if (unique.Count == 0 || Math.Sqrt((p.X - unique[unique.Count - 1].X) * (p.X - unique[unique.Count - 1].X) + (p.Y - unique[unique.Count - 1].Y) * (p.Y - unique[unique.Count - 1].Y)) > 1e-4)
                    unique.Add(p);
            }
            if (unique.Count < 3) return unique;

            static double Cross((double X, double Y) o, (double X, double Y) a, (double X, double Y) b) =>
                (a.X - o.X) * (b.Y - o.Y) - (a.Y - o.Y) * (b.X - o.X);

            var lower = new List<(double X, double Y)>();
            foreach (var p in unique)
            {
                while (lower.Count >= 2 && Cross(lower[lower.Count - 2], lower[lower.Count - 1], p) <= 1e-9)
                    lower.RemoveAt(lower.Count - 1);
                lower.Add(p);
            }

            var upper = new List<(double X, double Y)>();
            for (int i = unique.Count - 1; i >= 0; i--)
            {
                var p = unique[i];
                while (upper.Count >= 2 && Cross(upper[upper.Count - 2], upper[upper.Count - 1], p) <= 1e-9)
                    upper.RemoveAt(upper.Count - 1);
                upper.Add(p);
            }

            lower.RemoveAt(lower.Count - 1);
            upper.RemoveAt(upper.Count - 1);
            lower.AddRange(upper);
            return lower;
        }

        private static List<(double X, double Y)> OffsetPolygonCCW(List<(double X, double Y)> poly, double dist)
        {
            int n = poly.Count;
            if (n < 3) return poly;
            var result = new List<(double X, double Y)>(n);

            for (int i = 0; i < n; i++)
            {
                var pPrev = poly[(i - 1 + n) % n];
                var pCurr = poly[i];
                var pNext = poly[(i + 1) % n];

                double dx1 = pCurr.X - pPrev.X, dy1 = pCurr.Y - pPrev.Y;
                double l1 = Math.Sqrt(dx1 * dx1 + dy1 * dy1);
                double dx2 = pNext.X - pCurr.X, dy2 = pNext.Y - pCurr.Y;
                double l2 = Math.Sqrt(dx2 * dx2 + dy2 * dy2);
                if (l1 < 1e-9 || l2 < 1e-9) { result.Add(pCurr); continue; }

                // Outward normal for CCW polygon is (dy/l, -dx/l)
                double nx1 = dy1 / l1, ny1 = -dx1 / l1;
                double nx2 = dy2 / l2, ny2 = -dx2 / l2;

                double a1x = pPrev.X + nx1 * dist, a1y = pPrev.Y + ny1 * dist;
                double b1x = pCurr.X + nx2 * dist, b1y = pCurr.Y + ny2 * dist;

                double denom = dx1 * dy2 - dy1 * dx2;
                if (Math.Abs(denom) < 1e-9)
                {
                    result.Add((pCurr.X + nx1 * dist, pCurr.Y + ny1 * dist));
                    continue;
                }

                double t = ((b1x - a1x) * dy2 - (b1y - a1y) * dx2) / denom;
                result.Add((a1x + t * dx1, a1y + t * dy1));
            }
            return result;
        }
    }
}
