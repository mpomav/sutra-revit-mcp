using System;
using System.Collections.Generic;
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
    /// Reads DBText, MText (format-stripped), and BlockReference AttributeReference entities with
    /// coordinates normalized to mm (64-bit double rounded to 0.1 mm, matching linked DWGs in Revit
    /// and supporting UTM coordinates without int32 overflow). Supports compact
    /// [x_mm, y_mm, h_mm, text, layer] output, optional origin_mm relative shift, include_extents,
    /// units_override, layer_filter, text_filter, bbox_mm / bbox, include_mtext, include_attributes, and limit.
    /// </summary>
    internal static class CadTextsCommand
    {
        public static JObject Execute(JObject args)
        {
            string spaceMode = ((string)args["space"] ?? "model").Trim().ToLowerInvariant();
            string layerFilter = ((string)args["layer_filter"] ?? string.Empty).Trim();
            string textFilter = ((string)args["text_filter"] ?? string.Empty).Trim();
            bool includeMText = (bool?)args["include_mtext"] ?? true;
            bool includeAttributes = (bool?)args["include_attributes"] ?? true;
            bool includeExtents = (bool?)args["include_extents"] ?? false;
            bool compact = (bool?)args["compact"] ?? true;
            string unitsOverrideRaw = (string)args["units_override"];
            int limit = Math.Max(1, Math.Min(5000, (int?)args["limit"] ?? 500));

            var results = new JArray();
            var byLayer = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            int totalMatched = 0;
            CadCoordKit.ScaleSanity sanity = new CadCoordKit.ScaleSanity();
            int coordDecimals = 1;
            double scaleToMm = 1.0;
            string unitsOverride = null;
            double originXMm = 0.0, originYMm = 0.0;
            string drawingName = "";
            string sourceUnits = "";
            bool isSideDb = false;

            using (var scope = CadSideDbScope.Open(args))
            {
                Database db = scope.Database;
                Transaction tr = scope.Transaction;
                isSideDb = scope.IsSideDatabase;
                drawingName = scope.DrawingName;
                sourceUnits = db.Insunits.ToString();
                scaleToMm = CadCoordKit.ResolveScaleToMm(db.Insunits, unitsOverrideRaw, out unitsOverride);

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
                else if (args["bbox"] is JArray bb && bb.Count >= 4)
                {
                    minXMm = Math.Min((double)bb[0], (double)bb[2]) * scaleToMm;
                    maxXMm = Math.Max((double)bb[0], (double)bb[2]) * scaleToMm;
                    minYMm = Math.Min((double)bb[1], (double)bb[3]) * scaleToMm;
                    maxYMm = Math.Max((double)bb[1], (double)bb[3]) * scaleToMm;
                    hasBboxMm = true;
                }

                CadCoordKit.ResolveOriginMm(args, hasBboxMm, minXMm, minYMm, out originXMm, out originYMm, out _);

                sanity = CadCoordKit.DetectScaleSanity(tr, db, unitsOverride);
                coordDecimals = sanity.RecommendedDecimals;
                var bt = (BlockTable)tr.GetObject(db.BlockTableId, OpenMode.ForRead);
                var spacesToScan = new List<KeyValuePair<string, ObjectId>>();

                if (spaceMode == "model" || spaceMode == "all")
                    spacesToScan.Add(new KeyValuePair<string, ObjectId>("Model", bt[BlockTableRecord.ModelSpace]));

                if (spaceMode == "paper" || spaceMode == "all")
                {
                    foreach (ObjectId bid in bt)
                    {
                        var btr = (BlockTableRecord)tr.GetObject(bid, OpenMode.ForRead);
                        if (btr.IsLayout && bid != bt[BlockTableRecord.ModelSpace])
                            spacesToScan.Add(new KeyValuePair<string, ObjectId>(btr.Name, bid));
                    }
                }

                void TryCollect(Entity ent, string text, string layer, string kind, string space, Point3d pt, double height, double rotRad, string block, string tag)
                {
                    if (string.IsNullOrWhiteSpace(text)) return;
                    if (!string.IsNullOrEmpty(layerFilter) && layer.IndexOf(layerFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        return;
                    if (!string.IsNullOrEmpty(textFilter) && text.IndexOf(textFilter, StringComparison.OrdinalIgnoreCase) < 0)
                        return;

                    double xMm = pt.X * scaleToMm;
                    double yMm = pt.Y * scaleToMm;
                    if (hasBboxMm && (xMm < minXMm || xMm > maxXMm || yMm < minYMm || yMm > maxYMm))
                        return;

                    totalMatched++;
                    byLayer[layer] = byLayer.TryGetValue(layer, out int c) ? c + 1 : 1;

                    if (results.Count < limit)
                    {
                        double xOut = CadCoordKit.RoundCoord(xMm - originXMm, coordDecimals);
                        double yOut = CadCoordKit.RoundCoord(yMm - originYMm, coordDecimals);
                        double hOut = CadCoordKit.RoundCoord(height * scaleToMm, coordDecimals);
                        JArray extMm = includeExtents
                            ? CadCoordKit.TryGetExtentsMm(ent, Matrix3d.Identity, scaleToMm, originXMm, originYMm, xMm, yMm)
                            : null;

                        if (compact)
                        {
                            var row = new JArray(xOut, yOut, hOut, text, layer);
                            if (includeExtents) row.Add(extMm);
                            results.Add(row);
                        }
                        else
                        {
                            var row = new JObject
                            {
                                ["kind"] = kind,
                                ["text"] = text,
                                ["layer"] = layer,
                                ["x_mm"] = xOut,
                                ["y_mm"] = yOut,
                                ["height_mm"] = hOut,
                                ["rot_deg"] = Math.Round(rotRad * 180.0 / Math.PI, 1)
                            };
                            if (includeExtents) row["extents_mm"] = extMm;
                            if (spaceMode == "all") row["space"] = space;
                            if (!string.IsNullOrEmpty(block)) row["block"] = block;
                            if (!string.IsNullOrEmpty(tag)) row["tag"] = tag;
                            results.Add(row);
                        }
                    }
                }

                foreach (var sp in spacesToScan)
                {
                    var btr = (BlockTableRecord)tr.GetObject(sp.Value, OpenMode.ForRead);
                    foreach (ObjectId eid in btr)
                    {
                        Entity ent = tr.GetObject(eid, OpenMode.ForRead) as Entity;
                        if (ent == null || ent.IsErased) continue;

                        if (ent is DBText dt)
                        {
                            string txt = CleanText(dt.TextString);
                            Point3d pt = dt.Justify == AttachmentPoint.BaseLeft ? dt.Position : dt.AlignmentPoint;
                            TryCollect(dt, txt, dt.Layer ?? string.Empty, "TEXT", sp.Key, pt, dt.Height, dt.Rotation, null, null);
                        }
                        else if (includeMText && ent is MText mt)
                        {
                            string txt = CleanText(mt.Text);
                            TryCollect(mt, txt, mt.Layer ?? string.Empty, "MTEXT", sp.Key, mt.Location, mt.TextHeight, mt.Rotation, null, null);
                        }
                        else if (includeAttributes && ent is BlockReference br && br.AttributeCollection != null && br.AttributeCollection.Count > 0)
                        {
                            string blkName = ResolveBlockName(tr, br);
                            foreach (ObjectId attId in br.AttributeCollection)
                            {
                                var ar = tr.GetObject(attId, OpenMode.ForRead) as AttributeReference;
                                if (ar == null || ar.IsErased || ar.Invisible) continue;
                                string txt = CleanText(ar.TextString);
                                string layer = string.IsNullOrEmpty(ar.Layer) ? (br.Layer ?? string.Empty) : ar.Layer;
                                Point3d arPt = ar.Justify == AttachmentPoint.BaseLeft ? ar.Position : ar.AlignmentPoint;
                                TryCollect(ar, txt, layer, "ATTRIB", sp.Key, arPt, ar.Height, ar.Rotation, blkName, ar.Tag);
                            }
                        }
                    }
                }

                scope.Complete();
            }

            var byLayerObj = new JObject();
            foreach (var kv in byLayer.OrderByDescending(k => k.Value).Take(50))
                byLayerObj[kv.Key] = kv.Value;

            var resp = new JObject
            {
                ["drawing"] = drawingName,
                ["is_side_database"] = isSideDb,
                ["source_units"] = sourceUnits,
                ["scale_to_mm"] = scaleToMm,
                ["origin_mm"] = new JArray(CadCoordKit.RoundMm(originXMm), CadCoordKit.RoundMm(originYMm)),
                ["space"] = spaceMode,
                ["compact"] = compact,
                ["format"] = compact
                    ? (includeExtents ? "[x_mm, y_mm, height_mm, text, layer, [x1, y1, x2, y2]]" : "[x_mm, y_mm, height_mm, text, layer]")
                    : "object",
                ["total_matched"] = totalMatched,
                ["returned"] = results.Count,
                ["truncated"] = totalMatched > results.Count,
                ["by_layer"] = byLayerObj,
                ["texts"] = results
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

        private static string CleanText(string raw) => CadCoordKit.CleanAutoCadText(raw, " ");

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
    }
}
