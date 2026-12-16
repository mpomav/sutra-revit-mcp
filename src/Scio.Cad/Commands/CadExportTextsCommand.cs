using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Autodesk.AutoCAD.ApplicationServices;
using Autodesk.AutoCAD.DatabaseServices;
using Autodesk.AutoCAD.Geometry;
using Newtonsoft.Json.Linq;
using Scio.Cad.Core;
using Scio.Revit.Core;

namespace Scio.Cad.Commands
{
    /// <summary>
    /// T01: Exports all matching texts and/or entities (TEXT, MTEXT, ATTRIB, INSERT, LINE, LWPOLYLINE,
    /// HATCH, ACAD_TABLE) from an AutoCAD/Civil 3D drawing (active or specified via 'document')
    /// directly to UTF-8 BOM CSV in %USERPROFILE%\.scio\salidas\ in a single call (< 2 KB response).
    /// </summary>
    internal static class CadExportTextsCommand
    {
        private const int MaxBlockDepth = 8;

        public static JObject Execute(JObject args)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            string spaceMode = ((string)args["space"] ?? "model").Trim().ToLowerInvariant();
            bool explodeNested = (bool?)args["explode_nested"] ?? true;
            string layerFilter = ((string)args["layer_filter"] ?? string.Empty).Trim();
            string textFilter = ((string)args["text_filter"] ?? string.Empty).Trim();
            string unitsOverrideRaw = (string)args["units_override"];
            string requestedOut = ((string)args["output_path"] ?? string.Empty).Trim();

            var layerList = new List<string>();
            if (args["layers"] is JArray lArr)
            {
                foreach (var t in lArr)
                {
                    string s = (t?.ToString() ?? string.Empty).Trim();
                    if (!string.IsNullOrEmpty(s)) layerList.Add(s);
                }
            }

            var wantedTypes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            if (args["types"] is JArray tArr && tArr.Count > 0)
            {
                foreach (var t in tArr)
                {
                    string s = (t?.ToString() ?? string.Empty).Trim().ToUpperInvariant();
                    if (!string.IsNullOrEmpty(s)) wantedTypes.Add(s);
                }
            }
            else
            {
                bool includeTexts = (bool?)args["include_texts"] ?? true;
                bool includeEntities = (bool?)args["include_entities"] ?? false;
                if (includeTexts)
                {
                    wantedTypes.Add("TEXT");
                    if ((bool?)args["include_mtext"] ?? true) wantedTypes.Add("MTEXT");
                    if ((bool?)args["include_attributes"] ?? true) wantedTypes.Add("ATTRIB");
                    if ((bool?)args["include_table_cells"] ?? true) wantedTypes.Add("ACAD_TABLE");
                }
                if (includeEntities)
                {
                    wantedTypes.Add("INSERT");
                    wantedTypes.Add("LINE");
                    wantedTypes.Add("LWPOLYLINE");
                    wantedTypes.Add("POLYLINE");
                    wantedTypes.Add("CIRCLE");
                    wantedTypes.Add("ARC");
                    wantedTypes.Add("DIMENSION");
                    wantedTypes.Add("HATCH");
                }
            }

            bool wantText = wantedTypes.Contains("TEXT");
            bool wantMText = wantedTypes.Contains("MTEXT");
            bool wantAttrib = wantedTypes.Contains("ATTRIB");
            bool wantTable = wantedTypes.Contains("ACAD_TABLE") || wantedTypes.Contains("TABLE");
            bool wantInsert = wantedTypes.Contains("INSERT");
            bool wantLine = wantedTypes.Contains("LINE");
            bool wantCircle = wantedTypes.Contains("CIRCLE");
            bool wantArc = wantedTypes.Contains("ARC");
            bool wantDim = wantedTypes.Contains("DIMENSION");
            bool wantPoly = wantedTypes.Contains("LWPOLYLINE") || wantedTypes.Contains("POLYLINE") || wantCircle || wantArc || wantDim;
            bool wantHatch = wantedTypes.Contains("HATCH");
            bool wantAnyEntity = wantInsert || wantLine || wantPoly || wantCircle || wantArc || wantDim || wantHatch;

