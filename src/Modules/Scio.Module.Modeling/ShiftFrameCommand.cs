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

                    // 3. Move columns (preserving ElementIds)
                    var colResults = new JArray();
                    foreach (var p in planned)
                    {
                        if (p.DeltaFt.GetLength() > 1e-6)
                            ElementTransformUtils.MoveElement(d, p.Col.Id, p.DeltaFt);

                        XYZ newPt = p.OrigCenterFt + p.DeltaFt;
                        colResults.Add(new JArray(
                            IdCompat.ToInt64(p.Col.Id),
                            Math.Round(UnitKit.FeetToMm(p.DeltaFt.X), 1),
                            Math.Round(UnitKit.FeetToMm(p.DeltaFt.Y), 1),
                            Math.Round(UnitKit.FeetToMm(newPt.X), 1),
                            Math.Round(UnitKit.FeetToMm(newPt.Y), 1)));
                    }

                    // 4. Update connected beam curves (preserving ElementIds)
                    var beamResults = new JArray();
                    foreach (var bp in beamPlans)
                    {
                        if (bp.NewP0.DistanceTo(bp.NewP1) > d.Application.ShortCurveTolerance)
                        {
                            ((LocationCurve)bp.Beam.Location).Curve = Line.CreateBound(bp.NewP0, bp.NewP1);
                            beamResults.Add(new JArray(IdCompat.ToInt64(bp.Beam.Id), bp.MovedEnds));
                        }
                    }
                    d.Regenerate();

                    // 5. Re-allow framing end joins and restore geometry joins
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

                    return new JObject
                    {
                        ["columns_moved"] = colResults.Count,
                        ["beams_updated"] = beamResults.Count,
                        ["rejoined_count"] = rejoined,
                        ["columns_format"] = "[column_id, dx_mm, dy_mm, new_x_mm, new_y_mm]",
                        ["columns"] = colResults,
                        ["beams_format"] = "[beam_id, moved_ends]",
                        ["beams"] = beamResults
                    };
                },
                (d, staged) => staged,
                $"Shifted {planned.Count} column(s) and connected framing.");
        }

        private static List<XYZ> ComputeGridIntersections(Document doc)
        {
            var grids = new FilteredElementCollector(doc).OfClass(typeof(Grid)).Cast<Grid>().ToList();
            var pts = new List<XYZ>();
            for (int i = 0; i < grids.Count; i++)
            {
                Curve? ci = grids[i].Curve;
                if (ci == null) continue;
                for (int j = i + 1; j < grids.Count; j++)
                {
                    Curve? cj = grids[j].Curve;
                    if (cj == null) continue;
                    if (ci.Intersect(cj, out IntersectionResultArray? res) == SetComparisonResult.Overlap && res != null)
                    {
                        foreach (IntersectionResult ir in res)
                            pts.Add(ir.XYZPoint);
                    }
                }
            }
            return pts;
        }
    }
}
