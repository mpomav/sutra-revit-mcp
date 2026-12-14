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
    [ScioTool("scio_shift_frame", "modeling", "Move structural columns and automatically shift connected Structural Framing beam endpoints together in a single transaction (preserving ElementIds and restoring joins). Supports explicit per-column translation_mm or snap_to_grids.", ReadOnly = false)]
    public sealed class ShiftFrameCommand : IRevitCommand
    {
        [ScioParam("moves", "Optional array of explicit shifts: [{ column_id, translation_mm:[dx,dy,dz?] }].")]
        public JArray? Moves { get; set; }

        [ScioParam("column_ids", "Optional array of column ElementIds when using snap_to_grids=true.")]
        public List<long>? ColumnIds { get; set; }

        [ScioParam("snap_to_grids", "If true, shifts each column in column_ids to its nearest Revit Grid intersection within max_snap_mm (default false).")]
        public bool SnapToGrids { get; set; } = false;

        [ScioParam("max_snap_mm", "Maximum XY snap distance to grid intersection in mm when snap_to_grids=true (default 300).")]
        public double MaxSnapMm { get; set; } = 300.0;

        [ScioParam("endpoint_tol_mm", "Max XY distance from beam endpoint to column center to link beam end to column (default 500).")]
        public double EndpointTolMm { get; set; } = 500.0;

        [ScioParam("ungroup_if_needed", "If true (default), unpins and ungroups model Groups containing target columns/beams before moving, then regroups valid model members afterward (filtering out sketches).")]
        public bool UngroupIfNeeded { get; set; } = true;

        [ScioParam("regroup", "When ungroup_if_needed=true, recreates ungrouped Groups after moving (default true).")]
        public bool Regroup { get; set; } = true;

        [ScioParam("dry_run", "Preview without committing (default true).")]
        public bool DryRun { get; set; } = true;

        public ToolDescriptor Descriptor { get; } = JsonSchemaBuilder.DescribeTool(typeof(ShiftFrameCommand));

        public ToolResponse Execute(RevitContext context, ToolRequest request)
        {
            Document doc = context.RequireActiveDocument(request.TargetDocument);
            var movesArr = request.Arguments["moves"] as JArray;
            var colIdsArr = request.Arguments["column_ids"] as JArray;
            bool snapToGrids = request.Arguments.Value<bool?>("snap_to_grids") ?? false;
            double maxSnapFt = UnitKit.MmToFeet(Math.Max(10.0, request.Arguments.Value<double?>("max_snap_mm") ?? 300.0));
            double endTolFt = UnitKit.MmToFeet(Math.Max(50.0, request.Arguments.Value<double?>("endpoint_tol_mm") ?? 500.0));
            bool ungroupIfNeeded = request.Arguments.Value<bool?>("ungroup_if_needed") ?? true;
            bool regroup = request.Arguments.Value<bool?>("regroup") ?? true;
            bool dryRun = request.DryRun ?? request.Arguments.Value<bool?>("dry_run") ?? true;

            // Build planned shifts: (Element col, XYZ deltaFt)
            var planned = new List<(Element Col, XYZ DeltaFt, XYZ OrigCenterFt, BoundingBoxXYZ Bbox)>();

            if (movesArr != null && movesArr.Count > 0)
            {
                foreach (var item in movesArr.OfType<JObject>())
                {
                    var col = RevitElementKit.ResolveElement(doc, item["column_id"]);
                    if (col == null) continue;
                    var bb = col.get_BoundingBox(null);
                    if (bb == null) continue;
                    XYZ center = col.Location is LocationPoint lp ? lp.Point : 0.5 * (bb.Min + bb.Max);
                    XYZ delta = ModelingGeometryKit.ParsePointMm(item["translation_mm"]);
                    planned.Add((col, delta, center, bb));
                }
            }
            else if (snapToGrids && colIdsArr != null && colIdsArr.Count > 0)
            {
                var gridPts = ComputeGridIntersections(doc);
                foreach (var col in RevitElementKit.ResolveElements(doc, colIdsArr))
                {
                    var bb = col.get_BoundingBox(null);
                    if (bb == null) continue;
                    XYZ center = col.Location is LocationPoint lp ? lp.Point : 0.5 * (bb.Min + bb.Max);
                    XYZ? best = null;
                    double bestDist = maxSnapFt;
                    foreach (var gp in gridPts)
                    {
                        double dx = gp.X - center.X, dy = gp.Y - center.Y;
                        double d = Math.Sqrt(dx * dx + dy * dy);
                        if (d <= bestDist) { bestDist = d; best = gp; }
                    }
                    if (best != null)
                        planned.Add((col, new XYZ(best.X - center.X, best.Y - center.Y, 0.0), center, bb));
                }
            }

            if (planned.Count == 0)
                return ToolResponse.Refusal(request.RequestId, "no_moves", "Provide 'moves' or 'column_ids' with snap_to_grids=true.");

            return TransactionPipeline.RunVerified(
                doc,
                request.RequestId,
                $"Shift Frame ({planned.Count} column(s))",
                dryRun,
                d =>
                {
                    // 1. Find connected beams before moving
                    var allBeams = new FilteredElementCollector(d)
                        .OfCategory(BuiltInCategory.OST_StructuralFraming)
                        .WhereElementIsNotElementType()
                        .OfType<FamilyInstance>()
                        .Where(b => b.Location is LocationCurve lc && lc.Curve is Line)
                        .ToList();

                    var beamPlans = new List<(FamilyInstance Beam, XYZ NewP0, XYZ NewP1, string MovedEnds)>();
                    double zMarginFt = UnitKit.MmToFeet(500.0);

                    foreach (var beam in allBeams)
                    {
                        var lc = (LocationCurve)beam.Location;
                        XYZ p0 = lc.Curve.GetEndPoint(0);
                        XYZ p1 = lc.Curve.GetEndPoint(1);
                        XYZ? d0 = null, d1 = null;

                        foreach (var p in planned)
                        {
                            if (p0.Z >= p.Bbox.Min.Z - zMarginFt && p0.Z <= p.Bbox.Max.Z + zMarginFt)
                            {
                                double dist0 = Math.Sqrt(Math.Pow(p0.X - p.OrigCenterFt.X, 2) + Math.Pow(p0.Y - p.OrigCenterFt.Y, 2));
                                if (dist0 <= endTolFt) d0 = p.DeltaFt;
                            }
                            if (p1.Z >= p.Bbox.Min.Z - zMarginFt && p1.Z <= p.Bbox.Max.Z + zMarginFt)
                            {
                                double dist1 = Math.Sqrt(Math.Pow(p1.X - p.OrigCenterFt.X, 2) + Math.Pow(p1.Y - p.OrigCenterFt.Y, 2));
                                if (dist1 <= endTolFt) d1 = p.DeltaFt;
                            }
                        }

                        if (d0 != null || d1 != null)
                        {
                            XYZ np0 = d0 != null ? p0 + d0 : p0;
                            XYZ np1 = d1 != null ? p1 + d1 : p1;
                            string ends = (d0 != null && d1 != null) ? "both" : (d0 != null ? "start" : "end");
                            beamPlans.Add((beam, np0, np1, ends));
                        }
                    }

                    // 1b. T24 Ev2: Ungroup pinned/unpinned model Groups containing any target column or connected beam
                    var ungroupedInfo = new List<(string GroupName, bool WasPinned, List<ElementId> MemberIds)>();
                    if (ungroupIfNeeded)
                    {
                        var groupIds = new HashSet<long>();
                        foreach (var p in planned)
                            if (p.Col.GroupId != null && p.Col.GroupId != ElementId.InvalidElementId) groupIds.Add(IdCompat.ToInt64(p.Col.GroupId));
                        foreach (var bp in beamPlans)
                            if (bp.Beam.GroupId != null && bp.Beam.GroupId != ElementId.InvalidElementId) groupIds.Add(IdCompat.ToInt64(bp.Beam.GroupId));

                        foreach (long gid in groupIds)
                        {
                            if (d.GetElement(IdCompat.FromInt64(gid)) is Group grp)
                            {
                                string gName = grp.GroupType?.Name ?? grp.Name ?? string.Empty;
                                bool wasPinned = grp.Pinned;
                                if (wasPinned) grp.Pinned = false;
                                var rawMembers = grp.UngroupMembers();
                                var modelMembers = FilterGroupableModelElements(d, rawMembers);
                                ungroupedInfo.Add((gName, wasPinned, modelMembers));
                            }
                        }
                        if (ungroupedInfo.Count > 0) d.Regenerate();
                    }

                    // 2. Disallow framing end joins & unjoin geometry on affected beams
                    var savedJoins = new List<(ElementId A, ElementId B)>();
                    foreach (var bp in beamPlans)
                    {
                        try
                        {
                            StructuralFramingUtils.DisallowJoinAtEnd(bp.Beam, 0);
                            StructuralFramingUtils.DisallowJoinAtEnd(bp.Beam, 1);
                        }
                        catch { }
                        try
                        {
                            foreach (ElementId oid in JoinGeometryUtils.GetJoinedElements(d, bp.Beam))
                            {
                                var other = d.GetElement(oid);
                                if (other != null && JoinGeometryUtils.AreElementsJoined(d, bp.Beam, other))
                                {
                                    JoinGeometryUtils.UnjoinGeometry(d, bp.Beam, other);
                                    savedJoins.Add((bp.Beam.Id, oid));
                                }
                            }
                        }
                        catch { }
                    }
                    d.Regenerate();

                    // 3. Move columns (preserving ElementIds; T24 Ev3: apply Z via Base/Top Offset for level-constrained columns)
                    var colResults = new JArray();
                    foreach (var p in planned)
                    {
                        bool colWasPinned = p.Col.Pinned;
                        if (colWasPinned) p.Col.Pinned = false;

                        var xyDelta = new XYZ(p.DeltaFt.X, p.DeltaFt.Y, 0.0);
                        if (xyDelta.GetLength() > 1e-6)
                            ElementTransformUtils.MoveElement(d, p.Col.Id, xyDelta);

                        if (Math.Abs(p.DeltaFt.Z) > 1e-6)
                            ApplyVerticalOffsetDelta(d, p.Col, p.DeltaFt.Z);

                        if (colWasPinned) p.Col.Pinned = true;

                        XYZ newPt = p.OrigCenterFt + p.DeltaFt;
                        colResults.Add(new JArray(
                            IdCompat.ToInt64(p.Col.Id),
                            Math.Round(UnitKit.FeetToMm(p.DeltaFt.X), 1),
                            Math.Round(UnitKit.FeetToMm(p.DeltaFt.Y), 1),
                            Math.Round(UnitKit.FeetToMm(p.DeltaFt.Z), 1),
                            Math.Round(UnitKit.FeetToMm(newPt.X), 1),
                            Math.Round(UnitKit.FeetToMm(newPt.Y), 1)));
                    }

                    // 4. Update connected beam curves (preserving ElementIds)
                    var beamResults = new JArray();
                    foreach (var bp in beamPlans)
                    {
                        bool bWasPinned = bp.Beam.Pinned;
                        if (bWasPinned) bp.Beam.Pinned = false;
                        if (bp.NewP0.DistanceTo(bp.NewP1) > d.Application.ShortCurveTolerance)
                        {
                            ((LocationCurve)bp.Beam.Location).Curve = Line.CreateBound(bp.NewP0, bp.NewP1);
                            beamResults.Add(new JArray(IdCompat.ToInt64(bp.Beam.Id), bp.MovedEnds));
                        }
                        if (bWasPinned) bp.Beam.Pinned = true;
                    }
                    d.Regenerate();

                    // 5. Re-allow framing end joins, restore geometry joins, and optionally regroup
                    int rejoined = 0;
                    foreach (var bp in beamPlans)
                    {
                        try
                        {
                            StructuralFramingUtils.AllowJoinAtEnd(bp.Beam, 0);
                            StructuralFramingUtils.AllowJoinAtEnd(bp.Beam, 1);
                        }
                        catch { }
                    }
                    foreach (var (idA, idB) in savedJoins)
                    {
                        var a = d.GetElement(idA);
                        var b = d.GetElement(idB);
                        if (a == null || b == null) continue;
                        try
                        {
                            if (!JoinGeometryUtils.AreElementsJoined(d, a, b))
                                JoinGeometryUtils.JoinGeometry(d, a, b);
                            rejoined++;
                        }
                        catch { }
                    }

                    int regroupedCount = 0;
                    if (regroup && ungroupedInfo.Count > 0)
                    {
                        foreach (var gi in ungroupedInfo)
                        {
                            var validIds = gi.MemberIds.Where(id => d.GetElement(id) != null).ToList();
                            if (validIds.Count < 2) continue;
                            try
                            {
                                var newGrp = d.Create.NewGroup(validIds);
                                if (gi.WasPinned) newGrp.Pinned = true;
                                regroupedCount++;
                            }
                            catch { }
                        }
                    }

                    return new JObject
                    {
                        ["columns_moved"] = colResults.Count,
                        ["beams_updated"] = beamResults.Count,
                        ["rejoined_count"] = rejoined,
                        ["ungrouped_groups"] = ungroupedInfo.Count,
                        ["regrouped_groups"] = regroupedCount,
                        ["columns_format"] = "[column_id, dx_mm, dy_mm, dz_mm, new_x_mm, new_y_mm]",
                        ["columns"] = colResults,
                        ["beams_format"] = "[beam_id, moved_ends]",
                        ["beams"] = beamResults
                    };
                },
                (d, staged) => staged,
                $"Shifted {planned.Count} column(s) and connected framing.");
        }

        internal static List<ElementId> FilterGroupableModelElements(Document doc, ICollection<ElementId> rawIds)
        {
            var valid = new List<ElementId>();
            foreach (ElementId id in rawIds)
            {
                var el = doc.GetElement(id);
                if (el == null || el.Category == null) continue;
                if (el is Sketch || el is SketchPlane || el is CurveElement || el is DatumPlane) continue;
                if (el.Category.CategoryType != CategoryType.Model) continue;
                valid.Add(id);
            }
            return valid;
        }

        internal static bool ApplyVerticalOffsetDelta(Document doc, Element el, double dzFt)
        {
            bool applied = false;
            var offsetParams = new[]
            {
                BuiltInParameter.FAMILY_BASE_LEVEL_OFFSET_PARAM,
                BuiltInParameter.FAMILY_TOP_LEVEL_OFFSET_PARAM,
                BuiltInParameter.WALL_BASE_OFFSET,
                BuiltInParameter.WALL_TOP_OFFSET,
                BuiltInParameter.FLOOR_HEIGHTABOVELEVEL_PARAM,
                BuiltInParameter.INSTANCE_ELEVATION_PARAM,
                BuiltInParameter.STRUCTURAL_BEAM_END0_ELEVATION,
                BuiltInParameter.STRUCTURAL_BEAM_END1_ELEVATION
            };
            foreach (var bip in offsetParams)
            {
                var p = el.get_Parameter(bip);
                if (p != null && !p.IsReadOnly && p.StorageType == StorageType.Double)
                {
                    try { p.Set(p.AsDouble() + dzFt); applied = true; } catch { }
                }
            }
            if (!applied)
            {
                try { ElementTransformUtils.MoveElement(doc, el.Id, new XYZ(0, 0, dzFt)); applied = true; } catch { }
            }
            return applied;
        }

        private static List<XYZ> ComputeGridIntersections(Document doc)
        {
            var grids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().ToList();
            var pts = new List<XYZ>();
            var gridPolys = new List<IList<XYZ>>(grids.Count);
            foreach (var g in grids)
            {
                Curve? c = g.Curve;
                gridPolys.Add(c != null ? c.Tessellate() : Array.Empty<XYZ>());
            }

            for (int i = 0; i < gridPolys.Count; i++)
            {
                var pi = gridPolys[i];
                if (pi.Count < 2) continue;
                for (int j = i + 1; j < gridPolys.Count; j++)
                {
                    var pj = gridPolys[j];
                    if (pj.Count < 2) continue;
                    for (int a = 0; a < pi.Count - 1; a++)
                    {
                        for (int b = 0; b < pj.Count - 1; b++)
                        {
                            if (TryIntersect2DSegments(pi[a], pi[a + 1], pj[b], pj[b + 1], out XYZ hit))
                                pts.Add(hit);
                        }
                    }
                }
            }
            return pts;
        }

        private static bool TryIntersect2DSegments(XYZ a1, XYZ a2, XYZ b1, XYZ b2, out XYZ hit)
        {
            hit = XYZ.Zero;
            double dx1 = a2.X - a1.X, dy1 = a2.Y - a1.Y;
            double dx2 = b2.X - b1.X, dy2 = b2.Y - b1.Y;
            double denom = dx1 * dy2 - dy1 * dx2;
            if (Math.Abs(denom) < 1e-9) return false;

            double rx = b1.X - a1.X, ry = b1.Y - a1.Y;
            double t = (rx * dy2 - ry * dx2) / denom;
            double u = (rx * dy1 - ry * dx1) / denom;
            if (t < -1e-6 || t > 1.0 + 1e-6 || u < -1e-6 || u > 1.0 + 1e-6) return false;

            hit = new XYZ(a1.X + t * dx1, a1.Y + t * dy1, a1.Z);
            return true;
        }
    }
}
