using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// High-density AutoCAD / Civil 3D entity reader (scio_cad_entities) for TEXT, MTEXT, INSERT, HATCH,
    /// LINE, and LWPOLYLINE. Returns compact positional arrays in 64-bit double mm rounded to 0.1 mm (WCS
    /// or shifted by origin_mm), handles UTM coordinates without int32 overflow, dynamic block effective names,
    /// nested block traversal, outer hatch boundary tessellation (<= 100 mm chord), spatial deduplication,
    /// min_length_mm filtering for line segments, optional text extents, units_override, and offset/max_items pagination.
    /// </summary>
    internal static class CadEntitiesCommand
    {
        private const int MaxNestedDepth = 16;

        public static JObject Execute(JObject args)
        {
            var typesArr = args["types"] as JArray;
            if (typesArr == null || typesArr.Count == 0)
                throw new ArgumentException("Field 'types' is required and must contain one or more of: TEXT, MTEXT, INSERT, HATCH, LINE, LWPOLYLINE, ACAD_TABLE.");

            var wantedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var t in typesArr)
            {
                string s = (t?.ToString() ?? string.Empty).Trim().ToUpperInvariant();
                if (s == "TABLE") s = "ACAD_TABLE";
                if (!string.IsNullOrEmpty(s)) wantedTypes.Add(s);
            }
            if (wantedTypes.Count == 0)
                throw new ArgumentException("Field 'types' must contain at least one valid type (TEXT, MTEXT, INSERT, HATCH, LINE, LWPOLYLINE, ACAD_TABLE).");

            var layersFilter = new List<string>();
            if (args["layers"] is JArray la)
            {
                foreach (var l in la)
                {
                    string s = (l?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(s)) layersFilter.Add(s);
                }
            }
            string layerMatch = ((string)args["layer_match"] ?? "exact").Trim().ToLowerInvariant();
            string spaceMode = ((string)args["space"] ?? "model").Trim().ToLowerInvariant();
            bool explodeNested = (bool?)args["explode_nested"] ?? true;
            bool includeAttributes = (bool?)args["include_attributes"] ?? true;
            bool includeHatchBoundary = (bool?)args["include_hatch_boundary"] ?? true;
            bool includeExtents = (bool?)args["include_extents"] ?? false;
            bool includeHandles = (bool?)args["include_handles"] ?? false;
            string textContains = ((string)args["text_contains"] ?? string.Empty).Trim();
            string unitsOverrideRaw = (string)args["units_override"];
            double dedupeTolMm = Math.Max(0.0, (double?)args["dedupe_tolerance_mm"] ?? 5.0);
            double minLengthMm = Math.Max(0.0, (double?)args["min_length_mm"] ?? 0.0);
            int maxItems = Math.Max(1, Math.Min(5000, (int?)args["max_items"] ?? 2000));
            int offset = Math.Max(0, (int?)args["offset"] ?? 0);

            bool hasBbox = false;
            double minXMm = 0, minYMm = 0, maxXMm = 0, maxYMm = 0;
            if (args["bbox_mm"] is JArray bb && bb.Count >= 4)
            {
                minXMm = Math.Min((double)bb[0], (double)bb[2]);
                maxXMm = Math.Max((double)bb[0], (double)bb[2]);
                minYMm = Math.Min((double)bb[1], (double)bb[3]);
                maxYMm = Math.Max((double)bb[1], (double)bb[3]);
                hasBbox = true;
            }

            CadCoordKit.ResolveOriginMm(args, hasBbox, minXMm, minYMm, out double originXMm, out double originYMm, out _);

            double scaleToMm = 1.0;
            string unitsOverride = null;
            string docName = "";
            string unitsSource = "";
            bool isSideDb = false;

            var allItems = new List<(string Kind, JToken Row)>();
            var dedupeKeys = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            int dedupedCount = 0;

            bool LayerOk(string layer)
            {
                if (layersFilter.Count == 0) return true;
                if (layerMatch == "contains")
                    return layersFilter.Any(f => layer.IndexOf(f, StringComparison.OrdinalIgnoreCase) >= 0);
                return layersFilter.Any(f => string.Equals(layer, f, StringComparison.OrdinalIgnoreCase));
            }

            bool BboxOk(double xMm, double yMm) =>
                !hasBbox || (xMm >= minXMm && xMm <= maxXMm && yMm >= minYMm && yMm <= maxYMm);

            bool CheckDedupe(string prefix, string content, string layer, double xMm, double yMm, string extra = "")
            {
                if (dedupeTolMm <= 0.0) return true;
                long bx = (long)Math.Round(xMm / dedupeTolMm);
                long by = (long)Math.Round(yMm / dedupeTolMm);
                string key = prefix + "|" + content + "|" + layer + "|" + bx + "|" + by + "|" + extra;
                if (!dedupeKeys.Add(key))
                {
                    dedupedCount++;
                    return false;
                }
                return true;
            }

            bool CheckSegmentDedupe(string layer, double x1Mm, double y1Mm, double x2Mm, double y2Mm)
            {
                if (dedupeTolMm <= 0.0) return true;
                double cx1 = x1Mm, cy1 = y1Mm, cx2 = x2Mm, cy2 = y2Mm;
                if (cx1 > cx2 || (cx1 == cx2 && cy1 > cy2))
                {
                    cx1 = x2Mm; cy1 = y2Mm;
                    cx2 = x1Mm; cy2 = y1Mm;
                }
                long bx1 = (long)Math.Round(cx1 / dedupeTolMm);
                long by1 = (long)Math.Round(cy1 / dedupeTolMm);
                long bx2 = (long)Math.Round(cx2 / dedupeTolMm);
                long by2 = (long)Math.Round(cy2 / dedupeTolMm);
                string key = "L|" + layer + "|" + bx1 + "|" + by1 + "|" + bx2 + "|" + by2;
                if (!dedupeKeys.Add(key))
                {
                    dedupedCount++;
                    return false;
                }
                return true;
            }

            int coordDecimals = 1;
            CadCoordKit.ScaleSanity sanity = new CadCoordKit.ScaleSanity();
            double RoundVal(double v) => CadCoordKit.RoundCoord(v, coordDecimals);

            void TryAddSegment(Point3d rawA, Point3d rawB, Matrix3d xf, string effLayer, string handleStr)
            {
                Point3d pa = rawA.TransformBy(xf);
                Point3d pb = rawB.TransformBy(xf);
                double x1Mm = pa.X * scaleToMm;
                double y1Mm = pa.Y * scaleToMm;
                double x2Mm = pb.X * scaleToMm;
                double y2Mm = pb.Y * scaleToMm;

                double dx = x2Mm - x1Mm;
                double dy = y2Mm - y1Mm;
                double lenMm = Math.Sqrt(dx * dx + dy * dy);
                if (lenMm <= 1e-6 || lenMm < minLengthMm) return;

                if (hasBbox && !CadCoordKit.SegmentIntersectsBbox(x1Mm, y1Mm, x2Mm, y2Mm, minXMm, minYMm, maxXMm, maxYMm))
                    return;

                if (!CheckSegmentDedupe(effLayer, x1Mm, y1Mm, x2Mm, y2Mm))
                    return;

                var segRow = new JArray(
                    CadCoordKit.RoundCoord(x1Mm - originXMm, coordDecimals),
                    CadCoordKit.RoundCoord(y1Mm - originYMm, coordDecimals),
                    CadCoordKit.RoundCoord(x2Mm - originXMm, coordDecimals),
                    CadCoordKit.RoundCoord(y2Mm - originYMm, coordDecimals),
                    effLayer);
                if (includeHandles && !string.IsNullOrEmpty(handleStr)) segRow.Add(handleStr);
                allItems.Add(("L", segRow));
            }

            using (var scope = CadSideDbScope.Open(args))
            {
                Database db = scope.Database;
                Transaction tr = scope.Transaction;
                isSideDb = scope.IsSideDatabase;
                docName = scope.DrawingName;
                unitsSource = db.Insunits.ToString();
                scaleToMm = CadCoordKit.ResolveScaleToMm(db.Insunits, unitsOverrideRaw, out unitsOverride);
                sanity = CadCoordKit.DetectScaleSanity(tr, db, unitsOverride);
                coordDecimals = sanity.RecommendedDecimals;
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var spacesToScan = new List<ObjectId>();

                if (spaceMode == "model" || spaceMode == "all")
                    spacesToScan.Add(bt[BlockTableRecord.ModelSpace]);

                if (spaceMode == "paper" || spaceMode == "all")
                {
                    foreach (ObjectId bid in bt)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(bid, OpenMode.ForRead);
                        if (btr.IsLayout && bid != bt[BlockTableRecord.ModelSpace])
                            spacesToScan.Add(bid);
                    }
                }

                foreach (ObjectId spaceId in spacesToScan)
                {
                    var btr = (BlockTableRecord)tr.GetObject(spaceId, OpenMode.ForRead);
                    Walk(tr, btr, Matrix3d.Identity, string.Empty, 0);
                }

                tr.Commit();
            }

            void Walk(Transaction tr, BlockTableRecord btr, Matrix3d xf, string parentLayer, int depth)
            {
                if (depth > MaxNestedDepth) return;
                foreach (ObjectId id in btr)
                {
                    Entity ent = tr.GetObject(id, OpenMode.ForRead) as Entity;
                    if (ent == null || ent.IsErased) continue;

                    string effLayer = string.Equals(ent.Layer, "0", StringComparison.Ordinal) && !string.IsNullOrEmpty(parentLayer)
                        ? parentLayer
                        : (ent.Layer ?? string.Empty);

                    if (ent is DBText dt)
                    {
                        if (!wantedTypes.Contains("TEXT") || !LayerOk(effLayer)) continue;
                        string txt = CleanText(dt.TextString);
                        if (string.IsNullOrEmpty(txt)) continue;
                        if (!string.IsNullOrEmpty(textContains) && txt.IndexOf(textContains, StringComparison.OrdinalIgnoreCase) < 0) continue;

                        Point3d rawPt = dt.Justify == AttachmentPoint.BaseLeft ? dt.Position : dt.AlignmentPoint;
                        Point3d pt = rawPt.TransformBy(xf);
                        double xMm = pt.X * scaleToMm;
                        double yMm = pt.Y * scaleToMm;
                        if (!BboxOk(xMm, yMm)) continue;
                        if (!CheckDedupe("T", txt, effLayer, xMm, yMm)) continue;

                        double scaleMag = GetUniformScale(xf);
                        double hMm = dt.Height * scaleMag * scaleToMm;
                        double rotDeg = NormalizeDeg((dt.Rotation + GetTransformRotation(xf)) * 180.0 / Math.PI);
                        var row = new JArray(
                            RoundVal(xMm - originXMm),
                            RoundVal(yMm - originYMm),
                            RoundVal(hMm),
                            rotDeg, txt, effLayer);
                        if (includeExtents)
                            row.Add(CadCoordKit.TryGetExtentsMm(dt, xf, scaleToMm, originXMm, originYMm, xMm, yMm));
                        if (includeHandles) row.Add(dt.Handle.ToString());
                        allItems.Add(("T", row));
                    }
                    else if (ent is MText mt)
                    {
                        if (!wantedTypes.Contains("MTEXT") || !LayerOk(effLayer)) continue;
                        string txt = CleanText(mt.Text);
                        if (string.IsNullOrEmpty(txt)) continue;
                        if (!string.IsNullOrEmpty(textContains) && txt.IndexOf(textContains, StringComparison.OrdinalIgnoreCase) < 0) continue;

                        Point3d pt = mt.Location.TransformBy(xf);
                        double xMm = pt.X * scaleToMm;
                        double yMm = pt.Y * scaleToMm;
                        if (!BboxOk(xMm, yMm)) continue;
                        if (!CheckDedupe("T", txt, effLayer, xMm, yMm)) continue;

                        double scaleMag = GetUniformScale(xf);
                        double hMm = mt.TextHeight * scaleMag * scaleToMm;
                        double rotDeg = NormalizeDeg((mt.Rotation + GetTransformRotation(xf)) * 180.0 / Math.PI);
                        var row = new JArray(
                            RoundVal(xMm - originXMm),
                            RoundVal(yMm - originYMm),
                            RoundVal(hMm),
                            rotDeg, txt, effLayer);
                        if (includeExtents)
                            row.Add(CadCoordKit.TryGetExtentsMm(mt, xf, scaleToMm, originXMm, originYMm, xMm, yMm));
                        if (includeHandles) row.Add(mt.Handle.ToString());
                        allItems.Add(("T", row));
                    }
                    else if (ent is BlockReference br)
                    {
                        string blkName = ResolveEffectiveBlockName(tr, br);
                        if (wantedTypes.Contains("INSERT") && LayerOk(effLayer))
                        {
                            Point3d pt = br.Position.TransformBy(xf);
                            double xMm = pt.X * scaleToMm;
                            double yMm = pt.Y * scaleToMm;
                            if (BboxOk(xMm, yMm))
                            {
                                JObject attrs = includeAttributes ? ReadAttributes(tr, br) : null;
                                bool textOk = string.IsNullOrEmpty(textContains)
                                    || blkName.IndexOf(textContains, StringComparison.OrdinalIgnoreCase) >= 0
                                    || (attrs != null && attrs.Properties().Any(p => (p.Value?.ToString() ?? string.Empty).IndexOf(textContains, StringComparison.OrdinalIgnoreCase) >= 0));
                                if (textOk && CheckDedupe("I", blkName, effLayer, xMm, yMm))
                                {
                                    double rotDeg = NormalizeDeg((br.Rotation + GetTransformRotation(xf)) * 180.0 / Math.PI);
                                    double sx = Math.Round(br.ScaleFactors.X, 4);
                                    double sy = Math.Round(br.ScaleFactors.Y, 4);
                                    var row = new JArray(
                                        RoundVal(xMm - originXMm),
                                        RoundVal(yMm - originYMm),
                                        rotDeg, sx, sy, blkName, effLayer);
                                    if (attrs != null && attrs.Count > 0) row.Add(attrs);
                                    else row.Add(new JObject());
                                    if (includeHandles) row.Add(br.Handle.ToString());
                                    allItems.Add(("I", row));
                                }
                            }
                        }

                        if (explodeNested && br.BlockTableRecord.IsValid)
                        {
                            var childBtr = tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) as BlockTableRecord;
                            if (childBtr != null && !childBtr.IsLayout)
                            {
                                try
                                {
                                    Walk(tr, childBtr, xf * br.BlockTransform, effLayer, depth + 1);
                                }
                                catch { }
                            }
                        }
                    }
                    else if (ent is Hatch h)
                    {
                        if (!wantedTypes.Contains("HATCH") || !LayerOk(effLayer)) continue;
                        string pattern = h.PatternName ?? string.Empty;
                        if (!string.IsNullOrEmpty(textContains) && pattern.IndexOf(textContains, StringComparison.OrdinalIgnoreCase) < 0) continue;

                        List<double[]> poly = ExtractOuterHatchPolygonMm(h, xf, scaleToMm);
                        if (poly.Count < 3) continue;

                        double cxMm = poly.Average(p => p[0]);
                        double cyMm = poly.Average(p => p[1]);
                        if (!BboxOk(cxMm, cyMm)) continue;

                        double areaM2 = ComputeHatchAreaM2(h, poly, xf, scaleToMm);
                        if (!CheckDedupe("H", pattern, effLayer, cxMm, cyMm, Math.Round(areaM2, 2).ToString(System.Globalization.CultureInfo.InvariantCulture)))
                            continue;

                        var row = new JArray(pattern, effLayer, Math.Round(areaM2, 3));
                        if (includeHatchBoundary)
                        {
                            var polyArr = new JArray();
                            foreach (var p in poly)
                                polyArr.Add(new JArray(RoundVal(p[0] - originXMm), RoundVal(p[1] - originYMm)));
                            row.Add(polyArr);
                        }
                        if (includeHandles) row.Add(h.Handle.ToString());
                        allItems.Add(("H", row));
                    }
                    else if (ent is Line ln)
                    {
                        if (!wantedTypes.Contains("LINE") || !LayerOk(effLayer)) continue;
                        TryAddSegment(ln.StartPoint, ln.EndPoint, xf, effLayer, ln.Handle.ToString());
                    }
                    else if (ent is Polyline pl)
                    {
                        if ((!wantedTypes.Contains("LWPOLYLINE") && !wantedTypes.Contains("POLYLINE")) || !LayerOk(effLayer)) continue;
                        int vCount = pl.NumberOfVertices;
                        if (vCount < 2) continue;
                        int segCount = pl.Closed ? vCount : vCount - 1;
                        string plHandle = pl.Handle.ToString();
                        for (int i = 0; i < segCount; i++)
                        {
                            Point3d a = pl.GetPoint3dAt(i);
                            Point3d b = pl.GetPoint3dAt((i + 1) % vCount);
                            TryAddSegment(a, b, xf, effLayer, plHandle);
                        }
                    }
                    else if (ent is Polyline2d pl2)
                    {
                        if ((!wantedTypes.Contains("POLYLINE") && !wantedTypes.Contains("LWPOLYLINE")) || !LayerOk(effLayer)) continue;
                        var pts2 = new List<Point3d>();
                        foreach (ObjectId vid in pl2)
                        {
                            var v2 = tr.GetObject(vid, OpenMode.ForRead) as Vertex2d;
                            if (v2 != null && !v2.IsErased) pts2.Add(v2.Position);
                        }
                        int segCount = pl2.Closed ? pts2.Count : Math.Max(0, pts2.Count - 1);
                        string plHandle = pl2.Handle.ToString();
                        for (int i = 0; i < segCount; i++)
                            TryAddSegment(pts2[i], pts2[(i + 1) % pts2.Count], xf, effLayer, plHandle);
                    }
                    else if (ent is Polyline3d pl3)
                    {
                        if ((!wantedTypes.Contains("POLYLINE") && !wantedTypes.Contains("LWPOLYLINE")) || !LayerOk(effLayer)) continue;
                        var pts3 = new List<Point3d>();
                        foreach (ObjectId vid in pl3)
                        {
                            var v3 = tr.GetObject(vid, OpenMode.ForRead) as PolylineVertex3d;
                            if (v3 != null && !v3.IsErased) pts3.Add(v3.Position);
                        }
                        int segCount = pl3.Closed ? pts3.Count : Math.Max(0, pts3.Count - 1);
                        string plHandle = pl3.Handle.ToString();
                        for (int i = 0; i < segCount; i++)
                            TryAddSegment(pts3[i], pts3[(i + 1) % pts3.Count], xf, effLayer, plHandle);
                    }
                    else if (ent is Circle cir)
                    {
                        if (!wantedTypes.Contains("CIRCLE") || !LayerOk(effLayer)) continue;
                        Point3d cPt = cir.Center.TransformBy(xf);
                        double xMm = cPt.X * scaleToMm;
                        double yMm = cPt.Y * scaleToMm;
                        double rMm = cir.Radius * scaleToMm;
                        if (hasBbox && (xMm + rMm < minXMm || xMm - rMm > maxXMm || yMm + rMm < minYMm || yMm - rMm > maxYMm)) continue;
                        if (!CheckDedupe("C", Math.Round(rMm, 1).ToString(System.Globalization.CultureInfo.InvariantCulture), effLayer, xMm, yMm)) continue;
                        var cRow = new JArray(RoundVal(xMm - originXMm), RoundVal(yMm - originYMm), RoundVal(rMm), effLayer);
                        if (includeHandles) cRow.Add(cir.Handle.ToString());
                        allItems.Add(("C", cRow));
                    }
                    else if (ent is Arc arc)
                    {
                        if (!wantedTypes.Contains("ARC") || !LayerOk(effLayer)) continue;
                        Point3d cPt = arc.Center.TransformBy(xf);
                        double xMm = cPt.X * scaleToMm;
                        double yMm = cPt.Y * scaleToMm;
                        double rMm = arc.Radius * scaleToMm;
                        if (hasBbox && (xMm + rMm < minXMm || xMm - rMm > maxXMm || yMm + rMm < minYMm || yMm - rMm > maxYMm)) continue;
                        var aRow = new JArray(
                            RoundVal(xMm - originXMm), RoundVal(yMm - originYMm), RoundVal(rMm),
                            Math.Round(arc.StartAngle * 180.0 / Math.PI, 1), Math.Round(arc.EndAngle * 180.0 / Math.PI, 1), effLayer);
                        if (includeHandles) aRow.Add(arc.Handle.ToString());
                        allItems.Add(("A", aRow));
                    }
                    else if (ent is Dimension dim)
                    {
                        if (!wantedTypes.Contains("DIMENSION") || !LayerOk(effLayer)) continue;
                        Point3d tPos = dim.TextPosition.TransformBy(xf);
                        double xMm = tPos.X * scaleToMm;
                        double yMm = tPos.Y * scaleToMm;
                        if (hasBbox && (xMm < minXMm || xMm > maxXMm || yMm < minYMm || yMm > maxYMm)) continue;
                        double measMm = 0.0;
                        try { measMm = dim.Measurement * scaleToMm; } catch { }
                        string dimText = CadCoordKit.CleanAutoCadText(dim.DimensionText, " ");
                        var dObj = new JObject
                        {
                            ["kind"] = dim.GetRXClass().DxfName,
                            ["layer"] = effLayer,
                            ["measurement_mm"] = RoundVal(measMm),
                            ["text"] = dimText,
                            ["x_mm"] = RoundVal(xMm - originXMm),
                            ["y_mm"] = RoundVal(yMm - originYMm)
                        };
                        if (dim is AlignedDimension ad)
                        {
                            Point3d p1 = ad.XLine1Point.TransformBy(xf), p2 = ad.XLine2Point.TransformBy(xf);
                            dObj["p1_mm"] = new JArray(RoundVal(p1.X * scaleToMm - originXMm), RoundVal(p1.Y * scaleToMm - originYMm));
                            dObj["p2_mm"] = new JArray(RoundVal(p2.X * scaleToMm - originXMm), RoundVal(p2.Y * scaleToMm - originYMm));
                        }
                        else if (dim is RotatedDimension rd)
                        {
                            Point3d p1 = rd.XLine1Point.TransformBy(xf), p2 = rd.XLine2Point.TransformBy(xf);
                            dObj["p1_mm"] = new JArray(RoundVal(p1.X * scaleToMm - originXMm), RoundVal(p1.Y * scaleToMm - originYMm));
                            dObj["p2_mm"] = new JArray(RoundVal(p2.X * scaleToMm - originXMm), RoundVal(p2.Y * scaleToMm - originYMm));
                        }
                        if (includeHandles) dObj["handle"] = dim.Handle.ToString();
                        allItems.Add(("D", dObj));
                    }
                    else if (ent is Table tbl)
                    {
                        if (!wantedTypes.Contains("ACAD_TABLE") || !LayerOk(effLayer)) continue;
                        Point3d pos = tbl.Position.TransformBy(xf);
                        double xMm = pos.X * scaleToMm;
                        double yMm = pos.Y * scaleToMm;
                        JArray extOut = CadCoordKit.TryGetExtentsMm(tbl, xf, scaleToMm, originXMm, originYMm, xMm, yMm);

                        if (hasBbox)
                        {
                            double ex1 = (double)extOut[0] + originXMm;
                            double ey1 = (double)extOut[1] + originYMm;
                            double ex2 = (double)extOut[2] + originXMm;
                            double ey2 = (double)extOut[3] + originYMm;
                            bool overlaps = ex2 >= minXMm && ex1 <= maxXMm && ey2 >= minYMm && ey1 <= maxYMm;
                            if (!overlaps) continue;
                        }

                        int nRows = tbl.Rows.Count;
                        int nCols = tbl.Columns.Count;
                        var cellsArr = new JArray();
                        bool anyTextMatch = string.IsNullOrEmpty(textContains);
                        for (int r = 0; r < nRows; r++)
                        {
                            for (int c = 0; c < nCols; c++)
                            {
                                string rawCell = null;
                                try { rawCell = tbl.Cells[r, c].TextString; } catch { }
                                string cleanCell = CadCoordKit.CleanAutoCadText(rawCell, " ");
                                if (string.IsNullOrEmpty(cleanCell)) continue;
                                if (!anyTextMatch && cleanCell.IndexOf(textContains, StringComparison.OrdinalIgnoreCase) >= 0)
                                    anyTextMatch = true;
                                cellsArr.Add(new JArray(r, c, cleanCell));
                            }
                        }

                        if (!anyTextMatch || cellsArr.Count == 0) continue;
                        if (!CheckDedupe("TB", nRows + "x" + nCols, effLayer, xMm, yMm)) continue;

                        var tblObj = new JObject
                        {
                            ["x_mm"] = RoundVal(xMm - originXMm),
                            ["y_mm"] = RoundVal(yMm - originYMm),
                            ["layer"] = effLayer,
                            ["rows"] = nRows,
                            ["cols"] = nCols,
                            ["extents_mm"] = extOut,
                            ["cells"] = cellsArr
                        };
                        allItems.Add(("TB", tblObj));
                    }
                }
            }

            int total = allItems.Count;
            var page = allItems.Skip(offset).Take(maxItems).ToList();
            int returned = page.Count;
            bool truncated = (offset + returned) < total;

            var textsArr = new JArray();
            var insertsArr = new JArray();
            var hatchesArr = new JArray();
            var linesArr = new JArray();
            var tablesArr = new JArray();
            var circlesArr = new JArray();
            var arcsArr = new JArray();
            var dimsArr = new JArray();
            foreach (var item in page)
            {
                if (item.Kind == "T") textsArr.Add(item.Row);
                else if (item.Kind == "I") insertsArr.Add(item.Row);
                else if (item.Kind == "H") hatchesArr.Add(item.Row);
                else if (item.Kind == "L") linesArr.Add(item.Row);
                else if (item.Kind == "TB") tablesArr.Add(item.Row);
                else if (item.Kind == "C") circlesArr.Add(item.Row);
                else if (item.Kind == "A") arcsArr.Add(item.Row);
                else if (item.Kind == "D") dimsArr.Add(item.Row);
            }

            var resp = new JObject
            {
                ["document"] = docName,
                ["is_side_database"] = isSideDb,
                ["units_source"] = unitsSource,
                ["source_units"] = unitsSource,
                ["scale_to_mm"] = scaleToMm,
                ["origin_mm"] = new JArray(RoundVal(originXMm), RoundVal(originYMm)),
                ["total"] = total,
                ["returned"] = returned,
                ["truncated"] = truncated,
                ["next_offset"] = truncated ? (JToken)(offset + returned) : JValue.CreateNull(),
                ["deduped"] = dedupedCount,
                ["texts"] = textsArr,
                ["inserts"] = insertsArr,
                ["hatches"] = hatchesArr,
                ["lines"] = linesArr,
                ["tables"] = tablesArr,
                ["circles"] = circlesArr,
                ["arcs"] = arcsArr,
                ["dimensions"] = dimsArr
            };
            if (!string.IsNullOrEmpty(unitsOverride))
                resp["units_override"] = unitsOverride;
            if (!string.IsNullOrEmpty(sanity.Warning))
            {
                resp["units_warning"] = sanity.Warning;
                resp["suspected_units"] = sanity.SuspectedUnits;
                resp["coord_decimals"] = coordDecimals;
            }
            return resp;
        }

        private static List<double[]> ExtractOuterHatchPolygonMm(Hatch h, Matrix3d xf, double scaleToMm)
        {
            var pts = new List<double[]>();
            if (h.NumberOfLoops <= 0) return pts;

            int loopIdx = 0;
            for (int i = 0; i < h.NumberOfLoops; i++)
            {
                try
                {
                    if ((h.GetLoopAt(i).LoopType & HatchLoopTypes.External) != 0)
                    {
                        loopIdx = i;
                        break;
                    }
                }
                catch { }
            }

            HatchLoop loop;
            try { loop = h.GetLoopAt(loopIdx); }
            catch { return pts; }

            double maxChordDrawing = Math.Max(1e-4, 100.0 / scaleToMm);
            var rawPts = new List<Point2d>();

            if (loop.IsPolyline && loop.Polyline != null && loop.Polyline.Count >= 2)
            {
                var pl = loop.Polyline;
                int cnt = pl.Count;
                for (int i = 0; i < cnt; i++)
                {
                    BulgeVertex bv0 = pl[i];
                    BulgeVertex bv1 = pl[(i + 1) % cnt];
                    rawPts.Add(bv0.Vertex);
                    if (Math.Abs(bv0.Bulge) > 1e-4 && i < cnt - 1)
                    {
                        TessellateBulge(bv0.Vertex, bv1.Vertex, bv0.Bulge, maxChordDrawing, rawPts);
                    }
                }
            }
            else if (loop.Curves != null)
            {
                foreach (Curve2d c in loop.Curves)
                {
                    if (c == null) continue;
                    try
                    {
                        if (c is LineSegment2d ls)
                        {
                            rawPts.Add(ls.StartPoint);
                        }
                        else
                        {
                            double len = 0;
                            try { len = c.GetLength(c.GetParameterOf(c.StartPoint), c.GetParameterOf(c.EndPoint)); } catch { }
                            int segs = Math.Max(2, Math.Min(64, (int)Math.Ceiling(len / maxChordDrawing)));
                            Point2d[] samples = c.GetSamplePoints(segs + 1);
                            for (int k = 0; k < samples.Length - 1; k++)
                                rawPts.Add(samples[k]);
                        }
                    }
                    catch { }
                }
            }

            foreach (var p2 in rawPts)
            {
                Point3d p3 = new Point3d(p2.X, p2.Y, 0.0).TransformBy(xf);
                double xd = CadCoordKit.RoundMm(p3.X * scaleToMm);
                double yd = CadCoordKit.RoundMm(p3.Y * scaleToMm);
                if (pts.Count == 0 || pts[pts.Count - 1][0] != xd || pts[pts.Count - 1][1] != yd)
                    pts.Add(new[] { xd, yd });
            }
            if (pts.Count > 1 && pts[0][0] == pts[pts.Count - 1][0] && pts[0][1] == pts[pts.Count - 1][1])
                pts.RemoveAt(pts.Count - 1);

            return pts;
        }

        private static void TessellateBulge(Point2d p0, Point2d p1, double bulge, double maxChord, List<Point2d> acc)
        {
            double dx = p1.X - p0.X, dy = p1.Y - p0.Y;
            double chord = Math.Sqrt(dx * dx + dy * dy);
            if (chord < 1e-6) return;
            double theta = 4.0 * Math.Atan(Math.Abs(bulge));
            double sinHalf = Math.Sin(theta / 2.0);
            if (sinHalf < 1e-6) return;
            double radius = chord / (2.0 * sinHalf);
            double arcLen = radius * theta;
            int segs = Math.Max(2, Math.Min(32, (int)Math.Ceiling(arcLen / maxChord)));

            double mx = 0.5 * (p0.X + p1.X), my = 0.5 * (p0.Y + p1.Y);
            double cot = (1.0 - bulge * bulge) / (2.0 * bulge);
            double cx = mx - 0.5 * dy * cot;
            double cy = my + 0.5 * dx * cot;

            double a0 = Math.Atan2(p0.Y - cy, p0.X - cx);
            double sweep = bulge >= 0 ? theta : -theta;
            for (int k = 1; k < segs; k++)
            {
                double a = a0 + sweep * k / segs;
                acc.Add(new Point2d(cx + radius * Math.Cos(a), cy + radius * Math.Sin(a)));
            }
        }

        private static double ComputeHatchAreaM2(Hatch h, List<double[]> polyMm, Matrix3d xf, double scaleToMm)
        {
            try
            {
                double s = GetUniformScale(xf) * scaleToMm;
                double a = h.Area * s * s / 1_000_000.0;
                if (a > 0 && !double.IsNaN(a) && !double.IsInfinity(a)) return a;
            }
            catch { }

            // Fallback: shoelace area on mm polygon (shifted by first vertex to preserve precision at UTM scale)
            double x0 = polyMm[0][0], y0 = polyMm[0][1];
            double sum = 0;
            for (int i = 0; i < polyMm.Count; i++)
            {
                var p0 = polyMm[i];
                var p1 = polyMm[(i + 1) % polyMm.Count];
                sum += (p0[0] - x0) * (p1[1] - y0) - (p1[0] - x0) * (p0[1] - y0);
            }
            return Math.Abs(sum) * 0.5 / 1_000_000.0;
        }

        private static JObject ReadAttributes(Transaction tr, BlockReference br)
        {
            var attrs = new JObject();
            if (br.AttributeCollection == null || br.AttributeCollection.Count == 0) return attrs;
            foreach (ObjectId attId in br.AttributeCollection)
            {
                var ar = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                if (ar == null || ar.IsErased) continue;
                string tag = (ar.Tag ?? string.Empty).Trim();
                if (string.IsNullOrEmpty(tag)) continue;
                attrs[tag] = CleanText(ar.TextString);
            }
            return attrs;
        }

        private static string ResolveEffectiveBlockName(Transaction tr, BlockReference br)
        {
            try
            {
                ObjectId id = br.DynamicBlockTableRecord.IsValid ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                var def = (BlockTableRecord)tr.GetObject(id, OpenMode.ForRead);
                return def.Name ?? br.Name ?? string.Empty;
            }
            catch { return br.Name ?? string.Empty; }
        }

        private static string CleanText(string raw) => CadCoordKit.CleanAutoCadText(raw, " | ");

        private static double GetTransformRotation(Matrix3d xf)
        {
            Vector3d xAxis = Vector3d.XAxis.TransformBy(xf);
            return Math.Atan2(xAxis.Y, xAxis.X);
        }

        private static double GetUniformScale(Matrix3d xf)
        {
            double l = Vector3d.XAxis.TransformBy(xf).Length;
            return l > 1e-6 ? l : 1.0;
        }

        private static double NormalizeDeg(double deg)
        {
            double d = deg % 360.0;
            if (d < 0) d += 360.0;
            return Math.Round(d, 1);
        }
    }
}