            bool hasBboxMm = false;
            double minXMm = 0, minYMm = 0, maxXMm = 0, maxYMm = 0;
            if (args["bbox_mm"] is JArray bbMm && bbMm.Count >= 4)
            {
                minXMm = Math.Min((double)bbMm[0], (double)bbMm[2]);
                maxXMm = Math.Max((double)bbMm[0], (double)bbMm[2]);
                minYMm = Math.Min((double)bbMm[1], (double)bbMm[3]);
                maxYMm = Math.Max((double)bbMm[1], (double)bbMm[3]);
                hasBboxMm = true;
            }

            string salidasDir = ScioPaths.SalidasDir();
            Directory.CreateDirectory(salidasDir);
            string stamp = DateTime.Now.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);

            int totalRows = 0;
            int totalEntities = 0;
            var byLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var byType = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);

            var utf8Bom = new UTF8Encoding(encoderShouldEmitUTF8Identifier: true);
            StreamWriter mainWriter = null;
            StreamWriter entWriter = null;
            CadCoordKit.ScaleSanity sanity = new CadCoordKit.ScaleSanity();
            string csvPath = null;
            string entitiesCsvPath = null;
            string drawingName = "drawing";
            string sourceUnits = "";
            string unitsOverride = null;
            bool isSideDb = false;

            try
            {
                using (var scope = CadSideDbScope.Open(args))
                {
                    Database db = scope.Database;
                    Transaction tr = scope.Transaction;
                    isSideDb = scope.IsSideDatabase;
                    drawingName = scope.DrawingName;
                    sourceUnits = db.Insunits.ToString();
                    double scaleToMm = CadCoordKit.ResolveScaleToMm(db.Insunits, unitsOverrideRaw, out unitsOverride);

                    string safeDoc = SanitizeFileName(Path.GetFileNameWithoutExtension(drawingName));
                    csvPath = ResolveOutputPath(requestedOut, salidasDir, safeDoc + "_" + stamp + ".csv");
                    if (wantAnyEntity && (bool?)args["include_entities"] == true)
                    {
                        string baseNoExt = Path.Combine(Path.GetDirectoryName(csvPath) ?? salidasDir, Path.GetFileNameWithoutExtension(csvPath));
                        entitiesCsvPath = baseNoExt + "_entities.csv";
                    }

                    mainWriter = new StreamWriter(csvPath, false, utf8Bom);
                    mainWriter.WriteLine("handle,tipo,capa,x_mm,y_mm,z_mm,altura_mm,rot_deg,texto_raw,texto_norm,bloque_padre,layout");

                    if (!string.IsNullOrEmpty(entitiesCsvPath))
                    {
                        entWriter = new StreamWriter(entitiesCsvPath, false, utf8Bom);
                        entWriter.WriteLine("handle,space,kind,layer,x1_mm,y1_mm,x2_mm,y2_mm,length_mm,rot_deg,scale_x,scale_y,mirrored,block,extra");
                    }

                    sanity = CadCoordKit.DetectScaleSanity(tr, db, unitsOverride);
                    var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                    var spaces = new List<KeyValuePair<string, ObjectId>>();

                    if (spaceMode == "model" || spaceMode == "all")
                        spaces.Add(new KeyValuePair<string, ObjectId>("Model", bt[BlockTableRecord.ModelSpace]));

                    if (spaceMode == "paper" || spaceMode == "all")
                    {
                        foreach (ObjectId bid in bt)
                        {
                            // T63: skip erased/invalid layout records to avoid ePermanentlyErased
                            if (!bid.IsValid || bid.IsErased) continue;
                            BlockTableRecord btr;
                            try { btr = tr.GetObject(bid, OpenMode.ForRead, false) as BlockTableRecord; }
                            catch { continue; }
                            if (btr == null || btr.IsErased) continue;
                            if (btr.IsLayout && bid != bt[BlockTableRecord.ModelSpace])
                                spaces.Add(new KeyValuePair<string, ObjectId>(btr.Name, bid));
                        }
                    }

                    foreach (var sp in spaces)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(sp.Value, OpenMode.ForRead);
                        ScanBlock(
                            tr, btr, sp.Key, Matrix3d.Identity, string.Empty, string.Empty, 0,
                            new HashSet<ObjectId> { sp.Value },
                            wantText, wantMText, wantAttrib, wantTable, wantInsert, wantLine, wantPoly, wantHatch, explodeNested,
                            layerFilter, layerList, textFilter, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm, scaleToMm,
                            mainWriter, entWriter, byLayer, byType, ref totalRows, ref totalEntities);
                    }

                    scope.Complete();
                }
            }
            finally
            {
                if (mainWriter != null) mainWriter.Dispose();
                if (entWriter != null) entWriter.Dispose();
            }

            sw.Stop();
            CadLog.Info("cad_export_texts path=" + drawingName + " side=" + isSideDb + " rows=" + totalRows + " ms=" + sw.ElapsedMilliseconds);
            string fileHash = ComputeSha256(csvPath);

            var byLayerObj = new JObject();
            foreach (var kv in byLayer.OrderByDescending(k => k.Value).Take(40))
                byLayerObj[kv.Key] = kv.Value;

            var byTypeObj = new JObject();
            foreach (var kv in byType.OrderByDescending(k => k.Value))
                byTypeObj[kv.Key] = kv.Value;

            var resp = new JObject
            {
                ["drawing"] = drawingName,
                ["is_side_database"] = isSideDb,
                ["source_units"] = sourceUnits,
                ["csv_path"] = csvPath,
                ["texts_csv_path"] = csvPath,
                ["file_hash"] = fileHash,
                ["total_rows"] = totalRows,
                ["total_texts"] = totalRows,
                ["elapsed_ms"] = sw.ElapsedMilliseconds,
                ["by_type"] = byTypeObj,
                ["by_layer"] = byLayerObj
            };
            if (!string.IsNullOrEmpty(entitiesCsvPath))
            {
                resp["entities_csv_path"] = entitiesCsvPath;
                resp["total_entities"] = totalEntities;
            }
            if (!string.IsNullOrEmpty(unitsOverride))
                resp["units_override"] = unitsOverride;
            if (!string.IsNullOrEmpty(sanity.Warning))
            {
                resp["units_warning"] = sanity.Warning;
                resp["suspected_units"] = sanity.SuspectedUnits;
            }
            return resp;
        }

        private static void ScanBlock(
            Transaction tr,
            BlockTableRecord btr,
            string layout,
            Matrix3d transform,
            string parentLayer,
            string parentBlock,
            int depth,
            HashSet<ObjectId> visitedBlocks,
            bool wantText,
            bool wantMText,
            bool wantAttrib,
            bool wantTable,
            bool wantInsert,
            bool wantLine,
            bool wantPoly,
            bool wantHatch,
            bool explodeNested,
            string layerFilter,
            List<string> layerList,
            string textFilter,
            bool hasBboxMm,
            double minXMm,
            double minYMm,
            double maxXMm,
            double maxYMm,
            double scaleToMm,
            StreamWriter mainWriter,
            StreamWriter entWriter,
            Dictionary<string, int> byLayer,
            Dictionary<string, int> byType,
            ref int totalRows,
            ref int totalEntities)
        {
            foreach (ObjectId eid in btr)
            {
                // T63: skip erased/corrupt entities in paper/model space without aborting export
                if (!eid.IsValid || eid.IsErased) continue;
                Entity ent;
                try { ent = tr.GetObject(eid, OpenMode.ForRead, false) as Entity; }
                catch { continue; }
                if (ent == null || ent.IsErased) continue;

                string effectiveLayer = ResolveLayer(ent.Layer, parentLayer);
                string handle = ent.Handle.ToString();

                if (ent is DBText dt && wantText)
                {
                    Point3d pt = (dt.Justify == AttachmentPoint.BaseLeft ? dt.Position : dt.AlignmentPoint).TransformBy(transform);
                    WriteRow(mainWriter, handle, "TEXT", effectiveLayer, pt, dt.Height * scaleToMm, dt.Rotation * 180.0 / Math.PI,
                        dt.TextString ?? string.Empty, NormalizeText(dt.TextString), parentBlock, layout,
                        layerFilter, layerList, textFilter, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm, scaleToMm,
                        byLayer, byType, ref totalRows);
                }
                else if (ent is MText mt && wantMText)
                {
                    Point3d pt = mt.Location.TransformBy(transform);
                    WriteRow(mainWriter, handle, "MTEXT", effectiveLayer, pt, mt.TextHeight * scaleToMm, mt.Rotation * 180.0 / Math.PI,
                        mt.Contents ?? mt.Text ?? string.Empty, NormalizeText(mt.Text), parentBlock, layout,
                        layerFilter, layerList, textFilter, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm, scaleToMm,
                        byLayer, byType, ref totalRows);
                }
                else if (ent is Table tbl && wantTable)
                {
                    Point3d pt = tbl.Position.TransformBy(transform);
                    for (int r = 0; r < tbl.Rows.Count; r++)
                    {
                        for (int c = 0; c < tbl.Columns.Count; c++)
                        {
                            string raw = string.Empty;
                            try { raw = tbl.Cells[r, c].TextString ?? string.Empty; } catch { }
                            string norm = NormalizeText(raw);
                            if (string.IsNullOrEmpty(norm)) continue;
                            WriteRow(mainWriter, handle, "ACAD_TABLE", effectiveLayer, pt, 0.0, 0.0, raw, norm, parentBlock, layout,
                                layerFilter, layerList, textFilter, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm, scaleToMm,
                                byLayer, byType, ref totalRows);
                        }
                    }
                }
                else if (ent is BlockReference br)
                {
                    string blkName = ResolveBlockName(tr, br);
                    Point3d insPt = br.Position.TransformBy(transform);

                    if (wantInsert && PassesLayer(effectiveLayer, layerFilter, layerList) && PointInBbox(insPt, scaleToMm, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm))
                    {
                        // T37: Extract composed world rotation, XY scale factors, mirrored flag, and block attributes
                        Matrix3d combined = transform * br.BlockTransform;
                        Vector3d xAxis = Vector3d.XAxis.TransformBy(combined);
                        Vector3d yAxis = Vector3d.YAxis.TransformBy(combined);
                        double insRotDeg = Math.Atan2(xAxis.Y, xAxis.X) * 180.0 / Math.PI;
                        double sxMag = Math.Sqrt(xAxis.X * xAxis.X + xAxis.Y * xAxis.Y);
                        double syMag = Math.Sqrt(yAxis.X * yAxis.X + yAxis.Y * yAxis.Y);
                        double det2d = xAxis.X * yAxis.Y - xAxis.Y * yAxis.X;
                        bool isMirrored = det2d < -1e-9;
                        double scaleX = br.ScaleFactors.X < 0 ? -sxMag : sxMag;
                        double scaleY = br.ScaleFactors.Y < 0 ? -syMag : syMag;

                        string attribSummary = string.Empty;
                        if (br.AttributeCollection != null && br.AttributeCollection.Count > 0)
                        {
                            var pairs = new List<string>();
                            foreach (ObjectId attId in br.AttributeCollection)
                            {
                                var ar = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                                if (ar == null || ar.IsErased) continue;
                                string val = NormalizeText(ar.TextString);
                                if (string.IsNullOrEmpty(val)) continue;
                                string tag = (ar.Tag ?? string.Empty).Trim();
                                pairs.Add(string.IsNullOrEmpty(tag) ? val : tag + "=" + val);
                            }
                            if (pairs.Count > 0)
                                attribSummary = string.Join("; ", pairs);
                        }

                        WriteRow(mainWriter, handle, "INSERT", effectiveLayer, insPt, 0.0, insRotDeg,
                            blkName, blkName, parentBlock, layout,
                            string.Empty, null, string.Empty, false, 0, 0, 0, 0, scaleToMm,
                            byLayer, byType, ref totalRows, allowEmptyText: true);
                        if (entWriter != null)
                            WriteEntityCsv(entWriter, handle, layout, "INSERT", effectiveLayer,
                                insPt.X * scaleToMm, insPt.Y * scaleToMm, insPt.X * scaleToMm, insPt.Y * scaleToMm,
                                0.0, blkName, attribSummary, ref totalEntities,
                                rotDeg: insRotDeg, scaleX: scaleX, scaleY: scaleY, mirrored: isMirrored);
                    }

                    if (wantAttrib && br.AttributeCollection != null && br.AttributeCollection.Count > 0)
                    {
                        foreach (ObjectId attId in br.AttributeCollection)
                        {
                            var ar = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                            if (ar == null || ar.IsErased || ar.Invisible) continue;
                            string arLayer = ResolveLayer(ar.Layer, effectiveLayer);
                            Point3d arPt = (ar.Justify == AttachmentPoint.BaseLeft ? ar.Position : ar.AlignmentPoint).TransformBy(transform);
                            WriteRow(mainWriter, ar.Handle.ToString(), "ATTRIB", arLayer, arPt, ar.Height * scaleToMm, ar.Rotation * 180.0 / Math.PI,
                                ar.TextString ?? string.Empty, NormalizeText(ar.TextString), blkName, layout,
                                layerFilter, layerList, textFilter, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm, scaleToMm,
                                byLayer, byType, ref totalRows);
                        }
                    }

                    if (explodeNested && depth < MaxBlockDepth && br.BlockTableRecord.IsValid && !visitedBlocks.Contains(br.BlockTableRecord))
                    {
                        var childBtr = tr.GetObject(br.BlockTableRecord, OpenMode.ForRead) as BlockTableRecord;
                        if (childBtr != null && !childBtr.IsLayout)
                        {
                            visitedBlocks.Add(br.BlockTableRecord);
                            try
                            {
                                ScanBlock(
                                    tr, childBtr, layout, transform * br.BlockTransform, effectiveLayer, blkName, depth + 1, visitedBlocks,
                                    wantText, wantMText, wantAttrib, wantTable, wantInsert, wantLine, wantPoly, wantHatch, explodeNested,
                                    layerFilter, layerList, textFilter, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm, scaleToMm,
                                    mainWriter, entWriter, byLayer, byType, ref totalRows, ref totalEntities);
                            }
                            finally
                            {
                                visitedBlocks.Remove(br.BlockTableRecord);
                            }
                        }
                    }
                }
                else if (ent is Line ln && wantLine)
                {
                    if (!PassesLayer(effectiveLayer, layerFilter, layerList)) continue;
                    Point3d p1 = ln.StartPoint.TransformBy(transform);
                    Point3d p2 = ln.EndPoint.TransformBy(transform);
                    if (!SegmentInBbox(p1, p2, scaleToMm, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm)) continue;
                    double x1 = p1.X * scaleToMm, y1 = p1.Y * scaleToMm, x2 = p2.X * scaleToMm, y2 = p2.Y * scaleToMm;
                    double len = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
                    string geom = string.Format(CultureInfo.InvariantCulture, "x2={0:0.#};y2={1:0.#};len={2:0.#}", x2, y2, len);
                    WriteRow(mainWriter, handle, "LINE", effectiveLayer, p1, len, Math.Atan2(y2 - y1, x2 - x1) * 180.0 / Math.PI,
                        geom, geom, parentBlock, layout, string.Empty, null, string.Empty, false, 0, 0, 0, 0, scaleToMm,
                        byLayer, byType, ref totalRows, allowEmptyText: true);
                    if (entWriter != null)
                        WriteEntityCsv(entWriter, handle, layout, "LINE", effectiveLayer, x1, y1, x2, y2, len, parentBlock, string.Empty, ref totalEntities);
                }
                else if (ent is Polyline pl && wantPoly)
                {
                    if (!PassesLayer(effectiveLayer, layerFilter, layerList)) continue;
                    int n = pl.NumberOfVertices;
                    int segs = pl.Closed ? n : Math.Max(0, n - 1);
                    for (int i = 0; i < segs; i++)
                    {
                        Point3d p1 = pl.GetPoint3dAt(i).TransformBy(transform);
                        Point3d p2 = pl.GetPoint3dAt((i + 1) % n).TransformBy(transform);
                        if (!SegmentInBbox(p1, p2, scaleToMm, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm)) continue;
                        double x1 = p1.X * scaleToMm, y1 = p1.Y * scaleToMm, x2 = p2.X * scaleToMm, y2 = p2.Y * scaleToMm;
                        double len = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
                        string geom = string.Format(CultureInfo.InvariantCulture, "x2={0:0.#};y2={1:0.#};len={2:0.#}", x2, y2, len);
                        WriteRow(mainWriter, handle, "LWPOLYLINE", effectiveLayer, p1, len, Math.Atan2(y2 - y1, x2 - x1) * 180.0 / Math.PI,
                            geom, geom, parentBlock, layout, string.Empty, null, string.Empty, false, 0, 0, 0, 0, scaleToMm,
                            byLayer, byType, ref totalRows, allowEmptyText: true);
                        if (entWriter != null)
                            WriteEntityCsv(entWriter, handle, layout, "LWPOLYLINE", effectiveLayer, x1, y1, x2, y2, len, parentBlock, "seg=" + i, ref totalEntities);
                    }
                }
                else if (ent is Polyline2d pl2 && wantPoly)
                {
                    if (!PassesLayer(effectiveLayer, layerFilter, layerList)) continue;
                    var pts2 = new List<Point3d>();
                    foreach (ObjectId vid in pl2)
                    {
                        var v2 = tr.GetObject(vid, OpenMode.ForRead) as Vertex2d;
                        if (v2 != null && !v2.IsErased) pts2.Add(v2.Position.TransformBy(transform));
                    }
                    int segs = pl2.Closed ? pts2.Count : Math.Max(0, pts2.Count - 1);
                    for (int i = 0; i < segs; i++)
                    {
                        Point3d p1 = pts2[i], p2 = pts2[(i + 1) % pts2.Count];
                        if (!SegmentInBbox(p1, p2, scaleToMm, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm)) continue;
                        double x1 = p1.X * scaleToMm, y1 = p1.Y * scaleToMm, x2 = p2.X * scaleToMm, y2 = p2.Y * scaleToMm;
                        double len = Math.Sqrt((x2 - x1) * (x2 - x1) + (y2 - y1) * (y2 - y1));
                        string geom = string.Format(CultureInfo.InvariantCulture, "x2={0:0.#};y2={1:0.#};len={2:0.#}", x2, y2, len);
                        WriteRow(mainWriter, handle, "POLYLINE", effectiveLayer, p1, len, Math.Atan2(y2 - y1, x2 - x1) * 180.0 / Math.PI,
                            geom, geom, parentBlock, layout, string.Empty, null, string.Empty, false, 0, 0, 0, 0, scaleToMm,
                            byLayer, byType, ref totalRows, allowEmptyText: true);
                        if (entWriter != null)
                            WriteEntityCsv(entWriter, handle, layout, "POLYLINE", effectiveLayer, x1, y1, x2, y2, len, parentBlock, "seg=" + i, ref totalEntities);
                    }
                }
                else if (ent is Circle cir && wantPoly)
                {
                    if (!PassesLayer(effectiveLayer, layerFilter, layerList)) continue;
                    Point3d cPt = cir.Center.TransformBy(transform);
                    if (!PointInBbox(cPt, scaleToMm, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm)) continue;
                    double rMm = cir.Radius * scaleToMm;
                    string geom = string.Format(CultureInfo.InvariantCulture, "r_mm={0:0.##};d_mm={1:0.##}", rMm, 2.0 * rMm);
                    WriteRow(mainWriter, handle, "CIRCLE", effectiveLayer, cPt, 2.0 * rMm, 0.0, geom, geom, parentBlock, layout,
                        string.Empty, null, string.Empty, false, 0, 0, 0, 0, scaleToMm, byLayer, byType, ref totalRows, allowEmptyText: true);
                    if (entWriter != null)
                        WriteEntityCsv(entWriter, handle, layout, "CIRCLE", effectiveLayer, cPt.X * scaleToMm, cPt.Y * scaleToMm, cPt.X * scaleToMm, cPt.Y * scaleToMm, 2.0 * rMm, parentBlock, geom, ref totalEntities);
                }
                else if (ent is Dimension dim && wantPoly)
                {
                    if (!PassesLayer(effectiveLayer, layerFilter, layerList)) continue;
                    Point3d tPt = dim.TextPosition.TransformBy(transform);
                    if (!PointInBbox(tPt, scaleToMm, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm)) continue;
                    double measMm = 0.0;
                    try { measMm = dim.Measurement * scaleToMm; } catch { }
                    string dTxt = NormalizeText(dim.DimensionText);
                    string norm = string.IsNullOrEmpty(dTxt) ? measMm.ToString("0.#", CultureInfo.InvariantCulture) : dTxt;
                    WriteRow(mainWriter, handle, "DIMENSION", effectiveLayer, tPt, measMm, 0.0, dim.DimensionText ?? string.Empty, norm, parentBlock, layout,
                        string.Empty, null, string.Empty, false, 0, 0, 0, 0, scaleToMm, byLayer, byType, ref totalRows, allowEmptyText: true);
                    if (entWriter != null)
                        WriteEntityCsv(entWriter, handle, layout, "DIMENSION", effectiveLayer, tPt.X * scaleToMm, tPt.Y * scaleToMm, tPt.X * scaleToMm, tPt.Y * scaleToMm, measMm, parentBlock, norm, ref totalEntities);
                }
                else if (ent is Hatch ht && wantHatch)
                {
                    if (!PassesLayer(effectiveLayer, layerFilter, layerList)) continue;
                    try
                    {
                        Extents3d ext = ht.GeometricExtents;
                        Point3d p1 = ext.MinPoint.TransformBy(transform);
                        Point3d p2 = ext.MaxPoint.TransformBy(transform);
                        if (!SegmentInBbox(p1, p2, scaleToMm, hasBboxMm, minXMm, minYMm, maxXMm, maxYMm)) continue;
                        double areaMm2 = 0;
                        try { areaMm2 = ht.Area * scaleToMm * scaleToMm; } catch { }
                        string pat = ht.PatternName ?? string.Empty;
                        WriteRow(mainWriter, handle, "HATCH", effectiveLayer, p1, areaMm2, 0.0, pat, pat, parentBlock, layout,
                            string.Empty, null, string.Empty, false, 0, 0, 0, 0, scaleToMm,
                            byLayer, byType, ref totalRows, allowEmptyText: true);
                        if (entWriter != null)
                            WriteEntityCsv(entWriter, handle, layout, "HATCH", effectiveLayer, p1.X * scaleToMm, p1.Y * scaleToMm, p2.X * scaleToMm, p2.Y * scaleToMm, areaMm2, parentBlock, "pattern=" + pat, ref totalEntities);
                    }
                    catch { }
                }
            }
        }

        private static string NormalizeText(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
            string s = CadCoordKit.CleanAutoCadText(raw, " ")
                .Replace("\u2205", "Ø")
                .Replace("\\U+2205", "Ø")
                .Replace("\\u+2205", "Ø");
            s = Regex.Replace(s, @"\\[A-Za-z][^;\\{}]*;", string.Empty);
            s = s.Replace("{", string.Empty).Replace("}", string.Empty);
            s = Regex.Replace(s, @"\s+", " ").Trim();
            return s;
        }

        private static void WriteRow(
            StreamWriter writer,
            string handle,
            string tipo,
            string capa,
            Point3d pt,
            double alturaMm,
            double rotDeg,
            string textoRaw,
            string textoNorm,
            string bloquePadre,
            string layout,
            string layerFilter,
            List<string> layerList,
            string textFilter,
            bool hasBboxMm,
            double minXMm,
            double minYMm,
            double maxXMm,
            double maxYMm,
            double scaleToMm,
            Dictionary<string, int> byLayer,
            Dictionary<string, int> byType,
            ref int totalRows,
            bool allowEmptyText = false)
        {
            if (!allowEmptyText && string.IsNullOrWhiteSpace(textoNorm)) return;
            if (!PassesLayer(capa, layerFilter, layerList)) return;
            if (!string.IsNullOrEmpty(textFilter) && textoNorm.IndexOf(textFilter, StringComparison.OrdinalIgnoreCase) < 0) return;

            double xMm = pt.X * scaleToMm;
            double yMm = pt.Y * scaleToMm;
            double zMm = pt.Z * scaleToMm;
            if (hasBboxMm && (xMm < minXMm || xMm > maxXMm || yMm < minYMm || yMm > maxYMm)) return;

            writer.WriteLine(string.Join(",",
                Csv(handle),
                Csv(tipo),
                Csv(capa),
                Math.Round(xMm, 4).ToString("0.####", CultureInfo.InvariantCulture),
                Math.Round(yMm, 4).ToString("0.####", CultureInfo.InvariantCulture),
                Math.Round(zMm, 4).ToString("0.####", CultureInfo.InvariantCulture),
                Math.Round(alturaMm, 4).ToString("0.####", CultureInfo.InvariantCulture),
                Math.Round(rotDeg, 1).ToString("0.#", CultureInfo.InvariantCulture),
                Csv(textoRaw),
                Csv(textoNorm),
                Csv(bloquePadre),
                Csv(layout)));

            totalRows++;
            byLayer[capa] = byLayer.TryGetValue(capa, out int c) ? c + 1 : 1;
            byType[tipo] = byType.TryGetValue(tipo, out int k) ? k + 1 : 1;
        }

        private static void WriteEntityCsv(
            StreamWriter writer,
            string handle,
            string space,
            string kind,
            string layer,
            double x1, double y1, double x2, double y2, double len,
            string block, string extra,
            ref int totalEntities,
            double? rotDeg = null,
            double? scaleX = null,
            double? scaleY = null,
            bool? mirrored = null)
        {
            writer.WriteLine(string.Join(",",
                Csv(handle), Csv(space), Csv(kind), Csv(layer),
                Math.Round(x1, 4).ToString("0.####", CultureInfo.InvariantCulture),
                Math.Round(y1, 4).ToString("0.####", CultureInfo.InvariantCulture),
                Math.Round(x2, 4).ToString("0.####", CultureInfo.InvariantCulture),
                Math.Round(y2, 4).ToString("0.####", CultureInfo.InvariantCulture),
                Math.Round(len, 4).ToString("0.####", CultureInfo.InvariantCulture),
                rotDeg.HasValue ? Math.Round(rotDeg.Value, 2).ToString("0.##", CultureInfo.InvariantCulture) : string.Empty,
                scaleX.HasValue ? Math.Round(scaleX.Value, 4).ToString("0.####", CultureInfo.InvariantCulture) : string.Empty,
                scaleY.HasValue ? Math.Round(scaleY.Value, 4).ToString("0.####", CultureInfo.InvariantCulture) : string.Empty,
                mirrored.HasValue ? (mirrored.Value ? "true" : "false") : string.Empty,
                Csv(block), Csv(extra)));
            totalEntities++;
        }

        private static bool PassesLayer(string layer, string layerFilter, List<string> layerList)
        {
            string l = layer ?? string.Empty;
            if (!string.IsNullOrEmpty(layerFilter) && l.IndexOf(layerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                return false;
            if (layerList != null && layerList.Count > 0)
            {
                bool matched = false;
                for (int i = 0; i < layerList.Count; i++)
                {
                    if (l.IndexOf(layerList[i], StringComparison.OrdinalIgnoreCase) >= 0) { matched = true; break; }
                }
                if (!matched) return false;
            }
            return true;
        }

        private static bool PointInBbox(Point3d pt, double scaleToMm, bool hasBboxMm, double minX, double minY, double maxX, double maxY)
        {
            if (!hasBboxMm) return true;
            double x = pt.X * scaleToMm;
            double y = pt.Y * scaleToMm;
            return x >= minX && x <= maxX && y >= minY && y <= maxY;
        }

        private static bool SegmentInBbox(Point3d p1, Point3d p2, double scaleToMm, bool hasBboxMm, double minX, double minY, double maxX, double maxY)
        {
            if (!hasBboxMm) return true;
            double sMinX = Math.Min(p1.X, p2.X) * scaleToMm;
            double sMaxX = Math.Max(p1.X, p2.X) * scaleToMm;
            double sMinY = Math.Min(p1.Y, p2.Y) * scaleToMm;
            double sMaxY = Math.Max(p1.Y, p2.Y) * scaleToMm;
            return !(sMaxX < minX || sMinX > maxX || sMaxY < minY || sMinY > maxY);
        }

        private static string ResolveLayer(string entityLayer, string parentLayer)
        {
            if (string.IsNullOrEmpty(entityLayer) || (entityLayer == "0" && !string.IsNullOrEmpty(parentLayer)))
                return parentLayer ?? "0";
            return entityLayer;
        }

        private static string ResolveBlockName(Transaction tr, BlockReference br)
        {
            try
            {
                ObjectId id = br.DynamicBlockTableRecord.IsValid ? br.DynamicBlockTableRecord : br.BlockTableRecord;
                var def = (BlockTableRecord)tr.GetObject(id, OpenMode.ForRead);
                return def.Name ?? br.Name ?? string.Empty;
            }
            catch { return br.Name ?? string.Empty; }
        }

        private static string ResolveOutputPath(string requested, string salidasDir, string defaultFile)
        {
            if (string.IsNullOrWhiteSpace(requested))
                return Path.Combine(salidasDir, defaultFile);

            string resolved = Path.IsPathRooted(requested) ? requested : Path.Combine(salidasDir, requested);
            string dir = Path.GetDirectoryName(resolved);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            return resolved;
        }

        private static string ComputeSha256(string path)
        {
            try
            {
                using (var sha = SHA256.Create())
                using (var fs = File.OpenRead(path))
                    return BitConverter.ToString(sha.ComputeHash(fs)).Replace("-", string.Empty).ToLowerInvariant();
            }
            catch { return string.Empty; }
        }

        private static string SanitizeFileName(string name)
        {
            if (string.IsNullOrWhiteSpace(name)) return "drawing";
            var sb = new StringBuilder(name.Length);
            foreach (char c in name)
                sb.Append(char.IsLetterOrDigit(c) || c == '_' || c == '-' ? c : '_');
            return sb.ToString().Trim('_');
        }

        private static string Csv(string value)
        {
            string s = value ?? string.Empty;
            if (s.IndexOfAny(new[] { ',', '"', '\r', '\n' }) >= 0)
                return "\"" + s.Replace("\"", "\"\"") + "\"";
            return s;
        }
    }
}
